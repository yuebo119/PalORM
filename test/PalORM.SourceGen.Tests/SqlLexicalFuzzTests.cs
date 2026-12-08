using System.Collections.Immutable;

namespace PalORM.SourceGen.Tests;

/// <summary>确定性 fuzz（属性型对抗）：用固定种子生成含引号、注释、美元引号、控制字符、
/// 代理对与 Unicode 行分隔符的随机文本，直接调用扫描内核与渲染入口。
/// <para>不断言具体业务语义，只断言可机械证伪的不变量：不抛异常、偏移/长度不越界、
/// 行列非负且在原始文本范围内、同一输入两次结果一致、lineMap 映射规则一致、
/// largeFileMode 只保留 L1/L2/L7、Render 输出始终是合法生成物头。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5394:Do not use insecure randomness",
    Justification = "确定性 fuzz 种子：需要可复现序列，不用于安全用途。")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2245:Using pseudorandom number generators (PRNGs) is security-sensitive",
    Justification = "确定性 fuzz 种子：需要可复现序列，不用于安全用途。")]
public sealed class SqlLexicalFuzzTests
{
    private const int Iterations = 2000;
    private const int MaxLength = 220;
    private const int MaxMappedLine = 20;
    private static readonly char[] Alphabet =
    [
        '\'', '"', '`', '$', '@', '-', '/', '*', '#', '(', ')', '\\', '\n', '\r', '\t',
        'a', 'Z', '1', '_', ';', ' ', '中', '\0', '\u0001', '\u0085', '\u2028', '\u2029',
        '\uD83D', '\uDE00', '{', '}', '[', ']', '.', ',', ':', '=',
    ];
    private static readonly string?[] Providers = [null, "pg", "mysql", "sqlite"];
    private static readonly string[] LargeModeCodes = ["L1", "L2", "L7"];

    [Test]
    public async Task ValidatorCore_NeverThrowsAndPreservesInvariants()
    {
        var random = new Random(20261208);
        var failures = new List<string>();
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            string sql = RandomSql(random);
            string? provider = Providers[iteration % Providers.Length];
            failures.AddRange(CheckValidatorInvariants(sql, provider, random, iteration));
        }
        await Assert.That(string.Join(" | ", failures.Take(20))).IsEmpty();
    }

    /// <summary>Render 的范围不变量：不抛异常、输出头合法、Issue 落在原始内容范围内。
    /// 字节级的段映射语义由 SqlDiagnosticsAdversarialTests 的逐点用例锁定，本 fuzz 不重复声称。</summary>
    [Test]
    public async Task Render_NeverThrowsAndKeepsIssuesWithinOriginalContent()
    {
        var random = new Random(20261209);
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-fuzz");
        string fullPath = Path.Combine(projectDir, "q.sql");
        var failures = new List<string>();
        for (int iteration = 0; iteration < Iterations / 4; iteration++)
        {
            string original = RandomSql(random);
            string providerName = (iteration % 4) switch
            {
                0 => "pg",
                1 => "mysql",
                2 => "sqlite",
                _ => "postgresql",
            };
            failures.AddRange(CheckRenderInvariants(original, providerName, projectDir, fullPath, iteration));
        }
        await Assert.That(string.Join(" | ", failures.Take(20))).IsEmpty();
    }

    private static List<string> CheckValidatorInvariants(
        string sql, string? provider, Random random, int iteration)
    {
        var failures = new List<string>();
        var full = SqlLexicalValidator.ValidateCore(
            sql, provider, lineMap: null, largeFileMode: false).ToArray();
        var again = SqlLexicalValidator.ValidateCore(
            sql, provider, lineMap: null, largeFileMode: false).ToArray();
        if (!full.SequenceEqual(again))
            failures.Add($"{iteration}: 同一输入两次扫描结果不一致（确定性破坏）");

        CheckIssueBounds(failures, sql, full, iteration);
        CheckLineMap(failures, sql, provider, random, iteration);
        CheckLargeMode(failures, sql, provider, full, iteration);
        return failures;
    }

    private static void CheckIssueBounds(
        List<string> failures, string sql, SqlLexicalValidator.SqlIssue[] issues, int iteration)
    {
        foreach (SqlLexicalValidator.SqlIssue issue in issues)
        {
            if (issue.Offset < 0 || issue.Length <= 0 || issue.Offset + issue.Length > sql.Length)
            {
                failures.Add($"{iteration}: 越界 offset={issue.Offset} length={issue.Length} sql={SqlTestText.Escape(sql)}");
            }
            if (issue.SourceLine < 0 || issue.SourceColumn < 0 || string.IsNullOrEmpty(issue.Code))
                failures.Add($"{iteration}: 非法码/行列 code={issue.Code} line={issue.SourceLine} col={issue.SourceColumn}");
        }
    }

    private static void CheckLineMap(
        List<string> failures, string sql, string? provider, Random random, int iteration)
    {
        int[] lineMap = RandomLineMap(random, sql);
        var mapped = SqlLexicalValidator.ValidateCore(
            sql, provider, lineMap, largeFileMode: false).ToArray();
        foreach (SqlLexicalValidator.SqlIssue issue in mapped)
        {
            int resolvedLine = ResolvedLineOf(sql, issue.Offset);
            int expectedLine = resolvedLine < lineMap.Length ? lineMap[resolvedLine] : resolvedLine;
            if (issue.SourceLine != expectedLine)
                failures.Add($"{iteration}: lineMap 映射 {issue.SourceLine} ≠ {expectedLine} sql={SqlTestText.Escape(sql)}");
        }
    }

    private static void CheckLargeMode(
        List<string> failures, string sql, string? provider, SqlLexicalValidator.SqlIssue[] full, int iteration)
    {
        var large = SqlLexicalValidator.ValidateCore(
            sql, provider, lineMap: null, largeFileMode: true).ToArray();
        var expected = full.Where(issue => LargeModeCodes.Contains(issue.Code, StringComparer.Ordinal)).ToArray();
        if (!large.SequenceEqual(expected))
        {
            failures.Add(
                $"{iteration}: largeFileMode 结果不等于 L1/L2/L7 子集："
                + $"large={large.Describe()} full={full.Describe()}");
        }
    }

    private static List<string> CheckRenderInvariants(
        string original, string providerName, string projectDir, string fullPath, int iteration)
    {
        var failures = new List<string>();
        var model = new SqlFileEmitter.SqlFileMethodModel(
            "hint", null, "Queries", "Get", "q.sql", providerName);
        var texts = ImmutableArray.Create(
            new SqlFileEmitter.SqlFileContent(fullPath, SqlTestText.NormalizeNewlines(original), original));
        SqlFileEmitter.SqlFileRenderResult result =
            SqlFileEmitter.Render(model, texts, projectDir, sqlChecksEnabled: true);

        if (string.IsNullOrEmpty(result.Source)
            || !result.Source.Contains("// <auto-generated/>", StringComparison.Ordinal))
        {
            failures.Add($"{iteration}: Render 输出不是合法生成物头 sql={SqlTestText.Escape(original)}");
        }

        int lineCount = SourceLineCount(original);
        foreach (SqlLexicalValidator.SqlIssue issue in result.Issues)
        {
            if (issue.Offset < 0 || issue.Offset > original.Length)
                failures.Add($"{iteration}: 源偏移越界 {issue.Offset}/{original.Length} sql={SqlTestText.Escape(original)}");
            if (issue.SourceLine < 0 || issue.SourceLine >= lineCount)
                failures.Add($"{iteration}: 源行越界 {issue.SourceLine}/{lineCount} sql={SqlTestText.Escape(original)}");
            if (issue.SourceColumn < 0)
                failures.Add($"{iteration}: 源列越界 {issue.SourceColumn} sql={SqlTestText.Escape(original)}");
        }
        return failures;
    }

    private static string RandomSql(Random random)
    {
        int length = random.Next(0, MaxLength);
        var buffer = new char[length];
        for (int i = 0; i < length; i++)
            buffer[i] = Alphabet[random.Next(Alphabet.Length)];
        return new string(buffer);
    }

    private static int[] RandomLineMap(Random random, string sql)
    {
        int lineCount = 1 + sql.Count(static ch => ch == '\n');
        int length = random.Next(0, lineCount + 3);
        var map = new int[length];
        for (int i = 0; i < length; i++)
            map[i] = random.Next(0, MaxMappedLine);
        return map;
    }

    private static int ResolvedLineOf(string sql, int offset)
    {
        int line = 0;
        for (int i = 0; i < offset && i < sql.Length; i++)
        {
            if (sql[i] == '\n') line++;
        }
        return line;
    }

    /// <summary>原始文本的行数：Roslyn/SourceText 把 \r\n、\r、\n 都视为换行；
    /// 只数 \n 会在含孤 \r 的文件上低估行数（fuzz 实测发现），导致源行越界误报。</summary>
    private static int SourceLineCount(string text)
    {
        int count = 1;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                count++;
            }
            else if (text[i] == '\n')
            {
                count++;
            }
            i++;
        }
        return count;
    }
}
