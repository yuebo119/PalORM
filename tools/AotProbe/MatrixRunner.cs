using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PalORM.AotProbe;

/// <summary>矩阵 Runner：变体生成 → 构建发布 → 逐探针进程执行 → 断言 → facts JSON。
/// <para>阶梯（S0）：A-jit（适配器正确性对照）→ A-aot（主测定）；
/// B 组仅对 A-aot P0 全过者跑（物化相关探针）；--diagnose 时 A-aot 失败追加 trimjit 诊断臂。</para></summary>
internal static partial class MatrixRunner
{
    /// <summary>单探针超时；无重试机制（SQLite 文件库确定性环境，环境误判由 JIT 臂兜底——裁决 2026-10-28）。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);
    private const string MarkerPrefix = "AOTPROBE-OBS ";

    internal static int Run(string[] args) => RunAsync(args).GetAwaiter().GetResult();

    internal sealed record Options(
        string? LibId, string? Rid, List<string> Forms, HashSet<string> Groups, bool Diagnose, string? PgConn,
        bool AllowStale);

    /// <summary>while 手动步进而非 for 内 ++i：S127 禁止在 for 循环体改循环变量。</summary>
    private static Options ParseArgs(string[] args)
    {
        string? libId = null, rid = null, pgConn = null;
        var forms = new List<string>(["jit", "aot"]);
        var groups = new HashSet<string>(["A", "B"]);
        bool diagnose = false;
        bool allowStale = false;
        int i = 0;
        while (i < args.Length)
        {
            switch (args[i])
            {
                case "--lib": libId = args[i + 1]; i += 2; break;
                case "--rid": rid = args[i + 1]; i += 2; break;
                case "--forms": forms = [.. args[i + 1].Split(',', StringSplitOptions.TrimEntries)]; i += 2; break;
                case "--groups": groups = [.. args[i + 1].Split(',', StringSplitOptions.TrimEntries)]; i += 2; break;
                case "--diagnose": diagnose = true; i++; break;
                case "--allow-stale": allowStale = true; i++; break;
                case "--pg": pgConn = args[i + 1]; i += 2; break;
                default: throw new ArgumentException($"unknown arg: {args[i]}");
            }
        }
        return new Options(libId, rid, forms, groups, diagnose, pgConn, allowStale);
    }

    private static async Task<int> RunAsync(string[] args)
    {
        Options opt;
        try { opt = ParseArgs(args); }
        catch (ArgumentException ex) { Console.WriteLine(ex.Message); return 2; }
        catch (IndexOutOfRangeException) { Console.WriteLine("missing value for argument"); return 2; }

        var lib = AotProbeManifest.Libraries.FirstOrDefault(l => l.Id == opt.LibId);
        // --lib all：全部适配器就绪库（S1 全矩阵入口，单份 facts 落盘）
        if (opt.LibId == "all")
            lib = null;
        if (lib is null && opt.LibId != "all")
        {
            Console.WriteLine("usage: aotprobe run --lib <id|all> [--forms jit,aot] [--groups A,B] [--rid win-x64] [--diagnose] [--allow-stale]");
            Console.WriteLine("libraries: " + string.Join(", ", AotProbeManifest.Libraries.Select(l => l.Id + (l.AdapterReady ? "" : "(S1)"))));
            return 2;
        }
        var libs = lib is null
            ? AotProbeManifest.Libraries.Where(l => l.AdapterReady).ToList()
            : [lib];
        if (libs.Count == 0)
        {
            Console.WriteLine("no adapter-ready libraries in manifest");
            return 2;
        }

        string rid = opt.Rid ?? (OperatingSystem.IsWindows() ? "win-x64" : "linux-x64");
        // PG 通道（Marten 等 postgres 库）：CLI --pg > PALORM_AOTPROBE_PG > PALORM_PG_CONNECTION
        // （测试环境变量，.env.test 同名）> 无密码本机默认
        string pgConn = opt.PgConn
            ?? Environment.GetEnvironmentVariable("PALORM_AOTPROBE_PG")
            ?? Environment.GetEnvironmentVariable("PALORM_PG_CONNECTION")
            ?? "Host=127.0.0.1;Username=postgres;Database=postgres";
        string repoRoot = FindRepoRoot();

        // 新鲜度门禁：manifest 的 PalORM 版本必须与仓库版本一致（库升级即重测的机械化载体）
        string? stale = ManifestFreshness.Ensure(repoRoot);
        if (stale is not null)
        {
            if (!opt.AllowStale)
            {
                await Console.Error.WriteLineAsync($"FATAL: {stale}").ConfigureAwait(false);
                return 2;
            }
            await Console.Error.WriteLineAsync($"WARN: {stale}").ConfigureAwait(false);
        }

        var runs = new List<ArmRun>();
        foreach (var target in libs)
        {
            await RunPlannedArmsAsync(repoRoot, target, rid, opt, runs, pgConn).ConfigureAwait(false);
        }
        await WriteFactsAsync(repoRoot, rid, runs).ConfigureAwait(false);
        PrintSummary(runs);
        return 0;
    }

    private static async Task RunPlannedArmsAsync(
        string repoRoot, AotProbeManifest.Library lib, string rid, Options opt, List<ArmRun> runs, string pgConn)
    {
        foreach (string formName in opt.Forms.Where(f => f is "jit" or "aot"))
        {
            runs.Add(await RunArmAsync(repoRoot, lib, ProbeGroup.A, ParseForm(formName), rid, pgConn).ConfigureAwait(false));
        }

        // 臂查找必须限定当前库：--lib all 模式下 runs 跨库累积，拿别的库的 A-aot 当门会让失败库误跑 B 臂
        ArmRun? aAot = runs.FirstOrDefault(r => r.Library == lib.Id && r is { Group: "A", Form: "aot" });
        bool aAotP0Pass = aAot is not null && ArmP0Pass(aAot);

        if (aAotP0Pass && opt.Groups.Contains("B"))
        {
            ArmRun bAot = await RunArmAsync(repoRoot, lib, ProbeGroup.B, ProbeForm.Aot, rid, pgConn).ConfigureAwait(false);
            runs.Add(bAot);
            if (!ArmP0Pass(bAot))
                runs.Add(await RunArmAsync(repoRoot, lib, ProbeGroup.B, ProbeForm.Root, rid, pgConn).ConfigureAwait(false));
        }
        else if (opt.Diagnose && aAot is not null && !aAotP0Pass
                 && runs.All(r => r.Library != lib.Id || r.Form != "trimjit"))
        {
            // 诊断臂：trimjit（区分动态代码与裁剪）+ root（区分裁剪可救与否），按库判定避免跨库累积误跳过
            // root 结果供判定模型 R5c"需配置"档使用
            runs.Add(await RunArmAsync(repoRoot, lib, ProbeGroup.A, ProbeForm.TrimJit, rid, pgConn).ConfigureAwait(false));
            runs.Add(await RunArmAsync(repoRoot, lib, ProbeGroup.A, ProbeForm.Root, rid, pgConn).ConfigureAwait(false));
        }
    }

    private static void PrintSummary(List<ArmRun> runs)
    {
        Console.WriteLine();
        foreach (ArmRun arm in runs)
        {
            int pass = arm.Probes.Count(IsPass);
            Console.WriteLine($"{arm.Library}/{arm.Group}-{arm.Form}: binary={arm.BinaryReady} pass={pass}/{arm.Probes.Count} ilcWarnings={arm.Warnings.Count}");
            List<ProbeRunResult> failed = [.. arm.Probes.Where(p => !IsPass(p))];

            // 环境级整臂失败（全部探针同一错误）只报一次：8 条 Npgsql 认证错误逐条刷屏
            // 会把其余库的结果顶出视野（2026-12-07 PG 密码缺失实测）
            if (failed.Count > 1 && failed.Count == arm.Probes.Count)
            {
                string common = Truncate(failed[0].ErrorMessage ?? "", 160);
                if (failed.All(p => string.Equals(
                    Truncate(p.ErrorMessage ?? "", 160), common, StringComparison.Ordinal)))
                {
                    Console.WriteLine($"  ✗ 整臂同因失败（{failed.Count} 探针）：{common}");
                    continue;
                }
            }

            foreach (ProbeRunResult p in failed)
                Console.WriteLine($"  ✗ {p.Probe} status={p.Status} exit={p.ExitCode} {p.ErrorType}: {Truncate(p.ErrorMessage ?? "", 160)}");
        }
    }

    private static bool IsPass(ProbeRunResult p) => p.Status == "pass";

    /// <summary>臂级 P0 判定（报告/自检共用）：二进制就绪 + 至少一探针 + 全过。</summary>
    internal static bool ArmP0Pass(ArmRun arm) =>
        arm.BinaryReady && arm.Probes.Count > 0 && arm.Probes.All(IsPass);

    private static ProbeForm ParseForm(string name) => name switch
    {
        "jit" => ProbeForm.Jit,
        "aot" => ProbeForm.Aot,
        "trimjit" => ProbeForm.TrimJit,
        "root" => ProbeForm.Root,
        _ => throw new ArgumentException($"unknown form '{name}'"),
    };

    internal static async Task<ArmRun> RunArmAsync(
        string repoRoot, AotProbeManifest.Library lib, ProbeGroup group, ProbeForm form, string rid,
        string? pgConn = null)
    {
        Console.WriteLine($"== {lib.Id}/{group}-{VariantBuilder.FormName(form)} ==");
        VariantBuilder.BuiltVariant variant = VariantBuilder.Create(repoRoot, lib, group, form, rid, $"{lib.Id}.cs");

        (VariantBuilder.BuiltVariant? Prepared, string? Error) prepared =
            await PrepareLibAsync(repoRoot, lib, group, form, rid, variant).ConfigureAwait(false);
        // 失败详情必须原样进 facts（原实现只写常量占位文本，真实的 tool restore/optimize
        // 输出被丢弃——EF Core 11 编排失败时无法定位根因，2026-12-07 实测）
        if (prepared.Prepared is null)
            return new ArmRun(lib.Id, group.ToString(), VariantBuilder.FormName(form),
                BuildOk: false, prepared.Error ?? EfCorePrepFailure, PublishOk: false, null, [], []);
        variant = prepared.Prepared;

        var sw = Stopwatch.StartNew();
        ProcResult build = await RunProcessAsync(
            "dotnet", BuildArguments(variant, form, rid), variant.Directory, BuildTimeout).ConfigureAwait(false);
        Console.WriteLine($"  build/publish exit={build.ExitCode} in {sw.Elapsed.TotalSeconds:F1}s");

        var warnings = ParseIlWarnings(build.Output, lib);
        if (!build.TimedOut && build.ExitCode == 0)
        {
            var probes = new List<ProbeRunResult>();
            ProbeId[] plan = group == ProbeGroup.A
                ? [.. ProbeCatalog.All.Where(p => ProbeCatalog.IsApplicable(p.Id, lib.Id)).Select(p => p.Id)]
                : [.. ProbeCatalog.GetGroupBSet().Where(id => ProbeCatalog.IsApplicable(id, lib.Id))];
            foreach (ProbeId probe in plan)
            {
                probes.Add(await RunProbeAsync(variant, probe.ToString(), lib.Id, group, form,
                    lib.Provider == "postgres" ? pgConn ?? throw new InvalidOperationException("postgres 库需要 PG 通道（--pg 或 PALORM_AOTPROBE_PG）") : null).ConfigureAwait(false));
            }
            return new ArmRun(lib.Id, group.ToString(), VariantBuilder.FormName(form), BuildOk: true, null,
                PublishOk: true, null, warnings, probes);
        }

        // 失败分型：error CS* = 编译失败（R1），其余（ILC/native 编译期）= 发布失败（R2）
        bool compileFail = build.Output.Contains("error CS", StringComparison.Ordinal);
        string error = build.TimedOut ? "build/publish timeout" : Truncate(build.Output, 2000);
        return new ArmRun(lib.Id, group.ToString(), VariantBuilder.FormName(form), BuildOk: !compileFail, error,
            PublishOk: false, compileFail ? null : error, warnings, []);
    }


    private const string EfCorePrepFailure = "efcore 编译模型编排失败（详见 facts BuildError 字段）";

    /// <summary>库特定预备段（efcore 编译模型两阶段编排）；Prepared 为 null 时 Error 携带失败详情。</summary>
    private static async Task<(VariantBuilder.BuiltVariant? Prepared, string? Error)> PrepareLibAsync(
        string repoRoot, AotProbeManifest.Library lib, ProbeGroup group, ProbeForm form, string rid,
        VariantBuilder.BuiltVariant variant)
    {
        if (lib.Id != "efcore" || form is not (ProbeForm.Aot or ProbeForm.Root))
            return (variant, null);
        Console.WriteLine("  efcore: compiled-model orchestration");
        string efVersion = lib.Packages
            .First(package => package.Name == "Microsoft.EntityFrameworkCore.Sqlite")
            .Version;
        string? prepError = await PrepareEfCoreCompiledAsync(variant, efVersion).ConfigureAwait(false);
        return prepError is null
            ? (VariantBuilder.Create(repoRoot, lib, group, form, rid, $"{lib.Id}.cs", "EF_COMPILED"), null)
            : (null, prepError);
    }

    /// <summary>efcore 编译模型预备段：本地 dotnet-ef 工具 + dbcontext optimize。
    /// 返回 null 表示成功（调用方随后注入 EF_COMPILED 重建 csproj），非 null 为失败说明。
    /// <para><b>dotnet-ef 版本必须与运行时包同版</b>：工具与 EF Core 包不匹配时
    /// restore/optimize 失败（2026-12-07 实测：manifest 升 11.0.0 而工具仍钉 10.0.14，
    /// 编排静默失败致 binary=False）。版本从 manifest 读取，保持单一真源。</para></summary>
    private static async Task<string?> PrepareEfCoreCompiledAsync(
        VariantBuilder.BuiltVariant variant, string efVersion)
    {
        Directory.CreateDirectory(Path.Combine(variant.Directory, ".config"));
        await File.WriteAllTextAsync(Path.Combine(variant.Directory, ".config", "dotnet-tools.json"),
            "{\"version\":1,\"isRoot\":true,\"tools\":{\"dotnet-ef\":{\"version\":\""
            + efVersion
            + "\",\"commands\":[\"dotnet-ef\"]}}}\n").ConfigureAwait(false);

        ProcResult toolRestore = await RunProcessAsync("dotnet", "tool restore", variant.Directory,
            TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        if (toolRestore.ExitCode != 0)
            return "dotnet tool restore failed:\n" + Truncate(toolRestore.Output, 1500);

        // EF 11 的 `dotnet ef` 不再隐式 restore 工程：缺 project.assets.json 时
        // dbcontext optimize 直接 NETSDK1004（EF 10 时代由工具内部代劳，2026-12-07 实测差异）
        ProcResult projectRestore = await RunProcessAsync("dotnet", $"restore \"{variant.ProjectPath}\"",
            variant.Directory, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        if (projectRestore.ExitCode != 0)
            return "dotnet restore (efcore variant) failed:\n" + Truncate(projectRestore.Output, 1500);

        ProcResult optimize = await RunProcessAsync("dotnet",
            $"ef dbcontext optimize --project \"{variant.ProjectPath}\" --output-dir CompiledModels --namespace AotProbe.Variant.CompiledModels",
            variant.Directory, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        return optimize.ExitCode == 0 ? null : "ef dbcontext optimize failed:\n" + Truncate(optimize.Output, 1500);
    }

    private static string BuildArguments(VariantBuilder.BuiltVariant v, ProbeForm form, string rid) => form switch
    {
        // JIT 基线：普通 build，不 publish——变体 csproj 刻意不静态设 PublishAot（特性开关陷阱）
        ProbeForm.Jit => $"build \"{v.ProjectPath}\" -c Release",
        ProbeForm.Aot or ProbeForm.Root => $"publish \"{v.ProjectPath}\" -c Release -r {rid} --self-contained true -p:PublishAot=true -p:PublishTrimmed=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o \"{v.Directory}/publish\"",
        ProbeForm.TrimJit => $"publish \"{v.ProjectPath}\" -c Release -r {rid} --self-contained true -p:PublishTrimmed=true -o \"{v.Directory}/publish\"",
        _ => throw new UnreachableException(),
    };

    private static async Task<ProbeRunResult> RunProbeAsync(
        VariantBuilder.BuiltVariant variant, string probeName, string libId, ProbeGroup group, ProbeForm form,
        string? pgConn)
    {
        // sqlite 库：每探针独立库文件；postgres 库：db 位实参传 PG 基连接串（适配器内自建/自删探针库）
        string dbDir = Path.Combine(FindRepoRoot(), "tmp", "aotprobe", "db");
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, $"{libId}-{group}-{VariantBuilder.FormName(form)}-{probeName}-{Environment.ProcessId}.db3");
        DeleteDbTrio(dbPath);
        string dbArg = pgConn ?? dbPath;

        string fileName = variant.RunViaDotnet == "dotnet" ? "dotnet" : variant.BinaryPath;
        string arguments = variant.RunViaDotnet == "dotnet"
            ? $"\"{variant.BinaryPath}\" --probe {probeName} --db \"{dbArg}\""
            : $"--probe {probeName} --db \"{dbArg}\"";

        var sw = Stopwatch.StartNew();
        ProcResult r = await RunProcessAsync(fileName, arguments, variant.Directory, ProbeTimeout).ConfigureAwait(false);
        long elapsed = sw.ElapsedMilliseconds;

        ProbeObservation? obs = null;
        foreach (string line in r.Output.Split('\n'))
        {
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith(MarkerPrefix, StringComparison.Ordinal))
                obs = JsonSerializer.Deserialize(trimmed[MarkerPrefix.Length..], ToolJsonContext.Default.ProbeObservation);
        }

        string status;
        string? errorType = null, errorMessage = null;
        List<AssertionFailure> assertions = [];
        if (r.TimedOut) status = "timeout";
        else if (obs is null) { status = "error"; errorType = "NoMarker"; errorMessage = $"exit={r.ExitCode}"; }
        else if (obs.Status == ProbeStatus.Error) { status = "error"; errorType = obs.ErrorType; errorMessage = obs.ErrorMessage; }
        else
        {
            assertions = Verify(probeName, obs);
            status = assertions.Count == 0 ? "pass" : "fail";
        }

        DeleteDbTrio(dbPath);
        return new ProbeRunResult(probeName, status, r.ExitCode, obs is not null, errorType, errorMessage,
            obs?.Fields ?? [], assertions, elapsed);
    }

    /// <summary>断言唯一入口：期望值全部来自 Fixtures，适配器观测值不参与期望构造（断言反转）。</summary>
    private static List<AssertionFailure> Verify(string probeName, ProbeObservation obs)
    {
        if (!Enum.TryParse<ProbeId>(probeName, out var probe) || !Fixtures.PerProbe.TryGetValue(probe, out var expected))
            return [new AssertionFailure("*", "no-fixture", "", "")];

        var failures = new List<AssertionFailure>();
        foreach (ExpectedField exp in expected)
        {
            ObsField? field = obs.Fields.FirstOrDefault(f => f.Key == exp.Key);
            if (field is null)
            {
                failures.Add(new(exp.Key, "missing-field", exp.Expected, ""));
                continue;
            }
            bool ok = exp.Kind switch
            {
                MatchKind.Exact => string.Equals(field.Value, exp.Expected, StringComparison.Ordinal),
                MatchKind.PositiveLong => long.TryParse(field.Value, CultureInfo.InvariantCulture, out long v) && v > 0,
                MatchKind.TypeSuffix => field.TypeName == exp.Expected
                    || field.TypeName.EndsWith("." + exp.Expected, StringComparison.Ordinal),
                _ => false,
            };
            if (!ok)
                failures.Add(new(exp.Key, exp.Kind.ToString(), exp.Expected, field.Value));
        }
        return failures;
    }

    private static async Task WriteFactsAsync(string repoRoot, string rid, List<ArmRun> runs)
    {
        ProcResult sdk = await RunProcessAsync("dotnet", "--version", repoRoot, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        string resultsDir = Path.Combine(repoRoot, "tools", "AotProbe", "results");
        Directory.CreateDirectory(resultsDir);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var facts = new FactsFile(
            FactsFile.CurrentSchema, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            GradingRules.RulesVersion, ProbeCatalog.CatalogVersion, AotProbeManifest.ManifestVersion, Fixtures.FixtureVersion,
            sdk.Output.Trim(), rid, System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            runs);
        string path = Path.Combine(resultsDir, $"aotprobe-{stamp}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(facts, ToolJsonContext.Default.FactsFile)).ConfigureAwait(false);
        Console.WriteLine($"facts -> {path}");
    }

    internal static async Task<ProcResult> RunProcessAsync(string fileName, string arguments, string workingDir, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start: {fileName} {arguments}");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        bool timedOut = false;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* 进程恰已退出：无需处理 */ }
        }
        string output = string.Concat(await stdoutTask.ConfigureAwait(false), "\n", await stderrTask.ConfigureAwait(false));
        return new ProcResult(process.ExitCode, output, timedOut);
    }

    private static List<IlWarning> ParseIlWarnings(string buildOutput, AotProbeManifest.Library lib)
    {
        var warnings = new List<IlWarning>();
        foreach (string rawLine in buildOutput.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            Match m = IlCodeRegex().Match(line);
            if (!m.Success)
                continue;
            Match origin = DllRegex().Match(line);
            string originName = origin.Success ? origin.Value : "";
            // 归属判定含传递包（判定在 ClassifyOrigin）：origin 基名与包名互为前缀
            string originBase = originName.EndsWith(".dll", StringComparison.Ordinal)
                ? originName[..^4] : originName;
            string attribution = ClassifyOrigin(originBase, line, lib);
            warnings.Add(new IlWarning(m.Value, attribution, originName, Truncate(line, 400)));
        }
        return warnings;
    }

    /// <summary>告警归属：lib（直接/传递包，或库 API 缺注解导致告警落在适配器调用点——
    /// 手工审计同口径计数，repodb IL2026 实例 2026-10-28）/ framework（System./Microsoft.）/ host。</summary>
    private static string ClassifyOrigin(string originBase, string line, AotProbeManifest.Library lib)
    {
        bool isLib = lib.Packages.Any(p =>
            originBase == p.Name || p.Name.StartsWith(originBase + ".", StringComparison.Ordinal)
            || originBase.StartsWith(p.Name + ".", StringComparison.Ordinal));
        if (isLib)
            return "lib";
        if (originBase.Length == 0
            && line.Contains(@"AotProbe\adapters\", StringComparison.Ordinal))
            return "lib";
        bool isFramework = originBase.StartsWith("System.", StringComparison.Ordinal)
            || originBase.StartsWith("Microsoft.", StringComparison.Ordinal)
            || originBase.StartsWith("netstandard", StringComparison.Ordinal);
        return isFramework ? "framework" : "host";
    }

    [GeneratedRegex(@"\bIL[23]\d{3}\b")]
    private static partial Regex IlCodeRegex();

    [GeneratedRegex(@"[\w.]+\.dll")]
    private static partial Regex DllRegex();

    private static void DeleteDbTrio(string dbPath)
    {
        // 探针进程退出后句柄已释放，残留文件只影响磁盘整洁；失败不构成探针结果的一部分
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(dbPath + suffix); }
            catch (IOException) { /* Windows 句柄延迟释放：忽略，下轮覆盖 */ }
            catch (UnauthorizedAccessException) { /* 同上 */ }
        }
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PalORM.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("PalORM.slnx not found above " + AppContext.BaseDirectory);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    internal sealed record ProcResult(int ExitCode, string Output, bool TimedOut);
}
