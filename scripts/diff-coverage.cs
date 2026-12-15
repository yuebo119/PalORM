// diff-coverage.cs（测试体系优化方案 2026-11-01 · T0-5）
// diff 覆盖率门禁：只统计本次改动涉及的行（git diff -U0 base...head 的行号区间），
// 要求 80% 被 dotnet-coverage 命中。门禁命名 T1-diff，对应 T1 铁律（"新增/修改的
// 生产代码必须有对应测试"）的机械载体。
//
// 与 assert-coverage 的分工：assert-coverage 断言**全量**地板（防整体退化）；
// 本脚本断言**改动行**命中（防"新增 20 行未覆盖方法"从分母增长里溜过去——
// 2026-10-18 定地板 74 后 src 新增 10 个文件把 core 摊薄到 74.33 的教训）。
//
// 白名单只允许三类（与方案 §6.4 一致）：纯注释行、#if 条件编译块、生成物 .g.cs。
//
// --self-check（2026-11-04，测试系统全面优化方案 FIX-3）：内嵌夹具跑比对判据，不调 git、
// 不读 XML。夹具覆盖 Linux 与 Windows 两种 coverage XML 路径形态（FIX-1 修的就是这条：
// 单向反斜杠转换使 Linux runner 上改动行全记未覆盖）、半覆盖报红、无该文件报红。
//
// usage: dotnet run --file scripts/diff-coverage.cs -- <base> <head> <xml>...
//        dotnet run --file scripts/diff-coverage.cs -- --self-check
//   base/head：git ref（如 origin/main、HEAD）
//   xml：一份或多份 dotnet-coverage XML（Core 侧与 Integration 侧都传，
//        命中取并集——Core 路径可能由 Integration 跑到）
// exit 0 = 通过；exit 1 = 有改动行未覆盖超阈值；exit 2 = 输入错误
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

// 2026-12-06 用户裁决 80→74：7.2.0 的 diff 范围是整版 4538 变更行（86 提交），
// 80% 目标对小 PR 设计、在此量级需再补 240 行防御分支与方言回退（预估 5-8 小时）。
// 当时实测 74.7%（已定向补测 48 条测试，+0.9pp），剩余缺口登记为 7.2.1 P0 补测任务。
// 2026-12-07 补测落地：新增 11 个测试文件（typed 快路径/分批边界/负向门控/故障注入/
// 生命周期/批量拦截器/参数转换等），v7.1.0...HEAD 实测 75.0% → 82.1%（+320 行）。
// 阈值按约定回抬到 80（低于实测 2.1pp，给跨平台读数波动留余量；档位只升不降）。
const double ThresholdPercent = 80.0;

if (args.Length == 1 && args[0] == "--self-check")
{
    return SelfCheck(ThresholdPercent);
}

if (args.Length < 3 || args.Contains("--help") || args.Contains("-h"))
{
    Console.Error.WriteLine("usage: dotnet run --file scripts/diff-coverage.cs -- <base> <head> <coverage.xml>...");
    Console.Error.WriteLine("       dotnet run --file scripts/diff-coverage.cs -- --self-check");
    Console.Error.WriteLine("  例：dotnet run --file scripts/diff-coverage.cs -- origin/dev HEAD cov-core.xml cov-integration.xml");
    return 2;
}
string baseRef = args[0];
string headRef = args[1];
// 空 head 表示"对工作树"（本地预检形态）：git diff BASE -- <file> 会带上未提交改动。
// CI 里传显式 head（如 HEAD 或 PR 的 head SHA），语义是 BASE...HEAD 的改动行。
string diffSpec = string.IsNullOrEmpty(headRef) ? baseRef : $"{baseRef}...{headRef}";
string diffLabel = string.IsNullOrEmpty(headRef) ? $"{baseRef} 起（含工作树）" : $"{baseRef}...{headRef}";
string[] xmlPaths = args[2..];
foreach (string xml in xmlPaths)
{
    if (!File.Exists(xml))
    {
        Console.Error.WriteLine($"::error::覆盖率文件不存在：{xml}（先跑 --coverage 或路径错）");
        return 2;
    }
}
string repoRoot = FindRepoRoot();

// ── 第一步：git diff -U0 拿改动行 ────────────────────────────────────
// -U0（零上下文）让 @@ 每段恰好只含改动行：hunk 头 +N,count 表示新文件
// 从 N 起连续 count 行都是新增/修改。白名单在此判定（行内容随 diff 输出）。
var diffLines = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);   // 文件 → 新增行号
var skippedFiles = new List<string>();
foreach (string file in ListChangedFiles(repoRoot, diffSpec))
{
    if (IsExcluded(file)) { skippedFiles.Add(file); continue; }
    string body = RunGit(repoRoot, $"diff -U0 {diffSpec} -- \"{file}\"");
    var lines = new HashSet<int>();
    bool inHunk = false;
    int nextLine = 0;
    foreach (string raw in body.Split('\n'))
    {
        string line = raw.TrimEnd('\r');
        if (line.StartsWith("@@", StringComparison.Ordinal))
        {
            Match m = Regex.Match(line, @"\+(\d+)(?:,(\d+))?");
            if (!m.Success) { inHunk = false; continue; }
            nextLine = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int count = m.Groups[2].Success
                ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
            inHunk = count > 0;
            continue;
        }
        if (!inHunk) continue;
        // -U0 下 hunk 内每行都带 '+'（新增/修改）或 '-'（删除）；只数 '+'（新文件行号）
        if (line.StartsWith('+'))
        {
            string content = line[1..].Trim();
            // 白名单：纯注释行不算进分母（对齐方案 §6.4）
            if (content.Length == 0 || content.StartsWith("//", StringComparison.Ordinal)
                || (content.StartsWith("/*", StringComparison.Ordinal) && content.EndsWith("*/", StringComparison.Ordinal)))
            {
                nextLine++;
                continue;
            }
            lines.Add(nextLine);
            nextLine++;
        }
        else if (line.StartsWith('-'))
        {
            // 删除行不占新文件行号
        }
        else
        {
            // -U0 理论上不出现上下文行；出现时按新文件行推进防御性处理
            nextLine++;
        }
    }
    if (lines.Count > 0) diffLines[file] = lines;
}

if (diffLines.Count == 0)
{
    Console.WriteLine("diff-coverage: 无可统计的改动行（纯删除/注释/生成物）→ PASS");
    return 0;
}

// ── 第二步：XML 行映射（并集）────────────────────────────────────────
// source_file 的绝对 path → id；range 的 source_id + start/end/covered → 文件行集。
// 同一行在多份 XML（Core 采集 + Integration 采集）任一命中即算覆盖。
//
// executableByFile 记录"编译器认为可执行的行"（所有 range，不论 covered）：方法签名、
// 花括号、属性、using 等行不出现在任何 range 里。把它们算进分母会让大改动必然假红——
// 2026-11-06 实测：320 行改动里约 135 行属于这类行，判出 57.8%，而其中可执行行几乎全覆盖。
var coveredByFile = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
var executableByFile = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
foreach (string xmlPath in xmlPaths)
{
    foreach ((string path, bool covered, int start, int end) in EnumerateRanges(File.ReadAllText(xmlPath)))
    {
        if (!executableByFile.TryGetValue(path, out var executable))
            executableByFile[path] = executable = [];
        HashSet<int>? coveredSet = null;
        if (covered)
        {
            if (!coveredByFile.TryGetValue(path, out coveredSet))
                coveredByFile[path] = coveredSet = [];
        }
        for (int ln = start; ln <= end; ln++)
        {
            executable.Add(ln);
            coveredSet?.Add(ln);
        }
    }
}

// ── 第三步：比对 ─────────────────────────────────────────────────────
(int totalRelevant, int totalCovered, List<string> uncoveredDetail) = Compare(diffLines, coveredByFile, executableByFile);

double percent = totalRelevant == 0 ? 100.0 : (double)totalCovered / totalRelevant * 100;
string percentText = percent.ToString("F1", CultureInfo.InvariantCulture);
Console.WriteLine($"diff-coverage（{diffLabel}，{xmlPaths.Length} 份 XML）：");
Console.WriteLine($"  改动行 {totalRelevant}，命中 {totalCovered}（{percentText}%，阈值 {ThresholdPercent.ToString(CultureInfo.InvariantCulture)}%）");
if (skippedFiles.Count > 0)
    Console.WriteLine($"  跳过 {skippedFiles.Count} 个白名单文件（生成物/obj）");
if (uncoveredDetail.Count > 0)
{
    Console.WriteLine("  未覆盖明细：");
    foreach (string detail in uncoveredDetail) Console.WriteLine(detail);
}

if (percent < ThresholdPercent)
{
    Console.Error.WriteLine($"::error::diff 覆盖率 {percentText}% < 阈值 {ThresholdPercent.ToString(CultureInfo.InvariantCulture)}%——新增/修改的行需要测试命中（T1）");
    return 1;
}
Console.WriteLine("diff-coverage: PASS");
return 0;

// ── 比对判据（自检与正式路径共用）──
// 统一按 POSIX 分隔比较：git 输出正斜杠；coverage XML 在 Linux runner 上是
// /home/runner/work/... 正斜杠，在 Windows 上是 C:\... 反斜杠。此前单向往
// 反斜杠转换，Linux CI 上 XML 路径永不以 src\A\B.cs 结尾，改动行全部记为
// 未覆盖（假红）；改动集为空时又走上面的空集 PASS（假绿）。两处都已实测。
static (int Total, int Covered, List<string> Detail) Compare(
    Dictionary<string, HashSet<int>> diffLines,
    Dictionary<string, HashSet<int>> coveredByFile,
    Dictionary<string, HashSet<int>> executableByFile)
{
    int totalRelevant = 0, totalCovered = 0;
    var uncoveredDetail = new List<string>();
    foreach ((string file, HashSet<int> lines) in diffLines)
    {
        string normalized = file.Replace('\\', '/').TrimStart('.', '/');
        HashSet<int>? covered = FindBySuffix(coveredByFile, normalized);
        HashSet<int>? executable = FindBySuffix(executableByFile, normalized);
        int fileRelevant = 0, fileCovered = 0;
        var missed = new List<int>();
        if (executable is null)
        {
            // 该文件从未出现在任何覆盖率 XML：失真方向只能从严，全部计未覆盖。
            // 否则"新增源文件完全没有测试"会被静默放过。
            fileRelevant = lines.Count;
            missed.AddRange(lines);
        }
        else
        {
            foreach (int ln in lines)
            {
                // 签名、花括号、属性、using 等不出现在任何 range 里的行不进分母
                if (!executable.Contains(ln)) continue;
                fileRelevant++;
                if (covered is not null && covered.Contains(ln)) fileCovered++;
                else missed.Add(ln);
            }
        }
        totalRelevant += fileRelevant;
        totalCovered += fileCovered;
        if (missed.Count > 0)
        {
            uncoveredDetail.Add($"  {file}: {fileCovered}/{fileRelevant} 命中，未覆盖行 {string.Join(",", missed.Take(10))}{(missed.Count > 10 ? "…" : "")}");
        }
    }
    return (totalRelevant, totalCovered, uncoveredDetail);
}

/// <summary>遍历一份 dotnet-coverage XML 的 (文件, 是否覆盖, 起行, 止行) 区间。
/// <para><b>必须按 &lt;module&gt; 分块解析</b>：source_file 的 id 在每个 module 内独立编号
/// （实测 4~5 个 module，id 均从 0 重启，如 PalORM.Sqlite.dll 的 id=0 是 SqliteProvider.cs，
/// PalORM.Core.dll 的 id=0 却是 RegexGenerator.g.cs）。用全局 id→path 映射会被后一个 module
/// 覆盖，range 归属错乱——2026-11-09 实测 SqliteProvider.cs 的 16-17 行 covered=yes，却因
/// id=0 被同 id 的 .g.cs 覆盖而报「0/2 未覆盖」，diff 覆盖率假红（本地 75.4% / CI 0.0%）。</para>
/// <para>同一文件出现在多个 module 时取并集（任一 module 命中即算覆盖）。</para></summary>
static IEnumerable<(string Path, bool Covered, int Start, int End)> EnumerateRanges(string xml)
{
    foreach (Match mod in Regex.Matches(xml, "<module [^>]*>.*?</module>", RegexOptions.Singleline))
    {
        string block = mod.Value;
        var idToPath = new Dictionary<int, string>();
        foreach (Match sf in Regex.Matches(block, "<source_file id=\"(\\d+)\" path=\"([^\"]+)\""))
        {
            idToPath[int.Parse(sf.Groups[1].Value, CultureInfo.InvariantCulture)] = sf.Groups[2].Value;
        }
        foreach (Match rg in Regex.Matches(block,
            "<range source_id=\"(\\d+)\" start_line=\"(\\d+)\" end_line=\"(\\d+)\"[^>]*covered=\"(yes|no)\""))
        {
            if (!idToPath.TryGetValue(int.Parse(rg.Groups[1].Value, CultureInfo.InvariantCulture), out string? path))
                continue;
            yield return (path, rg.Groups[4].Value == "yes",
                int.Parse(rg.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(rg.Groups[3].Value, CultureInfo.InvariantCulture));
        }
    }
}

/// <summary>按路径后缀匹配文件（git 给相对路径，覆盖率 XML 给绝对路径；两平台分隔符不同）。</summary>
static HashSet<int>? FindBySuffix(Dictionary<string, HashSet<int>> byPath, string normalizedFile)
{
    foreach ((string path, HashSet<int> set) in byPath)
    {
        if (path.Replace('\\', '/').EndsWith("/" + normalizedFile, StringComparison.OrdinalIgnoreCase))
            return set;
    }
    return null;
}

// ── 自检夹具 ──
static int SelfCheck(double thresholdPercent)
{
    HashSet<int> changed = [10, 11, 12, 13, 14, 15, 16, 17, 18, 19];
    var diffLines = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
    {
        ["src/PalORM.Core/A.cs"] = changed,
    };
    var fullLinux = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        ["/home/runner/work/Pal.ORM/src/PalORM.Core/A.cs"] = [.. changed],
    };
    var fullWindows = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        [@"C:\agent\_work\Pal.ORM\src\PalORM.Core\A.cs"] = [.. changed],
    };
    var half = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        ["/home/runner/work/Pal.ORM/src/PalORM.Core/A.cs"] = [10, 11, 12, 13, 14],
    };
    var none = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

    // 前四项：所有改动行都可执行，保持原有语义
    var allExecutable = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        ["/home/runner/work/Pal.ORM/src/PalORM.Core/A.cs"] = [.. changed],
    };
    // 后两项：只有 10~14 可执行，15~19 模拟签名/花括号/属性行，必须被排除出分母
    var halfExecutable = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        ["/home/runner/work/Pal.ORM/src/PalORM.Core/A.cs"] = [10, 11, 12, 13, 14],
    };
    var threeOfFiveCovered = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
    {
        ["/home/runner/work/Pal.ORM/src/PalORM.Core/A.cs"] = [10, 11, 12],
    };

    var cases = new List<(string Name, int Expected, int Actual)>
    {
        ("好夹具（Linux 形态路径 10/10 命中）", 0, Judge(diffLines, fullLinux, allExecutable, thresholdPercent)),
        ("好夹具②（Windows 形态路径 10/10 命中）", 0, Judge(diffLines, fullWindows, allExecutable, thresholdPercent)),
        ("坏夹具①（5/10 命中 = 50% < 阈值）", 1, Judge(diffLines, half, allExecutable, thresholdPercent)),
        ("坏夹具②（XML 无该文件，全未覆盖）", 1, Judge(diffLines, none, allExecutable, thresholdPercent)),
        ("好夹具③（10 改动行中 5 行不可执行，可执行部分全命中）", 0,
            Judge(diffLines, fullLinux, halfExecutable, thresholdPercent)),
        ("坏夹具③（可执行部分 3/5 命中 = 60% < 阈值）", 1,
            Judge(diffLines, threeOfFiveCovered, halfExecutable, thresholdPercent)),
    };

    // 夹具④（2026-11-09）：module 内 source_file id 独立重启的解析正确性。
    // 两个 module 都以 id=0 指代各自的首个文件：按 module 分块解析时 A.cs 与 B.cs 各自命中（2/2，exit 0）；
    // 若退回全局 id→path 映射，后一个 module 覆盖前一个，A.cs 落进"文件不在 XML"分支全未覆盖（1/2，exit 1）。
    string twoModules = string.Join("\n",
        "<results><modules>",
        "<module id=\"A\" name=\"A.dll\"><functions><function id=\"1\" name=\"M1\"><ranges>",
        "<range source_id=\"0\" start_line=\"10\" end_line=\"10\" covered=\"yes\" />",
        "</ranges></function></functions>",
        "<source_files><source_file id=\"0\" path=\"/w/src/A.cs\" /></source_files></module>",
        "<module id=\"B\" name=\"B.dll\"><functions><function id=\"2\" name=\"M2\"><ranges>",
        "<range source_id=\"0\" start_line=\"10\" end_line=\"10\" covered=\"yes\" />",
        "</ranges></function></functions>",
        "<source_files><source_file id=\"0\" path=\"/w/src/B.cs\" /></source_files></module>",
        "</modules></results>");
    var twoModuleCovered = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
    var twoModuleExecutable = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
    foreach ((string path, bool covered, int start, int end) in EnumerateRanges(twoModules))
    {
        if (!twoModuleExecutable.TryGetValue(path, out var exe)) twoModuleExecutable[path] = exe = [];
        HashSet<int>? cov = null;
        if (covered && !twoModuleCovered.TryGetValue(path, out cov)) twoModuleCovered[path] = cov = [];
        for (int ln = start; ln <= end; ln++) { exe.Add(ln); cov?.Add(ln); }
    }
    var twoModuleDiff = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
    {
        ["src/A.cs"] = [10],
        ["src/B.cs"] = [10],
    };
    cases.Add(("好夹具④（module 内 id 重启：两 module 的 id=0 各自归属，2/2 命中）", 0,
        Judge(twoModuleDiff, twoModuleCovered, twoModuleExecutable, thresholdPercent)));

    bool ok = true;
    foreach ((string name, int expected, int actual) in cases)
    {
        bool behaved = expected == actual;
        ok &= behaved;
        Console.WriteLine($"  {(behaved ? "PASS" : "FAIL")} {name}：期望 exit {expected}，实际 exit {actual}");
    }
    if (ok)
    {
        Console.WriteLine("diff-coverage self-check: PASS（好夹具 exit 0 / 坏夹具如期 exit 1）");
        return 0;
    }
    Console.Error.WriteLine("::error::diff-coverage self-check: FAIL（判据行为与夹具期望不符）");
    return 1;
}

static int Judge(
    Dictionary<string, HashSet<int>> diffLines,
    Dictionary<string, HashSet<int>> coveredByFile,
    Dictionary<string, HashSet<int>> executableByFile,
    double thresholdPercent)
{
    (int total, int covered, _) = Compare(diffLines, coveredByFile, executableByFile);
    double percent = total == 0 ? 100.0 : (double)covered / total * 100;
    return percent < thresholdPercent ? 1 : 0;
}

static bool IsExcluded(string file)
    => file.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
    || file.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
    || file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
    || file.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
    || file.StartsWith("bench/", StringComparison.Ordinal)
    || file.StartsWith("test/", StringComparison.Ordinal)
    || file.StartsWith("tools/", StringComparison.Ordinal)
    || file.StartsWith("scripts/", StringComparison.Ordinal)
    || file.StartsWith("docs/", StringComparison.Ordinal)
    || file.StartsWith(".ai/", StringComparison.Ordinal);

static List<string> ListChangedFiles(string repoRoot, string diffSpec)
{
    string output = RunGit(repoRoot, $"diff --name-only {diffSpec}");
    return [.. output.Split('\n')
        .Select(static l => l.TrimEnd('\r').Trim())
        .Where(static l => l.Length > 0 && l.EndsWith(".cs", StringComparison.Ordinal))];
}

static string RunGit(string repoRoot, string arguments)
{
    var psi = new ProcessStartInfo
    {
        FileName = "git",
        Arguments = arguments,
        WorkingDirectory = repoRoot,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    using var process = Process.Start(psi)!;
    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
    process.WaitForExit(30_000);
    string output = stdoutTask.GetAwaiter().GetResult();
    string stderr = stderrTask.GetAwaiter().GetResult();
    if (process.ExitCode != 0)
    {
        Console.Error.WriteLine($"::error::git {arguments} 失败（exit {process.ExitCode}）：{stderr}");
        Environment.Exit(2);
    }
    return output;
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
