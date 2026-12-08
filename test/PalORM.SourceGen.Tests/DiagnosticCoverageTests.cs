namespace PalORM.SourceGen.Tests;

// P1-D（方案 §6.7 / CONTRACT-2）：诊断逐码守卫。
// 从 SourceGen 源码里的 PALORMxxx 字面量枚举全部诊断 ID（分析器描述符 + 生成器侧描述符），
// 映射到测试引用；缺失即失败。豁免必须写理由（当前为空）。
// 判别力自检：FindUncovered 对合成输入能报出缺失 ID——守卫自身不是 no-op。

internal static class DiagnosticCoverage
{
    /// <summary>返回既未在测试中引用、也未被豁免的诊断 ID。</summary>
    public static IReadOnlyList<string> FindUncovered(
        IEnumerable<string> diagnosticIds,
        IReadOnlySet<string> testedIds,
        IReadOnlyDictionary<string, string> exemptions)
    {
        List<string> uncovered = [];
        foreach (string id in diagnosticIds.Distinct(StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal))
        {
            if (testedIds.Contains(id)) continue;
            if (exemptions.ContainsKey(id)) continue;
            uncovered.Add(id);
        }
        return uncovered;
    }

    /// <summary>剥离行注释、块注释与 #pragma warning 抑制行，保留字符串字面量（诊断 ID 的合法载体）。
    /// 块注释跨行跟踪：注释掉的描述符不得计入源码 ID 集合，否则"54 个 ID"可被注释凑数；
    /// 压制 pragma 是"关闭某诊断"而非"测试某诊断"，计入会让覆盖门禁假绿。</summary>
    public static string StripComments(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        bool inBlock = false;
        foreach (string line in text.Split('\n'))
        {
            if (IsSuppressionPragma(line))
            {
                builder.Append('\n');
                continue;
            }
            builder.Append(StripLine(line, ref inBlock)).Append('\n');
        }
        return builder.ToString();
    }

    private static bool IsSuppressionPragma(string line)
        => line.TrimStart().StartsWith("#pragma warning", StringComparison.Ordinal);

    private static string StripLine(string line, ref bool inBlock)
    {
        var builder = new System.Text.StringBuilder(line.Length);
        int index = 0;
        while (index < line.Length)
        {
            if (inBlock)
            {
                int end = line.IndexOf("*/", index, StringComparison.Ordinal);
                if (end < 0) break;
                inBlock = false;
                index = end + 2;
                continue;
            }

            (int start, bool block) = FindNextComment(line, index);
            if (start < 0)
            {
                builder.Append(line, index, line.Length - index);
                break;
            }
            builder.Append(line, index, start - index);
            if (!block) break; // 行注释吞掉余下内容
            inBlock = true;
            index = start + 2;
        }
        return builder.ToString();
    }

    private static (int Start, bool Block) FindNextComment(string line, int from)
    {
        int lineComment = line.IndexOf("//", from, StringComparison.Ordinal);
        int blockComment = line.IndexOf("/*", from, StringComparison.Ordinal);
        if (lineComment < 0 && blockComment < 0) return (-1, false);
        if (blockComment < 0 || (lineComment >= 0 && lineComment < blockComment)) return (lineComment, false);
        return (blockComment, true);
    }
}

public sealed class DiagnosticCoverageTests
{
    /// <summary>豁免表：ID → 理由。当前为空（54/54 已覆盖）。</summary>
    private static readonly IReadOnlyDictionary<string, string> Exemptions =
        new Dictionary<string, string>(StringComparer.Ordinal);

    [Test]
    public async Task AllDiagnosticIds_HaveTestReference()
    {
        string root = TestRepo.Root();
        HashSet<string> diagnosticIds = CollectDiagnosticIds(root);
        HashSet<string> testedIds = CollectTestedIds(root);

        List<string> uncovered = [.. DiagnosticCoverage.FindUncovered(diagnosticIds, testedIds, Exemptions)];
        await Assert.That(diagnosticIds.Count).IsGreaterThanOrEqualTo(54)
            .Because($"诊断 ID 地板 54（49 分析器 + 5 生成器），实际 {diagnosticIds.Count}——源码扫描可能失效");
        await Assert.That(string.Join(",", uncovered)).IsEmpty()
            .Because("每个诊断 ID 必须有触发/不触发用例；新增诊断未配测试时本守卫报红");
    }

    [Test]
    public async Task SupportedDiagnostics_EqualsAnalyzerSourceIds()
    {
        // 方案 §5.5/T8：SupportedDiagnostics 是手工数组，063 漏加时诊断不触发而覆盖测试
        // 仍可能因测试源码引用了 ID 字面量而保持绿色（假绿）。集合断言锁定注册完整性。
        string root = TestRepo.Root();
        HashSet<string> analyzerSourceIds = CollectAnalyzerSourceIds(root);
        HashSet<string> supported =
            [.. new PalORMAnalyzer().SupportedDiagnostics.Select(static descriptor => descriptor.Id)];

        await Assert.That(string.Join(",", analyzerSourceIds.Except(supported).OrderBy(static x => x)))
            .IsEmpty().Because("源码定义但 SupportedDiagnostics 未注册——诊断永不触发");
        await Assert.That(string.Join(",", supported.Except(analyzerSourceIds).OrderBy(static x => x)))
            .IsEmpty().Because("SupportedDiagnostics 注册了源码中不存在的 ID");
        await Assert.That(analyzerSourceIds.Contains("PALORM063")).IsTrue()
            .Because("扫描面应包含 PalORMAnalyzer.cs 中的新规则");
    }

    [Test]
    public async Task AllDiagnosticIds_HaveAtLeastTwoTestMethods()
    {
        // 覆盖假绿防线（2026-12-08 测试系统审计）：只要求 ID"在任何测试里出现过"，
        // 一个单方法引用无法同时证明触发与不触发。要求每个 ID 至少两个独立 [Test] 方法引用。
        string root = TestRepo.Root();
        HashSet<string> diagnosticIds = CollectDiagnosticIds(root);
        Dictionary<string, HashSet<string>> references = CollectTestMethodsById(root);

        List<string> thin = FindThinCoverage(diagnosticIds, references, minimum: 2);
        await Assert.That(string.Join(",", thin)).IsEmpty()
            .Because("每个诊断 ID 至少由两个独立 [Test] 方法引用；单方法覆盖不足以同时证明触发与不触发");
    }

    [Test]
    public async Task Guard_ReportsSyntheticThinCoverage()
    {
        var references = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["PALORM001"] = ["a.cs#1"],
            ["PALORM002"] = ["a.cs#1", "a.cs#2"],
        };
        List<string> thin = FindThinCoverage(["PALORM001", "PALORM002"], references, minimum: 2);
        await Assert.That(string.Join(",", thin)).IsEqualTo("PALORM001:1");
    }

    [Test]
    public async Task Exemptions_HaveReasons()
    {
        List<string> problems = [.. Exemptions.Where(static pair => string.IsNullOrWhiteSpace(pair.Value))
            .Select(static pair => pair.Key)];
        await Assert.That(string.Join(",", problems)).IsEmpty();
    }

    [Test]
    public async Task Guard_IgnoresBlockAndLineCommentedIds()
    {
        // 与 D17/D20 同口径：注释掉的描述符不得计入 ID 集合，否则"54 个 ID"可被注释凑数。
        const string source = "a /* \"PALORM999\" */ b // \"PALORM998\"\n"
            + "/* 跨行\n\"PALORM997\" */ c \"PALORM001\"\n"
            + "#pragma warning disable PALORM996 \"PALORM995\"";
        string stripped = DiagnosticCoverage.StripComments(source);

        await Assert.That(stripped.Contains("PALORM999", StringComparison.Ordinal)).IsFalse();
        await Assert.That(stripped.Contains("PALORM998", StringComparison.Ordinal)).IsFalse();
        await Assert.That(stripped.Contains("PALORM997", StringComparison.Ordinal)).IsFalse();
        await Assert.That(stripped.Contains("PALORM996", StringComparison.Ordinal)).IsFalse();
        await Assert.That(stripped.Contains("PALORM001", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task Guard_ReportsSyntheticMissingId()
    {
        // 判别力自检：合成"有 46 个 ID、测试缺一个新 ID"的输入，守卫必须报出它
        HashSet<string> ids = [.. Enumerable.Range(1, 46).Select(i => $"PALORM{i:D3}")];
        HashSet<string> tested = [.. ids.Where(static id => id != "PALORM046")];
        List<string> uncovered = [.. DiagnosticCoverage.FindUncovered(ids, tested, Exemptions)];
        await Assert.That(string.Join(",", uncovered)).IsEqualTo("PALORM046");
    }

    private static List<string> FindThinCoverage(
        IEnumerable<string> diagnosticIds,
        Dictionary<string, HashSet<string>> references,
        int minimum)
    {
        var thin = new List<string>();
        foreach (string id in diagnosticIds.OrderBy(static x => x, StringComparer.Ordinal))
        {
            int count = references.TryGetValue(id, out HashSet<string>? methods) ? methods.Count : 0;
            if (count < minimum) thin.Add($"{id}:{count}");
        }
        return thin;
    }

    /// <summary>每个 ID → 引用它的独立 [Test] 方法集合。方法以行首 [Test] 切分，
    /// 注释剥离后只认方法体内的 ID 字面量；不再把"任何位置出现一次"当成覆盖。</summary>
    private static Dictionary<string, HashSet<string>> CollectTestMethodsById(string root)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string project in (string[])["PalORM.SourceGen.Tests", "PalORM.Core.Tests"])
        {
            string dir = Path.Combine(root, "test", project);
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildArtifact(file)) continue;
                CollectMethodReferences(File.ReadAllText(file), file, map);
            }
        }
        return map;
    }

    private static bool IsBuildArtifact(string file)
        => file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static void CollectMethodReferences(
        string text, string file, Dictionary<string, HashSet<string>> map)
    {
        string[] lines = StripComments(text).Split('\n');
        int methodIndex = -1;
        foreach (string line in lines)
        {
            if (line.TrimStart().StartsWith("[Test]", StringComparison.Ordinal))
            {
                methodIndex++;
                continue;
            }
            if (methodIndex < 0) continue;
            foreach (string id in ExtractIds(line))
                AddReference(map, id, $"{file}#{methodIndex}");
        }
    }

    private static void AddReference(
        Dictionary<string, HashSet<string>> map, string id, string methodKey)
    {
        if (!map.TryGetValue(id, out HashSet<string>? methods))
        {
            methods = new HashSet<string>(StringComparer.Ordinal);
            map[id] = methods;
        }
        methods.Add(methodKey);
    }

    /// <summary>源码侧 ID：只认双引号字符串字面量里的 PALORMxxx（描述符 id 的写法）。
    /// 注释中的提及不计，避免"只在注释里提到"被当成规则存在。</summary>
    private static HashSet<string> CollectDiagnosticIds(string root)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        string sourceDir = Path.Combine(root, "src", "PalORM.SourceGen");
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (string line in StripComments(File.ReadAllText(file)).Split('\n'))
            {
                foreach (string id in ExtractIds(line))
                    ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>分析器侧 ID：只认 PalORMAnalyzer.cs 双引号字面量（描述符 id 的写法）。
    /// 用于 SupportedDiagnostics 注册完整性断言（T8）。</summary>
    private static HashSet<string> CollectAnalyzerSourceIds(string root)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        string file = Path.Combine(root, "src", "PalORM.SourceGen", "PalORMAnalyzer.cs");
        foreach (string line in StripComments(File.ReadAllText(file)).Split('\n'))
        {
            foreach (string id in ExtractIds(line))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>测试侧引用：剥离注释后，出现 PALORMxxx 即视为有测试引用。</summary>
    private static HashSet<string> CollectTestedIds(string root)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (string project in (string[])["PalORM.SourceGen.Tests", "PalORM.Core.Tests"])
        {
            string dir = Path.Combine(root, "test", project);
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }
                string text = StripComments(File.ReadAllText(file));
                foreach (string id in ExtractIds(text))
                    ids.Add(id);
            }
        }
        return ids;
    }

    private static IEnumerable<string> ExtractIds(string text)
    {
        for (int i = 0; i < text.Length - 8; i++)
        {
            if (!text.AsSpan(i).StartsWith("PALORM", StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> tail = text.AsSpan(i + 6, 3);
            bool digits = true;
            foreach (char c in tail) digits &= char.IsAsciiDigit(c);
            if (digits) yield return text.Substring(i, 9);
        }
    }

    private static string StripComments(string text) => DiagnosticCoverage.StripComments(text);
}