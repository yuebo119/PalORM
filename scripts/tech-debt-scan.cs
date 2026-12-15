// tech-debt-scan.cs（自 .ai/scripts/tech-debt-scan.sh 迁移，脚本全面 C# 化轮）
// PalORM 技术债扫描——15 类检查，每项零残留即通过（第 15 类为 2026-10-18 新增的脚本索引完整性）。
// 迁移修正（按现形态重登记，DDD F-07 同款）：检查 8 的 Python 依赖消除（原 python3 缺失
// 假绿事故的根源直接不存在了，B 族防线失明根因退役）；检查 3 原 bash 引号 bug（'|| true'
// 被包进 grep -v 模式）按意图修正；检查 13 原对照 scripts/secret-guard.sh 已 C# 化且
// 钩子机制已改 core.hooksPath=.githooks，按现形态检查。
// 契约：0=全过；1=有 FAIL；stdout 与 .sh 版对拍兼容。
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

Environment.CurrentDirectory = FindRepoRoot();
var CI = args.Length > 0 && args[0] == "--ci";
var passCount = 0; var failCount = 0; var skipCount = 0;

Console.WriteLine("═══════════════════════════════════════════");
Console.WriteLine($" PalORM 技术债扫描 ({DateTime.Now:yyyy-MM-dd HH:mm})");
Console.WriteLine("═══════════════════════════════════════════");
Console.WriteLine();

// ─── 1. [Obsolete] 残留（WARN 级，有明确移除计划的允许）───
// ITM-681：锚定行首——注释行（/// [Obsolete...）不算真实特性（B13 同型）
// 2026-10-18 审计：补 vendored 排除（与检查 2 对齐）——此处原先扫 bench/ 全树，命中的
// 3 处全是 bench/BenchmarkDotNet/ 上游 fork 自带的 BDN 代码，本仓无从处置，属纯噪音
// 假阳性（ci.slnf 已把该子树登记为豁免）。
var obsolete = GrepLines(Rx(@"^\s*\[Obsolete"), "bench/BenchmarkDotNet/", "src", "test", "tools", "bench");
if (obsolete.Count == 0)
{
    Console.WriteLine("PASS  1. [Obsolete] 残留 (0 处)");
    passCount++;
}
else
{
    Console.WriteLine($"WARN  1. [Obsolete] 残留 ({obsolete.Count} 处——有明确移除计划的允许)");
    foreach (var l in obsolete.Take(5)) Console.WriteLine("      " + l);
    passCount++;
}

Check("2. TODO/HACK/FIXME 注释", GrepLines(Rx(@"// TODO|// HACK|// FIXME|// XXX"), "bench/BenchmarkDotNet/", "src", "test", "tools", "bench"), strict: true);
Check("3. Console.WriteLine 在 src/", GrepLines(Rx(@"Console\."), null, "src"), strict: true);
Check("4. 空 catch 无注释", GrepLines(Rx(@"catch.*\{\}"), null, "src", "test"), strict: true);
Check("5. tab 字符（应为 space）", TabFiles(), strict: true);
// 6/7 长行（2026-10-18 第二轮审计转 strict）：此前 strict:false，命中 20 处也只报 PASS
// 并计入通过数，属「检查永不失败」的软门禁。两处已于同日清零（src 0 处 / test 0 处），
// 此刻转 strict 才能锁住成果；再出现长行即 FAIL。
Check("6. src/ 超长行 > 180（SourceGen 允许）", LongLines("src", excludeSourceGen: true, excludeAotTest: false, max: 20), strict: true);
Check("7. test/ 超长行 > 180（AotTest 允许）", LongLines("test", excludeSourceGen: false, excludeAotTest: true, max: 20), strict: true);

// ─── 8. SuppressMessage 无 Justification（原 Python DOTALL 多行扫描 → C# Regex）───
var noJust = new List<string>();
var suppressRegex = new Regex(@"\[SuppressMessage\([^]]+\)\]", RegexOptions.Singleline);
foreach (var f in EnumerateCs("src"))
{
    var content = File.ReadAllText(f);
    foreach (Match m in suppressRegex.Matches(content))
    {
        if (!m.Value.Contains("Justification"))
        {
            var line = content[..m.Index].Count(c => c == '\n') + 1;
            noJust.Add($"{f}:{line} MISSING Justification");
        }
    }
}
Check("8. SuppressMessage 无 Justification", noJust, strict: true);

// ─── 9. 测试用例数对照（grep [Test] 标记数，不跑测试；B14 口径）───
// 2026-10-18 审计：阈值原为硬编码 400（实测 1099，余量 63%）——删掉 700 个测试仍 PASS。
// 改为读 bench/baselines/test-counts.json 的 sourceMarkers 地板（声明口径，与执行口径
// 的 passed 地板分列，T11 双口径定义）；文件缺失时退回 400 保底不放行。
// 判据为什么保留 >=（2026-11-04 复核，勿再改 !=）：本项只防「标记被删」；增标记必须显式改
// 三处文档声明，由 D10 硬等值记录（doc-consistency-check），改 != 只是把同一件事做第二遍。
// 该地板 2026-11-04 起与声明同源，由 D10 --fix 一并写回（原 1070 是 10-18 定值，实测 1525
// 时已松 29.8%，即删 455 个标记才报警——地板本身不能靠人工跟随用例增长）。
var coreCount = CountTestMarkers("test/PalORM.Core.Tests");
var sgCount = CountTestMarkers("test/PalORM.SourceGen.Tests");
var intCount = CountTestMarkers("test/PalORM.Integration.Tests");
var actual = coreCount + sgCount + intCount;
var markerFloor = 400;
if (File.Exists("bench/baselines/test-counts.json"))
{
    try
    {
        markerFloor = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText("bench/baselines/test-counts.json"))?["sourceMarkers"]?.GetValue<int>() ?? 400;
    }
    catch (System.Text.Json.JsonException)
    {
        // 基线文件损坏时退回保底值，并由 D10/D12 的对账面暴露问题
    }
}
if (actual >= markerFloor)
{
    Console.WriteLine($"PASS  9. 测试用例数达标（[Test] 标记 {actual} 个 ≥ 地板 {markerFloor}：Core={coreCount} SourceGen={sgCount} Integration={intCount}）");
    passCount++;
}
else
{
    Console.WriteLine($"FAIL  9. 测试用例数跌破地板（[Test] 标记 {actual} 个 < 地板 {markerFloor}——用例被删或未同步？）");
    failCount++;
}

// ─── 10. 版本号三方一致（Build.props = csproj = README 安装 = 消费者 = tag）───
var baseVer = ExtractFirst(File.Exists("Directory.Build.props") ? File.ReadAllText("Directory.Build.props") : "", @"<Version>([^<]+)");
var mismatch = "";
if (baseVer.Length == 0) mismatch += " 版本真源缺失";
foreach (var v in DistinctVersions("src/*/*.csproj", @"<Version>([^<]+)")) if (v != baseVer) mismatch += $" csproj={v}";
foreach (var v in DistinctVersions("README.md", """Include="PalORM\.[A-Za-z]+" Version="([0-9.]+)""")) if (v != baseVer) mismatch += $" README-安装={v}";
foreach (var v in DistinctVersions("test/PalORM.PackageConsumer.Aot/*.csproj", """Include="PalORM\.[A-Za-z]+" Version="([0-9.]+)""")) if (v != baseVer) mismatch += $" 消费者={v}";
// tag 对账（2026-10-18 --ci 语义）：CI 的浅克隆/PR 合并提交上 tag 列表不含被验证提交的
// 版本标签，恒报漂移——该维度只在本地（开发者有完整 tag 集）有意义。
if (!CI)
{
    var tagVer = RunCapture("git", "tag --sort=-v:refname").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimStart('v') ?? "";
    if (tagVer.Length > 0 && tagVer != baseVer) mismatch += $" tag=v{tagVer}";
}
if (mismatch.Length == 0)
{
    Console.WriteLine($"PASS  10. 版本三方一致 ({baseVer} + README + 消费者{(CI ? "；tag 对账本地专属，CI 跳过" : " + tag")})");
    passCount++;
}
else
{
    Console.WriteLine($"FAIL  10. 版本三方不一致 (基线={baseVer}:{mismatch})");
    failCount++;
}

// ─── 11. PALORM006/007 占位诊断复发检测（排除注释行与已删除记录）───
var g11 = new List<string>();
if (File.Exists("src/PalORM.SourceGen/PalORMAnalyzer.cs"))
{
    foreach (var (line, idx) in File.ReadLines("src/PalORM.SourceGen/PalORMAnalyzer.cs").Select((l, i) => (l, i + 1)))
    {
        if (!line.Contains("PALORM006") && !line.Contains("PALORM007")) continue;
        if (Regex.IsMatch(line, @"^\s*//")) continue;
        if (line.Contains("已删除") || line.Contains("已删") || line.Contains("已移除")) continue;
        g11.Add($"src/PalORM.SourceGen/PalORMAnalyzer.cs:{idx}:{line.Trim()}");
    }
}
Check("11. PALORM006/007 占位诊断复发", g11, strict: true);

// ─── 12. .gitignore 关键排除项 ───
var gitignoreOk = true;
if (File.Exists(".gitignore"))
{
    var gi = File.ReadAllText(".gitignore");
    foreach (var pattern in new[] { ".env.test", ".vscode/", ".idea/", "bin/", "obj/" })
    {
        if (!gi.Contains(pattern))
        {
            Console.WriteLine($"FAIL  12. .gitignore 缺少排除项: {pattern}");
            failCount++;
            gitignoreOk = false;
            break;
        }
    }
}
else
{
    Console.WriteLine("FAIL  12. .gitignore 缺失");
    failCount++;
    gitignoreOk = false;
}
if (gitignoreOk)
{
    Console.WriteLine("PASS  12. .gitignore 关键排除项完整");
    passCount++;
}

// ─── 13. 钩子接线检查（按现形态：core.hooksPath=.githooks + pre-commit 存在）───
// 原检查对照 scripts/secret-guard.sh vs .git/hooks/pre-commit 的 cp 副本——该形态已被
// core.hooksPath 指向 .githooks/ 取代，且源脚本已 C# 化（secret-guard.cs）。
var hooksPath = RunCapture("git", "config core.hooksPath").Trim();
if (hooksPath.Length == 0 && !File.Exists(".git/hooks/pre-commit"))
{
    Console.WriteLine("PASS  13. 提交钩子未安装（跳过）");
    passCount++;
}
else if (hooksPath == ".githooks" && File.Exists(".githooks/pre-commit"))
{
    Console.WriteLine("PASS  13. 提交钩子接线正常（core.hooksPath=.githooks）");
    passCount++;
}
else
{
    Console.WriteLine($"FAIL  13. 提交钩子接线异常（hooksPath={hooksPath}）——执行: git config core.hooksPath .githooks");
    failCount++;
}

// ─── 14. CI 盲区：本地分支领先远端（B181）───
var hasOrigin = RunCapture("git", "rev-parse --verify -q origin/dev").Trim().Length > 0
             && RunCapture("git", "rev-parse --verify -q origin/main").Trim().Length > 0;
if (CI)
{
    // 该维度衡量的是"本地开发是否长期脱离 CI 反馈"——CI 环境本身即反馈回路，无意义。
    Console.WriteLine("SKIP  14. CI 盲区检查（--ci：本地专属维度）");
    skipCount++;
}
else if (!hasOrigin)
{
    Console.WriteLine("PASS  14. CI 盲区检查跳过（远端引用不可用：网络或首次克隆）");
    passCount++;
}
else
{
    var aheadDev = int.Parse(RunCapture("git", "rev-list --count origin/dev..dev").Trim() is { Length: > 0 } s1 ? s1 : "0");
    var aheadMain = int.Parse(RunCapture("git", "rev-list --count origin/main..main").Trim() is { Length: > 0 } s2 ? s2 : "0");
    if (aheadDev <= 10 && aheadMain <= 10)
    {
        Console.WriteLine($"PASS  14. CI 盲区正常（dev 领先 {aheadDev} / main 领先 {aheadMain}，阈值 10）");
        passCount++;
    }
    else
    {
        Console.WriteLine($"FAIL  14. CI 盲区：dev 领先 {aheadDev} / main 领先 {aheadMain}（阈值 10）——尽快 push 恢复 CI 反馈回路，防发布门禁沦为首次 CI 接触");
        failCount++;
    }
}

// ─── 15. 脚本索引完整性（T-DEF-7 的机械载体，2026-10-18 第二轮审计新增）───
// 规则原文（test/prompt.md T-DEF-7）：「测试脚本无索引，18 个脚本对新人可发现性差，
// 必须有 scripts/README.md 分类索引」。规则存在但此前无任何检查读索引，实测 28 个脚本
// 只登记 15 个。本项逐文件核对，缺登记即 FAIL；新增脚本必须同步索引。
var scriptDir = "scripts";
var readmePath = Path.Combine(scriptDir, "README.md");
var unindexed = new List<string>();
if (!File.Exists(readmePath))
{
    Console.WriteLine($"FAIL  15. scripts/README.md 缺失（T-DEF-7 要求脚本索引）");
    failCount++;
}
else
{
    var readme = File.ReadAllText(readmePath);
    foreach (var f in Directory.GetFiles(scriptDir, "*.cs").OrderBy(f => f, StringComparer.Ordinal))
    {
        var name = Path.GetFileName(f);
        if (!readme.Contains(name, StringComparison.Ordinal)) unindexed.Add(name);
    }
    if (unindexed.Count == 0)
    {
        Console.WriteLine($"PASS  15. 脚本索引完整（{Directory.GetFiles(scriptDir, "*.cs").Length} 个脚本全部登记于 scripts/README.md）");
        passCount++;
    }
    else
    {
        Console.WriteLine($"FAIL  15. 脚本未登记于 scripts/README.md（{unindexed.Count} 个）: {string.Join(' ', unindexed.Take(10))}");
        failCount++;
    }
}

Console.WriteLine();
Console.WriteLine("═══════════════════════════════════════════");
Console.WriteLine($" 结果: {passCount} 通过 / {failCount} 失败{(skipCount > 0 ? $" / {skipCount} 跳过" : "")}");
Console.WriteLine("═══════════════════════════════════════════");
return failCount > 0 ? 1 : 0;

// ── 辅助 ──

void Check(string name, List<string> result, bool strict)
{
    if (strict && result.Count > 0)
    {
        Console.WriteLine($"FAIL  {name} ({result.Count} 处)");
        foreach (var l in result.Take(5)) Console.WriteLine("      " + l);
        failCount++;
    }
    else
    {
        Console.WriteLine($"PASS  {name} ({result.Count} 处)");
        passCount++;
    }
}

static System.Text.RegularExpressions.Regex Rx(string pattern)
{
    return new(pattern, RegexOptions.Compiled);
}

static List<string> GrepLines(System.Text.RegularExpressions.Regex regex, string? extraExclude, params string[] dirs)
{
    var hits = new List<string>();
    foreach (var dir in dirs)
    {
        if (!Directory.Exists(dir)) continue;
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = f.Replace('\\', '/');
            if (rel.Contains("obj/") || rel.Contains("bin/")) continue;
            if (extraExclude is not null && rel.Contains(extraExclude)) continue;
            var i = 0;
            foreach (var line in File.ReadLines(f))
            {
                i++;
                if (regex.IsMatch(line)) hits.Add($"{rel}:{i}:{line}");
            }
        }
    }
    return hits;
}

static List<string> TabFiles()
{
    var hits = new List<string>();
    foreach (var f in Directory.EnumerateFiles("src", "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
    {
        var rel = f.Replace('\\', '/');
        if (rel.Contains("obj/") || rel.Contains("bin/")) continue;
        if (File.ReadAllText(f).Contains('\t')) hits.Add(rel);
    }
    return hits;
}

static List<string> LongLines(string root, bool excludeSourceGen, bool excludeAotTest, int max)
{
    var hits = new List<string>();
    foreach (var f in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
    {
        var rel = f.Replace('\\', '/');
        if (rel.Contains("obj/") || rel.Contains("bin/")) continue;
        if (excludeSourceGen && rel.Contains("PalORM.SourceGen/")) continue;
        if (excludeAotTest && rel.Contains("PalORM.AotTest")) continue;
        var i = 0;
        foreach (var line in File.ReadLines(f))
        {
            i++;
            if (line.Length > 180) hits.Add($"{rel}:{i}");
        }
    }
    return [.. hits.Take(max)];
}

static IEnumerable<string> EnumerateCs(string root)
{
    foreach (var f in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
    {
        var rel = f.Replace('\\', '/');
        if (rel.Contains("obj/") || rel.Contains("bin/")) continue;
        yield return rel;
    }
}

static int CountTestMarkers(string dir)
{
    var total = 0;
    foreach (var f in EnumerateCs(dir)) total += File.ReadLines(f).Count(l => l.Contains("[Test]"));
    return total;
}

static string ExtractFirst(string content, string pattern)
{
    var m = Regex2(pattern).Match(content);
    return m.Success ? m.Groups[1].Value.Trim() : "";
}

static IEnumerable<string> DistinctVersions(string glob, string pattern)
{
    // glob 支持 src/*/*.csproj 与单文件两种形态（与 .sh 的 grep 目标集合对齐）
    var files = new List<string>();
    if (glob.Contains('*'))
    {
        var parts = glob.Split('/');
        var root = parts[0];
        foreach (var mid in Directory.Exists(root) ? Directory.GetDirectories(root) : [])
        {
            var candidate = Path.Combine(mid, parts[^1]);
            if (File.Exists(candidate)) files.Add(candidate);
        }
    }
    else if (File.Exists(glob)) files.Add(glob);
    var versions = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var f in files)
    {
        foreach (Match m in Regex2(pattern).Matches(File.ReadAllText(f)))
        {
            versions.Add(m.Groups[1].Value.Trim());
        }
    }
    return versions;
}

static System.Text.RegularExpressions.Regex Regex2(string pattern)
{
    return new(pattern, RegexOptions.Compiled);
}

static string RunCapture(string fileName, string arguments)
{
    var psi = new ProcessStartInfo(fileName, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    using var p = Process.Start(psi)!;
    Task<string> stderrDrain = p.StandardError.ReadToEndAsync();
    var output = p.StandardOutput.ReadToEnd();
    _ = stderrDrain.GetAwaiter().GetResult();
    p.WaitForExit();
    return output;
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    Console.Error.WriteLine("错误: 未找到仓库根（PalORM.slnx 哨兵缺失）");
    Environment.Exit(2);
    return "";
}
