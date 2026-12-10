namespace PalORM.SourceGen.Tests;

// P1-D（方案 §6.7 / CONTRACT-2）：诊断逐码守卫。
// 从 SourceGen 源码里的 PALORMxxx 字面量枚举全部诊断 ID（分析器描述符 + 生成器侧描述符），
// 映射到测试引用；缺失即失败。豁免表为空且已删除——源码声明的全部 ID 均有真实用例
// （总数随诊断增长，以守卫实测为准；此处不写死数字，写死曾两次漂移），
// 留空的豁免机制只会成为未来的静默通道（2026-12-08 清理）。
// 判别力自检：ThinCoverage 对合成输入能报出缺失 ID——守卫自身不是 no-op。

internal static class DiagnosticCoverage
{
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
        Dictionary<string, MethodCoverage> references = CollectTestMethodsById(root);

        List<string> thin = FindThinCoverage(diagnosticIds, references, minimum: 2);
        await Assert.That(string.Join(",", thin)).IsEmpty()
            .Because("每个诊断 ID 至少由两个独立 [Test] 方法引用；单方法覆盖不足以同时证明触发与不触发");
    }

    [Test]
    public async Task AllDiagnosticIds_HaveNegativeAssertionMethod()
    {
        // 方向配对（2026-12-08 审计）：两个正向方法也满足"双方法"，但没证明"合法形状不误报"。
        // 判据 = 某个方法内有同时含该 ID 与否定断言（IsFalse/DoesNotContain/ThrowsNothing）的行。
        // 局限：负向断言与 ID 必须同行；跨行写法不计入，需改写为同行断言。
        string root = TestRepo.Root();
        HashSet<string> diagnosticIds = CollectDiagnosticIds(root);
        Dictionary<string, MethodCoverage> references = CollectTestMethodsById(root);

        List<string> missing = FindMissingNegativeCoverage(diagnosticIds, references);
        await Assert.That(string.Join(",", missing)).IsEmpty()
            .Because("每个诊断 ID 至少要有一条负向断言（合法形状不误报），否则覆盖只剩正向");
    }

    [Test]
    public async Task Guard_ReportsSyntheticThinCoverage()
    {
        var references = new Dictionary<string, MethodCoverage>(StringComparer.Ordinal)
        {
            ["PALORM001"] = MethodCoverage.Of("a.cs#1", negative: false),
            ["PALORM002"] = MethodCoverage.Of(["a.cs#1", "a.cs#2"], negative: false),
        };
        List<string> thin = FindThinCoverage(["PALORM001", "PALORM002"], references, minimum: 2);
        await Assert.That(string.Join(",", thin)).IsEqualTo("PALORM001:1");
    }

    [Test]
    public async Task Guard_ReportsSyntheticMissingNegative()
    {
        var references = new Dictionary<string, MethodCoverage>(StringComparer.Ordinal)
        {
            ["PALORM001"] = MethodCoverage.Of(["a.cs#1", "a.cs#2"], negative: false),
            ["PALORM002"] = MethodCoverage.Of(["a.cs#1", "a.cs#2"], negative: true),
        };
        List<string> missing = FindMissingNegativeCoverage(["PALORM001", "PALORM002"], references);
        await Assert.That(string.Join(",", missing)).IsEqualTo("PALORM001");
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

    private sealed class MethodCoverage
    {
        internal HashSet<string> AllMethods { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> NegativeMethods { get; } = new(StringComparer.Ordinal);

        internal static MethodCoverage Of(string[] methods, bool negative)
        {
            var coverage = new MethodCoverage();
            foreach (string method in methods)
            {
                coverage.AllMethods.Add(method);
                if (negative) coverage.NegativeMethods.Add(method);
            }
            return coverage;
        }

        internal static MethodCoverage Of(string method, bool negative)
            => Of([method], negative);
    }

    private static List<string> FindThinCoverage(
        IEnumerable<string> diagnosticIds,
        Dictionary<string, MethodCoverage> references,
        int minimum)
    {
        var thin = new List<string>();
        foreach (string id in diagnosticIds.OrderBy(static x => x, StringComparer.Ordinal))
        {
            int count = references.TryGetValue(id, out MethodCoverage? coverage) ? coverage.AllMethods.Count : 0;
            if (count < minimum) thin.Add($"{id}:{count}");
        }
        return thin;
    }

    private static List<string> FindMissingNegativeCoverage(
        IEnumerable<string> diagnosticIds,
        Dictionary<string, MethodCoverage> references)
    {
        var missing = new List<string>();
        foreach (string id in diagnosticIds.OrderBy(static x => x, StringComparer.Ordinal))
        {
            int negative = references.TryGetValue(id, out MethodCoverage? coverage) ? coverage.NegativeMethods.Count : 0;
            if (negative == 0) missing.Add(id);
        }
        return missing;
    }

    /// <summary>每个 ID → 引用它的独立 [Test] 方法与其中带否定断言的方法。方法以行首 [Test]
    /// 切分，注释剥离后只认双引号字面量；同行出现 ID 与 IsFalse/DoesNotContain/ThrowsNothing
    /// 才计负向（跨行写法不计，需改写为同行断言）。</summary>
    private static Dictionary<string, MethodCoverage> CollectTestMethodsById(string root)
    {
        var map = new Dictionary<string, MethodCoverage>(StringComparer.Ordinal);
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
        string text, string file, Dictionary<string, MethodCoverage> map)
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
            bool negative = IsNegativeAssertion(line);
            foreach (string id in ExtractIds(line))
                AddReference(map, id, $"{file}#{methodIndex}", negative);
        }
    }

    private static bool IsNegativeAssertion(string line)
        => line.Contains("IsFalse(", StringComparison.Ordinal)
        || line.Contains("DoesNotContain(", StringComparison.Ordinal)
        || line.Contains("ThrowsNothing(", StringComparison.Ordinal);

    private static void AddReference(
        Dictionary<string, MethodCoverage> map, string id, string methodKey, bool negative)
    {
        if (!map.TryGetValue(id, out MethodCoverage? coverage))
        {
            coverage = new MethodCoverage();
            map[id] = coverage;
        }
        coverage.AllMethods.Add(methodKey);
        if (negative) coverage.NegativeMethods.Add(methodKey);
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

    /// <summary>只认双引号字符串字面量里的 PALORMxxx（描述符 id 与断言的写法）。方法名里的
    /// 历史 ID（如已删规则 PALORM017 的回归用例名）不得计为"有测试引用"；注释由
    /// StripComments 处理，pragma 抑制行整行剥离。</summary>
    private static IEnumerable<string> ExtractIds(string text)
    {
        for (int i = 0; i + 10 < text.Length; i++)
        {
            if (text[i] != '"' || !text.AsSpan(i + 1).StartsWith("PALORM", StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> digits = text.AsSpan(i + 7, 3);
            bool valid = true;
            foreach (char c in digits) valid &= char.IsAsciiDigit(c);
            if (valid && text[i + 10] == '"') yield return text.Substring(i + 1, 9);
        }
    }

    private static string StripComments(string text) => DiagnosticCoverage.StripComments(text);
}