// full-perf 子命令（自 run-full-perf.sh 迁移，T4-3）：微基准侧编排步骤。
// 由 full 入口第 1 步以 SKIP_REPORT=1 调用；单独跑只在调试时用，报告只能含 BDN 明细。
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PalORM.Bench.Shared;

namespace PalORM.PerfCli;

internal static class FullPerf
{
    /// <summary>本进程内的 [0/6]…[5/6] 步骤耗时（阶段 0 时间分解用）。
    /// <para>与 PerfCli 的步骤表不同：这里拆的是"步骤 1"内部（构建/负载/内存/启动/BDN/门禁），
    /// 因为步骤 1 占全量墙钟的约三分之一，不拆开就无法判断"5 分 48 秒"花在哪。</para></summary>
    private static readonly List<PerfInnerStep> InnerSteps = [];

    public static IReadOnlyList<PerfInnerStep> Steps => InnerSteps;

    public static int Run(bool skipReport, bool withRemote)
    {
        InnerSteps.Clear();
        var root = Perf.RepoRoot();
        var benchDir = Path.Combine(root, "bench", "PalORM.Benchmarks");
        const string gate = "tools/PalORM.PerfGate";
        var resultsDir = Path.Combine(root, "BenchmarkDotNet.Artifacts", "results");
        var reportDir = Path.Combine(root, "bench", "reports");
        var stamp = Perf.Stamp();
        var reportMd = Path.Combine(reportDir, $"perf-report-{stamp}.md");
        var logDir = Path.Combine(reportDir, $"logs-{stamp}");
        Directory.CreateDirectory(reportDir);
        Directory.CreateDirectory(logDir);

        Perf.Step("[0/6] 构建（Release）");
        var stepSw = System.Diagnostics.Stopwatch.StartNew();
        BuildTail(benchDir, "PalORM.Benchmarks.csproj");
        BuildTail(Path.Combine(root, gate), "PalORM.PerfGate.csproj");
        // 启动量具（[3/6]）以 --no-build 跑 SourceGen.Tests 的 Release 产物——不在此构建时，
        // 新机器/清理 bin 后该步恒 fail（exe 缺失，2026-09-26 基线重录实测）。
        BuildTail(Path.Combine(root, "test", "PalORM.SourceGen.Tests"), "PalORM.SourceGen.Tests.csproj");
        RecordInner("构建（Release，三项目）", stepSw);

        Perf.Step("[1/6] 负载测试 第 1 轮（维度 3/4/11）");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        _ = Perf.RunFiltered("dotnet", $"run --project \"{benchDir}\" -c Release --no-build -- --workload",
            Path.Combine(logDir, "workload-run1.log"), "threads|种子");
        RecordInner("负载测试 run1", stepSw);
        Perf.Step("[1/6] 负载测试 第 2 轮（运行间方差对照）");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        _ = Perf.RunFiltered("dotnet", $"run --project \"{benchDir}\" -c Release --no-build -- --workload",
            Path.Combine(logDir, "workload-run2.log"), "threads");
        RecordInner("负载测试 run2", stepSw);
        var workloadJson = Perf.NewestFile(Path.Combine(benchDir, "bin", "Release", "net10.0"), "workload-sqlite-*.json");

        Perf.Step("[2/6] 大结果集内存 + 构建分配（维度 1/7）");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        _ = Perf.RunFiltered("dotnet", $"run --project \"{benchDir}\" -c Release --no-build -- --memory",
            Path.Combine(logDir, "memory.log"), "memory");
        RecordInner("大结果集内存 + 构建分配", stepSw);
        var memoryJson = Perf.NewestFile(Path.Combine(benchDir, "bin", "Release", "net10.0"), "memory-sqlite.json");

        Perf.Step("[3/6] 启动量具（维度 9：单方法 IL 上界，两维）");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        var (startupCode, startupOutput) = Perf.RunCapture("dotnet",
            $"run --project \"{Path.Combine(root, "test", "PalORM.SourceGen.Tests")}\" -c Release --no-build -- --treenode-filter \"/*/*/RegistryScaleTests/*\"");
        RecordInner("启动量具", stepSw);
        var startup = startupCode == 0 && startupOutput.Contains("成功: 2", StringComparison.Ordinal) ? "ok" : "fail";
        Perf.Out($"启动量具: {startup}");
        // 落盘供编排层（perf report）在生成统一报告时取用——统一报告在全部夹具之后才生成，
        // 不能依赖本脚本的进程内变量
        File.WriteAllText(Path.Combine(reportDir, "last-startup-status.txt"), startup, new UTF8Encoding(false));

        Perf.Step("[4/6] BDN 微基准（维度 1，与门禁同参 1/2/3）");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        // 先清结果目录——混入陈旧报告会让门禁读到截断/异构 JSON（实测先例）
        var bdnArtifacts = Path.Combine(root, "BenchmarkDotNet.Artifacts");
        if (Directory.Exists(bdnArtifacts))
        {
            Directory.Delete(bdnArtifacts, recursive: true);
        }
        // PALORM_BENCH_LABEL：显式声明这是"门禁同参集"（可复现的操作性子集，与临时单基准跑区分开）
        Environment.SetEnvironmentVariable("PALORM_BENCH_LABEL", "gate-set");
        // 2026-09-30 全面性能轮实测（修复）：BDN filter 不能带 bash 单引号——ProcessStartInfo
        // 参数串不剥引号（bash 才剥），BDN 收到字面引号报 typo 且 filter 全空；退出码必须接住，
        // 否则 BDN 失败被吞、推迟到门禁 FATAL"结果目录不存在"才暴露（B104 家族）。
        // 2026-11-02 降参 3/5 → 2/3：门禁三条阈值里，分配（+20%）与分配比（+10%）都是确定性量，
        // 与迭代次数无关；耗时比（+30%）是同轮比值且容差宽。省约 40~60 秒。
        // 2026-12-06 修：757f509（P-04 长期回归）把 PalORM_Format_LongColumns 登记进基线，
        // 但 filter 未同步，导致每轮门禁必报「结果缺失」。按方法名精确补跑，不展开整个
        // SqlBuildBenchmarks（其余 3 个方法无基线条目，跑也不参与判定）。
        // 2026-12-11（M1）：ShapeBenchmarks（S3 Sparse/S5 LongText 形状维度）并入同参集——
        // 维度 5 状态由 BDN 信封中的形状条目推导，不入集则形状基准永不进正式批。
        int bdnExit = Perf.RunFiltered("dotnet",
            $"run --project \"{benchDir}\" -c Release --no-build -- " +
            "--filter *CrudBenchmarks* *OrmComparisonBenchmarks* *PalORM_Format_LongColumns* *ShapeBenchmarks* " +
            "--launchCount 1 --warmupCount 2 --iterationCount 3 --exporters json",
            Path.Combine(logDir, "bdn.log"), "Global total");
        // B131（2026-10-04 实测）：BDN filter 失配（含 glob 展开形态）时进交互/打印清单后仍退 0——
        // RunFiltered 第四参是控制台过滤正则不是失败判据，只看退出码会把零执行报成 OK。
        // B191（2026-10-17 实测）：存在性判据仍被零执行打穿——BDN job exe 构建失败（NU1101，
        // vendored Weaver 冷缓存）时同样打印 "Global total time: .. executed benchmarks: 0"
        // 且退 0；判据升级为解析 executed benchmarks 计数，缺失或为 0 即失败（与 DapperSuite 的
        // "returned 0 benchmarks" 判据同族对称，d855b65）。
        var bdnLog = File.ReadAllText(Path.Combine(logDir, "bdn.log"));
        var executedMatch = Regex.Match(bdnLog, @"executed benchmarks:\s*(\d+)");
        if (bdnExit == 0
            && (!bdnLog.Contains("Global total", StringComparison.Ordinal)
                || !executedMatch.Success
                || executedMatch.Groups[1].Value == "0"))
        {
            Perf.Err($"=== BDN 零执行（filter 失配/交互模式退出/job 构建失败，见 {Path.Combine(logDir, "bdn.log")}）===");
            bdnExit = 1;
        }
        RecordInner("BDN 微基准（门禁同参 1/2/3）", stepSw);

        Perf.Step("[5/6] 门禁判定");
        stepSw = System.Diagnostics.Stopwatch.StartNew();
        var gateLog = Path.Combine(logDir, "gate.log");
        var gateExit = Perf.RunTail("dotnet",
            $"run --project \"{Path.Combine(root, gate)}\" -c Release --no-build -- " +
            $"check --results \"{resultsDir}\" --baseline \"{Path.Combine(root, "bench", "baselines", "perf-baseline.json")}\"",
            gateLog, 3);
        RecordInner("门禁判定（BDN 基线）", stepSw);

        Perf.Step("[6/6] 生成 markdown 报告");
        // SKIP_REPORT=1：由编排层（perf full）在全部夹具跑完后统一生成一份报告。
        if (skipReport)
        {
            Perf.Out("已跳过（SKIP_REPORT=1，报告由编排层在全部夹具完成后统一生成）");
        }
        else
        {
            stepSw = System.Diagnostics.Stopwatch.StartNew();
            RunReport(root, resultsDir, workloadJson, memoryJson, startup, reportMd);
            RecordInner("生成 markdown 报告", stepSw);
        }

        if (withRemote && File.Exists(Path.Combine(root, ".env.test")))
        {
            Perf.Out("（WITH_REMOTE=1：远程批量档由 .ai/perf-probe/RemoteBulk.cs 承担，属 gitignored 本地探针，不在本命令内复刻）");
        }

        Perf.Out("");
        Perf.Out("═══════════════════════════════════════════");
        Perf.Out(" 全量测评完成");
        // 报告行只在真生成了报告时打印——SKIP_REPORT 时打印预留路径会让人去找不存在的文件
        Perf.Out(skipReport
            ? " 报告: 由编排层（perf full 的第 5 步）在全部夹具完成后生成"
            : $" 报告: {reportMd}");
        Perf.Out($" 日志: {logDir}");
        Perf.Out($" 门禁: {(gateExit == 0 ? "通过" : "存在回归（见 gate.log）")}");
        Perf.Out("═══════════════════════════════════════════");
        // BDN 失败（含 filter 形态错）就地失败——负载/内存/启动是补充维度可容忍，
        // BDN 是门禁数据源不可容忍（2026-09-30 修复：吞码缺陷）。
        // B192（2026-10-17 实测）：gateExit 曾被吞——门禁 FATAL（BDN 报告 JSON 缺字段）时本步
        // 仍返回 0，编排层标 OK 继续跑 15 分钟 PerfHub 才在总门禁暴露；gate 非零（回归/FATAL
        // 同返 1）即就地失败，与 bdnExit 同族传播，不再让坏数据流到下一步。
        if (bdnExit != 0) return bdnExit;
        WriteInnerSteps(root, stamp);
        return gateExit;
    }

    /// <summary>内部步骤耗时落旁车（跨进程可读；同进程的 TimingReport 优先读内存列表）。
    /// 写失败只告警不阻断——时间分解是诊断材料，不能因为它让全量跑测失败。</summary>
    private static void WriteInnerSteps(string root, string stamp)
    {
        try
        {
            string dir = Path.Combine(root, "bench", "reports");
            File.WriteAllText(
                Path.Combine(dir, $"fullperf-steps-{stamp}.json"),
                JsonSerializer.Serialize(InnerSteps, TimingCliJsonContext.Default.ListPerfInnerStep));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Perf.Err($"内部步骤计时落盘失败（不影响跑测）：{ex.Message}");
        }
    }

    private static void RecordInner(string name, System.Diagnostics.Stopwatch sw)
        => InnerSteps.Add(new PerfInnerStep { Name = name, Seconds = sw.Elapsed.TotalSeconds });

    /// <summary>统一报告生成（report 入口与 full-perf 第 6 步共用；失败不抛出——报告的价值恰在如实呈现回归）。</summary>
    public static void RunReport(string root, string resultsDir, string? workloadJson, string? memoryJson, string startup, string reportMd)
    {
        var benchBin = Path.Combine(root, "bench", "PalORM.Benchmarks", "bin", "Release", "net10.0");
        workloadJson ??= Perf.NewestFile(benchBin, "workload-sqlite-*.json");
        memoryJson ??= Perf.NewestFile(benchBin, "memory-sqlite.json");
        var startupFile = Path.Combine(root, "bench", "reports", "last-startup-status.txt");
        var startupArg = File.Exists(startupFile) ? File.ReadAllText(startupFile).Trim() : startup;
        Directory.CreateDirectory(Path.Combine(root, "bench", "reports"));
        var outPath = reportMd;

        var args = $"report --results \"{resultsDir}\" " +
            $"--baseline \"{Path.Combine(root, "bench", "baselines", "perf-baseline.json")}\" " +
            $"--envelopes \"{Path.Combine(root, "bench", "results")}\" " +
            $"--index-baseline \"{Path.Combine(root, "bench", "baselines", "perfhub-index-baseline.json")}\" " +
            $"--out \"{outPath}\"";
        if (workloadJson is not null)
        {
            args += $" --workload \"{workloadJson}\"";
        }
        if (memoryJson is not null)
        {
            args += $" --memory \"{memoryJson}\"";
        }
        if (startupArg.Length > 0)
        {
            args += $" --startup \"{startupArg}\"";
        }
        _ = Perf.Run("dotnet", $"run --project \"{Path.Combine(root, "tools", "PalORM.PerfGate")}\" -c Release -- {args}");
        Perf.Out($"报告: {outPath}");
    }

    private static void BuildTail(string projectDir, string csproj)
    {
        var (_, output) = Perf.RunCapture("dotnet", $"build \"{Path.Combine(projectDir, csproj)}\" -c Release --nologo");
        // 等价 `2>&1 | tail -2`：只显示最后两行（tail 直通保留子进程行尾）
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.TakeLast(2))
        {
            Console.WriteLine(line.TrimEnd('\r'));
        }
    }
}
