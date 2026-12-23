// test-quality-scripts.cs（自 test-quality-scripts.sh 迁移，脚本 C# 化整改方案 T5-1；
// 语言门禁见本文件尾部"脚本语言政策"段，对应方案 T6-3）
// 质量脚本的固定回归夹具。验证成功与故障输入的退出码和计数。
// AI 系统脚本在 .ai/scripts/（本地工具，不入仓库）：存在时全量回归；
// 不存在时（fresh clone / CI）跳过 AI 段、仍回归仓库内防线
//（stub-check / SDK pin / secret-guard / 语言门禁四段）。
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// 输出统一 UTF-8 无 BOM（对齐家族 bash 输出；行尾平台默认）
Console.OutputEncoding = new UTF8Encoding(false);

var repoRoot = FindRepoRoot();
Environment.CurrentDirectory = repoRoot;
var tmp = Path.Combine(Path.GetTempPath(), "quality-fixtures-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
var fail = 0;

try
{
    // 2026-10-08 迁移后形态：AI 段被测对象已从 .ai/scripts/*.sh 迁为 scripts/*.cs（dotnet run）
    var aiScripts = Path.Combine(repoRoot, "scripts");
    var skipAi = !File.Exists(Path.Combine(aiScripts, "verify-action-items.cs"));
    if (skipAi)
    {
        Console.WriteLine("SKIP: scripts/verify-action-items.cs not found — AI 段跳过，仅回归仓库内防线");
    }

    if (!skipAi)
    {
        FixtureVerifyActionItems(aiScripts, tmp);
    }

    FixtureStubCheck(tmp);
    FixtureParamCollectionReuseGate(tmp);
    FixtureComparePerfBatches(tmp);
    FixtureSiblingMapAxisC(tmp);

    if (!skipAi)
    {
        FixtureReviewSnapshot(aiScripts, tmp);
        FixtureGateCheckG12(aiScripts, tmp);
        FixtureVerifyPhase(aiScripts, tmp);
    }

    FixtureSdkPin(repoRoot);
    FixtureNoPcreGrep(repoRoot);
    FixtureSecretGuardSelfTest();
    FixtureGateRegistrySelfChecks(repoRoot, tmp);
    FixtureScriptLanguagePolicy(repoRoot);
    FixtureScriptStderrDrain(repoRoot);
    FixtureTechDebtTrackedInputs(repoRoot);
    FixtureD16cInputBoundary(tmp);

    if (fail == 0)
    {
        Console.WriteLine("\n质量脚本回归夹具全部通过。");
    }
}


finally
{
    try
    {
        Directory.Delete(tmp, recursive: true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // gate-check 夹具的 git 对象文件为只读，Windows 上递归删除会拒访问——临时目录留给系统清理
    }
}
return fail == 0 ? 0 : 1;

void Bail(string reason)
{
    Console.WriteLine(reason);
    fail = 1;
}

// ─── verify-action-items（AI 段，2026-10-08 C# 形态重写 + v2 语义对齐）───
// 夹具语义修正：原 v1 夹具断言"缺失标识符→FAIL"与 v2 收窄原则相反（v2 只核对文件路径，
// 标识符一律跳过——PalOrmDefinitelyMissingSymbol 类无扩展名无斜杠属跳过形态）；
// "缺失：1"（v1 文案）改对 v2 实际输出"缺失 1"。此两处漂移自 v2 重写日起未被发现（CI 盲区）。
void FixtureVerifyActionItems(string aiScripts, string tmpDir)
{
    Console.WriteLine("─── verify-action-items ───");
    var script = "scripts/verify-action-items.cs";
    File.WriteAllText(Path.Combine(tmpDir, "action-pass.md"), "# fixture\n`README.md`\n", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(tmpDir, "action-fail-file.md"), "# fixture\n`missing-file.yml`\n", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(tmpDir, "action-fail-symbol.md"), "# fixture\n`PalOrmDefinitelyMissingSymbol`\n", new UTF8Encoding(false));

    var passOk = RunDotnetFileCapture(script, [$"\"{Path.Combine(tmpDir, "action-pass.md")}\""], out var passLog);
    if (!passOk)
    {
        Bail($"FAIL 干净账本夹具未通过（{string.Join(' ', passLog.Split('\n').TakeLast(2))}）");
        return;
    }
    var failFileOk = RunDotnetFileCapture(script, [$"\"{Path.Combine(tmpDir, "action-fail-file.md")}\""], out var failFileLog);
    if (failFileOk)
    {
        Bail("FAIL 缺失文件未导致失败");
        return;
    }
    if (!failFileLog.Contains("缺失 1", StringComparison.Ordinal))
    {
        Bail("FAIL 缺失文件计数错误");
        return;
    }
    // v2 语义：标识符不是核对对象（多是"待创建"对象）——期望跳过而非失败
    var symbolOk = RunDotnetFileCapture(script, [$"\"{Path.Combine(tmpDir, "action-fail-symbol.md")}\""], out var symbolLog);
    if (!symbolOk || !symbolLog.Contains("跳过", StringComparison.Ordinal))
    {
        Bail("FAIL 标识符夹具应被 v2 跳过（收窄原则：只核对文件路径）");
        return;
    }
    Console.WriteLine("PASS verify-action-items");
}

// ─── stub-check（仓库内防线，C# 形态）───
void FixtureStubCheck(string tmpDir)
{
    Console.WriteLine("\n─── stub-check ───");
    var cleanDir = Path.Combine(tmpDir, "clean");
    var stubDir = Path.Combine(tmpDir, "stub");
    Directory.CreateDirectory(cleanDir);
    Directory.CreateDirectory(stubDir);
    File.WriteAllText(Path.Combine(cleanDir, "Complete.cs"), "internal sealed class Complete { int Value() { return 1; } }\n", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(stubDir, "Stub.cs"), "internal sealed class Stub { object Route() => this; }\n", new UTF8Encoding(false));

    _ = RunDotnetFileCapture("scripts/stub-check.cs", [cleanDir], out _);
    var stubOk = RunDotnetFileCapture("scripts/stub-check.cs", [stubDir], out var stubLog);
    if (stubOk)
    {
        Bail("FAIL 空壳夹具未导致失败");
        return;
    }
    if (!stubLog.Contains("发现 1 个", StringComparison.Ordinal))
    {
        Bail("FAIL 空壳计数错误");
        return;
    }
    Console.WriteLine("PASS stub-check");
}

// ─── gate-param-collection-reuse（参数集合复用纪律门禁）───
// 正反双路径：真实仓库当前全绿；去掉一处标记的故障夹具必须红（R-UNNESTB 的机械化拦截）
void FixtureParamCollectionReuseGate(string tmpDir)
{
    Console.WriteLine("\n─── gate-param-collection-reuse ───");
    // 正路径：真实仓库
    _ = RunDotnetFileCapture("scripts/gate-param-collection-reuse.cs", [repoRoot], out var okLog);
    if (!okLog.Contains("PASS", StringComparison.Ordinal))
    {
        Bail("FAIL 参数集合复用门禁在真实仓库上未通过");
        return;
    }

    // 反路径：故障夹具——复制 src/ 结构到 tmp，去掉一处标记后应报错并指位
    // （门禁按工作目录定位仓库根，故须切 cwd；脚本路径用绝对路径）
    var faultRoot = Path.Combine(tmpDir, "paramgate");
    var faultSrc = Path.Combine(faultRoot, "src", "Fault");
    Directory.CreateDirectory(faultSrc);
    File.WriteAllText(Path.Combine(faultRoot, "Directory.Build.props"), "<Project />\n", new UTF8Encoding(false));
    Directory.CreateDirectory(Path.Combine(faultSrc, "obj"));
    File.WriteAllText(Path.Combine(faultSrc, "Good.cs"),
        "class Good { void M(System.Data.Common.DbCommand c) { // PARAM-REUSE-OK[carrier] 载体命令\n c.Parameters.Clear(); } }\n",
        new UTF8Encoding(false));

    string gateScript = Path.Combine(repoRoot, "scripts", "gate-param-collection-reuse.cs");

    // 反路径①：完全缺标记
    File.WriteAllText(Path.Combine(faultSrc, "Bad.cs"),
        "class Bad { void M(System.Data.Common.DbCommand c) { c.Parameters.Clear(); } }\n",
        new UTF8Encoding(false));
    if (!RunGateExpectFailure(gateScript, faultRoot, "Bad.cs", "缺标记"))
    {
        return;
    }

    // 反路径②（2026-10-05 审计新增）：假 pool 断言——未点名池标识符必须被拦
    // （真实事故：局部事实为真、整体结论为假的标记骗过了纯声明制门禁）
    File.WriteAllText(Path.Combine(faultSrc, "Bad.cs"),
        "class Bad { void M(System.Data.Common.DbCommand c) { // PARAM-REUSE-OK[pool] 声称来自池\n c.Parameters.Clear(); } }\n",
        new UTF8Encoding(false));
    if (!RunGateExpectFailure(gateScript, faultRoot, "断言与事实矛盾", "假 pool（无标识符）"))
    {
        return;
    }

    // 反路径③：carrier 断言被证伪——同文件对该命令有执行调用
    File.WriteAllText(Path.Combine(faultSrc, "Bad.cs"),
        "class Bad { void M(System.Data.Common.DbCommand c) { // PARAM-REUSE-OK[carrier] 声称从不执行\n c.Parameters.Clear(); c.ExecuteNonQuery(); } }\n",
        new UTF8Encoding(false));
    if (!RunGateExpectFailure(gateScript, faultRoot, "断言与事实矛盾", "假 carrier（有执行调用）"))
    {
        return;
    }
    Console.WriteLine("PASS gate-param-collection-reuse");
}

// ─── compare-perf-batches（跨批次性能对照，2026-10-18 取代三个一次性 .mjs）───
// 正路径：合成两批历史文件（MedianNs 已知），断言单位换算与摆动倍数正确。
// 负路径：不存在的日期必须非零退出并给出可用日期。
// 该夹具锁的正是 .mjs 版被废弃的原因：单位错标（µs 当 ms）与批次/标签错配。
void FixtureComparePerfBatches(string tmpDir)
{
    Console.WriteLine("\n─── compare-perf-batches ───");
    var dir = Path.Combine(tmpDir, "perf");
    Directory.CreateDirectory(dir);
    // 两批：ADO_NET 1.0ms→2.0ms（摆动 2.00×），PalORM 500µs→500µs（摆动 1.00×）
    var batch1 = """{"Measurements":["""
        + """{"Dialect":"SQLite","Implementation":"ADO_NET","Operation":"Fake","Rows":2000,"MedianNs":1000000},"""
        + """{"Dialect":"SQLite","Implementation":"PalORM","Operation":"Fake","Rows":2000,"MedianNs":500000}]}""";
    var batch2 = """{"Measurements":["""
        + """{"Dialect":"SQLite","Implementation":"ADO_NET","Operation":"Fake","Rows":2000,"MedianNs":2000000},"""
        + """{"Dialect":"SQLite","Implementation":"PalORM","Operation":"Fake","Rows":2000,"MedianNs":500000}]}""";
    File.WriteAllText(Path.Combine(dir, "history-20260101-000000.json"), batch1, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dir, "history-20260101-010000.json"), batch2, new UTF8Encoding(false));

    var ok = RunDotnetFileCapture("scripts/compare-perf-batches.cs",
        ["--dir", dir, "--date", "20260101", "--items", "SQLite/Fake/2000"], out var log);
    if (!ok)
    {
        Bail($"FAIL 合成批次未正常输出（{string.Join(' ', log.Split('\n').TakeLast(2))}）");
        return;
    }
    if (!log.Contains("1.00 ms", StringComparison.Ordinal) || !log.Contains("2.00 ms", StringComparison.Ordinal))
    {
        Bail("FAIL 单位换算错误（1000000/2000000 ns 应显示为 1.00 ms / 2.00 ms）");
        return;
    }
    if (!log.Contains("2.00×", StringComparison.Ordinal))
    {
        Bail("FAIL 摆动倍数计算错误（期望 2.00×）");
        return;
    }
    if (!log.Contains("00:00:00", StringComparison.Ordinal) || !log.Contains("01:00:00", StringComparison.Ordinal))
    {
        Bail("FAIL 批次时间标签缺失（应由文件名生成，不得写死）");
        return;
    }

    var badDate = RunDotnetFileCapture("scripts/compare-perf-batches.cs",
        ["--dir", dir, "--date", "20990101"], out var badLog);
    if (badDate || !badLog.Contains("可用日期", StringComparison.Ordinal))
    {
        Bail("FAIL 不存在的日期未非零退出或未给出可用日期");
        return;
    }
    Console.WriteLine("PASS compare-perf-batches");
}

// ─── sibling-map 轴 C（Core 共享文件方言分支族，2026-10-18 增）───
// 正路径：合成三成员（3 方言 / 2 方言 / 1 方言）的 Core 文件，断言：
//   ①成员名与行号被枚举；②三方言成员不打「双方言」标；③只覆盖 2/3 的成员必须打标；
//   ④方言计数正确（同成员多次出现累加）。
// 该夹具锁的正是轴 C 的判别力：只枚举不判缺项时，工具无法暴露"修一个分支漏其余"。
void FixtureSiblingMapAxisC(string tmpDir)
{
    Console.WriteLine("\n─── sibling-map 轴 C ───");
    var dir = Path.Combine(tmpDir, "core");
    Directory.CreateDirectory(dir);
    var file = Path.Combine(dir, "SharedCore.cs");
    File.WriteAllText(file,
        """
        public sealed class SharedCore<TProvider>
        {
            public void ThreeWay()
            {
                if (TProvider.Dialect == SqlDialect.Sqlite) { }
                if (TProvider.Dialect == SqlDialect.PostgreSql) { }
                if (TProvider.Dialect == SqlDialect.MySql) { }
            }

            public void TwoWay()
            {
                if (TProvider.Dialect == SqlDialect.PostgreSql) { }
                if (TProvider.Dialect == SqlDialect.MySql) { }
                if (TProvider.Dialect == SqlDialect.MySql) { }
            }

            public void OnlyPg()
            {
                if (TProvider.Dialect != SqlDialect.PostgreSql) { }
            }
        }
        """,
        new UTF8Encoding(false));

    var ok = RunDotnetFileCapture("scripts/sibling-map.cs", ["--file", file], out var log);
    if (!ok)
    {
        Bail($"FAIL sibling-map 轴 C 未正常输出（{string.Join(' ', log.Split('\n').TakeLast(2))}）");
        return;
    }
    foreach (var expected in new[] { "ThreeWay", "TwoWay", "OnlyPg" })
    {
        if (!log.Contains(expected, StringComparison.Ordinal))
        {
            Bail($"FAIL 轴 C 未枚举出合成文件的成员 {expected}");
            return;
        }
    }
    var threeWayLine = log.Split('\n').FirstOrDefault(l => l.Contains("ThreeWay", StringComparison.Ordinal)) ?? "";
    if (threeWayLine.Contains("双方言", StringComparison.Ordinal))
    {
        Bail($"FAIL 三方言成员被误标双方言（{threeWayLine.Trim()}）");
        return;
    }
    var twoWayLine = log.Split('\n').FirstOrDefault(l => l.Contains("TwoWay", StringComparison.Ordinal)) ?? "";
    if (!twoWayLine.Contains("双方言", StringComparison.Ordinal) || !twoWayLine.Contains("MySql×2", StringComparison.Ordinal))
    {
        Bail($"FAIL 双方言成员未打标或计数错误（{twoWayLine.Trim()}）");
        return;
    }
    var onlyPgLine = log.Split('\n').FirstOrDefault(l => l.Contains("OnlyPg", StringComparison.Ordinal)) ?? "";
    if (onlyPgLine.Contains("双方言", StringComparison.Ordinal))
    {
        Bail($"FAIL 单方言成员被误标双方言（{onlyPgLine.Trim()}）");
        return;
    }
    Console.WriteLine("PASS sibling-map 轴 C");
}

// 门禁在故障夹具上必须非零退出且输出含指定关键字
bool RunGateExpectFailure(string gateScript, string faultRoot, string expectSubstring, string label)
{
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet", $"run --file \"{gateScript}\"")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        WorkingDirectory = faultRoot,
    };
    using var gateProc = System.Diagnostics.Process.Start(psi)!;
    Task<string> stdoutTask = gateProc.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = gateProc.StandardError.ReadToEndAsync();
    gateProc.WaitForExit();
    string log = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
    if (gateProc.ExitCode == 0 || !log.Contains(expectSubstring, StringComparison.Ordinal))
    {
        Bail($"FAIL 参数集合复用门禁未拦截：{label}");
        return false;
    }
    return true;
}

// ─── review-snapshot（AI 段，2026-10-08 C# 形态重写）───
void FixtureReviewSnapshot(string aiScripts, string tmpDir)
{
    Console.WriteLine("\n─── review-snapshot ───");
    _ = RunDotnetFileCapture("scripts/review-snapshot.cs", ["--no-build"], out var log);
    if (!log.Contains("构建状态", StringComparison.Ordinal) || !log.Contains("已跳过（--no-build）", StringComparison.Ordinal))
    {
        Bail("FAIL 快照无构建模式输出不完整");
        return;
    }
    if (log.Contains("测试文件：5835", StringComparison.Ordinal))
    {
        Bail("FAIL 快照仍统计生成产物");
        return;
    }
    Console.WriteLine("PASS review-snapshot");
}

// ─── gate-check G12 故障与恢复（AI 段，2026-10-08 C# 形态重写）───
// 三处形态修正：①gate-check.cs 以 PalORM.slnx 为仓库根哨兵——夹具根须放置空哨兵文件，
// 否则 FindRepoRoot 向上穿透到真实仓库根（语义污染）；②被测脚本用绝对路径（workingDir
// 已切夹具仓库）；③恢复段补 commit——原夹具 add -A 后 staged deletion 使 G33 必然 FAIL，
// 与"恢复后须通过"的断言矛盾（存量断裂根因之一，G33 加入后该段从未真绿）。
void FixtureGateCheckG12(string aiScripts, string tmpDir)
{
    Console.WriteLine("\n─── gate-check G12 ───");
    var gateScript = Path.Combine(repoRoot, "scripts", "gate-check.cs").Replace('\\', '/');
    var gateRoot = Path.Combine(tmpDir, "gate");
    var gateDir = Path.Combine(gateRoot, "src", "Fixture");
    Directory.CreateDirectory(gateDir);
    File.WriteAllText(Path.Combine(gateRoot, "PalORM.slnx"), "", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(gateDir, "Fixture.csproj"),
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsAotCompatible>true</IsAotCompatible></PropertyGroup></Project>\n",
        new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(gateDir, "Clean.cs"),
        "using System.Collections.Generic; public static class Clean { public static List<int> Values() => []; }\n",
        new UTF8Encoding(false));
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "init -q")
    {
        WorkingDirectory = gateRoot,
        UseShellExecute = false,
    })!.WaitForExit();
    GitIn(gateRoot, "add .");
    // G33 工作树脏检查：临时仓库必须 commit 干净，否则 gate-check 的 G33 必然 FAIL（预存断裂根因）。
    var commitOut = GitIn(gateRoot, "-c user.name=fixture -c user.email=fixture@test.local commit -qm \"测试：夹具初始化\"");
    var status = GitIn(gateRoot, "status --porcelain");
    if (status.Length > 0)
    {
        Bail($"FAIL G12 夹具仓库未清空（commit 输出=[{commitOut}] status=[{status}]）");
        return;
    }

    var gatePass = RunDotnetFileCapture(gateScript, [], out var gatePassLog, workingDir: gateRoot);
    if (!gatePass || !gatePassLog.Contains("PASS G12: 禁止公开 static 可写状态", StringComparison.Ordinal))
    {
        var head = string.Join(" | ", gatePassLog.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3));
        Bail($"FAIL G12 干净夹具未通过（gate-check 尾部输出：{head}）");
        return;
    }
    File.WriteAllText(Path.Combine(gateDir, "Broken.cs"),
        "public static class Broken { public static int Value\n{\n    get;\n    set;\n} }\n",
        new UTF8Encoding(false));
    GitIn(gateRoot, "add .");
    var brokenOk = RunDotnetFileCapture(gateScript, [], out var gateFailLog, workingDir: gateRoot);
    if (brokenOk || !gateFailLog.Contains("FAIL G12: 禁止公开 static 可写状态（违规数：1）", StringComparison.Ordinal))
    {
        Bail("FAIL G12 多行可写属性未导致失败或计数错误");
        return;
    }
    File.WriteAllText(Path.Combine(gateDir, "Broken.cs"),
        "using System.Collections.Generic; public static class Broken { public static List<int> Items { get; } = []; }\n",
        new UTF8Encoding(false));
    GitIn(gateRoot, "add .");
    var collectionOk = RunDotnetFileCapture(gateScript, [], out var gateCollectionLog, workingDir: gateRoot);
    if (collectionOk || !gateCollectionLog.Contains("FAIL G12: 禁止公开 static 可写状态（违规数：1）", StringComparison.Ordinal))
    {
        Bail("FAIL G12 可变集合属性未导致失败或计数错误");
        return;
    }
    File.Delete(Path.Combine(gateDir, "Broken.cs"));
    GitIn(gateRoot, "add -A");
    GitIn(gateRoot, "-c user.name=fixture -c user.email=fixture@test.local commit -qm \"remove broken\"");
    var recoveredOk = RunDotnetFileCapture(gateScript, [], out var gateRecoveredLog, workingDir: gateRoot);
    if (!recoveredOk || !gateRecoveredLog.Contains("PASS G12: 禁止公开 static 可写状态", StringComparison.Ordinal))
    {
        Bail("FAIL G12 移除违规后未恢复");
        return;
    }
    Console.WriteLine("PASS gate-check G12 故障与恢复");
}

// ─── verify-phase 参数失败传播（AI 段，2026-10-08 C# 形态重写）───
void FixtureVerifyPhase(string aiScripts, string tmpDir)
{
    Console.WriteLine("\n─── verify-phase ───");
    var ok = RunDotnetFileCapture("scripts/verify-phase.cs", ["invalid"], out var log);
    if (ok || !log.Contains("用法", StringComparison.Ordinal) || !log.Contains("phase-number", StringComparison.Ordinal))
    {
        Bail("FAIL 非法阶段参数失败传播或输出不完整");
        return;
    }
    Console.WriteLine("PASS verify-phase 参数失败传播");
}

// ─── SDK 固定与 CI 一致性 ───
void FixtureSdkPin(string root)
{
    Console.WriteLine("\n─── SDK pin ───");
    // net10 分支：rollForward latestFeature 语义——global.json 是 band 锚点，实跑 SDK 允许同
    // feature band 更高 patch（CI runner 装 10.0.403 而钉版 10.0.401 属预期合法态）。
    // 故比较 feature band（major.minor.bandDigit，如 10.0.4xx 的 "10.0.4"）而非完整三位。
    string BandOf(string v)
    {
        var m = Regex.Match(v, "^(\\d+\\.\\d+\\.\\d)\\d*");
        return m.Success ? m.Groups[1].Value : "";
    }
    var pinMatch = Regex.Match(File.ReadAllText(Path.Combine(root, "global.json")), "\"version\"\\s*:\\s*\"(\\d+\\.\\d+\\.\\d+)");
    var sdkVersion = RunGateCapture("dotnet", "--version").Trim();
    var pinBand = BandOf(pinMatch.Groups[1].Value);
    var sdkBand = BandOf(sdkVersion);
    if (!pinMatch.Success || pinBand.Length == 0 || sdkBand.Length == 0 || pinBand != sdkBand)
    {
        Bail($"FAIL 当前 SDK band({sdkVersion}) 与 global.json band({pinMatch.Groups[1].Value}) 不一致");
        return;
    }
    // ci.yml 已收敛为调用 verify.yml 的 14 行空壳（job 全部在 verify.yml）——SDK 断言改查 verify.yml（真源）
    var verifyYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "verify.yml"));
    if (verifyYml.Contains("dotnet-version: \"10.0.x\"", StringComparison.Ordinal))
    {
        Bail("FAIL CI 仍使用浮动 .NET SDK");
        return;
    }
    var setupCount = Regex.Matches(verifyYml, "uses: actions/setup-dotnet").Count;
    var globalJsonCount = Regex.Matches(verifyYml, "global-json-file: global.json").Count;
    // 唯一例外：net11 消费者冒烟需要 SDK 11 编译 net11.0 目标（SDK 10 不携带 net11 ref pack），
    // 允许带「# 例外：」行内注释的显式 dotnet-version 声明；其余 setup 仍必须读 global.json。
    var exceptionCount = Regex.Matches(verifyYml, @"dotnet-version:\s*11\.0\.x\s*#\s*例外").Count;
    if (setupCount != globalJsonCount + exceptionCount)
    {
        Bail("FAIL CI setup-dotnet 未全部读取 global.json");
        return;
    }
    Console.WriteLine("PASS SDK 固定与 CI 一致性");
}

// ─── 脚本可移植性（无 PCRE grep 依赖；B87 三重防自指）───
void FixtureNoPcreGrep(string root)
{
    Console.WriteLine("\n─── 脚本可移植性（无 PCRE grep 依赖）───");
    // 模式要求 -oP 后跟空白（真实调用形态）；豁免注释行（注释提及历史写法是合法的，
    // 可移植性问题只在"实际调用"——三重防自指：说明文本、模式空格后缀、注释豁免）
    var pattern = new Regex("grep -oP\\s", RegexOptions.Compiled);
    List<string> hits = [];
    foreach (var dir in new[] { Path.Combine(root, "scripts"), Path.Combine(root, ".github", "workflows") })
    {
        if (!Directory.Exists(dir))
        {
            continue;
        }
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var lines = SafeReadLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (pattern.IsMatch(lines[i]) && !lines[i].TrimStart().StartsWith('#'))
                {
                    hits.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{i + 1}:{lines[i]}");
                }
            }
        }
    }
    if (hits.Count > 0)
    {
        Bail("FAIL 存在 grep -oP（PCRE 语法跨实现不兼容，换 POSIX grep+sed）:\n" + string.Join('\n', hits));
        return;
    }
    Console.WriteLine("PASS scripts/ 与 workflows/ 无 grep -oP（PCRE）依赖");
}

// ─── secret-guard 自测（B41：误报/真阳性双向向量回归）───
void FixtureSecretGuardSelfTest()
{
    Console.WriteLine("─── secret-guard 自测（B41：误报/真阳性双向向量回归）───");
    var ok = RunDotnetFileCapture("scripts/secret-guard.cs", ["--selftest"], out var log);
    if (!ok || !log.Contains("SELFTEST PASS", StringComparison.Ordinal))
    {
        Bail("FAIL secret-guard 自测未通过");
        return;
    }
    Console.WriteLine("PASS secret-guard 自测");
}

// ─── 脚本语言政策（D9 白名单制；方案 T6-3 机械门禁）───
// 仓内出现白名单外的 .sh/.mjs/.py/.rb/.pl 即 FAIL。白名单唯一条目：.githooks/pre-commit
//（git hook 机制要求可执行脚本入口）。新增白名单须在 docs/编码规范.md 登记理由并经用户同意。
void FixtureScriptLanguagePolicy(string root)
{
    Console.WriteLine("\n─── 脚本语言政策（白名单外非 C# 脚本）───");
    HashSet<string> whitelist = [".githooks/pre-commit"];
    HashSet<string> extensions = [".sh", ".mjs", ".py", ".rb", ".pl"];
    List<string> violations = [];
    // F-03（2026-12-20）：政策约束的是入库脚本——输入集合取 git ls-files（已纳管），
    // 未跟踪的 vendored 源码/本地探针不参与（此前物理枚举被 bench/BenchmarkDotNet 污染）。
    string[] tracked = GitIn(root, "ls-files -z").Split('\0', StringSplitOptions.RemoveEmptyEntries);
    foreach (var relRaw in tracked)
    {
        var rel = relRaw.Replace('\\', '/');
        if (rel.StartsWith("obj/", StringComparison.Ordinal) || rel.StartsWith("bin/", StringComparison.Ordinal)
            || rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal)
            || rel.StartsWith(".git/", StringComparison.Ordinal) || rel.StartsWith("node_modules/", StringComparison.Ordinal)
            || rel.StartsWith("packages/", StringComparison.Ordinal)
            || rel.StartsWith("nupkgs/", StringComparison.Ordinal) || rel.StartsWith("artifacts/", StringComparison.Ordinal)
            || rel.StartsWith("data/", StringComparison.Ordinal) || rel.StartsWith(".ai/", StringComparison.Ordinal)
            || rel.StartsWith("docs/", StringComparison.Ordinal) || rel.StartsWith("BenchmarkDotNet.Artifacts/", StringComparison.Ordinal)
            || rel.StartsWith("bench/reports/", StringComparison.Ordinal)
            || rel.StartsWith(".playwright-mcp/", StringComparison.Ordinal) || rel.StartsWith("StrykerOutput/", StringComparison.Ordinal)
            // tmp/ = 会话级临时区（跑测日志/审计输出/一次性探针），与 artifacts/ 同族：
            // 2026-10-18 审计补登——历史会话遗留的三个对比 .mjs 曾使本项在本地假红（CI 干净
            // 克隆无此目录，从未暴露）。政策约束的是入库脚本，scratch 不在管辖面。
            || rel.StartsWith("tmp/", StringComparison.Ordinal))
        {
            continue; // 依赖树/本地工具(.ai 不入仓库)/历史文档/scratch 不在政策范围
        }
        if (extensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase) && !whitelist.Contains(rel, StringComparer.OrdinalIgnoreCase))
        {
            violations.Add(rel);
        }
    }
    if (violations.Count > 0)
    {
        Bail("FAIL 白名单外非 C# 脚本（政策：脚本一律 C#，豁免须用户同意并登记 docs/编码规范.md）:\n        "
            + string.Join("\n        ", violations));
        return;
    }
    Console.WriteLine("PASS 脚本语言政策（白名单外零非 C# 脚本）");
}

// ─── 进程助手 ───
static string[] SafeReadLines(string file)
{
    try
    {
        return File.ReadAllLines(file);
    }
    catch (IOException)
    {
        return [];
    }
}

// ─── tech-debt-scan 输入边界（F-03，2026-12-20）───
// 验收：未跟踪 vendored 文件的 TODO 不影响 --ci；已跟踪源码的 TODO 使 --ci 变红；
// 文件删除后与 git ls-files 一致；--working-tree 人工模式仍包含物理未跟踪文件。
void FixtureTechDebtTrackedInputs(string repoRoot)
{
    Console.WriteLine("─── tech-debt-scan tracked input boundary ───");
    string untrackedDir = Path.Combine(repoRoot, "bench", "BenchmarkDotNet", "src", "fixture");
    Directory.CreateDirectory(untrackedDir);
    string untrackedProbe = Path.Combine(untrackedDir, "TrackedInputProbe.cs");
    string trackedDir = Path.Combine(repoRoot, "bench", "PalORM.PerfHub");
    string trackedProbe = Path.Combine(trackedDir, "TrackedInputProbe.cs");
    bool addedToIndex = false;
    try
    {
        File.WriteAllText(untrackedProbe, "// TODO: untracked pollution probe\n", new UTF8Encoding(false));
        bool ciOk = RunDotnetFileCapture("scripts/tech-debt-scan.cs", ["--ci"], out string ciLog);
        if (!ciOk
            || !ciLog.Contains("PASS  2. TODO/HACK/FIXME 注释 (0 处)", StringComparison.Ordinal)
            || !ciLog.Contains("输入集合: tracked", StringComparison.Ordinal))
        {
            Bail($"FAIL tech-debt --ci 被未跟踪文件污染（exitOk={ciOk}）");
            return;
        }

        bool workingTreeOk = RunDotnetFileCapture("scripts/tech-debt-scan.cs", ["--working-tree"], out string workingTreeLog);
        if (workingTreeOk || !workingTreeLog.Contains("FAIL  2. TODO/HACK/FIXME", StringComparison.Ordinal))
        {
            Bail("FAIL tech-debt --working-tree 应包含未跟踪文件的 TODO（人工模式）");
            return;
        }

        // 用 git add -N 模拟已跟踪文件（不触碰已有文件）
        File.WriteAllText(trackedProbe, "// TODO: tracked pollution probe\n", new UTF8Encoding(false));
        _ = GitIn(repoRoot, "add -N -- bench/PalORM.PerfHub/TrackedInputProbe.cs");
        addedToIndex = true;
        bool trackedCiOk = RunDotnetFileCapture("scripts/tech-debt-scan.cs", ["--ci"], out string trackedCiLog);
        if (trackedCiOk || !trackedCiLog.Contains("FAIL  2. TODO/HACK/FIXME", StringComparison.Ordinal))
        {
            Bail("FAIL tech-debt --ci 未检出已跟踪文件的 TODO");
            return;
        }

        // 工作树删除已跟踪文件（未暂存）：输入集合过滤不存在文件，与 git ls-files 一致
        File.Delete(trackedProbe);
        bool deletedOk = RunDotnetFileCapture("scripts/tech-debt-scan.cs", ["--ci"], out string deletedLog);
        if (!deletedOk || !deletedLog.Contains("PASS  2. TODO/HACK/FIXME 注释 (0 处)", StringComparison.Ordinal))
        {
            Bail("FAIL tech-debt --ci 在已跟踪文件删除后应与工作树一致");
            return;
        }

        Console.WriteLine("PASS tech-debt-scan tracked input boundary");
    }
    finally
    {
        if (addedToIndex)
            _ = GitIn(repoRoot, "reset -q -- bench/PalORM.PerfHub/TrackedInputProbe.cs");
        if (File.Exists(trackedProbe)) File.Delete(trackedProbe);
        if (File.Exists(untrackedProbe)) File.Delete(untrackedProbe);
    }
}

void FixtureD16cInputBoundary(string tmpDir)
{
    Console.WriteLine();
    Console.WriteLine("─── doc-consistency D16c input boundary ───");
    string repo = Path.Combine(tmpDir, "d16c");
    string results = Path.Combine(repo, "bench", "perfhub", "results");
    Directory.CreateDirectory(results);
    File.WriteAllText(Path.Combine(repo, "PalORM.slnx"), "", new UTF8Encoding(false));
    string history = Path.Combine(results, "history-20260101-000000.json");
    string untracked = Path.Combine(results, "history-20260102-000000.json");
    const string readme = """
        # fixture
        ### 调用形态对照
        | 方言 | per-op | 长会话 | 池化 |
        |---|---|---|---|
        | SQLite | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |
        | MySQL | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |
        | PostgreSQL | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |

        | 方言 | Insert | Insert 池化 | Update | Update 池化 | BulkInsert | BulkInsert 池化 |
        |---|---|---|---|---|---|---|
        | SQLite | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |
        | MySQL | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |
        | PostgreSQL | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB | 1 µs / 1KB |
        ### 下一节
        """;
    File.WriteAllText(Path.Combine(repo, "README.md"), readme, new UTF8Encoding(false));

    string BuildJson(int count, bool duplicate)
    {
        var measurements = new List<Dictionary<string, object?>>();
        string[] dialects = ["SQLite", "MySQL", "PostgreSQL"];
        string[] readOps = ["GetByKey", "GetByKeySession", "PooledGetByKey"];
        string[] writeOps = ["Insert", "PooledInsert", "Update", "PooledUpdate", "BulkInsert", "PooledBulkInsert"];
        foreach (string dialect in dialects)
        {
            foreach (string op in readOps.Concat(writeOps))
            {
                if (measurements.Count >= count) break;
                bool divided = op.Contains("Session", StringComparison.Ordinal) || op == "PooledGetByKey";
                measurements.Add(new Dictionary<string, object?>
                {
                    ["Implementation"] = "PalORM",
                    ["Rows"] = 2000,
                    ["Operation"] = op,
                    ["Dialect"] = dialect,
                    ["MedianNs"] = divided ? 32000d : 1000d,
                    ["AllocatedBytesPerOp"] = divided ? 32768d : 1024d,
                });
            }
        }
        if (duplicate && measurements.Count > 0)
            measurements.Add(new Dictionary<string, object?>(measurements[0]));
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["Measurements"] = measurements });
    }

    File.WriteAllText(history, BuildJson(27, duplicate: false), new UTF8Encoding(false));
    GitIn(repo, "init -q");
    GitIn(repo, "add .");
    string script = Path.Combine(repoRoot, "scripts", "doc-consistency-check.cs");

    bool fullOk = RunDotnetFileCapture(script, ["--d16c-only"], out string fullLog, repo);
    if (!fullOk || !fullLog.Contains("PASS D16c", StringComparison.Ordinal)
        || !fullLog.Contains("54 个数值", StringComparison.Ordinal))
    {
        Bail($"FAIL D16c 完整 54 项夹具未通过（exitOk={fullOk}）");
        return;
    }

    // 未跟踪残留不得改变门禁结果
    File.WriteAllText(untracked, BuildJson(26, duplicate: false), new UTF8Encoding(false));
    bool untrackedOk = RunDotnetFileCapture(script, ["--d16c-only"], out string untrackedLog, repo);
    if (!untrackedOk || !untrackedLog.Contains("PASS D16c", StringComparison.Ordinal))
    {
        Bail("FAIL D16c 被未跟踪历史文件污染");
        return;
    }
    File.Delete(untracked);

    // 52 项（缺键）与重复键都必须报错
    File.WriteAllText(history, BuildJson(26, duplicate: false), new UTF8Encoding(false));
    bool missingOk = RunDotnetFileCapture(script, ["--d16c-only"], out string missingLog, repo);
    if (missingOk || !missingLog.Contains("FAIL D16c", StringComparison.Ordinal))
    {
        Bail("FAIL D16c 缺键批次未报错");
        return;
    }
    File.WriteAllText(history, BuildJson(27, duplicate: true), new UTF8Encoding(false));
    bool duplicateOk = RunDotnetFileCapture(script, ["--d16c-only"], out string duplicateLog, repo);
    if (duplicateOk || !duplicateLog.Contains("FAIL D16c", StringComparison.Ordinal))
    {
        Bail("FAIL D16c 重复键批次未报错");
        return;
    }
    Console.WriteLine("PASS doc-consistency D16c input boundary");
}

bool RunDotnetFileCapture(string scriptFile, string[] args, out string output, string? workingDir = null)
{
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet", $"run --file {scriptFile} {(args.Length > 0 ? "-- " + string.Join(' ', args) : "")}")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = System.Text.Encoding.UTF8,
        StandardErrorEncoding = System.Text.Encoding.UTF8,
    };
    if (workingDir is not null)
    {
        psi.WorkingDirectory = workingDir;
    }
    using var p = System.Diagnostics.Process.Start(psi)!;
    var outTask = p.StandardOutput.ReadToEndAsync();
    var errTask = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    output = outTask.Result + errTask.Result;
    return p.ExitCode == 0;
}

static string RunGateCapture(string command, string arguments)
{
    var psi = new System.Diagnostics.ProcessStartInfo(command, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    using var p = System.Diagnostics.Process.Start(psi)!;
    var outTask = p.StandardOutput.ReadToEndAsync();
    var errTask = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (outTask.Result + errTask.Result).Trim();
}

static string GitIn(string workingDir, string arguments)
{
    var psi = new System.Diagnostics.ProcessStartInfo("git", arguments)
    {
        WorkingDirectory = workingDir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    using var p = System.Diagnostics.Process.Start(psi)!;
    var outTask = p.StandardOutput.ReadToEndAsync();
    var errTask = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (outTask.Result + errTask.Result).Trim();
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    Console.Error.WriteLine("::error::未找到仓库根（PalORM.slnx）——请在仓库内运行");
    Environment.Exit(2);
    return "";
}

/// <summary>GATE-1/GATE-2（2026-11-04）：七脚本 --self-check 归一 + 门禁判据变异。
/// 从 gate-registry.json 的 selfCheck 段逐个调用 --self-check（好夹具 exit 0），
/// 再对 3 个脚本做 6 条判据变异（方向反/删判据/阈值偏移），断言自检夹具全部抓到（exit 1）。
/// 读取 bench/baselines/gate-registry.json 单一真源。</summary>
void FixtureGateRegistrySelfChecks(string repoRoot, string tmp)
{
    var registryPath = Path.Combine(repoRoot, "bench", "baselines", "gate-registry.json");
    if (!File.Exists(registryPath))
    {
        Console.WriteLine("SKIP: gate-registry.json not found — GATE-1/GATE-2 跳过");
        return;
    }
    var registry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(registryPath))!;
    var selfCheckScripts = registry["selfCheck"]?.AsArray()
        ?.Select(n => n?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList()
        ?? [];

    // GATE-1：七脚本逐个 --self-check（好夹具 exit 0）
    foreach (var script in selfCheckScripts)
    {
        var (code, _) = RunGateScriptCapture("dotnet", $"run --file scripts/{script}.cs -- --self-check", repoRoot);
        if (code != 0)
        {
            Console.WriteLine($"FAIL GATE-1: {script} --self-check exit {code}（自检判据失效）");
            fail++;
        }
        else
        {
            Console.WriteLine($"PASS GATE-1: {script} --self-check exit 0");
        }
    }

    // GATE-2：6 条判据变异——改反方向 / 删判据 / 偏移阈值，自检必须抓到（exit != 0）
    var mutations = new (string Script, string Old, string New, string Description)[]
    {
        ("assert-test-counts",
            "if (passed != floorPassed)",
            "if (passed == floorPassed)",
            "方向反：passed != floor → passed == floor"),
        ("assert-test-counts",
            "if (skipped != 0)",
            "if (false)",
            "删判据：skipped 校验恒不触发"),
        ("assert-coverage",
            "if (moduleCoverage < floor)",
            "if (moduleCoverage > floor)",
            "方向反：低于地板 → 高于地板"),
        ("assert-coverage",
            "if (slack > maxSlackPercentagePoints)",
            "if (slack > 999)",
            "偏移阈值：自收紧上限失效"),
        ("mutation-score",
            "if (score < minScore)",
            "if (score > minScore)",
            "方向反：低于阈值 → 高于阈值"),
        ("assertion-strength-check",
            "if (behavioral.IsMatch(block)) continue;",
            "if (false) continue;",
            "删判据：行为断言检查恒不触发"),
    };
    foreach (var (script, oldText, newText, description) in mutations)
    {
        var scriptPath = Path.Combine(repoRoot, "scripts", $"{script}.cs");
        var original = File.ReadAllText(scriptPath);
        if (!original.Contains(oldText))
        {
            Console.WriteLine($"SKIP GATE-2: {script} 的判据 {description} 已不在源中（重锚变异模板）");
            continue;
        }
        File.WriteAllText(scriptPath, original.Replace(oldText, newText), new UTF8Encoding(false));
        System.Threading.Thread.Sleep(100);   // 确保文件时间戳变化触发重编译
        try
        {
            var (code, _) = RunGateScriptCapture("dotnet", $"run --file scripts/{script}.cs -- --self-check", repoRoot);
            if (code == 0)
            {
                Console.WriteLine($"FAIL GATE-2: {script} {description}——变异后自检未抓到（判据失效）");
                fail++;
            }
            else
            {
                Console.WriteLine($"PASS GATE-2: {script} {description}——变异被夹具抓到");
            }
        }
        finally
        {
            File.WriteAllText(scriptPath, original, new UTF8Encoding(false));
        System.Threading.Thread.Sleep(100);
        }
    }
}

static (int Code, string Output) RunGateScriptCapture(string fileName, string arguments, string workingDirectory)
{
    var startInfo = new System.Diagnostics.ProcessStartInfo(fileName, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        UseShellExecute = false,
        WorkingDirectory = workingDirectory,
    };
    using var p = System.Diagnostics.Process.Start(startInfo)!;
    Task<string> stdoutTask = p.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
    return (p.ExitCode, output);
}

// B255（2026-12-15）：子进程同时重定向 stdout/stderr 时，同步先读 stdout 后读 stderr 会在
// stderr 写满管道时互等死锁（check-locked-tests 在 20+ 快照改动下实测挂起）。静态守卫
// 扫描 scripts/*.cs：禁止同步读取 StandardError；重定向 stderr 的文件必须有异步或事件排空。
void FixtureScriptStderrDrain(string root)
{
    Console.WriteLine("\n─── 脚本 stderr 排空纪律（B255）───");
    string forbidden = "StandardError." + "ReadToEnd()";
    var violations = new List<string>();
    foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "scripts"), "*.cs"))
    {
        string text = File.ReadAllText(file);
        string name = Path.GetFileName(file);
        if (text.Contains(forbidden, StringComparison.Ordinal))
            violations.Add($"{name} 含同步 {forbidden}");
        if (text.Contains("RedirectStandardError = true", StringComparison.Ordinal)
            && !Regex.IsMatch(text, @"ReadToEndAsync|BeginErrorReadLine|ErrorDataReceived|StandardError\.ReadAsync"))
            violations.Add($"{name} 重定向 stderr 但未见异步/事件排空");
    }
    if (violations.Count > 0)
    {
        Bail("FAIL 脚本 stderr 排空纪律：" + string.Join("; ", violations));
        return;
    }
    Console.WriteLine("PASS 脚本 stderr 排空纪律（无同步 StandardError.ReadToEnd，重定向文件均有异步或事件排空）");
}
