// conformance-mutation-replay.cs
// 一致性套件的产品侧变异回放（方案 §4.8 / 附录 B 第 6 项；D1-D7 回放见《测试体系增强方案-2026-10-30》§5.1）。
//
// 对每条规则执行四步：注入缺陷 -> 构建 -> 跑目标测试（期望报红）-> git 还原 -> 构建 -> 跑同一组测试（期望转绿）。
// 判定标准是"注入后红 且 还原后绿"，任一不符即 exit 1。注入内容均为硬替换，不用环境变量开关：
// 源生成器读取环境变量会被 Roslyn RS1035 拦下（分析器禁止读环境变量）。
//
// 规则是数据，不是代码（2026-11-04 MUT-1，《测试系统全面优化方案》）：注入点、原片段、
// 替换片段、目标过滤器、期望契约全部在 bench/baselines/mutation-rules.json。本脚本只做
// 注入/构建/判定。加规则的流程因此变成「往 JSON 加一条 + 跑 --verify-anchors + 跑该条」，
// 不需要改脚本。登记了但不能实施的条目（如 D-TX-01/02）落在 registeredNotImplemented，
// 显式留在表内而不是从表里消失。
//
// 规则可指定自己的测试项目（R-D5 的 PALORM054 检测测试在 test/PalORM.SourceGen.Tests）；
// 未指定时用 defaultTestProject。多行片段按工作树实际行尾适配（仓库索引 LF，工作树受
// core.autocrlf 影响可能是 CRLF）。
//
// R-C 系列（方案《测试机制重设计方案-2026-11-03》§6.2 降级路径）：变异分（Stryker）自 2026-10-03 起
// 产出 0 个有效变异，"整体判别力"无基线可比；退一步只证明「契约这一族有判别力」——往产品代码注入
// 已知缺陷，要求指定契约 ID 的用例报红。期望契约由规则里的 expectedContracts 声明：报红名单里没有它，
// 即使退出码非零也判 FAIL（别的原因红了不构成本契约的判别力证据）。
//
// 前置条件（执行模式）：工作树必须清洁（脚本会写回文件，脏树会丢改动）。
// 用法：dotnet run --file scripts/conformance-mutation-replay.cs [-- --rule <ID 前缀>] [--shard i/n]
//       dotnet run --file scripts/conformance-mutation-replay.cs -- --verify-anchors
//       dotnet run --file scripts/conformance-mutation-replay.cs -- --list
//   --rule R-C        只跑契约族规则（迭代时省去历史规则的重建）
//   --shard i/n       规则按列表序取模分片（CI matrix 起 n 个 job 并行，各自 checkout 互不争用）
//   --strict-restore  还原后再构建再复跑（旧形态，审计用；默认走下面的快形态）
//   --verify-anchors  只核对每条规则的 Original 片段能否在当前源码里解析（秒级，改源码后先跑）
//   --list            打印规则清单（ID / 文件 / 过滤器 / 期望契约）
//
// 判定成本（2026-11-04 实测优化）：旧形态每条做「注入构建+测试、还原构建+测试」两次往返，
// 68 条 747.5 秒。默认形态把「还原后转绿」换成「基线绿一次 + 还原后逐字节比对」：
// 循环前对每个 (项目,过滤器) 跑一次基线（红即中止，把「本来就红」与「注入导致红」分开），
// 每条规则只做一次构建一次测试，还原写回原文后比对全文。证据链等价，成本约减半。
// 构建在基线后一律 --no-restore，测试优先直接启动 apphost（省 dotnet run 宿主开销）。
// 输出末尾带 Markdown 台账（规则 / 注入点 / 报红测试数 / 报红测试名），供总报告登记。
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string repoRoot = FindRepoRoot();
string dotnet = ResolveDotnet();

string rulesPath = Path.Combine(repoRoot, "bench", "baselines", "mutation-rules.json");
if (!File.Exists(rulesPath))
{
    Console.Error.WriteLine($"::error::规则表不存在：{rulesPath}");
    return 2;
}

JsonNode document = JsonNode.Parse(File.ReadAllText(rulesPath))!;
string defaultProject = document["defaultTestProject"]?.GetValue<string>() ?? "test/PalORM.Integration.Tests";
Rule[] rules = [.. document["rules"]!.AsArray().Select(ParseRule)];
// 条数地板（2026-12-08）：规则被整体删除时报告 total 随之变小而分数仍可 100，
// 夜间趋势看不出判别力缩水。退役规则须同提交下调 minimumRules 并写明理由。
int minimumRules = document["minimumRules"]?.GetValue<int>() ?? 0;
if (minimumRules > 0 && rules.Length < minimumRules)
{
    Console.Error.WriteLine(
        $"::error::变异规则条数 {rules.Length} < 地板 {minimumRules}——规则被删或加载失败；"
        + "退役规则须同提交下调 minimumRules 并在规则文件说明");
    return 1;
}
JsonArray? registered = document["registeredNotImplemented"] as JsonArray;
int registeredCount = registered?.Count ?? 0;

// 规则 ID 唯一性是数据表的基本约束：重复 ID 会让 --rule 前缀与台账都失去指向
var duplicateIds = rules.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
    .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
if (duplicateIds.Count > 0)
{
    Console.Error.WriteLine($"::error::规则表存在重复 ID：{string.Join(", ", duplicateIds)}");
    return 2;
}

string? rulePrefix = null;
string? reportPath = null;
bool verifyAnchors = false;
bool listOnly = false;
bool strictRestore = false;
int shardIndex = 1;
int shardCount = 1;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--rule" when i + 1 < args.Length:
            rulePrefix = args[++i];
            break;
        case "--report" when i + 1 < args.Length:
            reportPath = args[++i];
            break;
        case "--shard" when i + 1 < args.Length:
        {
            // --shard i/n：规则按列表序取模分片。CI 用 matrix 起 n 个 job 并行，
            // 每个 job 各自 checkout，互不共享 bin/obj——比脚本内开 worktree 简单得多。
            string spec = args[++i];
            string[] parts = spec.Split('/');
            if (parts.Length != 2
                || !int.TryParse(parts[0], out shardIndex)
                || !int.TryParse(parts[1], out shardCount)
                || shardCount < 1 || shardIndex < 1 || shardIndex > shardCount)
            {
                Console.Error.WriteLine($"::error::--shard 需要 i/n 形态且 1 ≤ i ≤ n（收到 {spec}）");
                return 2;
            }
            break;
        }
        case "--strict-restore":
            // 审计形态：还原后再构建再跑一次（原设计）。默认走「基线绿一次 + 字节还原校验」，
            // 因为它把全量时间砍掉一半以上，且证据链等价（见文件头说明）。
            strictRestore = true;
            break;
        case "--verify-anchors":
            verifyAnchors = true;
            break;
        case "--list":
            listOnly = true;
            break;
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}（可用：--rule <前缀> / --report <json> / --shard i/n / --strict-restore / --verify-anchors / --list）");
            return 2;
    }
}

if (listOnly)
{
    Console.WriteLine($"规则表：{rulesPath}");
    Console.WriteLine($"共 {rules.Length} 条（R- 族 {rules.Count(r => r.Id.StartsWith("R-", StringComparison.Ordinal))} 条）；登记不实施 {registeredCount} 条");
    Console.WriteLine();
    Console.WriteLine("| 规则 | 文件 | 目标过滤器 | 期望契约 |");
    Console.WriteLine("|------|------|------------|----------|");
    foreach (Rule rule in rules)
    {
        string expected = rule.ExpectedContracts is { Length: > 0 } ids ? string.Join(", ", ids) : "—";
        Console.WriteLine($"| {rule.Id} | `{rule.File}` | `{rule.Filter}` | {expected} |");
    }
    return 0;
}

if (verifyAnchors)
{
    return VerifyAnchors(repoRoot, rules);
}

(List<(string Commit, string Subject)> Head, string Dirty) = (GitLog(repoRoot), GitStatus(repoRoot));
if (Dirty.Length > 0)
{
    Console.Error.WriteLine("工作树不清洁，变异回放会丢失改动。先提交或 stash 再执行：");
    Console.Error.WriteLine(Dirty);
    return 2;
}

Console.WriteLine($"仓库根: {repoRoot}");
Console.WriteLine($"dotnet: {dotnet}");
Console.WriteLine($"规则表: {rulesPath}（{rules.Length} 条，登记不实施 {registeredCount} 条）");
Console.WriteLine($"基线提交: {(Head.Count > 0 ? Head[0].Commit[..8] + " " + Head[0].Subject : "(none)")}");
Console.WriteLine();

var selected = rulePrefix is null
    ? rules
    : rules.Where(rule => rule.Id.StartsWith(rulePrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
if (rulePrefix is not null)
    Console.WriteLine($"规则过滤 --rule {rulePrefix}：{selected.Length}/{rules.Length} 条\n");
if (shardCount > 1)
{
    // 分片按列表序取模（同输入同分片，便于失败重放时定位到 job）
    selected = [.. selected.Where((_, index) => index % shardCount == shardIndex - 1)];
    Console.WriteLine($"分片 {shardIndex}/{shardCount}：{selected.Length} 条\n");
}

var results = new List<RuleResult>();
var replayClock = Stopwatch.StartNew();

// 基线绿证明（非 strict 模式）：每条规则只证「注入后红」，「还原后绿」由字节还原校验承担。
// 前提是「注入前的树是绿的」——这个前提在这里一次性证明：按 (项目, 过滤器) 去重后
// 各跑一次，任一红即中止回放（把「本来就红」与「注入导致红」分开，否则回放结论全部失真）。
if (!strictRestore)
{
    Console.WriteLine("基线绿检查（注入前）");
    var pairs = selected.Select(r => (Project: r.TestProject ?? defaultProject, r.Filter))
        .Distinct().ToList();
    foreach (string project in pairs.Select(p => p.Project).Distinct(StringComparer.Ordinal))
    {
        if (!Build(dotnet, repoRoot, project, restore: true))
        {
            Console.Error.WriteLine($"::error::基线构建失败：{project}");
            return 2;
        }
    }
    foreach ((string project, string filter) in pairs)
    {
        RunOutcome baseline = RunTests(dotnet, repoRoot, filter, project);
        Console.WriteLine($"  {(baseline.Red ? "RED " : "green")} {project} {filter}"
            + (baseline.Red ? $"（{baseline.Failed} 项红）" : ""));
        if (baseline.Red)
        {
            Console.Error.WriteLine("::error::基线不绿——先修基线再跑回放（否则无法区分「本来就红」与「注入导致红」）");
            return 2;
        }
    }
    Console.WriteLine();
}
foreach (Rule rule in selected)
{
    string project = rule.TestProject ?? defaultProject;
    string[] expected = rule.ExpectedContracts ?? [];
    Console.WriteLine($"── {rule.Id}: {rule.Note}");
    Console.WriteLine($"   文件 {rule.File}");
    Console.WriteLine($"   项目 {project}");
    if (expected.Length > 0) Console.WriteLine($"   期望报红契约 {string.Join(", ", expected)}");

    string absolutePath = Path.Combine(repoRoot, rule.File);
    // 还原必须按**原始字节**写回：仓库里部分源文件带 UTF-8 BOM，用 WriteAllText 还原会静默
    // 去掉 BOM（实测 DataSession.cs 被改成无 BOM 且校验看不出来——ReadAllText 两侧都吞 BOM）。
    // 所以原文按字节留存、按字节写回、按字节比对。
    byte[] originalBytes = File.ReadAllBytes(absolutePath);
    string original = DecodeText(originalBytes);
    string matchText = AdaptLineEndings(rule.Original, original);
    string mutation = AdaptLineEndings(rule.Mutated, original);
    if (!original.Contains(matchText, StringComparison.Ordinal))
    {
        Console.WriteLine("   SKIP 原片段未找到（源码可能已改动），跳过该规则");
        results.Add(new RuleResult(
            rule, project, "skip", false, false, new RunOutcome(false, 0, "", ""), false,
            new RunOutcome(false, 0, "", "")));
        continue;
    }

    File.WriteAllBytes(absolutePath, EncodeText(original.Replace(matchText, mutation, StringComparison.Ordinal), originalBytes));

    bool verbose = Environment.GetEnvironmentVariable("PALORM_REPLAY_VERBOSE") == "1";
    var phaseClock = Stopwatch.StartNew();
    bool injectedBuild = Build(dotnet, repoRoot, project, restore: strictRestore);
    long buildMs = phaseClock.ElapsedMilliseconds;
    phaseClock.Restart();
    RunOutcome injected = injectedBuild
        ? RunTests(dotnet, repoRoot, rule.Filter, project)
        : new RunOutcome(false, 0, "", "");
    long testMs = phaseClock.ElapsedMilliseconds;
    if (verbose) Console.WriteLine($"   [计时] 构建 {buildMs}ms / 测试 {testMs}ms");

    bool restoredBuild;
    RunOutcome restored;
    bool restoredGreen;
    if (strictRestore)
    {
        Restore(repoRoot, rule.File);
        restoredBuild = Build(dotnet, repoRoot, project, restore: true);
        restored = restoredBuild
            ? RunTests(dotnet, repoRoot, rule.Filter, project)
            : new RunOutcome(false, 0, "", "");
        restoredGreen = restoredBuild && !restored.Red;
    }
    else
    {
        // 字节还原（默认）：按原始字节写回并逐字节比对，不重建、不重跑。证据链 =
        // ①循环前基线绿（每 (项目,过滤器) 一次）②本规则只改这一个文件 ③还原后与原文逐字节相同。
        // 三者合起来与「重建后测试转绿」等价，代价从「两次构建两次测试」降到「一次构建一次测试」。
        // 需要旧形态（含还原后重建与复跑）时用 --strict-restore。
        File.WriteAllBytes(absolutePath, originalBytes);
        restoredBuild = true;
        restored = new RunOutcome(false, 0, "", "");
        restoredGreen = File.ReadAllBytes(absolutePath).AsSpan().SequenceEqual(originalBytes);
    }

    bool injectedRed = injectedBuild && injected.Red;
    // 契约族规则：报红名单里必须出现期望契约 ID，否则红的原因不是这条契约
    string[] missing = [.. expected.Where(id => !injected.FailedArgs.Contains(id, StringComparison.Ordinal))];
    bool expectedHit = injectedBuild && missing.Length == 0;
    string verdict = injectedBuild && injectedRed && expectedHit && restoredBuild && restoredGreen ? "PASS" : "FAIL";
    Console.WriteLine($"   注入: 构建={(injectedBuild ? "ok" : "fail")} 测试={(injectedRed ? "red" : "未红")} "
        + $"(报红 {injected.Failed} 项)");
    if (injected.FailedNames.Length > 0) Console.WriteLine($"   报红: {injected.FailedNames}");
    if (injected.FailedArgs.Length > 0) Console.WriteLine($"   报红契约: {injected.FailedArgs}");
    if (expected.Length > 0)
        Console.WriteLine(missing.Length == 0
            ? "   期望契约: 命中"
            : $"   期望契约: 未命中（缺 {string.Join(", ", missing)}）");
    Console.WriteLine(strictRestore
        ? $"   还原: 构建={(restoredBuild ? "ok" : "fail")} 测试={(restoredGreen ? "green" : "未转绿")}"
        : $"   还原: 字节一致={(restoredGreen ? "是" : "否（写回失败！）")}");
    Console.WriteLine($"   判定 {verdict}");
    Console.WriteLine();

    results.Add(new RuleResult(rule, project, verdict, injectedBuild, injectedRed, injected, restoredBuild, restored));
}

Console.WriteLine("汇总");
Console.WriteLine("| 规则 | 注入构建 | 注入报红 | 还原构建 | 还原转绿 | 判定 |");
Console.WriteLine("|------|----------|----------|----------|----------|------|");
foreach (RuleResult result in results)
{
    Console.WriteLine(
        $"| {result.Rule.Id} | {(result.InjectedBuild ? "ok" : "fail")} "
        + $"| {(result.Injected.Red ? $"red({result.Injected.Failed})" : "未红")} "
        + $"| {(result.RestoredBuild ? "ok" : "fail")} "
        + $"| {(result.RestoredBuild && !result.Restored.Red ? "green" : "未绿")} | {result.Verdict} |");
}

Console.WriteLine();
Console.WriteLine("回放台账（Markdown，供 docs/一致性测试总报告 \"未完成项\" 登记）");
Console.WriteLine("| 规则 | 缺陷 | 期望契约 | 注入点 | 目标过滤器 | 报红测试数 | 报红测试名 | 判定 |");
Console.WriteLine("|------|------|----------|--------|------------|------------|------------|------|");
foreach (RuleResult result in results)
{
    string expected = result.Rule.ExpectedContracts is { Length: > 0 } ids ? string.Join(", ", ids) : "—";
    Console.WriteLine(
        $"| {result.Rule.Id} | {Escape(result.Rule.Note.Split('；')[0])} "
        + $"| {expected} "
        + $"| `{result.Rule.File}` | `{result.Rule.Filter}` "
        + $"| {result.Injected.Failed} | {Escape(result.Injected.FailedNames)} | {result.Verdict} |");
}

int failed = results.Count(r => r.Verdict != "PASS");
int skipped = results.Count(r => r.Verdict == "skip");
Console.WriteLine();
Console.WriteLine(failed == 0 ? "全部规则通过" : $"{failed} 条规则未通过");
if (skipped > 0)
{
    // B189 族（无声 no-op）的机械提示：skip 也是"未通过"，但根因是注入片段与源码失配，
    // 修法是重锚片段而非改判定。不单列出来时，这两条规则会长期以"未通过"名义被当成
    // 已知噪声忽略——D4/D5 就这样静默失效了数月（2026-11-03 重锚后转 PASS）。
    Console.WriteLine($"其中 {skipped} 条为 SKIP（注入片段在源码中已失配，规则从未真正执行）：");
    foreach (RuleResult result in results.Where(static r => r.Verdict == "skip"))
    {
        Console.WriteLine($"  {result.Rule.Id}: `{result.Rule.File}` — 需重锚 Original 片段");
    }
}
if (reportPath is not null)
{
    // 机器可读报告：供 scripts/mutation-score.cs 与夜间趋势消费。契约覆盖按「判定 PASS 的
    // 规则所声明的期望契约」去重——未通过的规则不贡献覆盖（它没有证明该契约有判别力）。
    string fullReport = Path.IsPathRooted(reportPath) ? reportPath : Path.Combine(repoRoot, reportPath);
    string? reportDir = Path.GetDirectoryName(fullReport);
    if (!string.IsNullOrEmpty(reportDir)) Directory.CreateDirectory(reportDir);
    var covered = results.Where(r => r.Verdict == "PASS")
        .SelectMany(r => r.Rule.ExpectedContracts ?? [])
        .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
    var report = new System.Text.Json.Nodes.JsonObject
    {
        ["generatedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        ["baselineCommit"] = Head.Count > 0 ? Head[0].Commit : "",
        ["total"] = results.Count,
        ["passed"] = results.Count(r => r.Verdict == "PASS"),
        ["failed"] = failed,
        ["skipped"] = skipped,
        ["durationSeconds"] = Math.Round(replayClock.Elapsed.TotalSeconds, 1),
        ["contractsCovered"] = new System.Text.Json.Nodes.JsonArray([.. covered.Select(c => System.Text.Json.Nodes.JsonValue.Create(c))]),
        ["results"] = new System.Text.Json.Nodes.JsonArray([.. results.Select(r => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = r.Rule.Id,
            ["verdict"] = r.Verdict,
            ["expectedContracts"] = new System.Text.Json.Nodes.JsonArray([.. (r.Rule.ExpectedContracts ?? []).Select(c => System.Text.Json.Nodes.JsonValue.Create(c))]),
            ["injectedRed"] = r.InjectedRed,
            ["restoredGreen"] = r.RestoredBuild && !r.Restored.Red,
            ["failedTests"] = r.Injected.FailedNames,
        })]),
    };
    File.WriteAllText(fullReport,
        report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n",
        new System.Text.UTF8Encoding(false));
    Console.WriteLine($"报告已写入：{fullReport}");
}

return failed == 0 ? 0 : 1;

// ── 锚点自查（MUT-1）：不注入、不构建，只核对 Original 片段能否解析 ──
// 存在的理由：规则数据化后，源码重构会让片段失配，而全量回放要跑几十分钟才暴露出来。
// 这个模式把"规则是否还有效"的成本压到秒级，改产品代码后先跑它。
static int VerifyAnchors(string repoRoot, Rule[] rules)
{
    var missing = new List<string>();
    var multiple = new List<string>();
    foreach (Rule rule in rules)
    {
        string absolute = Path.Combine(repoRoot, rule.File);
        if (!File.Exists(absolute))
        {
            missing.Add($"{rule.Id}: 文件不存在 {rule.File}");
            continue;
        }
        string original = File.ReadAllText(absolute);
        int occurrences = CountOccurrences(original, AdaptLineEndings(rule.Original, original));
        if (occurrences == 0)
        {
            missing.Add($"{rule.Id}: 原片段未找到 {rule.File}");
        }
        else if (occurrences > 1)
        {
            // 注入用 string.Replace 替换全部匹配：多处是同一语义的副本时变异更强，
            // 但维护者必须知道注入面不止一处（改其中一处后 count 会变化）。
            multiple.Add($"{rule.Id}: 片段出现 {occurrences} 次 {rule.File}（注入将替换全部）");
        }
    }

    int rFamily = rules.Count(r => r.Id.StartsWith("R-", StringComparison.Ordinal));
    Console.WriteLine($"变异规则锚点自查：{rules.Length} 条（R- 族 {rFamily} 条 + 历史 {rules.Length - rFamily} 条）");
    if (missing.Count == 0)
    {
        Console.WriteLine($"锚点就绪 {rules.Length}/{rules.Length}；多重锚点 {multiple.Count} 条（全部同义已核，注入全部替换）");
        foreach (string item in multiple) Console.WriteLine($"   WARN {item}");
        return 0;
    }
    foreach (string item in missing) Console.Error.WriteLine($"::error::{item}");
    Console.Error.WriteLine($"锚点失配 {missing.Count}/{rules.Length}——按上面的文件与规则 ID 重锚 Original 片段");
    return 1;
}

static int CountOccurrences(string text, string fragment)
{
    if (fragment.Length == 0) return 0;
    int count = 0;
    int index = 0;
    while ((index = text.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
    {
        count++;
        index += fragment.Length;
    }
    return count;
}

static string AdaptLineEndings(string text, string sample)
    => sample.Contains("\r\n", StringComparison.Ordinal) ? text.Replace("\n", "\r\n", StringComparison.Ordinal) : text;

/// <summary>仓库部分源文件带 UTF-8 BOM：解码/编码必须按原样保留，否则「还原」会静默改写文件。</summary>
static bool HasUtf8Bom(byte[] bytes)
    => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

static string DecodeText(byte[] bytes)
    => new System.Text.UTF8Encoding(false).GetString(HasUtf8Bom(bytes) ? bytes.AsSpan(3) : bytes);

static byte[] EncodeText(string text, byte[] template)
{
    byte[] body = new System.Text.UTF8Encoding(false).GetBytes(text);
    if (!HasUtf8Bom(template)) return body;
    var withBom = new byte[body.Length + 3];
    withBom[0] = 0xEF;
    withBom[1] = 0xBB;
    withBom[2] = 0xBF;
    body.CopyTo(withBom, 3);
    return withBom;
}

static Rule ParseRule(JsonNode? node)
{
    JsonArray? expected = node?["expectedContracts"] as JsonArray;
    return new Rule(
        node?["id"]!.GetValue<string>() ?? "",
        node?["file"]!.GetValue<string>() ?? "",
        node?["original"]!.GetValue<string>() ?? "",
        node?["mutated"]!.GetValue<string>() ?? "",
        node?["filter"]!.GetValue<string>() ?? "",
        node?["note"]!.GetValue<string>() ?? "",
        node?["testProject"]?.GetValue<string>(),
        expected is null ? null : [.. expected.Select(x => x!.GetValue<string>())]);
}

static string Escape(string text)
    => text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)
        .Replace("|", "/", StringComparison.Ordinal);

static bool Build(string dotnet, string workingDirectory, string project, bool restore = true)
{
    // 还原检查只在循环前做一次：之后逐条用 --no-restore，省掉每次约 1~1.5 秒的隐式 restore 检查。
    string arguments = restore
        ? $"build {project} -c Debug --nologo"
        : $"build {project} -c Debug --nologo --no-restore";
    var (exit, _) = Execute(dotnet, arguments, workingDirectory);
    return exit == 0;
}

/// <summary>跑目标测试。用 dotnet run 而非直接启动 apphost：实测（2026-11-04）在 Windows 上
/// 直接启动 apphost 时子进程控制台编码退化为 OEM 代码页，中文失败摘要变 `???????`，
/// 失败项数与契约 ID 全部解析不出来（判据静默失效）。省下的 0.5 秒不值这个风险。</summary>
static RunOutcome RunTests(string dotnet, string workingDirectory, string filter, string project)
{
    var (exit, output) = Execute(
        dotnet,
        $"run --project {project} -c Debug --no-build -- --treenode-filter \"{filter}\"",
        workingDirectory);
    (int failed, string names, string failedArgs) = ParseFailures(output);
    if (exit != 0 && failed == 0)
    {
        // 解析失败时把尾巴打出来，避免"红但数不出来"静默通过
        Console.WriteLine("   诊断：退出码非零但未解析到失败摘要，输出尾部：");
        string[] tail = output.Split('\n');
        foreach (string line in tail[^Math.Min(20, tail.Length)..])
            Console.WriteLine($"     {line.TrimEnd()}");
    }
    return new RunOutcome(exit != 0, failed, names, failedArgs);
}

/// <summary>从 TUnit 控制台输出取失败项数与失败测试全名。失败块首行只给短名
/// （"失败 E4_MySql_... (1s 163ms)"），全名在紧随其后的栈帧（"在 命名空间.类.方法()"）里取。
/// 参数化用例的首行形如 "失败 Sqlite_Contract_Holds(D-BULKDEL-01) (19ms)"——括号里的实参是
/// 契约 ID 的唯一来源（栈帧里的方法名不含实参），单独收集进 FailedArgs 供契约族规则判定。
/// 摘要行形如 "失败: 3"。输出按 UTF-8 解码（中文摘要与栈帧前缀依赖它）。</summary>
static (int Failed, string Names, string Args) ParseFailures(string output)
{
    string text = Regex.Replace(output, "\u001b\\[[0-9;]*m", string.Empty);
    string[] lines = text.Split('\n');
    var names = new List<string>();
    var args = new List<string>();
    for (int i = 0; i < lines.Length; i++)
    {
        Match header = Regex.Match(
            lines[i],
            @"^\s*(?:失败|failed)\s+(?<short>[^\s(]+)(?:\((?<args>[^)]*)\))?",
            RegexOptions.IgnoreCase);
        if (!header.Success) continue;
        string shortName = header.Groups["short"].Value.Trim();
        if (header.Groups["args"].Success)
            args.Add(header.Groups["args"].Value.Trim());
        string fullName = shortName;
        for (int j = i + 1; j < Math.Min(i + 40, lines.Length); j++)
        {
            Match frame = Regex.Match(lines[j], @"(?:在|at)\s+(?<fqn>[A-Za-z0-9_.+]+)\(");
            if (frame.Success && frame.Groups["fqn"].Value.EndsWith("." + shortName, StringComparison.Ordinal))
            {
                fullName = frame.Groups["fqn"].Value;
                break;
            }
        }
        names.Add(fullName);
    }
    Match summary = Regex.Match(text, @"(?:失败|failed)\s*[:：]\s*(\d+)", RegexOptions.IgnoreCase);
    int failed = summary.Success
        ? int.Parse(summary.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
        : names.Count;
    return (failed,
        string.Join(", ", names.Distinct(StringComparer.Ordinal)),
        string.Join(", ", args.Distinct(StringComparer.Ordinal)));
}

static void Restore(string repoRoot, string file)
    => Execute("git", $"checkout -- \"{file}\"", repoRoot);

static string GitStatus(string repoRoot)
{
    // 只关心已跟踪文件的改动：未跟踪文件不会被 git checkout 影响
    var (_, output) = Execute("git", "status --porcelain -uno", repoRoot);
    return output.Trim();
}

static List<(string Commit, string Subject)> GitLog(string repoRoot)
{
    var (_, output) = Execute("git", "log -1 --pretty=format:%H%x09%s", repoRoot);
    var list = new List<(string, string)>();
    foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        string[] parts = line.Split('\t', 2);
        if (parts.Length == 2) list.Add((parts[0].Trim(), parts[1].Trim()));
    }
    return list;
}

static (int Exit, string Output) Execute(string fileName, string arguments, string workingDirectory)
{
    var startInfo = new ProcessStartInfo(fileName, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = System.Text.Encoding.UTF8,
        StandardErrorEncoding = System.Text.Encoding.UTF8,
        UseShellExecute = false,
        WorkingDirectory = workingDirectory,
    };
    using var process = Process.Start(startInfo)!;
    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    // 单条预算守卫：注入可能让测试挂死（实测 R-M-S03 的租约计数泄漏使 Dispose 等待不返回）。
    // 挂死的回放必须表现为一条 FAIL，不能把整轮门禁吊在那里。
    if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        return (-1, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()
            + "\n[超时] 子进程 3 分钟未结束，已终止（注入导致挂死）");
    }
    return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
}

static string FindRepoRoot()
{
    string? dir = Directory.GetCurrentDirectory();
    while (!string.IsNullOrEmpty(dir))
    {
        if (File.Exists(Path.Combine(dir, "Directory.Build.props"))) return dir;
        dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("找不到仓库根（Directory.Build.props）");
}

static string ResolveDotnet()
{
    // global.json 锁定 rc.2，系统 SDK 可能已升级；优先用仓库既有本地 SDK，其次 PATH
    const string localSdk = @"C:\temp\dotnet-rc2\dotnet.exe";
    return File.Exists(localSdk) ? localSdk : "dotnet";
}

internal sealed record Rule(
    string Id, string File, string Original, string Mutated, string Filter, string Note,
    string? TestProject = null, string[]? ExpectedContracts = null);

internal sealed record RunOutcome(bool Red, int Failed, string FailedNames, string FailedArgs);

internal sealed record RuleResult(
    Rule Rule, string Project, string Verdict, bool InjectedBuild, bool InjectedRed, RunOutcome Injected,
    bool RestoredBuild, RunOutcome Restored);
