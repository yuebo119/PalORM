// doc-consistency-check.cs（自 .ai/scripts/doc-consistency-check.sh 迁移，脚本全面 C# 化轮）
// PalORM 文档一致性机械校验 D4/D10-D21。所有 checks 独立运行，单一事实来源原则。
// （2026-10-18 两轮审计后的有效编号：D4 过期计数、D10 [Test] 计数、D11 版本三方、
//  D12 文档 API 存在性、D13 G 级级别对账、D14 T 级严重度对账；D1/D2/D5/D6/D7/D9 已删除，
//  D3/D8 字样检查随 D13 取代。2026-10-26 README 精炼轮新增 D15 站内锚点可达、D16 性能倍数对账；
//  2026-12-08 方案 §3.4 新增 D20 诊断表集合/修复列/分组对账。）
// --fix：D10 三处计数自动同步（ITM-735 的 awk 精确重写语义保真——只替换含 [Test]+声明+计数的行）。
// 契约：0=全过；1=有 FAIL；--fix 模式 0=同步完成；stdout 与 .sh 版对拍兼容（含 ANSI 色码）。
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

Environment.CurrentDirectory = FindRepoRoot();
var passed = 0; var failed = 0; var skipped = 0;
const string RED = "\x1b[0;31m", GREEN = "\x1b[0;32m", YELLOW = "\x1b[0;33m", NC = "\x1b[0m";

void Fail(string msg) { Console.WriteLine($"{RED}FAIL {msg}{NC}"); failed++; }
void Pass(string msg) { Console.WriteLine($"{GREEN}PASS {msg}{NC}"); passed++; }
void Skip(string msg) { Console.WriteLine($"{YELLOW}SKIP {msg}{NC}"); skipped++; }

if (args.Length > 0 && args[0] == "--d16c-only")
{
    RunD16c();
    Console.WriteLine();
    Console.WriteLine($"通过: {passed}  失败: {failed}  跳过: {skipped}");
    return failed > 0 ? 1 : 0;
}

// ── D 组重构（2026-10-18 质量审计）──
// 原 D1/D2/D5/D6/D7/D9 六项在 v5.x 文档重构后已无对照对象：每次运行都走"跳过并 PASS"分支，
// 却计入通过数——六项死检查长期冒充有效防线。原 D3/D8 只检查文档里有指定字样（"已整改"/
// "✅"），与代码真实行为无关联，由 D13 的机器对账取代。有效编号现为 D4/D10/D11/D12/D13。

// ── D4: 所有文档不含已过期的当前计数陈述 ──
var staleRegex = new Regex(@"Core (71/71|89/89|92/92|94/94|96/96|104/104)|tests-(241|258|259|262|264|266|274|276)%2F|(241|258|259|262|264|266|274|276)/", RegexOptions.Compiled);
var staleFound = false;
foreach (var (doc, di) in new[] { ("docs", 0), ("README.md", 1) })
{
    var files = di == 0
        ? TrackedFiles("docs").Where(static f => f.EndsWith(".md", StringComparison.Ordinal))
        : (File.Exists("README.md") ? ["README.md"] : Enumerable.Empty<string>());
    foreach (var f in files)
    {
        var i = 0;
        foreach (var line in File.ReadLines(f))
        {
            i++;
            if (!staleRegex.IsMatch(line)) continue;
            if (Regex.IsMatch(line, @"基线|S1|S2|历史|阶段|迁移")) continue;
            if (line.StartsWith('|')) continue;
            if (Regex.IsMatch(line, @"\.cs:[0-9]")) continue;
            staleFound = true;
            Console.WriteLine($"  {f.Replace('\\', '/')}:{i}: {line.Trim()}");
        }
    }
}
if (!staleFound) Pass("D4 无过期当前计数陈述");
else Fail("D4 存在过期当前计数（见上）");

// ── D10: [Test] 计数声明（四个写入点）= 实测标记数（含 --fix 自动同步）──
// 写入点台账（2026-10-16 v7.37 轮补全；2026-11-04 增第 4 处）：docs/架构设计.md ×2
// （首行总验证 + 状态表行）、docs/API参考.md ×1（首行测试口径）、docs/测试体系规范.md ×1
// （§验证指针行）、bench/baselines/test-counts.json ×1（sourceMarkers 地板）。原校验只查
// 架构设计.md 的加粗行一处：API参考.md 的声明曾被 V12 探针 git checkout 连带打回（lessons
// B190）、测试体系规范.md 的声明是 533 化石值（少实测 566），两个写入点均无校验面（B103 族）。
//
// 第 4 处（2026-11-04）为什么并入本项而不是单开任务：sourceMarkers 是 tech-debt #9 与
// test-gate T11 的地板，它的精确性本来只靠人工跟随。实测 1525 时地板仍是 1070（2026-10-18
// 定值），删掉 455 个标记（29.8%）才报警——快照式常数随用例增长单调变松（B103 族同因）。
// 曾考虑把两处判据从 >= 改 !=，但那与 D10 重复：D10 已要求任何增删都显式改三处声明，
// 精确匹配只是把同一件事做第二遍并增加一步人工。故改为让地板与声明同源，由 --fix 一起
// 写回，判据保留 >=（防退化即可，增长由本项记录）。
var d10Docs = new[] { "docs/架构设计.md", "docs/API参考.md", "docs/测试体系规范.md" };
const string MarkerBaseline = "bench/baselines/test-counts.json";
if (args.Length > 0 && args[0] == "--fix")
{
    var fixCount = CountTestMarkers();
    var fixPlaces = 0;
    foreach (var doc in d10Docs)
    {
        if (!File.Exists(doc)) continue;
        var lines = File.ReadAllLines(doc);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains("[Test]") && lines[i].Contains("声明") && Regex.IsMatch(lines[i], @"[0-9]+ 项"))
            {
                lines[i] = Regex.Replace(lines[i], @"[0-9]+ 项", $"{fixCount} 项");
                fixPlaces++;
            }
        }
        File.WriteAllLines(doc, lines, new UTF8Encoding(false));
    }
    var baselineFixed = "未变";
    if (File.Exists(MarkerBaseline))
    {
        var raw = File.ReadAllText(MarkerBaseline);
        var updated = Regex.Replace(raw, @"""sourceMarkers"":\s*\d+", $"\"sourceMarkers\": {fixCount}");
        if (updated == raw)
        {
            baselineFixed = "已是实测值";
        }
        else
        {
            File.WriteAllText(MarkerBaseline, updated, new UTF8Encoding(false));
            baselineFixed = "已同步";
        }
    }
    Console.WriteLine($"D10 --fix: {fixPlaces} 处计数已同步为 {fixCount}；sourceMarkers {baselineFixed}");
    return 0;
}
var markTotal = CountTestMarkers().ToString();
var d10Bad = new List<string>();
foreach (var doc in d10Docs)
{
    if (!File.Exists(doc)) { d10Bad.Add($"{doc} 缺失"); continue; }
    foreach (Match m in Regex.Matches(File.ReadAllText(doc), @"(\d+) 项 `\[Test\]` 声明"))
        if (m.Groups[1].Value != markTotal) d10Bad.Add($"{doc} 声明 {m.Groups[1].Value}≠实测 {markTotal}");
}
// 第 4 写入点：地板与实测必须同源，否则地板相对实测变松（判据本身仍留 >=，见上方说明）。
if (!File.Exists(MarkerBaseline)) d10Bad.Add($"{MarkerBaseline} 缺失");
else
{
    var floorMatch = Regex.Match(File.ReadAllText(MarkerBaseline), @"""sourceMarkers"":\s*(\d+)");
    if (!floorMatch.Success) d10Bad.Add($"{MarkerBaseline} 缺 sourceMarkers 字段");
    else if (floorMatch.Groups[1].Value != markTotal) d10Bad.Add($"{MarkerBaseline} sourceMarkers {floorMatch.Groups[1].Value}≠实测 {markTotal}");
}
// D10 扩围（CONTRACT-4，2026-10-31）：.ai/test/prompt.md 与路线图也是计数写入点。
// 两者不得写死测试总数（曾写死 1099 / Core 612 等），必须指向 test-counts.json 真源。
// .ai 是本地知识层（gitignored，CI 检出不存在）：缺失时跳过而非报红——与上方 T 对账
// "CI 无 .ai 时自动跳过"同一口径；路线图是入库文件，缺失仍报红。
// 2026-11-02 缺陷修正：扩围当初未加豁免，CI 的 Quality Gates 自此恒红（D10 假信号）。
foreach (var doc in (string[])[".ai/test/prompt.md", "docs/测试体系路线图.md"])
{
    if (!File.Exists(doc))
    {
        if (doc.StartsWith(".ai", StringComparison.Ordinal)) continue;
        d10Bad.Add($"{doc} 缺失");
        continue;
    }
    var text = File.ReadAllText(doc);
    if (!text.Contains("test-counts.json", StringComparison.Ordinal))
        d10Bad.Add($"{doc} 未指向 test-counts.json");
    foreach (Match m in Regex.Matches(text, @"当前\s*(\d{3,})\s*(?:/|项|$)"))
        d10Bad.Add($"{doc} 写死计数 {m.Groups[1].Value}");
}
if (d10Bad.Count == 0) Pass($"D10 [Test] 计数声明一致（3 个声明文件 + sourceMarkers 地板 = 实测 {markTotal}；2 个指针文件未写死数字）");
else Fail($"D10 [Test] 计数声明漂移（{string.Join("；", d10Bad)}）——用 --fix 同步");

// ── D11: 生成物工具版本 = 包版本真源（含 OTel InstrumentationVersion）───
var propsText = File.Exists("Directory.Build.props") ? File.ReadAllText("Directory.Build.props") : "";
var pkgVersion = FirstMatch(propsText, @"<Version>([^<]+)")?.Group1?.Trim() ?? "";
var metaText = File.Exists("src/PalORM.SourceGen/GeneratedCodeMetadata.cs") ? File.ReadAllText("src/PalORM.SourceGen/GeneratedCodeMetadata.cs") : "";
var toolVersion = ResolveVersion(metaText, "ToolVersion = \"([^\"]+)", pkgVersion);
var metricsText = File.Exists("src/PalORM.Core/PalORMMetrics.cs") ? File.ReadAllText("src/PalORM.Core/PalORMMetrics.cs") : "";
var otelVersion = ResolveVersion(metricsText, "InstrumentationVersion = \"([^\"]+)", pkgVersion);
if (pkgVersion.Length == 0 || toolVersion.Length == 0 || otelVersion.Length == 0)
    Fail("D11 未找到包版本（Directory.Build.props <Version>）、生成物工具版本（GeneratedCodeMetadata.ToolVersion）或 OTel 版本（PalORMMetrics.InstrumentationVersion）");
else if (pkgVersion == toolVersion && pkgVersion == otelVersion) Pass($"D11 生成物工具版本与 OTel 版本 = 包版本（{pkgVersion}）");
else Fail($"D11 版本不一致：工具 {toolVersion} · OTel {otelVersion} · 包 {pkgVersion}（同步 GeneratedCodeMetadata.cs 与 PalORMMetrics.cs）");

// ── D12: 文档表格声明的调用式 API 必须存在于源码 ──
List<string> srcFiles = [.. TrackedFiles("src").Where(static f => f.EndsWith(".cs", StringComparison.Ordinal))];
var srcContent = new Lazy<string>(() => string.Join("\n", srcFiles.Select(File.ReadAllText)));
var declaredApis = new SortedSet<string>(StringComparer.Ordinal);
foreach (var line in File.ReadLines("docs/API参考.md"))
{
    if (!line.StartsWith('|')) continue;
    foreach (Match m in Regex.Matches(line, @"`\.(?<n>[A-Za-z_][A-Za-z0-9_]*)\("))
    {
        declaredApis.Add(m.Groups["n"].Value);
    }
}
var apiMissing = new List<string>();
foreach (var name in declaredApis)
{
    var declRegex = new Regex($@"\b(public|internal|protected)\b[^;{{}}\n]*\b{name}\s*[<(]", RegexOptions.Compiled);
    if (!srcFiles.Any(f => declRegex.IsMatch(File.ReadAllText(f)))) apiMissing.Add(name);
}
if (apiMissing.Count == 0) Pass($"D12 文档表格声明的 {declaredApis.Count} 个调用式 API 均在源码中存在");
else Fail($"D12 文档声明但源码不存在: {string.Join(' ', apiMissing)}（补实现或从 docs/API参考.md 删除该行）");

// ── D12 扩列（2026-10-29，一致性方案阶段 1）：源码有文档无 = 警告；参数个数不一致 = 红 ──
// 口径：反射读已构建的 PalORM.Core.dll 取真实公开签名（正则解析源码会被泛型逗号、默认值与
// lambda 干扰）。列 2 只告警不阻断，避免一次性引入大量待补条目让门禁长期红。
var coreDll = Path.Combine("test", "PalORM.Integration.Tests", "bin", "Debug", "net10.0", "PalORM.Core.dll");
if (!File.Exists(coreDll))
{
    Console.WriteLine($"{GREEN}PASS D12b 源码面在文档中（跳过：未找到 {coreDll}，先构建）{NC}");
    Console.WriteLine($"{GREEN}PASS D12c 签名参数个数一致（同上跳过）{NC}");
}
else
{
    var asm = System.Reflection.Assembly.LoadFrom(coreDll);
    // API-36（2026-12-05）：分层豁免——内部契约类型的方法不进用户 API 参考表格，
    // 名单与 public-api-snapshot --split 同源（internal-contract-types.txt）。
    var internalContractTypes = File.Exists("bench/baselines/public-api/internal-contract-types.txt")
        ? File.ReadAllLines("bench/baselines/public-api/internal-contract-types.txt")
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal)
        : [];
    // API-36：D12b 的显式豁免名单（object 重写/Provider 扩展点/框架回调/Obsolete 旧名）。
    var apiDocExemptions = File.Exists("bench/baselines/api-doc-exemptions.txt")
        ? File.ReadAllLines("bench/baselines/api-doc-exemptions.txt")
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal)
        : [];
    var publicMethods = asm.GetTypes()
        .Where(t => t.IsPublic && !internalContractTypes.Contains(t.FullName ?? ""))
        .SelectMany(t => t.GetMethods(
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Static))
        .Where(m => !m.IsSpecialName && !m.Name.Contains('<', StringComparison.Ordinal))
        .GroupBy(m => m.Name)
        .ToDictionary(
            g => g.Key,
            g => g.Select(m =>
                {
                    // 扩展方法的第一个参数是接收者（this），文档不把它算作调用实参
                    var parameters = m.GetParameters();
                    var receiver = m.IsStatic && m.IsDefined(
                        typeof(System.Runtime.CompilerServices.ExtensionAttribute), false) ? 1 : 0;
                    return (
                        Min: parameters.Skip(receiver).Count(p => !p.IsOptional),
                        Max: parameters.Length - receiver);
                })
                .ToList(),
            StringComparer.Ordinal);

    var undocumented = publicMethods.Keys
        .Where(n => !declaredApis.Contains(n) && !apiDocExemptions.Contains(n))
        .OrderBy(n => n, StringComparer.Ordinal)
        .ToList();
    var sample = string.Join(' ', undocumented.Take(12));
    Console.WriteLine(
        $"{GREEN}WARN D12b 源码公开方法未进文档表格 {undocumented.Count} 个（不阻断，登记待补；"
        + $"已豁免内部契约类型 {internalContractTypes.Count} 个、显式豁免 {apiDocExemptions.Count} 个）：{sample}"
        + $"{(undocumented.Count > 12 ? " ..." : "")}{NC}");

    var signatureBad = new List<string>();
    // 文档写法：`.Name(类型或占位符)`；`(...)` 表示省略，不比个数
    var docText = File.ReadAllText("docs/API参考.md");
    foreach (Match row in Regex.Matches(docText, "`\\.(?<n>[A-Za-z_][A-Za-z0-9_]*)\\((?<a>[^`]*)\\)`"))
    {
        var methodName = row.Groups["n"].Value;
        var argText = row.Groups["a"].Value.Trim();
        if (argText.Contains("...", StringComparison.Ordinal)) continue;
        if (!publicMethods.TryGetValue(methodName, out var arities)) continue;   // 列 1 已覆盖缺失
        var documented = argText.Length == 0 ? 0 : argText.Count(c => c == ',') + 1;
        // 文档写的是"调用形状"：可省略的参数也常写进去，因此按 [必填数, 总数] 区间匹配
        if (!arities.Any(r => documented >= r.Min && documented <= r.Max))
            signatureBad.Add($"{methodName}/{documented}");
    }
    if (signatureBad.Count == 0) Pass("D12c 文档签名参数个数与源码重载一致");
    else Fail($"D12c 文档签名参数个数与源码不符: {string.Join(' ', signatureBad)}（改文档或补对应重载）");
}

// ── D13: 门禁级别三方对账（文档表 ⊗ 脚本实际判定方式）──
// 2026-10-18 审计新增。实例：G10/G15/G16 在 .ai/gate/prompt.md 与 docs/编码规范.md 都标
// 「警告级」，gate-check.cs 却用 CheckZero 按阻断执行——文档说警告、代码真拦截，两边都没人核。
// 判据来源：gate-check.cs 的调用方式（CheckZero=阻断 / CheckWarn=警告），与两处文档表的级别列
// 逐项对账；文档或代码任一侧改动而未同步另一侧即 FAIL。
var gateSrc = File.Exists("scripts/gate-check.cs") ? File.ReadAllText("scripts/gate-check.cs") : "";
var scriptLevels = new Dictionary<string, string>(StringComparer.Ordinal);
foreach (Match m in Regex.Matches(gateSrc, @"Check(Zero|Warn)\(""G(\d+)"""))
{
    scriptLevels[$"G{m.Groups[2].Value}"] = m.Groups[1].Value == "Zero" ? "阻断" : "警告";
}
// 手工实现的分支检查（G31-G33）无法从调用方式推断级别，由 gate-check 的
// GATE-LEVELS 声明行登记；缺该行则这些项不参与对账（宁可少查，不可错判）。
foreach (Match m in Regex.Matches(gateSrc, @"GATE-LEVELS:([^
]+)"))
{
    foreach (Match kv in Regex.Matches(m.Groups[1].Value, @"(G\d+)=(WARN|BLOCK)"))
    {
        scriptLevels[kv.Groups[1].Value] = kv.Groups[2].Value == "WARN" ? "警告" : "阻断";
    }
}
var docLevelBad = new List<string>();
var docLevelChecked = 0;
foreach (var doc in new[] { ".ai/gate/prompt.md", "docs/编码规范.md" })
{
    if (!File.Exists(doc)) continue;
    foreach (var line in File.ReadLines(doc))
    {
        if (!line.StartsWith('|')) continue;
        var m = Regex.Match(line, @"^\|\s*(G\d+)\s*\|([^|]*)\|([^|]*)\|([^|]*)\|");
        if (!m.Success) continue;
        var id = m.Groups[1].Value;
        if (!scriptLevels.TryGetValue(id, out var actual)) continue;
        var cell = m.Groups[4].Value;
        // 文档侧级别表达：编码规范用 ✅ / ⚠️ 警告级；gate 提示词用 阻断 / 警告
        var declared = cell.Contains("警告", StringComparison.Ordinal) ? "警告"
            : cell.Contains("阻断", StringComparison.Ordinal) ? "阻断"
            : cell.Contains('✅') ? "阻断" : "";
        if (declared.Length == 0) continue;
        docLevelChecked++;
        if (declared != actual) docLevelBad.Add($"{doc} {id} 文档={declared} 脚本={actual}");
    }
}
if (docLevelBad.Count == 0)
    Pass($"D13 门禁级别三方对账一致（{docLevelChecked} 处 G 项声明与 gate-check 判定方式对齐）");
else
    Fail($"D13 门禁级别文档与脚本不一致（{string.Join("；", docLevelBad)}）——改文档级别或改脚本 CheckZero/CheckWarn");

// ── D14: T 级严重度对账（文档 T 表 ⊗ test-gate 实际判定方式）──
// 2026-10-18 第二轮审计新增。实例：T6（外部库清理）文档标阻断而脚本只 WARN，T9 文档标
// 警告而脚本 FAIL，T11 文档标阻断而脚本只 WARN——与 D13 修的 G10/G15/G16 完全同型，但
// D13 只覆盖 G 面，T 面留了同样的洞。判据来源：test-gate.cs 中 WARN/FAIL 输出行（PASS 为
// 中性不参与对账），与 test/prompt.md 的 T 表「违反后果」列逐项比对。
// 注意：本项依赖 .ai/test/prompt.md（本地知识层），CI 无 .ai 时自动跳过，仅本地生效。
var tLevelBad = new List<string>();
var tLevelChecked = 0;
if (File.Exists(".ai/test/prompt.md") && File.Exists("scripts/test-gate.cs"))
{
    var testGateSrc = File.ReadAllText("scripts/test-gate.cs");
    var scriptT = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (Match m in Regex.Matches(testGateSrc, @"(FAIL|WARN)\s{2}(T\d+)\s"))
    {
        scriptT[m.Groups[2].Value] = m.Groups[1].Value == "FAIL" ? "阻断" : "警告";
    }
    foreach (var line in File.ReadLines(".ai/test/prompt.md"))
    {
        if (!line.StartsWith('|')) continue;
        var m = Regex.Match(line, @"^\|\s*(T\d+)\s*\|.*\|\s*(阻断|警告)\s*\|\s*$");
        if (!m.Success) continue;
        var id = m.Groups[1].Value;
        if (!scriptT.TryGetValue(id, out var actual)) continue;
        tLevelChecked++;
        if (m.Groups[2].Value != actual) tLevelBad.Add($"T{id[1..]} 文档={m.Groups[2].Value} 脚本={actual}");
    }
}
// 2026-11-09（综合根治方案 GATE-4）：集合为空不等于通过——CI 无 .ai 时本项恒 0 项 PASS，
// 把"判据不适用"呈现为"对账一致"。改为：.ai 缺失 → SKIP（明确不适用）；.ai 在但解析
// 不出任何 T 条目 → FAIL（判据失明，正则失配或表格被改）。
if (tLevelChecked == 0)
{
    if (!File.Exists(".ai/test/prompt.md"))
        Skip("D14 .ai/test/prompt.md 缺失（CI 无 .ai 知识层），T 级对账不适用");
    else
        Fail("D14 .ai/test/prompt.md 存在但未解析出任何 T 条目声明——判据失明（表格被改或正则失配）");
}
else if (tLevelBad.Count == 0)
    Pass($"D14 T 级严重度对账一致（{tLevelChecked} 处 T 项声明与 test-gate 判定方式对齐）");
else
    Fail($"D14 T 级严重度文档与脚本不一致（{string.Join("；", tLevelBad)}）——改文档级别或改脚本 FAIL/WARN");

// ── D15: README/README.en.md 站内锚点可达（2026-10-26 新增）──
// 动因：README 重排后 4 处锚点静默失效（`#-数据库兼容性` 等 emoji 前缀未跟随标题生成规则），
// 徽章与目录链接点了不动。GitHub 的 slug 规则：小写、去 emoji 与标点、空格转 -。
// 判据=解析文档内全部 `](#xxx)`，逐个比对本文档标题 slug 集合；外部链接不在本检查范围。
var anchorBad = new List<string>();
var anchorChecked = 0;
foreach (var doc in new[] { "README.md", "README.en.md" })
{
    if (!File.Exists(doc)) continue;
    var docLines = File.ReadAllLines(doc);
    var slugs = new HashSet<string>(StringComparer.Ordinal);
    foreach (var line in docLines)
    {
        var hm = Regex.Match(line, @"^#{1,6}\s+(.*)$");
        if (!hm.Success) continue;
        var sb = new StringBuilder();
        foreach (var ch in hm.Groups[1].Value.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ') sb.Append('-');
        }
        slugs.Add(sb.ToString());
    }
    var lineNo = 0;
    foreach (var line in docLines)
    {
        lineNo++;
        foreach (Match m in Regex.Matches(line, @"\]\(#([^)]+)\)"))
        {
            anchorChecked++;
            if (!slugs.Contains(m.Groups[1].Value))
                anchorBad.Add($"{doc}:{lineNo} #{m.Groups[1].Value}");
        }
    }
}
if (anchorBad.Count == 0)
    Pass($"D15 站内锚点全部可达（{anchorChecked} 个）");
else
    Fail($"D15 站内锚点失效（{string.Join("；", anchorBad)}）——按标题 slug 修正（去 emoji、空格转 -）");

// ── D16: README 性能表二与模板对账（2026-11-02 改版）──
// 提取 MathJax 着色倍数：`$\color{#65a30d}{0.71}$`。2026-11-02 用户定标：去掉 emoji 与方括号，
// 倍数改用字体颜色表达档位（GitHub 会剥离 span/font 的样式，MathJax 的 \color 实测可渲染）。
// 基准格写纯 `1.00`，不参与提取；两侧计数比较，防单边修改。
List<string> ExtractBracketRatios(string text)
{
    var result = new List<string>();
    foreach (Match m in Regex.Matches(text, @"\\color\{#[0-9a-fA-F]{6}\}\{(\d+(?:\.\d{2}))\}"))
    {
        result.Add(m.Groups[1].Value);
    }

    return result;
}
// 动因：性能章曾长期手抄生成报告的表格，两处并存必然漂移。2026-11-02 起 README 性能表
// 改为「表二」形态（按方言分表、9 组倍数），旧 fivearm 报告只有 PalORM 视角的加粗倍数，
// 覆盖不了全部组，故数据源改为 docs/README性能表模板.md（同一批数据的入库快照）。
// 判据：README 性能章的方括号倍数（[🟩0.71] / **[🟥2.10]** / [1.00]）与模板正文逐值对账，
// 双向比较计数，防单边修改。
var perfBad = new List<string>();
var perfChecked = 0;
const string perfTemplatePath = "docs/README性能表模板.md";
if (!File.Exists(perfTemplatePath))
{
    Console.WriteLine($"  D16 跳过：未找到 {perfTemplatePath}");
}
else
{
    var templateText = File.ReadAllText(perfTemplatePath);
    var templateStart = templateText.IndexOf("## 📊", StringComparison.Ordinal);
    templateText = templateStart >= 0 ? templateText[templateStart..] : templateText;
    var readmeLines = File.ReadAllLines("README.md");
    var perfStart = Array.FindIndex(readmeLines, l => l.StartsWith("## 📊", StringComparison.Ordinal));
    // 边界取下一个二级标题而非固定章节名：2026-10-28 README 把「安装」并入「快速开始」后，
    // 原「找 ## 📦」的写法让 perfEnd=-1、循环零次执行，D16 从 195 项变成 0 项仍 PASS（门禁静默空转）。
    var perfEnd = perfStart >= 0 ? Array.FindIndex(readmeLines, perfStart + 1, l => l.StartsWith("## ", StringComparison.Ordinal)) : -1;
    if (perfStart >= 0 && perfEnd > perfStart)
    {
        var section = string.Join("\n", readmeLines[perfStart..perfEnd]);
        var readmeMult = ExtractBracketRatios(section);
        var templateMult = ExtractBracketRatios(templateText);
        perfChecked = readmeMult.Count;
        var readmeCounts = readmeMult.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var templateCounts = templateMult.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        foreach (var kv in readmeCounts)
        {
            templateCounts.TryGetValue(kv.Key, out var n);
            if (n < kv.Value)
                perfBad.Add($"README 多出 {kv.Key}（README {kv.Value} 次 / 模板 {n} 次）");
        }
        foreach (var kv in templateCounts)
        {
            readmeCounts.TryGetValue(kv.Key, out var n);
            if (n < kv.Value)
                perfBad.Add($"README 缺少 {kv.Key}（模板 {kv.Value} 次 / README {n} 次）");
        }

        // 总览表（组 | 胜场 | 时延中位比 | 内存中位比）是纯数字，不在 \color 提取范围内。
        // 2026-11-23 实测：模板总览停在旧批次（PalORM 22/87）而 README 已是新批（32/87），
        // 倍数分布恰好一致，D16 全绿——总览行必须单独对账，否则「只改版本号不改表格」漏检。
        // 判据：第 1 列命中组名白名单、第 2 列是纯整数（档位 2,000 含逗号自动排除）。
        var overviewGroups = new HashSet<string>(StringComparer.Ordinal)
        { "ADO", "PalORM", "Dapper.AOT", "RepoDb", "EF Core", "Dapper", "FreeSql", "linq2db", "SqlSugar" };
        List<string> OverviewRows(string text)
        {
            var rows = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string[] cells = line.Split('|');
                if (cells.Length < 3) continue;
                if (!overviewGroups.Contains(cells[1].Trim())) continue;
                if (!int.TryParse(cells[2].Trim(), out _)) continue;
                rows.Add(line.Replace(" ", ""));
            }
            return rows;
        }
        var readmeOverview = OverviewRows(section);
        var templateOverview = OverviewRows(templateText);
        foreach (string row in readmeOverview)
            if (!templateOverview.Contains(row))
                perfBad.Add($"总览行模板缺失或不一致：{row}");
        foreach (string row in templateOverview)
            if (!readmeOverview.Contains(row))
                perfBad.Add($"总览行 README 缺失或不一致：{row}");
    }
    if (perfBad.Count == 0 && perfChecked == 0)
        Fail("D16 性能章未解析到任何方括号倍数——0 项核对等于门禁失效，先查章节边界是否失配");
    else if (perfBad.Count == 0)
        Pass($"D16 README 性能表二与 {perfTemplatePath} 逐值一致（{perfChecked} 个倍数）");
    else
        Fail($"D16 README 性能表二与模板不一致（{string.Join("；", perfBad.Take(8))}）——按模板重生成或同步模板");
}

// ── D16b: README 胜场数与 crossbench 批次实测对账（2026-11-09 新增）──
// 动因：README.en 的「胜场 51/87」与中文「22/87」同批 87 格必有一错（实测 22），
// 且 RepoDb/Dapper/FreeSql/linq2db/SqlSugar 各行与离群值整体漂移——手写数字无机械校验。
// 判据：取 bench/crossbench/results/ 下最新已纳管批次 JSON（git ls-files；未跟踪的本地跑测
// 不参与 README 对账，避免本地污染批或临时批改变提交门禁），按 (方言, 操作, 档) 聚合两遍
// 反序平均，每格取 MedianNs 最低者为胜者，统计各组胜场，与两份 README 的「胜场 /87」行逐组对账。
// 未跑横评（无批次文件）时跳过，不判红。
var crossbenchDir = "bench/crossbench/results";
var winBad = new List<string>();
var winChecked = 0;
string? latestBatch = null;
if (Directory.Exists(crossbenchDir))
{
    var gitPsi = new System.Diagnostics.ProcessStartInfo("git")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    gitPsi.ArgumentList.Add("ls-files");
    gitPsi.ArgumentList.Add("--");
    gitPsi.ArgumentList.Add($"{crossbenchDir}/crossbench-*.json");
    using var gitProc = System.Diagnostics.Process.Start(gitPsi);
    if (gitProc is not null)
    {
        Task<string> gitErrDrain = gitProc.StandardError.ReadToEndAsync();
        string gitOut = gitProc.StandardOutput.ReadToEnd();
        _ = gitErrDrain.GetAwaiter().GetResult();
        gitProc.WaitForExit();
        if (gitProc.ExitCode == 0)
        {
            latestBatch = gitOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(f => f.Replace('/', Path.DirectorySeparatorChar))
                .Where(File.Exists)
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .FirstOrDefault();
        }
    }
    latestBatch ??= Directory.GetFiles(crossbenchDir, "crossbench-*.json")
        .OrderByDescending(f => f, StringComparer.Ordinal)
        .FirstOrDefault();
}
if (latestBatch is null)
{
    Console.WriteLine($"  D16b 跳过：未找到 {crossbenchDir}/crossbench-*.json");
}
else
{
    var nameMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ADO_NET"] = "ADO", ["PalORM"] = "PalORM", ["DapperAot"] = "Dapper.AOT",
        ["EfCore"] = "EF Core", ["Dapper"] = "Dapper", ["RepoDb"] = "RepoDb",
        ["SqlSugar"] = "SqlSugar", ["FreeSql"] = "FreeSql", ["Linq2Db"] = "linq2db",
    };
    var sums = new Dictionary<string, (double Sum, int Count)>(StringComparer.Ordinal);
    using (var doc = JsonDocument.Parse(File.ReadAllText(latestBatch)))
    {
        // 批次两种形态（2026-12-07 起）：新信封 { "meta":.., "measurements":[..] } 与旧裸数组
        JsonElement batchItems;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            batchItems = doc.RootElement;
        }
        else if (doc.RootElement.TryGetProperty("measurements", out JsonElement inner))
        {
            batchItems = inner;
        }
        else
        {
            batchItems = default;
        }

        foreach (var e in batchItems.EnumerateArray())
        {
            string key = string.Concat(e.GetProperty("Dialect").GetString(), "|",
                e.GetProperty("Operation").GetString(), "|", e.GetProperty("Rows").GetInt32(), "|",
                e.GetProperty("Implementation").GetString());
            double ns = e.GetProperty("MedianNs").GetDouble();
            sums[key] = sums.TryGetValue(key, out var s) ? (s.Sum + ns, s.Count + 1) : (ns, 1);
        }
    }
    var best = new Dictionary<string, (double Ns, string Impl)>(StringComparer.Ordinal);
    foreach (var kv in sums)
    {
        string[] parts = kv.Key.Split('|');
        string cell = string.Concat(parts[0], "|", parts[1], "|", parts[2]);
        double avg = kv.Value.Sum / kv.Value.Count;
        if (!best.TryGetValue(cell, out var b) || avg < b.Ns) best[cell] = (avg, parts[3]);
    }
    var wins = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var kv in best)
    {
        string impl = kv.Value.Impl;
        wins[impl] = wins.TryGetValue(impl, out var n) ? n + 1 : 1;
    }
    var readmeWins = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (string file in new[] { "README.md", "README.en.md" })
    {
        if (!File.Exists(file)) continue;
        // 两种声明形态都要核（2026-12-09 补）：表格行 `| PalORM | 29 |` 与概述列表
        // `- **PalORM**：胜场 29/87`（中文）/ `- **PalORM**: wins 29/87`（英文）。
        // 此前只解析表格行，英文版列表里的旧值（30/87）长期未被发现。
        foreach (string line in File.ReadLines(file))
        {
            string group;
            int w;
            if (line.StartsWith('|'))
            {
                string[] cells = line.Split('|');
                if (cells.Length < 3) continue;
                group = cells[1].Trim();
                if (!nameMap.ContainsValue(group)) continue;
                if (!int.TryParse(cells[2].Trim(), out w)) continue;
            }
            else
            {
                Match m = Regex.Match(line, @"^- \*\*(?<g>[^*]{1,32})\*\*(?:：胜场|:\s*wins)\s*(?<w>\d+)/87");
                if (!m.Success) continue;
                group = m.Groups["g"].Value.Trim();
                if (!nameMap.ContainsValue(group)) continue;
                w = int.Parse(m.Groups["w"].Value);
            }
            string key = file + "|" + group;
            if (readmeWins.TryGetValue(key, out var prev) && prev != w)
                winBad.Add($"{file} 组 {group} 胜场行出现两个值 {prev}/{w}");
            readmeWins[key] = w;
        }
    }
    foreach (var kv in readmeWins)
    {
        string[] p = kv.Key.Split('|');
        string impl = nameMap.FirstOrDefault(x => x.Value == p[1]).Key ?? p[1];
        int actual = wins.TryGetValue(impl, out var n) ? n : 0;
        if (kv.Value != actual)
            winBad.Add($"{p[0]} {p[1]} 声明 {kv.Value}/87 ≠ 实测 {actual}/87（批次 {Path.GetFileName(latestBatch)}）");
        winChecked++;
    }
    if (winBad.Count == 0 && winChecked == 0)
        Fail("D16b 未解析到任何胜场行——0 项核对等于门禁失效");
    else if (winBad.Count == 0)
        Pass($"D16b README 胜场与 crossbench 批次实测一致（{winChecked} 组 / {best.Count} 格，{Path.GetFileName(latestBatch)}）");
    else
        Fail($"D16b README 胜场与实测不一致（{string.Join("；", winBad.Take(8))}）");
}

RunD16c();

void RunD16c()
{
    // ── D16c: README 调用形态表与 PerfHub 完整批对账（2026-11-23 新增）──
    // 动因：该表两次漂移——72ba7b7 把 per-op 列混用横评批（横评无 GetByKeySession/Pooled* 等形态项），
    // 内存列整列抄成时延值（SQLite BulkInsert 写 2623KB，实测分配 1758KB，2623.2 正是其 µs 时延）。
    // 该表此前无任何门禁：D16 只比 \color 倍数，D16b 只比胜场行。
    // 判据：取 results 下条目数 > 400 的最新完整批，组 PalORM / Rows 2000；README 段内 6 行逐列首个
    // 「时延 / 内存」对与实测相对误差 ≤ 10%（容差覆盖单位换算与一位小数舍入，可抓本次三类错：单位错
    // 49%、混批 19%~65%）。
    var shapeBad = new List<string>();
    var shapeChecked = 0;
    const string shapeMarker = "### 调用形态对照";
    var perfhubDir = "bench/perfhub/results";
    // 取最近 3 个完整批而非最新一批（2026-12-09）：单批的 MySQL/PG 往返与池化分配摆动可达
    // +186%（PooledInsert 内存 14.5/17.9/41.4KB），README 跟着最新批走就变成「每跑一批改一次 README」。
    // 3 批中位与结果库门禁的窗口口径同源，读数稳定且仍反映当前状态。
    var shapeBatches = new List<string>();
    int trackedShapeFileCount = 0;
    if (Directory.Exists(perfhubDir))
    {
        // G04：只读取已纳管历史批次；每批必须先满足三方言 × 9 操作 × 两指标的完整矩阵，
        // 不能仅按条目数阈值挑选，也不能让未跟踪本地文件改变门禁结果。
        string[] trackedShapeFiles = [.. TrackedFiles(perfhubDir)
            .Where(static f => f.StartsWith("bench/perfhub/results/history-", StringComparison.Ordinal)
                && f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static f => f, StringComparer.Ordinal)];
        trackedShapeFileCount = trackedShapeFiles.Length;
        foreach (string f in trackedShapeFiles)
        {
            if (IsCompleteShapeBatch(f))
            {
                shapeBatches.Add(f);
                if (shapeBatches.Count >= 3) break;
            }
        }
    }
    var readmeText = File.ReadAllText("README.md");
    int shapeStart = readmeText.IndexOf(shapeMarker, StringComparison.Ordinal);
    if (shapeBatches.Count == 0 && trackedShapeFileCount > 0)
        Fail($"D16c 已纳管 PerfHub 历史批中没有完整矩阵（{trackedShapeFileCount} 个文件；要求三方言 × 9 操作 × 时延/内存且无重复键）");
    else if (shapeBatches.Count == 0)
        Console.WriteLine($"  D16c 跳过：{perfhubDir} 下无完整批");
    else if (shapeStart < 0)
        Console.WriteLine("  D16c 跳过：README 未找到调用形态段落");
    else
    {
        int shapeEnd = readmeText.IndexOf("\n### ", shapeStart + shapeMarker.Length, StringComparison.Ordinal);
        string shapeSection = shapeEnd > 0 ? readmeText[shapeStart..shapeEnd] : readmeText[shapeStart..];
        var shapeSamples = new Dictionary<string, List<(double Us, double Kb)>>(StringComparer.Ordinal);
        foreach (string batchFile in shapeBatches)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(batchFile));
            foreach (JsonElement e in doc.RootElement.GetProperty("Measurements").EnumerateArray())
            {
                if (e.GetProperty("Implementation").GetString() != "PalORM") continue;
                if (e.GetProperty("Rows").GetInt32() != 2000) continue;
                string op = e.GetProperty("Operation").GetString() ?? "";
                if (op is not ("GetByKey" or "GetByKeySession" or "PooledGetByKey" or "Insert" or "PooledInsert"
                    or "Update" or "PooledUpdate" or "BulkInsert" or "PooledBulkInsert")) continue;
                // 读表三列按「每键」折算：单会话 32 键循环与池化租还都是 32 次操作的总量。
                double div = op.Contains("Session") || op == "PooledGetByKey" ? 32d : 1d;
                string sampleKey = (e.GetProperty("Dialect").GetString() ?? "") + "|" + op;
                if (!shapeSamples.TryGetValue(sampleKey, out List<(double Us, double Kb)>? list))
                {
                    list = [];
                    shapeSamples[sampleKey] = list;
                }

                list.Add((e.GetProperty("MedianNs").GetDouble() / 1000d / div,
                    e.GetProperty("AllocatedBytesPerOp").GetDouble() / 1024d / div));
            }
        }

        var shapeActual = new Dictionary<string, (double Us, double Kb)>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<(double Us, double Kb)>> entry in shapeSamples)
        {
            double[] us = [.. entry.Value.Select(x => x.Us).Order()];
            double[] kb = [.. entry.Value.Select(x => x.Kb).Order()];
            shapeActual[entry.Key] = (us[us.Length / 2], kb[kb.Length / 2]);
        }

        string[] readOps = ["GetByKey", "GetByKeySession", "PooledGetByKey"];
        string[] writeOps = ["Insert", "PooledInsert", "Update", "PooledUpdate", "BulkInsert", "PooledBulkInsert"];
        var rowRegex = new Regex(@"^\|\s*(SQLite|MySQL|PostgreSQL)\s*\|(.+)$", RegexOptions.Multiline);
        var cellRegex = new Regex(@"(\d+(?:\.\d+)?)\s*(µs|ms)\s*/\s*(\d+(?:\.\d+)?)\s*(KB|MB)");
        foreach (Match row in rowRegex.Matches(shapeSection))
        {
            string dialect = row.Groups[1].Value;
            MatchCollection cells = cellRegex.Matches(row.Groups[2].Value);
            string[]? ops = cells.Count == 3 ? readOps : cells.Count == 6 ? writeOps : null;
            if (ops is null)
            {
                shapeBad.Add($"{dialect} 行列数 {cells.Count} 无法映射（应为 3 或 6）");
                continue;
            }
            for (int i = 0; i < cells.Count; i++)
            {
                if (!shapeActual.TryGetValue(dialect + "|" + ops[i], out var exp))
                {
                    shapeBad.Add($"{dialect} {ops[i]} 缺少完整批实测数据");
                    continue;
                }
                double gotUs = double.Parse(cells[i].Groups[1].Value, CultureInfo.InvariantCulture)
                    * (cells[i].Groups[2].Value == "ms" ? 1000d : 1d);
                double gotKb = double.Parse(cells[i].Groups[3].Value, CultureInfo.InvariantCulture)
                    * (cells[i].Groups[4].Value == "MB" ? 1024d : 1d);
                shapeChecked += 2;
                // 容差分档（2026-12-09）：时延 25%、内存 200%。原实现两面都 10%，但三批实测的批间
                // 摆动远超它——MySQL GetByKey 时延 193/233/301µs（+56%）、PooledInsert 内存
                // 14.5/17.9/41.4KB（+186%）。10% 的结果是每跑一批完整批都红，把「改 README 迁就门禁」
                // 变成固定动作，属奖励黑客形态。分档后仍能抓本门禁立项时的两类错：时延单位错
                // （µs↔ms 1000 倍）与内存数量级错（KB↔MB 1024 倍）；放掉的是 10~25% 的混批。
                if (Math.Abs(gotUs - exp.Us) / exp.Us > 0.25)
                    shapeBad.Add($"{dialect} {ops[i]} 时延 {gotUs:0.###}µs ≠ 实测 {exp.Us:0.###}µs");
                if (Math.Abs(gotKb - exp.Kb) / exp.Kb > 2.0)
                    shapeBad.Add($"{dialect} {ops[i]} 内存 {gotKb:0.###}KB ≠ 实测 {exp.Kb:0.###}KB");
            }
        }
        if (shapeBad.Count == 0 && shapeChecked != 54)
            Fail($"D16c 调用形态段核对数 {shapeChecked}，期望 54（三方言 × 9 操作 × 时延/内存）——缺键或表格形态不完整");
        else if (shapeBad.Count == 0)
            Pass($"D16c README 调用形态表与 PerfHub 完整批一致（{shapeChecked} 个数值，{shapeBatches.Count} 批中位：{string.Join(" / ", shapeBatches.Select(Path.GetFileName))}）");
        else
            Fail($"D16c README 调用形态表与 PerfHub 实测不一致（{string.Join("；", shapeBad.Take(6))}）——按最近 {shapeBatches.Count} 批中位复算");
    }
}

static bool IsCompleteShapeBatch(string file)
{
    try
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
        if (!doc.RootElement.TryGetProperty("Measurements", out JsonElement measurements)
            || measurements.ValueKind != JsonValueKind.Array)
            return false;
        string[] dialects = ["SQLite", "MySQL", "PostgreSQL"];
        string[] operations =
        [
            "GetByKey", "GetByKeySession", "PooledGetByKey", "Insert", "PooledInsert",
            "Update", "PooledUpdate", "BulkInsert", "PooledBulkInsert"
        ];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement e in measurements.EnumerateArray())
        {
            if (!e.TryGetProperty("Implementation", out JsonElement impl)
                || impl.GetString() != "PalORM"
                || !e.TryGetProperty("Rows", out JsonElement rows)
                || rows.GetInt32() != 2000)
                continue;
            string op = e.TryGetProperty("Operation", out JsonElement opElement) ? opElement.GetString() ?? "" : "";
            string dialect = e.TryGetProperty("Dialect", out JsonElement dialectElement) ? dialectElement.GetString() ?? "" : "";
            if (!dialects.Contains(dialect, StringComparer.Ordinal) || !operations.Contains(op, StringComparer.Ordinal))
                continue;
            if (!e.TryGetProperty("MedianNs", out JsonElement median)
                || median.ValueKind != JsonValueKind.Number || median.GetDouble() <= 0
                || !e.TryGetProperty("AllocatedBytesPerOp", out JsonElement allocated)
                || allocated.ValueKind != JsonValueKind.Number || allocated.GetDouble() < 0)
                return false;
            if (!seen.Add(dialect + "|" + op))
                return false;
        }
        return seen.Count == dialects.Length * operations.Length;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
        or InvalidOperationException or FormatException)
    {
        return false;
    }
}

// ── D17: 诊断计数声明 = SourceGen 实际描述符（2026-10-31 新增）──
// 动因：README 长期写 45 条（42+3），实际已有 46 条（43+3）；计数是手写的，必然漂移。
// 判据：从 PalORMAnalyzer.cs 提取分析器 ID、从其余 SourceGen 文件提取生成器 ID，
// 与 README 中文/英文声明逐项对账。
var analyzerIds = new HashSet<string>(StringComparer.Ordinal);
var generatorIds = new HashSet<string>(StringComparer.Ordinal);
if (Directory.Exists("src/PalORM.SourceGen"))
{
    foreach (var file in TrackedFiles("src/PalORM.SourceGen").Where(static f => f.EndsWith(".cs", StringComparison.Ordinal)))
    {
        foreach (var id in ExtractSourceDiagnosticIds(File.ReadAllText(file)))
        {
            if (Path.GetFileName(file) == "PalORMAnalyzer.cs") analyzerIds.Add(id);
            else generatorIds.Add(id);
        }
    }
}
// 判别力自检：行注释与块注释里的 ID 都不计入（与 DiagnosticCoverageTests 同口径）。
var d17Probe = new HashSet<string>(
    ExtractSourceDiagnosticIds(
        "// \"PALORM999\"\n/* \"PALORM998\" */\nnew(\"PALORM001\")"), StringComparer.Ordinal);
if (d17Probe.Count != 1 || !d17Probe.Contains("PALORM001"))
{
    Fail("D17 自检失败：注释中的诊断 ID 被计入源码集合（应只认代码里的字符串字面量）");
}
var diagnosticTotal = analyzerIds.Count + generatorIds.Count;
var d17Bad = new List<string>();
var readmeZh = File.Exists("README.md") ? File.ReadAllText("README.md") : "";
var readmeEn = File.Exists("README.en.md") ? File.ReadAllText("README.en.md") : "";
if (!readmeZh.Contains($"{diagnosticTotal} 条", StringComparison.Ordinal))
    d17Bad.Add($"README.md 未声明 {diagnosticTotal} 条");
if (!readmeZh.Contains($"{analyzerIds.Count} 分析器 + {generatorIds.Count} 生成器", StringComparison.Ordinal))
    d17Bad.Add($"README.md 未声明 {analyzerIds.Count} 分析器 + {generatorIds.Count} 生成器");
if (!readmeEn.Contains($"{diagnosticTotal} Roslyn diagnostics", StringComparison.Ordinal))
    d17Bad.Add($"README.en.md 未声明 {diagnosticTotal} Roslyn diagnostics");
// 2026-12-08 扩面：badge 与英文对比表是同一事实的另两处副本，此前不在检查范围，
// 曾实测出现 badge 写 49、英文表写 52（49+3）而同文件正文已是 54（49+5）。
var badgeCount = new Regex(@"diagnostics-(\d+)_rules");
foreach (var (docName, docText) in new[] { ("README.md", readmeZh), ("README.en.md", readmeEn) })
{
    var badgeMatch = badgeCount.Match(docText);
    if (badgeMatch.Success && badgeMatch.Groups[1].Value != diagnosticTotal.ToString(CultureInfo.InvariantCulture))
        d17Bad.Add($"{docName} badge 写 {badgeMatch.Groups[1].Value} rules，实际 {diagnosticTotal}");
}
if (!readmeEn.Contains($"{diagnosticTotal} rules ({analyzerIds.Count} analyzers + {generatorIds.Count} generators)", StringComparison.Ordinal))
    d17Bad.Add($"README.en.md 对比表未声明 {diagnosticTotal} rules ({analyzerIds.Count} analyzers + {generatorIds.Count} generators)");
if (d17Bad.Count == 0)
{
    Pass($"D17 诊断计数声明一致（{diagnosticTotal} = {analyzerIds.Count} 分析器 + {generatorIds.Count} 生成器）");
}
else
{
    Fail($"D17 诊断计数漂移（{string.Join("；", d17Bad)}）——改 README 中文/英文或补源生成器描述符");
}

// ── D18: 文档无控制字符（API-34，2026-12-05）──
// docs/API参考.md 曾含 1 个 NUL 字节（file 报 data，Read/Edit 工具无法处理整文件）。
// 判据：docs/**/*.md 与 README*.md 不含除 \t \n \r 外的 C0 控制字符与 DEL。
var d18Bad = new List<string>();
IEnumerable<string> d18Files = TrackedFiles("docs").Where(static f => f.EndsWith(".md", StringComparison.Ordinal));
d18Files = d18Files.Concat(TrackedFiles(".").Where(static f => f.Count(static c => c == '/') == 0
    && f.StartsWith("README", StringComparison.Ordinal) && f.EndsWith(".md", StringComparison.Ordinal)));
foreach (var file in d18Files)
{
    byte[] bytes = File.ReadAllBytes(file);
    for (int i = 0; i < bytes.Length; i++)
    {
        byte b = bytes[i];
        if ((b < 0x20 && b != (byte)'\t' && b != (byte)'\n' && b != (byte)'\r') || b == 0x7F)
        {
            d18Bad.Add($"{file}@{i}: 0x{b:X2}");
            break;
        }
    }
}
if (d18Bad.Count == 0) Pass("D18 文档无控制字符");
else Fail($"D18 文档含控制字符（{string.Join("；", d18Bad.Take(5))}）");

// ── D19: README 版本声明 = 包版本真源（2026-12-07：人工核对变机械）──
// 两处声明：版本行（PalORM / Dapper / Dapper.AOT / EF Core / RepoDb）与 AOT 选型表行
// （PalORM / Dapper.AOT / RepoDb / EF Core / FreeSql）。期望值来源：Directory.Build.props
// <Version> 与 bench/thirdparty-packages.props 的对比库清单（构建时动态注入的同一真源）。
// 任一处漂移即红——升级依赖时 README 必须在同一提交内同步（与横评批次 meta.packages 同源）。
static string? D19ComparePackageVersion(string packageId)
{
    const string manifest = "bench/thirdparty-packages.props";
    if (!File.Exists(manifest)) return null;
    string text = File.ReadAllText(manifest);
    var m = Regex.Match(text, $@"<PalORMThirdPartyPackage\s+Include=""{Regex.Escape(packageId)}""\s+Version=""([^""]+)""");
    return m.Success ? m.Groups[1].Value : null;
}

var d19Readme = File.Exists("README.md") ? File.ReadAllText("README.md") : "";
if (d19Readme.Length == 0)
{
    Fail("D19 README.md 不存在");
}
else
{
    var d19Bad = new List<string>();
    var d19Declared = Regex.Match(d19Readme,
        @"版本（\d{4}-\d{2}-\d{2} 核对）：PalORM ([\d.]+) · Dapper ([\d.]+) \+ Dapper\.AOT ([\d.]+) · EF Core ([\d.]+) · RepoDb ([\d.]+)");
    if (!d19Declared.Success)
    {
        d19Bad.Add("未找到版本声明行（格式应为「版本（YYYY-MM-DD 核对）：PalORM x · Dapper y + Dapper.AOT z · EF Core w · RepoDb v」）");
    }
    else
    {
        (string Name, string Declared, string? Actual)[] d19Expectations =
        [
            ("PalORM", d19Declared.Groups[1].Value, pkgVersion),
            ("Dapper", d19Declared.Groups[2].Value, D19ComparePackageVersion("Dapper")),
            ("Dapper.AOT", d19Declared.Groups[3].Value, D19ComparePackageVersion("Dapper.AOT")),
            ("EF Core", d19Declared.Groups[4].Value, D19ComparePackageVersion("Microsoft.EntityFrameworkCore.Sqlite")),
            ("RepoDb", d19Declared.Groups[5].Value, D19ComparePackageVersion("RepoDb")),
        ];
        foreach ((string name, string declaredVersion, string? actual) in d19Expectations)
        {
            if (actual is null) d19Bad.Add($"{name} 未在对比库清单找到条目（README 声明 {declaredVersion}）");
            else if (actual != declaredVersion) d19Bad.Add($"{name} README {declaredVersion} ≠ 实际 {actual}");
        }
    }

    var d19AotRow = Regex.Match(d19Readme,
        @"\|\s*选型维度\s*\|\s*PalORM ([\d.]+)\s*\|\s*Dapper\.AOT ([\d.]+)\s*\|\s*RepoDb ([\d.]+)\s*\|\s*EF Core ([\d.]+)\s*\|\s*FreeSql ([\d.]+)");
    if (!d19AotRow.Success)
    {
        d19Bad.Add("未找到 AOT 选型表版本行");
    }
    else
    {
        (string Name, string Declared, string? Actual)[] d19AotExpectations =
        [
            ("PalORM", d19AotRow.Groups[1].Value, pkgVersion),
            ("Dapper.AOT", d19AotRow.Groups[2].Value, D19ComparePackageVersion("Dapper.AOT")),
            ("RepoDb", d19AotRow.Groups[3].Value, D19ComparePackageVersion("RepoDb")),
            ("EF Core", d19AotRow.Groups[4].Value, D19ComparePackageVersion("Microsoft.EntityFrameworkCore.Sqlite")),
            ("FreeSql", d19AotRow.Groups[5].Value, D19ComparePackageVersion("FreeSql")),
        ];
        foreach ((string name, string declaredVersion, string? actual) in d19AotExpectations)
        {
            if (actual is not null && actual != declaredVersion)
            {
                d19Bad.Add($"AOT 表 {name} README {declaredVersion} ≠ 实际 {actual}");
            }
        }
    }

    if (d19Bad.Count == 0) Pass("D19 README 版本声明与包版本真源一致（2 处声明 × 5 包）");
    else Fail($"D19 README 版本声明漂移：{string.Join("；", d19Bad)}（升级依赖时同一提交内同步 README）");
}

// ── D20: 诊断表可操作性（方案 §3.4，2026-12-08）──
// 四项必选：ID 集合一致（含区间展开）、修复列可执行、分组覆盖、每 ID 单组；
// 可选计数声明对账。四种坏输入必须报红：缺一个 ID、多一个 ID、空修复列、未分组 ID。
// 解析范围限定在「### 编译时验证」到下一个 ### 标题之间，正文的历史提及不进入集合。
var d20Problems = new List<string>();
var d20Rows = new List<(string Id, string Fix, string Group)>();
const string d20DocPath = "docs/API参考.md";
string[] d20GroupNames = ["实体建模", "列映射", "查询调用", "SQL 资产", "生成器契约"];
var d20SourceIds = new HashSet<string>(analyzerIds, StringComparer.Ordinal);
d20SourceIds.UnionWith(generatorIds);
var declaredGroupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
if (!File.Exists(d20DocPath))
{
    d20Problems.Add($"{d20DocPath} 不存在");
}
else
{
    string d20Doc = File.ReadAllText(d20DocPath);
    int d20Start = d20Doc.IndexOf("### 编译时验证", StringComparison.Ordinal);
    if (d20Start < 0)
    {
        d20Problems.Add("未找到「### 编译时验证」诊断表节");
    }
    else
    {
        int d20End = d20Doc.IndexOf("\n### ", d20Start + 1, StringComparison.Ordinal);
        string d20Section = d20End > 0 ? d20Doc[d20Start..d20End] : d20Doc[d20Start..];
        string currentGroup = "";
        var seenGroupHeadings = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawLine in d20Section.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("#### ", StringComparison.Ordinal))
            {
                string headingText = line[5..].Trim();
                var headingCount = Regex.Match(headingText, @"^(.+?)（(\d+) 条）$");
                if (headingCount.Success)
                {
                    currentGroup = headingCount.Groups[1].Value.Trim();
                    declaredGroupCounts[currentGroup] =
                        int.Parse(headingCount.Groups[2].Value, CultureInfo.InvariantCulture);
                }
                else
                {
                    currentGroup = headingText;
                    int paren = currentGroup.IndexOf('（');
                    if (paren > 0) currentGroup = currentGroup[..paren].Trim();
                }
                if (!seenGroupHeadings.Add(currentGroup))
                    d20Problems.Add($"分组标题重复: 「{currentGroup}」");
                continue;
            }
            if (!line.StartsWith("|", StringComparison.Ordinal)
                || !line.Contains("PALORM", StringComparison.Ordinal))
            {
                continue;
            }

            string[] cells = [.. SplitMarkdownRow(line).Select(static cell => cell.Trim())];
            // 行首 | 产生空首格：4 列表格 → 6 格。多出或少掉均说明单元格内含未转义的 '|'。
            if (cells.Length != 6)
            {
                d20Problems.Add($"诊断表列数不是 4（单元格含未转义的 '|'，字面竖线请写 \\|）: {line}");
                continue;
            }
            string rule = cells[1].Replace("**", "", StringComparison.Ordinal);
            string fix = cells[4];
            if (!Regex.IsMatch(rule, @"^PALORM\d{3}(?:-\d{3})?$"))
            {
                d20Problems.Add($"诊断表规则列形态非法: '{rule}'");
                continue;
            }
            foreach (string id in ExpandDiagnosticRange(rule))
                d20Rows.Add((id, fix, currentGroup));
        }

        // 可选计数校验：标题与「诊断 N = A + G」声明。
        var heading = Regex.Match(d20Section,
            @"### 编译时验证[^\n]*?(\d+) 条 PALORM 诊断（(\d+) 条分析器 \+ (\d+) 条生成器");
        if (!heading.Success)
        {
            d20Problems.Add("未解析到「N 条 PALORM 诊断（A 条分析器 + G 条生成器）」标题声明");
        }
        else
        {
            if (heading.Groups[1].Value != d20SourceIds.Count.ToString(CultureInfo.InvariantCulture))
                d20Problems.Add($"标题总数 {heading.Groups[1].Value} ≠ 源码 {d20SourceIds.Count}");
            if (heading.Groups[2].Value != analyzerIds.Count.ToString(CultureInfo.InvariantCulture))
                d20Problems.Add($"标题分析器数 {heading.Groups[2].Value} ≠ 源码 {analyzerIds.Count}");
            if (heading.Groups[3].Value != generatorIds.Count.ToString(CultureInfo.InvariantCulture))
                d20Problems.Add($"标题生成器数 {heading.Groups[3].Value} ≠ 源码 {generatorIds.Count}");
        }
        foreach (Match countMatch in Regex.Matches(d20Doc, @"诊断\s+(\d+)\s+=\s+(\d+)\s+\+\s+(\d+)"))
        {
            if (countMatch.Groups[1].Value != d20SourceIds.Count.ToString(CultureInfo.InvariantCulture)
                || countMatch.Groups[2].Value != analyzerIds.Count.ToString(CultureInfo.InvariantCulture)
                || countMatch.Groups[3].Value != generatorIds.Count.ToString(CultureInfo.InvariantCulture))
            {
                d20Problems.Add(
                    $"「诊断 {countMatch.Groups[1].Value} = {countMatch.Groups[2].Value} + {countMatch.Groups[3].Value}」"
                    + $" ≠ 源码 {d20SourceIds.Count} = {analyzerIds.Count} + {generatorIds.Count}");
            }
        }
    }

    if (d20Rows.Count == 0)
        d20Problems.Add("诊断表未解析到任何数据行——0 行核对等于门禁失效（先查章节边界与四列形态）");
    d20Problems.AddRange(ValidateDiagnosticTable(
        d20Rows, d20SourceIds, new HashSet<string>(d20GroupNames, StringComparer.Ordinal)));
    d20Problems.AddRange(ValidateGroupHeadingCounts(d20Rows, declaredGroupCounts, d20GroupNames));

    // 判别力自检：四种坏输入必须报红，正例必须为绿。
    string d20SelfCheck = D20SelfCheck(d20GroupNames);
    if (d20SelfCheck.Length > 0)
        d20Problems.Add($"D20 判别力自检失败: {d20SelfCheck}");
}

if (d20Problems.Count == 0)
{
    Pass($"D20 诊断表 {d20Rows.Count} 行与源码 {d20SourceIds.Count} 个 ID 一致（修复列/五分组/计数）");
}
else
{
    Fail($"D20 诊断表可操作性校验失败（{string.Join("；", d20Problems.Take(10))}）");
}

// ── D21: AGENTS.md 体量预算与可验证事实对账（2026-12-13 智能体文本审计）──
// 背景：AGENTS.md 曾同时承担项目事实、四系统导航、性能汇报格式与构建策略，
// 其中大部分已由 .ai/README.md、docs/性能基准规范.md、TableGen.cs 与 pre-commit 承载。
// 重复文本的固定成本是每次会话的上下文预算，多写入点则必然漂移（本次审计实测
// D 编号范围在 scripts/README.md、docs/编码规范.md、.ai/README.md 三处各写一个值）。
// 判据：体量 ≤ 预算；出现的版本/TFM/诊断条数必须等于真源；反引号内相对路径必须存在；
// D 编号范围声明必须等于本脚本实现的最大编号。自检：四类坏输入必须报红。
const int d21BudgetBytes = 6144;
string d21Text = File.Exists("AGENTS.md") ? File.ReadAllText("AGENTS.md") : "";
int d21MaxD = 0;
foreach (Match m in Regex.Matches(
             File.ReadAllText("scripts/doc-consistency-check.cs"), @"// ── D(\d+):"))
{
    d21MaxD = Math.Max(d21MaxD, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
}
var d21Problems = ValidateAgentsMd(d21Text, d21BudgetBytes, pkgVersion, d21MaxD);
string d21SelfCheck = D21SelfCheck(pkgVersion);
if (d21SelfCheck.Length > 0) d21Problems.Add($"D21 判别力自检失败: {d21SelfCheck}");

if (d21Problems.Count == 0)
{
    Pass($"D21 AGENTS.md {Encoding.UTF8.GetByteCount(d21Text)} 字节 ≤ {d21BudgetBytes}，"
        + $"事实与路径对账一致，D 范围声明到 D{d21MaxD}");
}
else
{
    Fail($"D21 AGENTS.md 预算/事实校验失败（{string.Join("；", d21Problems.Take(10))}）");
}

Console.WriteLine();
Console.WriteLine($"通过: {passed}  失败: {failed}  跳过: {skipped}");
return failed > 0 ? 1 : 0;

// ── 辅助 ──

/// <summary>源码诊断 ID 提取：剥离 // 行注释与 /* */ 块注释后，只认双引号字面量里的
/// PALORMxxx。注释中的 ID（如临时注释掉的描述符）不得进入 D17/D20 集合，否则计数与
/// 文档断言被污染。字符串字面量保留（ID 本身就在字符串里）。</summary>
static IEnumerable<string> ExtractSourceDiagnosticIds(string text)
{
    var code = new StringBuilder(text.Length);
    bool inBlockComment = false;
    for (int i = 0; i < text.Length; i++)
    {
        char ch = text[i];
        if (inBlockComment)
        {
            if (ch == '*' && i + 1 < text.Length && text[i + 1] == '/')
            {
                inBlockComment = false;
                i++;
            }
            continue;
        }
        if (ch == '/' && i + 1 < text.Length)
        {
            if (text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                code.Append('\n');
                continue;
            }
            if (text[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }
        }
        code.Append(ch);
    }

    foreach (Match match in Regex.Matches(code.ToString(), @"""PALORM(\d{3})"""))
        yield return $"PALORM{match.Groups[1].Value}";
}

/// <summary>D20 区间展开：PALORM008-010 → 008/009/010（闭区间）；单 ID 原样返回。</summary>
static IEnumerable<string> ExpandDiagnosticRange(string rule)
{
    if (rule.Length == 9)
        return [rule];
    int start = int.Parse(rule.Substring(6, 3), CultureInfo.InvariantCulture);
    int end = int.Parse(rule.Substring(10, 3), CultureInfo.InvariantCulture);
    if (end < start) return [rule];
    var ids = new List<string>(end - start + 1);
    for (int value = start; value <= end; value++)
        ids.Add($"PALORM{value:D3}");
    return ids;
}

/// <summary>D20 四项必选校验：重复/未知分组/修复列不可执行/集合不一致。
/// 纯函数，便于判别力自检（四种坏输入必须产生问题）。</summary>
static List<string> ValidateDiagnosticTable(
    IEnumerable<(string Id, string Fix, string Group)> rows,
    IReadOnlySet<string> sourceIds,
    IReadOnlySet<string> groupNames)
{
    var problems = new List<string>();
    var seen = new Dictionary<string, string>(StringComparer.Ordinal);
    string[] actionWords = ["补", "改", "移", "删", "替换", "拆", "加", "声明", "改用", "避免", "设置", "使用"];
    foreach ((string id, string fix, string group) in rows)
    {
        if (seen.TryGetValue(id, out string? previousGroup))
        {
            problems.Add($"{id} 重复出现（{previousGroup} / {group}）");
            continue;
        }
        seen[id] = group;
        if (!groupNames.Contains(group))
            problems.Add($"{id} 未进入任何已知分组（当前 '{group}'）");
        if (string.IsNullOrWhiteSpace(fix)
            || fix.Length < 15
            || !actionWords.Any(word => fix.Contains(word, StringComparison.Ordinal)))
        {
            problems.Add($"{id} 修复列不可执行: '{fix}'");
        }
    }
    foreach (string id in sourceIds.Except(seen.Keys).OrderBy(static x => x, StringComparer.Ordinal))
        problems.Add($"文档缺 {id}");
    foreach (string id in seen.Keys.Except(sourceIds).OrderBy(static x => x, StringComparer.Ordinal))
        problems.Add($"文档多 {id}（源码不存在）");
    return problems;
}

/// <summary>Markdown 表格行切分：尊重 `\|` 转义（字面竖线留在单元格内），
/// 供 D20 严格四列判定使用。返回含首尾空格的原始单元格。</summary>
static List<string> SplitMarkdownRow(string line)
{
    var cells = new List<string>();
    var builder = new StringBuilder();
    for (int i = 0; i < line.Length; i++)
    {
        char ch = line[i];
        if (ch == '\\' && i + 1 < line.Length && line[i + 1] == '|')
        {
            builder.Append('|');
            i++;
            continue;
        }
        if (ch == '|')
        {
            cells.Add(builder.ToString());
            builder.Clear();
            continue;
        }
        builder.Append(ch);
    }
    cells.Add(builder.ToString());
    return cells;
}

/// <summary>D20 分组标题计数校验：`#### 组名（N 条）` 的 N 必须等于该组数据行数。
/// 纯函数，便于判别力自检（标题写 30 条而实际 29 行必须报红）。</summary>
static List<string> ValidateGroupHeadingCounts(
    IEnumerable<(string Id, string Fix, string Group)> rows,
    IReadOnlyDictionary<string, int> declared,
    IEnumerable<string> groupNames)
{
    var problems = new List<string>();
    var actual = rows.GroupBy(static row => row.Group, StringComparer.Ordinal)
        .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
    foreach (string group in groupNames)
    {
        if (!declared.TryGetValue(group, out int declaredCount))
        {
            problems.Add($"分组「{group}」缺少标题计数声明（应为 #### {group}（N 条））");
            continue;
        }
        int actualCount = actual.TryGetValue(group, out int count) ? count : 0;
        if (declaredCount != actualCount)
            problems.Add($"分组「{group}」标题声明 {declaredCount} 条 ≠ 实际 {actualCount} 行");
    }
    return problems;
}

/// <summary>D20 判别力自检：缺 ID / 多 ID / 空修复列 / 未分组 四种坏输入必须报红，
/// 分组标题计数不符也必须报红；正例必须为绿——守卫自身不是 no-op。</summary>
static string D20SelfCheck(string[] groupNames)
{
    var groups = new HashSet<string>(groupNames, StringComparer.Ordinal);
    var source = new HashSet<string>(["PALORM001", "PALORM002"], StringComparer.Ordinal);
    (string Id, string Fix, string Group)[] good =
    [
        ("PALORM001", "补 `[Key]` 到实体上并确认主键唯一", "实体建模"),
        ("PALORM002", "补 `[Column]` 显式声明列名", "列映射"),
    ];

    if (ValidateDiagnosticTable(good, source, groups).Count != 0)
        return "正例被误报";
    if (ValidateDiagnosticTable(good[..1], source, groups).Count == 0)
        return "缺一个 ID 未报红";
    if (ValidateDiagnosticTable([.. good, ("PALORM999", "补 `[Key]` 到实体上并确认主键唯一", "实体建模")],
            source, groups).Count == 0)
    {
        return "多一个 ID 未报红";
    }
    if (ValidateDiagnosticTable(
            [good[0], ("PALORM002", "", "列映射")], source, groups).Count == 0)
    {
        return "空修复列未报红";
    }
    if (ValidateDiagnosticTable(
            [good[0], ("PALORM002", "补 `[Column]` 显式声明列名", "未分组")], source, groups).Count == 0)
    {
        return "未分组 ID 未报红";
    }

    string[] selfGroups = ["实体建模", "列映射"];
    if (ValidateGroupHeadingCounts(good,
            new Dictionary<string, int> { ["实体建模"] = 1, ["列映射"] = 1 }, selfGroups).Count != 0)
    {
        return "分组标题计数正例被误报";
    }
    if (ValidateGroupHeadingCounts(good,
            new Dictionary<string, int> { ["实体建模"] = 2, ["列映射"] = 1 }, selfGroups).Count == 0)
    {
        return "分组标题计数不符未报红";
    }

    string[] escapedRow = [.. SplitMarkdownRow("| a | b \\| c | d |")];
    if (escapedRow.Length != 5 || escapedRow[2].Trim() != "b | c")
        return "Markdown 行切分未处理转义竖线";

    string[] range = [.. ExpandDiagnosticRange("PALORM008-010")];
    if (range.Length != 3 || range[0] != "PALORM008" || range[2] != "PALORM010")
        return "区间展开错误";
    string[] single = [.. ExpandDiagnosticRange("PALORM061")];
    if (single.Length != 1 || single[0] != "PALORM061")
        return "单 ID 展开错误";
    return "";
}

/// <summary>D21 判据：AGENTS.md 是可执行事实的摘要，不是第二份规范手册。
/// 返回空列表即通过；每项为一条可定位的问题。</summary>
static List<string> ValidateAgentsMd(string text, int budgetBytes, string pkgVersion, int maxD)
{
    var problems = new List<string>();
    if (text.Length == 0)
    {
        problems.Add("AGENTS.md 缺失或为空");
        return problems;
    }

    int bytes = Encoding.UTF8.GetByteCount(text);
    if (bytes > budgetBytes)
        problems.Add($"体量 {bytes} > 预算 {budgetBytes} 字节（删重复段落，勿放宽预算）");

    var tfm = Regex.Match(text, @"统一\s*`(net\d+\.\d+)`\s*单目标");
    if (tfm.Success)
    {
        string props = File.Exists("Directory.Build.props")
            ? File.ReadAllText("Directory.Build.props") : "";
        var actual = Regex.Match(props, @"<TargetFramework>([^<]+)</TargetFramework>");
        if (!actual.Success) problems.Add("Directory.Build.props 未找到 TargetFramework");
        else if (actual.Groups[1].Value != tfm.Groups[1].Value)
            problems.Add($"AGENTS.md TFM {tfm.Groups[1].Value} ≠ props {actual.Groups[1].Value}");
    }

    var ver = Regex.Match(text, @"当前\s*(\d+\.\d+\.\d+)");
    if (ver.Success && pkgVersion.Length > 0 && ver.Groups[1].Value != pkgVersion)
        problems.Add($"AGENTS.md 版本字面量 {ver.Groups[1].Value} ≠ props {pkgVersion}");

    var errCount = Regex.Match(text, @"error 级[^\n|]*?当前\s*(\d+)\s*条");
    if (errCount.Success)
    {
        int actual = File.Exists(".editorconfig")
            ? File.ReadLines(".editorconfig").Count(l => Regex.IsMatch(l, @"severity\s*=\s*error"))
            : -1;
        if (actual < 0) problems.Add(".editorconfig 缺失，无法核对 error 级条数");
        else if (actual != int.Parse(errCount.Groups[1].Value, CultureInfo.InvariantCulture))
            problems.Add($"AGENTS.md error 级 {errCount.Groups[1].Value} 条 ≠ .editorconfig {actual} 条");
    }

    foreach (Match m in Regex.Matches(text, @"`([^`\n]+)`"))
    {
        string token = m.Groups[1].Value.Trim();
        if (token.Contains(' ') || token.Contains('*') || token.Contains('|')
            || token.Contains('<') || token.Contains('>') || token.Contains("..", StringComparison.Ordinal))
        {
            continue;
        }
        if (!token.Contains('/')) continue;
        if (token.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
        if (token.StartsWith("~/", StringComparison.Ordinal)) continue;
        string rel = token.TrimEnd('/');
        // 本地开发工件（.gitignore 排除，不随主仓 checkout）：.ai 嵌套仓库。
        // CI checkout 不含它；工作树存在时下方存在性检查照常生效，不存在且属本地工件则跳过。
        bool localOnlyArtifact = rel == ".ai" || rel.StartsWith(".ai/", StringComparison.Ordinal);
        if (!File.Exists(rel) && !Directory.Exists(rel) && !localOnlyArtifact)
            problems.Add($"AGENTS.md 引用路径不存在: {rel}");
    }

    // D 编号范围声明：任何活文档写 D4/D10-DNN 或 D10-DNN，NN 必须是脚本实现的最大编号。
    if (maxD > 0)
    {
        foreach (string doc in new[] { "scripts/README.md", "docs/编码规范.md", ".ai/README.md" })
        {
            if (!File.Exists(doc)) continue;
            foreach (Match m in Regex.Matches(File.ReadAllText(doc), @"D4/D10-D(\d+)|D10-D(\d+)"))
            {
                string declared = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (int.Parse(declared, CultureInfo.InvariantCulture) != maxD)
                    problems.Add($"{doc} D 范围声明到 D{declared} ≠ 脚本实现 D{maxD}");
            }
        }
    }

    return problems;
}

/// <summary>D21 判别力自检：正例必须绿，超预算/版本不符/路径不存在/诊断条数不符必须红。</summary>
static string D21SelfCheck(string pkgVersion)
{
    const string good = "# T\n\n统一 `net10.0` 单目标。见 `docs/编码规范.md`。\n";
    if (ValidateAgentsMd(good, 4096, pkgVersion, 0).Count != 0) return "正例被误报";
    if (ValidateAgentsMd(good, 10, pkgVersion, 0).Count == 0) return "超预算未报红";
    if (ValidateAgentsMd("当前 0.0.1\n", 4096, "7.6.0", 0).Count == 0) return "版本不符未报红";
    if (ValidateAgentsMd("见 `docs/不存在-xyz.md`。\n", 4096, pkgVersion, 0).Count == 0)
        return "不存在路径未报红";
    if (ValidateAgentsMd("规范 error 级 当前 999 条。\n", 4096, pkgVersion, 0).Count == 0)
        return "诊断条数不符未报红";
    return "";
}

static (string Group1, string Group2)? FirstMatch(string content, string pattern)
{
    var m = Regex.Match(content, pattern);
    return m.Success ? (m.Groups[1].Value, m.Groups.Count > 2 ? m.Groups[2].Value : "") : null;
}

/// <summary>D11 版本解析（2026-10-31）：源码写死字面量时直接取值；改为
/// <c>PalORMVersionInfo.Version</c> 时验证生成目标存在且使用 <c>$(Version)</c>，
/// 再按包版本处理。生成目标缺失或未接线时返回空，D11 照常失败。</summary>
static string ResolveVersion(string source, string pattern, string pkgVersion)
{
    string literal = FirstMatch(source, pattern)?.Group1 ?? "";
    if (literal.Length > 0) return literal;
    if (!source.Contains("PalORMVersionInfo.Version", StringComparison.Ordinal)) return "";
    if (!File.Exists("Directory.Build.targets")) return "";
    string targets = File.ReadAllText("Directory.Build.targets");
    return targets.Contains("PalORMVersionInfo", StringComparison.Ordinal)
        && targets.Contains("$(Version)", StringComparison.Ordinal)
        ? pkgVersion
        : "";
}

static int CountTestMarkers()
{
    var total = 0;
    foreach (var dir in new[] { "test/PalORM.Core.Tests", "test/PalORM.SourceGen.Tests", "test/PalORM.Integration.Tests" })
    {
        string prefix = dir + "/";
        foreach (var f in TrackedFiles(dir).Where(f => f.StartsWith(prefix, StringComparison.Ordinal) && f.EndsWith(".cs", StringComparison.Ordinal)))
            total += File.ReadLines(f).Count(l => l.Contains("[Test]"));
    }
    return total;
}

/// <summary>F-03（2026-12-20）：门禁输入集合取 git ls-files（已纳管），未跟踪文件不参与。</summary>
static IEnumerable<string> TrackedFiles(string pattern)
{
    var psi = new System.Diagnostics.ProcessStartInfo("git", $"ls-files -z -- {pattern}")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    using var process = System.Diagnostics.Process.Start(psi)!;
    Task<string> stderrDrain = process.StandardError.ReadToEndAsync();
    string output = process.StandardOutput.ReadToEnd();
    _ = stderrDrain.GetAwaiter().GetResult();
    process.WaitForExit();
    return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
        .Select(static f => f.Replace('\\', '/'))
        .Where(static f => !f.Contains("obj/") && !f.Contains("bin/"))
        .Where(File.Exists)];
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
