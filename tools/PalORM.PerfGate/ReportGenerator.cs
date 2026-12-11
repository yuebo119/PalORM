using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PalORM.Bench.Shared;

namespace PalORM.PerfGate;

/// <summary>一键测评的 markdown 报告汇总——读取 BDN 结果、负载与内存 JSON，产出带表格的完整报告。
/// <para>由 scripts/run-full-perf.sh 在全部测量步之后调用（`report` 子命令）。</para></summary>
internal static partial class ReportGenerator
{
    internal sealed record WorkloadTierJson(
        int Threads, long OpsPerSecond, double P50Ms, double P95Ms, double P99Ms);

    internal sealed class WorkloadReportJson
    {
        public int Schema { get; set; }

        public string? Shape { get; set; }

        public long Rows { get; set; }

        public double WriteRatio { get; set; }

        public List<WorkloadTierJson> Tiers { get; set; } = [];
    }

    internal sealed record MemoryTierJson(long Rows, double AllocMb, double LiveMb, double Ms);

    internal sealed record BuildAllocJson(double FromB, double WhereToSqlB);

    internal sealed class MemoryReportJson
    {
        public int Schema { get; set; }

        public string? Shape { get; set; }

        public long SeedRows { get; set; }

        public BuildAllocJson? Build { get; set; }

        public List<MemoryTierJson> Tiers { get; set; } = [];
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(WorkloadReportJson))]
    [JsonSerializable(typeof(MemoryReportJson))]
    internal sealed partial class SectionJsonContext : JsonSerializerContext;

    internal static (int Passed, int Total) Generate(
        string resultsDirectory,
        PerfBaseline baseline,
        ReportInputs inputs,
        string outputPath)
    {
        ResultSet results = ResultReader.Read(resultsDirectory);
        // 结果库批次——维度总览与跨夹具节都据此判定，避免"报告只有绿项"或"标了未实现其实已实现"
        List<PerfResultEnvelope> runs = string.IsNullOrEmpty(inputs.EnvelopesDirectory)
            ? []
            : IndexGenerator.LoadAll(inputs.EnvelopesDirectory);

        var md = new StringBuilder(8_192);
        AppendHeader(md, baseline, runs);
        AppendProvenance(md, resultsDirectory, runs);
        AppendDimensionOverview(
            md,
            hasWorkload: File.Exists(inputs.WorkloadJsonPath ?? string.Empty),
            hasMemory: File.Exists(inputs.MemoryJsonPath ?? string.Empty),
            startupPassed: string.Equals(inputs.StartupStatus, "ok", StringComparison.OrdinalIgnoreCase),
            runs);
        int passed = AppendBdnSection(md, baseline, results);
        AppendOptionalSection(md, inputs.WorkloadJsonPath, AppendWorkloadSection);
        AppendOptionalSection(md, inputs.MemoryJsonPath, AppendMemorySection);
        AppendCrossFixtureSection(md, inputs.EnvelopesDirectory, inputs.IndexBaselinePath);
        md.AppendLine();
        md.AppendLine("> 本报告由 `tools/PalORM.PerfGate report` 生成；口径与阈值定义见 docs/性能基准规范.md。");

        string directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(outputPath, md.ToString());
        PrintConsoleSummary(baseline, runs, passed, outputPath);
        return (passed, baseline.Benchmarks.Count);
    }

    /// <summary>控制台表格摘要——报告写文件之后把关键结果直接打到终端。
    /// <para>为什么要有：报告是 markdown 文件，跑完得打开才知道结果；而"跑测时人在看终端"
    /// 是常态。这里只放三张最小的表——各夹具最近一批、门禁判定、12 维覆盖，
    /// 明细仍以报告文件为准。</para></summary>
    private static void PrintConsoleSummary(
        PerfBaseline baseline, List<PerfResultEnvelope> runs, int passed, string outputPath)
    {
        Console.WriteLine();
        Console.WriteLine("╭─ 测试结果 " + new string('─', 62));
        Console.WriteLine("│ 各夹具最近一批");
        // 列宽按实际数据定：时间戳 25 显示列（"2026-09-23 18:27:11 +08:00"）、
        // 方言范围最长 24（"MySQL+PostgreSQL+SQLite"），故各留 26。
        Console.WriteLine("│ " + Pad("夹具", 12) + Pad("批次时间", 26) + Pad("方言范围", 26) + Pad("项数", 6)
            + Pad("失败", 6) + "健康度");
        foreach (IGrouping<string, PerfResultEnvelope> group in runs.GroupBy(static r => r.Harness))
        {
            List<PerfResultEnvelope> candidates =
                [.. group.Where(static x => !PerfResultWriter.IsSubsetLabel(x.Label))];
            if (candidates.Count == 0)
            {
                continue;
            }

            PerfResultEnvelope r = candidates[0];
            int failures = r.Sections.Count(static s => s.Kind.Contains("failure", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("│ " + Pad(r.Harness, 12) + Pad(r.Timestamp, 26) + Pad(IndexGenerator.DialectScope(r), 26)
                + Pad(r.Items.Count.ToString(CultureInfo.InvariantCulture), 6)
                + Pad(failures > 0 ? $"⚠{failures}" : "—", 6)
                + (r.Regime.Health is "clean" ? "clean" : r.Regime.Health));
        }

        Console.WriteLine("│");
        Console.WriteLine("│ 门禁");
        string bdnLine = string.Create(CultureInfo.InvariantCulture,
            $"│   微基准 BDN：{passed}/{baseline.Benchmarks.Count} 阈值内");
        Console.WriteLine(bdnLine + (passed == baseline.Benchmarks.Count ? " ✓" : " ✗ 有回归"));
        Console.WriteLine($"│   报告：{outputPath}");
        Console.WriteLine("╰" + new string('─', 72));
    }

    /// <summary>按显示宽度左对齐填充——中文按 2 列算，否则表格会错位。</summary>
    private static string Pad(string text, int width)
    {
        int shown = 0;
        foreach (char ch in text)
        {
            shown += ch > 0x2E80 ? 2 : 1;
        }

        return text + new string(' ', Math.Max(1, width - shown));
    }

    /// <summary>可选输入路径——统一报告的数据来源。缺项即"该节未采集"，不是错误。</summary>
    internal sealed record ReportInputs(
        string? WorkloadJsonPath,
        string? MemoryJsonPath,
        string? StartupStatus,
        string? EnvelopesDirectory,
        string? IndexBaselinePath);

    /// <summary>跨夹具节——把结果库里三套夹具的批次、口径登记、健康度与关键项追加到同一份报告。
    /// 这是"一次跑测出一份报告"的落点：此前 BDN 明细在 perf-report-*.md、跨夹具登记在
    /// perf-index.md，读者要自己拼。</summary>
    private static void AppendCrossFixtureSection(
        StringBuilder md, string? envelopesDirectory, string? indexBaselinePath)
    {
        md.AppendLine();
        md.AppendLine("---");
        md.AppendLine();
        md.AppendLine("## 跨夹具批次登记");
        md.AppendLine();

        if (string.IsNullOrEmpty(envelopesDirectory))
        {
            md.AppendLine("（未传入 `--envelopes`，本节未采集）");
            return;
        }

        if (!IndexGenerator.TryAppend(md, envelopesDirectory, out string reason))
        {
            md.AppendLine(CultureInfo.InvariantCulture, $"（{reason}）");
            return;
        }

        if (!string.IsNullOrEmpty(indexBaselinePath) && File.Exists(indexBaselinePath))
        {
            md.AppendLine();
            md.AppendLine(CultureInfo.InvariantCulture, $"索引门禁基线：`{indexBaselinePath}`。");
            md.AppendLine("判定命令 `tools/PalORM.PerfGate check-index --baseline <该文件>`"
                + "（本报告不重复其退出码）。");
        }
    }

    /// <summary>数据源与新鲜度（2026-11-02 单源重组）：报告分两层，各用一份测量数据源——
    /// 8+1 组横评（CrossBench 单批，9 组同批同轮）与 PalORM 回归（PerfHub 批，3 臂）。
    /// 两者夹具与批次都不同，比值只在各自视图内可比。批次时间与覆盖状态顶到报告最前面，
    /// 防止"读到的是最新数字"这类误读（旧报告曾把两批数据混进同一行）。</summary>
    private static void AppendProvenance(
        StringBuilder md, string resultsDirectory, List<PerfResultEnvelope> runs)
    {
        // 结果目录是 BDN 的 BenchmarkDotNet.Artifacts/results，不能直接指向 bench/results；
        // 从该目录向上找含 bench/crossbench/results 的仓库根（2026-11-02 实测：直接 ..\crossbench
        // 推导落在 BenchmarkDotNet.Artifacts 下，数据源表误报"无完整批"）。
        string crossDir = Path.Combine(FindRepoRoot(resultsDirectory), "bench", "crossbench", "results");
        string? crossFile = CrossBenchBatch.LatestFullBatchPath(crossDir);
        PerfResultEnvelope? perfhub = LatestFull(runs, "perfhub");

        md.AppendLine("## 数据源与新鲜度");
        md.AppendLine();
        md.AppendLine("| 视图 | 数据源 | 批次时间 | 状态 |");
        md.AppendLine("|---|---|---|---|");
        if (crossFile is null)
        {
            md.AppendLine("| 8+1 组横评 | （无完整 CrossBench 批） | — | ⚠ 本节未采集 |");
        }
        else
        {
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| 8+1 组横评 | `{Path.GetFileName(crossFile)}` | {TableGen.ParseBatchStamp(crossFile)} | ✅ 完整批（9 组 × 三方言 × 两档） |"));
        }

        string perfhubLabel = "";
        if (perfhub is not null)
        {
            perfhubLabel = string.IsNullOrEmpty(perfhub.Label) ? perfhub.Harness : perfhub.Label;
        }

        md.AppendLine(perfhub is null
            ? "| PalORM 回归 | （结果库无非子集 perfhub 批） | — | ⚠ 本节未采集 |"
            : string.Create(CultureInfo.InvariantCulture,
                $"| PalORM 回归 | `{perfhubLabel}` | {perfhub.Timestamp} | ✅ {perfhub.Items.Count} 项 |"));
        md.AppendLine();
        md.AppendLine("> 两层口径不同：横评 = 9 组同批同轮（两遍反序平均，分母 = 同批 ADO 基准）；"
            + "回归 = PerfHub 三臂（per-operation 会话，分母 = 同批 PerfHub ADO）。"
            + "比值只在各自视图内可比，禁止跨视图把数字放进同一行。");
        md.AppendLine();
    }

    /// <summary>从任意起始目录向上找仓库根（判据 = 存在 bench/crossbench/results）；
    /// 找不到回退起始目录，调用方按"无完整批"处理，不抛异常。</summary>
    private static string FindRepoRoot(string start)
    {
        DirectoryInfo? dir = new(Path.GetFullPath(start));
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "bench", "crossbench", "results")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return Path.GetFullPath(start);
    }

    /// <summary>12 维总览——每维一行：状态 + 本轮数据来源。未测维度如实列出，
    /// 防止"报告只有绿项"掩盖覆盖缺口（规范 §1 的矩阵即为本表的真源）。
    /// <para>状态由**本轮实测批次**推导（<paramref name="runs"/>），不按"功能是否存在"写死：
    /// 硬编码曾把已实现的维度 8（PerfHub 往返计数）与维度 10（长稳量具）标成"未实现"。</para></summary>
    private static void AppendDimensionOverview(
        StringBuilder md, bool hasWorkload, bool hasMemory, bool startupPassed,
        List<PerfResultEnvelope> runs)
    {
        PerfResultEnvelope? perfhub = LatestFull(runs, "perfhub");
        PerfResultEnvelope? dappersuite = LatestFull(runs, "dappersuite");
        PerfResultEnvelope? stability = runs.FirstOrDefault(static r =>
            r.Label.Contains("stability", StringComparison.OrdinalIgnoreCase));
        PerfResultSection? pool = FindPoolSection(runs);
        bool hasRoundTrips = perfhub?.Items.Any(static i => i.RoundTripsPerOp > 0) == true;

        md.AppendLine("## 12 维总览");
        md.AppendLine();
        md.AppendLine("| # | 维度 | 本轮状态 | 本轮结果 / 缺口 |");
        md.AppendLine("|---|---|---|---|");
        md.AppendLine("| 1 | 单操作微基准 | ✅ 已测 | BDN 基线项见下表 |");
        md.AppendLine(perfhub is not null
            ? "| 2 | 批量吞吐 | ✅ 已测 | PerfHub 跨方言批量五形态（BulkInsert/Update/Delete/UpsertBatch/TxBulkInsert） |"
            : "| 2 | 批量吞吐 | ⚠️ 部分 | 仅 BDN SQLite 档；PerfHub 批次缺失 |");
        md.AppendLine(hasWorkload
            ? "| 3 | 延迟分布 | ✅ 已测 | p50/p95/p99 见负载表 |"
            : "| 3 | 延迟分布 | ❌ 未采集 | 缺 --workload JSON |");
        md.AppendLine(hasWorkload
            ? "| 4 | 并发扩展 | ✅ 已测 | 线程档曲线见负载表 |"
            : "| 4 | 并发扩展 | ❌ 未采集 | 缺 --workload JSON |");
        md.AppendLine(ShapeLine(runs));
        md.AppendLine(PoolLine(pool));
        md.AppendLine(hasMemory
            ? "| 7 | 资源效率 | ✅ 部分 | 分配/存活曲线见内存表；流式对比仅在 PerfHub StreamAll |"
            : "| 7 | 资源效率 | ❌ 未采集 | 缺 --memory JSON |");
        md.AppendLine(hasRoundTrips
            ? "| 8 | 往返与语句效率 | ✅ 已测 | PerfHub 计数装饰器实测往返/op 与 prepared 复用（见关键项表） |"
            : "| 8 | 往返与语句效率 | ❌ 未采集 | 缺 PerfHub 批次（计数装饰器仅 SQLite 方言生效） |");
        md.AppendLine(startupPassed
            ? "| 9 | 启动与冷路径 | ✅ 已测 | 规模量具全绿（单方法 IL ≤64KB 上界，两维） |"
            : "| 9 | 启动与冷路径 | ⚠️ 未采集 | 启动量具结果未传入（--startup ok） |");
        md.AppendLine(StabilityLine(stability, perfhub));
        md.AppendLine(hasWorkload
            ? "| 11 | 混合负载 | ✅ 已测 | 80/20 读写混合（见负载表） |"
            : "| 11 | 混合负载 | ❌ 未采集 | 缺 --workload JSON |");
        md.AppendLine(dappersuite is not null
            ? "| 12 | 统计纪律 | ✅ | 阈值余量按实测噪声底标定（规范 §4）；官方形状哨兵批次已在结果库 |"
            : "| 12 | 统计纪律 | ✅ | 阈值余量按实测噪声底标定（规范 §4） |");
        md.AppendLine();
        md.AppendLine("> p50/p95/p99 仅展示，不参与门禁（共享服务器方差；B100 纪律）。");
        md.AppendLine();
    }

    /// <summary>维度 5 状态：由最近一轮 BDN 信封的条目推导——形状基准（ShapeBenchmarks）
    /// 的 S3/S5 项在本轮实测中出现即「已测」，否则如实列出缺口。此处曾写死「⚠️ 部分」，
    /// S3/S5 接入后报告无法自动转绿（维度状态必须由实测批次推导，与维度 8/10 同纪律）。</summary>
    private static string ShapeLine(List<PerfResultEnvelope> runs)
    {
        // BDN 信封恒为门禁同参集（label=gate-set，属子集标签）——不能用 LatestFull 过滤，
        // 否则形状基准接入后仍永远显示「部分」。按「最近一个含 ShapeBenchmarks 项的批」判定。
        PerfResultEnvelope? bdn = runs.FirstOrDefault(static r =>
            r.Harness.Equals("benchmarks", StringComparison.OrdinalIgnoreCase)
            && !r.Sections.Any(static s => s.Kind.Contains("failure", StringComparison.OrdinalIgnoreCase))
            && r.Items.Any(static i => i.Note.Equals("ShapeBenchmarks", StringComparison.Ordinal)));
        bool hasS3 = false, hasS5 = false;
        if (bdn is not null)
        {
            foreach (PerfResultItem item in bdn.Items)
            {
                if (!item.Note.Equals("ShapeBenchmarks", StringComparison.Ordinal)) continue;
                hasS3 |= item.Name.StartsWith("S3_", StringComparison.Ordinal);
                hasS5 |= item.Name.StartsWith("S5_", StringComparison.Ordinal);
            }
        }

        if (hasS3 && hasS5)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"| 5 | 数据形状敏感性 | ✅ 已测 | S1/S2 由 PerfHub 覆盖；S3 Sparse/S5 LongText 见 ShapeBenchmarks（BDN 批次 {bdn!.Timestamp}，1_000 行档）；S4 二进制由 08_Binary 派生形状覆盖（256B/64KB） |");
        }

        string missing = (hasS3, hasS5) switch
        {
            (true, false) => "缺 S5 LongText 形状基准",
            (false, true) => "缺 S3 Sparse 形状基准",
            _ => "S3/S5 形状基准未在本轮 BDN 批次出现"
        };
        return $"| 5 | 数据形状敏感性 | ⚠️ 部分 | S1/S2 由 PerfHub 覆盖；{missing}；S4 二进制由 08_Binary 派生形状覆盖（256B/64KB） |";
    }

    /// <summary>结果库中某夹具最近一批**非子集**批次（覆盖面完整，可代表"本轮采到了哪些维度"）。
    /// 子集批会缺掉未跑方言/未跑档位的测量面：2026-10-23 实测 mysql+pg 复测批把维度 8 的
    /// SQLite 往返计数顶掉，报告误报"未采集"。判定维度状态用它，引用数字仍走可引用批次。</summary>
    private static PerfResultEnvelope? LatestFull(List<PerfResultEnvelope> runs, string harness)
        => runs.FirstOrDefault(r =>
            r.Harness.Equals(harness, StringComparison.OrdinalIgnoreCase)
            && !PerfResultWriter.IsSubsetLabel(r.Label)
            && !r.Sections.Any(static s => s.Kind.Contains("failure", StringComparison.OrdinalIgnoreCase)));

    private static string Metric(PerfResultSection section, string key)
        => section.Metrics.TryGetValue(key, out double value)
            ? value.ToString("F2", CultureInfo.InvariantCulture)
            : "?";

    private static PerfResultSection? FindPoolSection(List<PerfResultEnvelope> runs)
        => runs.SelectMany(static r => r.Sections)
            .FirstOrDefault(static s => s.Kind.Equals("pool", StringComparison.OrdinalIgnoreCase));

    private static string PoolLine(PerfResultSection? pool)
    {
        if (pool is null)
            return "| 6 | 连接与池 | ❌ 未测 | 建连/空闲回收/churn 专项探针（--pool） |";
        return $"| 6 | 连接与池 | ✅ 已测 | {pool.Dialect}：会话池租还 {Metric(pool, "poolRentUs")} µs / 带查询 {Metric(pool, "poolRentQueryUs")} µs；新建会话 {Metric(pool, "newSessionUs")} µs；裸连接 {Metric(pool, "rawOpenUs")} µs |";
    }

    private static string StabilityLine(PerfResultEnvelope? stability, PerfResultEnvelope? perfhub)
    {
        if (stability is null)
            return "| 10 | 长时稳定 | ❌ 未采集 | 本批未跑 --stability（量具已实现，见规范 §5） |";
        bool current = perfhub is not null
            && string.CompareOrdinal(stability.Timestamp, perfhub.Timestamp) >= 0;
        string state = current ? "✅ 已补测" : "⚠️ 见时间";
        string relation = current ? "，晚于本轮主批" : "，早于本轮主批";
        PerfResultSection? section = stability.Sections.FirstOrDefault(static s =>
            s.Kind.Equals("stability", StringComparison.OrdinalIgnoreCase));
        string metrics = section is null
            ? ""
            : $"（Δ吞吐 {Metric(section, "throughputDeltaPercent")}% · ΔWS {Metric(section, "workingSetDeltaPercent")}%）";
        return $"| 10 | 长时稳定 | {state} | 最近长稳批次 {stability.Timestamp}{relation}{metrics} |";
    }

    private static void AppendHeader(StringBuilder md, PerfBaseline baseline, List<PerfResultEnvelope> runs)
    {
        md.AppendLine("# PalORM 性能全量报告");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"- 生成时间：{DateTime.UtcNow:yyyy-MM-dd HH:mm} (UTC)");
        md.AppendLine(CultureInfo.InvariantCulture, $"- 基线：{baseline.Version} / {baseline.Date}（schema {baseline.Schema}）");
        // 环境两行分开写：基线环境是阈值的来源，本轮实测环境才是这批数据"在哪跑的"。
        // 只写基线环境会让"报告声明的运行时"与"实际跑测的运行时"静默脱节（2026-10-23 实测 rc.1/rc.2 不一致）。
        PerfResultEnvironment? current = CurrentEnvironment(runs);
        if (current is null)
        {
            md.AppendLine(CultureInfo.InvariantCulture,
                $"- 环境：{baseline.Environment.Os} · {baseline.Environment.Processor} · {baseline.Environment.Runtime}（取自基线；本轮无带环境的批次信封）");
        }
        else
        {
            md.AppendLine(CultureInfo.InvariantCulture,
                $"- 环境（本轮实测）：{current.Os} · {current.Processor} · {current.Runtime}");
            md.AppendLine(CultureInfo.InvariantCulture,
                $"- 基线环境：{baseline.Environment.Os} · {baseline.Environment.Processor} · {baseline.Environment.Runtime}");
        }

        md.AppendLine(CultureInfo.InvariantCulture, $"- 阈值：分配 +{baseline.Thresholds.AllocatedPct:F0}% · 分配比 +{baseline.Thresholds.AllocRatioPct:F0}% · 耗时比 +{baseline.Thresholds.TimeRatioPct:F0}%");
        md.AppendLine();
    }

    /// <summary>本轮实测环境：最近的非子集批次信封。子集批次覆盖面不完整，不作为环境代表；
    /// 旧信封的 Environment 可能为空，逐条回退直到找到带 Runtime 的批次。</summary>
    private static PerfResultEnvironment? CurrentEnvironment(List<PerfResultEnvelope> runs)
    {
        PerfResultEnvelope? full = runs.FirstOrDefault(static r =>
            !PerfResultWriter.IsSubsetLabel(r.Label) && !string.IsNullOrEmpty(r.Environment.Runtime));
        return full?.Environment
            ?? runs.FirstOrDefault(static r => !string.IsNullOrEmpty(r.Environment.Runtime))?.Environment;
    }

    private static int AppendBdnSection(StringBuilder md, PerfBaseline baseline, ResultSet results)
    {
        md.AppendLine("## 维度 1 · 单操作微基准（BDN，vs 基线）");
        md.AppendLine();
        md.AppendLine("| 基准 | 分配 B/op | Δ分配 | 分配比（现/基线） | 耗时比（现/基线） | 判定 |");
        md.AppendLine("|---|---:|---:|---|---|---|");

        int passed = 0;
        foreach (BaselineEntry entry in baseline.Benchmarks)
        {
            (string Row, bool Ok) = JudgeRow(entry, results, baseline.Thresholds);
            md.AppendLine(Row);
            if (Ok)
            {
                passed++;
            }
        }

        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture,
            $"**门禁判定：{passed}/{baseline.Benchmarks.Count} 阈值内**（分配为确定性指标；耗时比同轮计算约掉机器差异）。");
        md.AppendLine();
        return passed;
    }

    private static (string Row, bool Ok) JudgeRow(
        BaselineEntry entry, ResultSet results, BaselineThresholds thresholds)
    {
        string shortName = entry.Name[(entry.Name.LastIndexOf('.') + 1)..];
        if (!results.Benchmarks.TryGetValue(entry.Name, out BenchmarkMeasurement? current))
        {
            return ($"| {shortName} | - | - | - | - | 缺失 |", false);
        }

        double deltaPct = entry.AllocatedBytes == 0
            ? 0
            : ((current.AllocatedBytes / entry.AllocatedBytes) - 1) * 100;
        bool ok = current.AllocatedBytes <= entry.AllocatedBytes * (1 + (thresholds.AllocatedPct / 100));

        string allocRatioText = "-";
        string timeRatioText = "-";
        string? peerName = entry.RatioVs ?? RatioPeer(entry.Name, results.Benchmarks);
        if (peerName is not null && results.Benchmarks.TryGetValue(peerName, out BenchmarkMeasurement? peer))
        {
            double allocRatio = peer.AllocatedBytes == 0 ? 0 : current.AllocatedBytes / peer.AllocatedBytes;
            if (entry.AllocRatio is not null)
            {
                allocRatioText = $"{allocRatio:F3}/{entry.AllocRatio:F3}";
                ok &= allocRatio <= entry.AllocRatio.Value * (1 + (thresholds.AllocRatioPct / 100));
            }
            if (entry.TimeRatio is not null && peer.MedianNanoseconds > 0)
            {
                double timeRatio = current.MedianNanoseconds / peer.MedianNanoseconds;
                timeRatioText = $"{timeRatio:F3}/{entry.TimeRatio:F3}";
                ok &= timeRatio <= entry.TimeRatio.Value * (1 + (thresholds.TimeRatioPct / 100));
            }
        }

        string verdict = ok ? "OK" : "FAIL";
        string row = string.Create(
            CultureInfo.InvariantCulture,
            $"| {shortName} | {current.AllocatedBytes:F0} | {deltaPct:+0.0;-0.0}% | {allocRatioText} | {timeRatioText} | {verdict} |");
        return (row, ok);
    }

    private static void AppendWorkloadSection(StringBuilder md, string jsonPath)
    {
        using FileStream stream = File.OpenRead(jsonPath);
        WorkloadReportJson? workload = JsonSerializer.Deserialize(stream, SectionJsonContext.Default.WorkloadReportJson);
        if (workload is null)
        {
            return;
        }

        md.AppendLine(CultureInfo.InvariantCulture,
            $"## 维度 3/4/11 · 并发负载——延迟分布 / 扩展曲线 / 80:20 混合（{workload.Shape} × {workload.Rows:N0}）");
        md.AppendLine();
        md.AppendLine("| 线程 | ops/s | p50 (ms) | p95 (ms) | p99 (ms) |");
        md.AppendLine("|---:|---:|---:|---:|---:|");
        foreach (WorkloadTierJson tier in workload.Tiers)
        {
            md.AppendLine(CultureInfo.InvariantCulture,
                $"| {tier.Threads} | {tier.OpsPerSecond:N0} | {tier.P50Ms:F3} | {tier.P95Ms:F3} | {tier.P99Ms:F3} |");
        }
        md.AppendLine();
    }

    private static void AppendMemorySection(StringBuilder md, string jsonPath)
    {
        using FileStream stream = File.OpenRead(jsonPath);
        MemoryReportJson? memory = JsonSerializer.Deserialize(stream, SectionJsonContext.Default.MemoryReportJson);
        if (memory is null)
        {
            return;
        }

        md.AppendLine(CultureInfo.InvariantCulture, $"## 维度 7 · 大结果集内存（{memory.Shape}，全量物化）");
        md.AppendLine();
        md.AppendLine("| 档位 | 分配总量 | 实体存活 | 耗时 |");
        md.AppendLine("|---:|---:|---:|---:|");
        foreach (MemoryTierJson tier in memory.Tiers)
        {
            md.AppendLine(CultureInfo.InvariantCulture,
                $"| {tier.Rows:N0} | {tier.AllocMb:F1} MB | {tier.LiveMb:F1} MB | {tier.Ms:F0} ms |");
        }
        md.AppendLine();
        if (memory.Build is not null)
        {
            md.AppendLine(CultureInfo.InvariantCulture,
                $"查询构建分配：`From<T>()` {memory.Build.FromB:F1} B/次 · `Where + ToSql` {memory.Build.WhereToSqlB:F1} B/次。");
            md.AppendLine();
        }
    }

    private static void AppendOptionalSection(StringBuilder md, string? jsonPath, Action<StringBuilder, string> append)
    {
        if (jsonPath is null || !File.Exists(jsonPath))
        {
            return;
        }
        append(md, jsonPath);
    }

    /// <summary>与 Program.Judge 同规则的对照选取（ADO 优先、其次 Dapper）。</summary>
    private static string? RatioPeer(string entryName, Dictionary<string, BenchmarkMeasurement> benchmarks)
    {
        string leaf = entryName[(entryName.LastIndexOf('.') + 1)..];
        foreach (string prefix in new[] { "ADO_NET_", "Dapper_" })
        {
            string? candidate = benchmarks.Keys.FirstOrDefault(name =>
                name.EndsWith('.' + prefix + leaf, StringComparison.Ordinal)
                || name.EndsWith(prefix + leaf, StringComparison.Ordinal));
            if (candidate is not null)
            {
                return candidate;
            }
        }
        return null;
    }
}
