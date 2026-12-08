using System.Text.RegularExpressions;
using PalORM;

namespace PalORM.SourceGen.Tests;

/// <summary>SQL 词法器（PALORM061/062 内核）的语料与矩阵测试（方案 §4.2/§4.3/§4.7）。
/// <para>硬判据：合法语料零误报；非法语料逐项命中且行列正确。语料文件位于
/// TestData/SqlLexical/（每个方言一份，按矩阵逐特性覆盖）；非法用例内联——
/// 未闭合定界符会吞掉后续文本，多条非法构造无法共存于一个文件。</para></summary>
public sealed class SqlLexicalValidatorTests
{
    [Test]
    [Arguments("Legal.Ansi.sql", null)]
    [Arguments("Legal.Pg.sql", "pg")]
    [Arguments("Legal.MySql.sql", "mysql")]
    [Arguments("Legal.Sqlite.sql", "sqlite")]
    public async Task LegalCorpus_HasNoIssues(string fileName, string? provider)
    {
        string path = Path.Combine(CorpusDirectory(), fileName);
        string sql = await File.ReadAllTextAsync(path);

        var issues = SqlLexicalValidator.Validate(sql, provider, lineMap: null).ToArray();

        await Assert.That(issues.Length).IsEqualTo(0)
            .Because($"合法语料零误报是硬判据（{fileName}；实际：{issues.Describe()}）");
    }

    [Test]
    [Arguments("SELECT 1 /* open", null, "L1", 0, 9)]
    [Arguments("/* a\nb", "pg", "L1", 0, 0)]
    [Arguments("SELECT /* open", "mysql", "L1", 0, 7)]
    [Arguments("SELECT 'open", null, "L2", 0, 7)]
    [Arguments("SELECT 'a\nb", null, "L2", 0, 7)]
    [Arguments("SELECT E'open", "pg", "L2", 0, 8)]
    [Arguments("SELECT \"open", null, "L3", 0, 7)]
    [Arguments("SELECT \"a\nb", null, "L3", 0, 7)]
    [Arguments("SELECT \"a\"\"b", null, "L3", 0, 7)]
    [Arguments("SELECT `open", "mysql", "L4", 0, 7)]
    [Arguments("SELECT `a\nb", "sqlite", "L4", 0, 7)]
    [Arguments("SELECT `a``b", "mysql", "L4", 0, 7)]
    [Arguments("SELECT (1", null, "L5", 0, 7)]
    [Arguments("SELECT 1)", null, "L5", 0, 8)]
    [Arguments("SELECT ((1)", null, "L5", 0, 7)]
    [Arguments("SELECT $$open", "pg", "L6", 0, 7)]
    [Arguments("SELECT $tag$open", "pg", "L6", 0, 7)]
    [Arguments("SELECT $a$x$b$", "pg", "L6", 0, 7)]
    [Arguments("SELECT\v 1", null, "L7", 0, 6)]
    [Arguments("SELECT 1\u0001", null, "L7", 0, 8)]
    [Arguments("SELECT\u007F", null, "L7", 0, 6)]
    [Arguments("SELECT\u0085", null, "L7", 0, 6)]
    [Arguments("SELECT @1", null, "L8", 0, 7)]
    [Arguments("SELECT @", null, "L8", 0, 7)]
    [Arguments("SELECT @$x", null, "L8", 0, 7)]
    public async Task InvalidCorpus_ReportsExpectedCodeAtLineAndColumn(
        string sql, string? provider, string code, int expectedLine, int expectedColumn)
    {
        var matches = SqlLexicalValidator.Validate(sql, provider, lineMap: null)
            .ToArray()
            .Where(issue => issue.Code == code)
            .ToArray();

        await Assert.That(matches.Length).IsGreaterThan(0)
            .Because($"应命中 {code}；实际：{SqlLexicalValidator.Validate(sql, provider, lineMap: null).ToArray().Describe()}");
        await Assert.That(matches[0].SourceLine).IsEqualTo(expectedLine);
        await Assert.That(matches[0].SourceColumn).IsEqualTo(expectedColumn);
    }

    [Test]
    public async Task NestedBlockComments_OnlyReportedOnPostgres()
    {
        const string sql = "/* a /* b */";

        var pg = SqlLexicalValidator.Validate(sql, "pg", lineMap: null).ToArray();
        var mysql = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();

        await Assert.That(pg.Any(issue => issue.Code == "L1")).IsTrue();
        await Assert.That(mysql.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Backtick_IsNotADelimiterOnPostgres()
    {
        var issues = SqlLexicalValidator.Validate("SELECT `open", "pg", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0);
    }

    [Test]
    public async Task DollarQuote_IsNotRecognizedOutsidePostgres()
    {
        var mysql = SqlLexicalValidator.Validate("SELECT $$open", "mysql", lineMap: null).ToArray();
        var sqlite = SqlLexicalValidator.Validate("SELECT $$open", "sqlite", lineMap: null).ToArray();
        await Assert.That(mysql.Length).IsEqualTo(0);
        await Assert.That(sqlite.Length).IsEqualTo(0);
    }

    [Test]
    public async Task BackslashEscapes_AreDialectSpecific()
    {
        // MySQL 默认反斜杠转义：\' 不闭合 → L2；SQLite 不开启 → 引号在 \ 后正常闭合。
        const string sql = "SELECT 'a\\'";

        var mysql = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        var sqlite = SqlLexicalValidator.Validate(sql, "sqlite", lineMap: null).ToArray();

        await Assert.That(mysql.Any(issue => issue.Code == "L2")).IsTrue();
        await Assert.That(sqlite.Length).IsEqualTo(0);
    }

    [Test]
    public async Task DashComment_RequiresWhitespaceOnMySql()
    {
        // MySQL 的 --x 不是注释：同一行的单引号进入字符串状态，未闭合即 L2；
        // ANSI 下整行是注释，引号被忽略。
        const string sql = "SELECT 1 --x 'open";

        var mysql = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        var ansi = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();

        await Assert.That(mysql.Any(issue => issue.Code == "L2" && issue.SourceLine == 0)).IsTrue();
        await Assert.That(ansi.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Placeholders_LegalFormsAreNotReported()
    {
        const string sql = "SELECT @p0, @_x, @>, @?, @@version, @-1, @ 1, @user";
        var issues = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
    }

    [Test]
    public async Task PlaceholderInsideStringOrComment_IsNotReported()
    {
        const string sql = "SELECT '@1' AS a; -- @$\n/* @% */ SELECT 1";
        var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
    }

    [Test]
    public async Task ParenthesesInsideStringsAndComments_AreIgnored()
    {
        const string sql = "SELECT '(' AS a, ')' AS b; -- (\n/* ) */ SELECT (1 + 2) AS c";
        var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
    }

    [Test]
    public async Task ControlCharacters_AllowTabLineFeedCarriageReturn()
    {
        var issues = SqlLexicalValidator.Validate("SELECT\t1\r\n2\n", null, lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ControlCharacterPredicate_EqualsIdentifierSafetyWithWhitespaceAllowlist()
    {
        // 方案 §4.2 L7：同谓词、不同放行名单——逐字符锁定与 Core 防线的等价关系。
        for (int code = 0; code <= 0x9F; code++)
        {
            char ch = (char)code;
            bool expected = IdentifierSafety.IsControlChar(ch)
                && ch is not '\t' and not '\n' and not '\r';
            await Assert.That(SqlLexicalValidator.IsForbiddenControlChar(ch)).IsEqualTo(expected)
                .Because($"U+{code:X4} 的判定应与 IdentifierSafety 同谓词并放行 \\t\\n\\r");
        }
    }

    [Test]
    public async Task LargeFileMode_KeepsStructuralAndControlChecks_ButSkipsPlaceholder()
    {
        const string sql = "SELECT @1 'unclosed";

        var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null, largeFileMode: true).ToArray();

        await Assert.That(issues.Any(issue => issue.Code == "L2")).IsTrue();
        await Assert.That(issues.Any(issue => issue.Code == "L8")).IsFalse();
    }

    [Test]
    public async Task LineMap_MapsResolvedLineBackToSourceLine()
    {
        // Resolved 第 0 行来自原文件第 9 行、第 1 行来自第 4 行（模拟 provider 段跳过）。
        int[] lineMap = [9, 4];
        var issues = SqlLexicalValidator.Validate("SELECT 1;\nSELECT 'open", "pg", lineMap).ToArray();

        var issue = issues.Single(i => i.Code == "L2");
        await Assert.That(issue.SourceLine).IsEqualTo(4);
        await Assert.That(issue.SourceColumn).IsEqualTo(7);
    }

    [Test]
    public async Task CrLfAndMultiByte_DoNotShiftColumns()
    {
        const string sql = "SELECT '中文' AS a;\r\nSELECT '未闭合";
        var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();

        var issue = issues.Single(i => i.Code == "L2");
        await Assert.That(issue.SourceLine).IsEqualTo(1);
        await Assert.That(issue.SourceColumn).IsEqualTo(7);
    }

    [Test]
    public async Task ValidateSafely_SwallowsScannerException()
    {
        // 方案 §4.6 fail-open：词法器异常不得阻断构建（异常路径由本测试锁定）。
        EquatableArray<SqlLexicalValidator.SqlIssue> result =
            SqlLexicalValidator.ValidateSafely(static () => throw new InvalidOperationException("probe"));

        await Assert.That(result.ToArray().Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("postgresql", "pg")]
    [Arguments("pg", "pg")]
    [Arguments(" pg ", "pg")]
    [Arguments("MySQL", "mysql")]
    [Arguments("my", "mysql")]
    [Arguments("sqlite", "sqlite")]
    [Arguments("sq", "sqlite")]
    [Arguments("postgres", null)]
    [Arguments("   ", null)]
    [Arguments(null, null)]
    public async Task NormalizeProvider_FollowsSectionWhitelist(string? input, string? expected)
    {
        await Assert.That(SqlLexicalValidator.NormalizeProvider(input)).IsEqualTo(expected);
    }

    [Test]
    public async Task RepositorySqlFiles_AreLexicallyClean()
    {
        // 方案 §4.7 第二层（存量回归）：仓库 .sql 全部为合法语料。
        string[] files =
        [
            "test/PalORM.Integration.Tests/Queries/ProviderQuery.sql",
            "test/PalORM.Integration.Tests/Queries/TestQuery.sql",
            "test/PalORM.PackageConsumer.Aot/Queries/Ping.sql",
        ];
        foreach (string relative in files)
        {
            string sql = await File.ReadAllTextAsync(Path.Combine(TestRepo.Root(), relative));
            var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();
            await Assert.That(issues.Length).IsEqualTo(0).Because($"{relative}: {issues.Describe()}");
        }
    }

    [Test]
    public async Task DocumentationSqlExamples_AreLexicallyClean()
    {
        // 方案 §4.7 第二层：文档 SQL 示例直接调词法器（不经过生成器）。示例是片段，
        // 按最严 profile 扫描——新增方言专用转义应在文档里声明 Provider，或登记到本测试。
        var issuesByFile = new List<string>();
        foreach (string file in EnumerateDocumentation())
        {
            string text = await File.ReadAllTextAsync(file);
            foreach (Match block in Regex.Matches(text, "```sql\\r?\\n(?<body>[\\s\\S]*?)```"))
            {
                string sql = block.Groups["body"].Value;
                var issues = SqlLexicalValidator.Validate(sql, null, lineMap: null).ToArray();
                if (issues.Length > 0)
                    issuesByFile.Add($"{Path.GetFileName(file)}: {issues.Describe()}");
            }
        }
        await Assert.That(string.Join(" | ", issuesByFile)).IsEmpty();
    }

    private static IEnumerable<string> EnumerateDocumentation()
    {
        string root = TestRepo.Root();
        if (Directory.Exists(Path.Combine(root, "docs")))
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories))
                yield return file;
        }
        foreach (string name in (string[])["README.md", "README.en.md"])
        {
            string path = Path.Combine(root, name);
            if (File.Exists(path)) yield return path;
        }
    }

    [Test]
    public async Task LargeFileMode_OnlyReportsL1L2L7()
    {
        // 方案 §4.6：大文件降级只保留 L1/L2/L7；L3/L4/L5/L6/L8 不再上报
        //（状态机仍进入字符串/注释状态，避免其内容污染 L1/L2/L7）。
        await AssertLargeModeCodeAsync("SELECT /* open", null, "L1");
        await AssertLargeModeCodeAsync("SELECT 'open", null, "L2");
        await AssertLargeModeCodeAsync("SELECT\u0001", null, "L7");

        foreach ((string sql, string? provider) in (ValueTuple<string, string?>[])
        [
            ("SELECT \"open", null),
            ("SELECT `open", "mysql"),
            ("SELECT (1", null),
            ("SELECT 1)", null),
            ("SELECT $$open", "pg"),
            ("SELECT @1", null),
        ])
        {
            var issues = SqlLexicalValidator.Validate(
                sql, provider, lineMap: null, largeFileMode: true).ToArray();
            await Assert.That(issues.Length).IsEqualTo(0).Because($"{sql}: {issues.Describe()}");
        }
    }

    private static async Task AssertLargeModeCodeAsync(string sql, string? provider, string code)
    {
        var issues = SqlLexicalValidator.Validate(
            sql, provider, lineMap: null, largeFileMode: true).ToArray();
        await Assert.That(issues.Length).IsEqualTo(1);
        await Assert.That(issues[0].Code).IsEqualTo(code);
    }

    private static string CorpusDirectory()
        => Path.Combine(TestRepo.Root(), "test", "PalORM.SourceGen.Tests", "TestData", "SqlLexical");
}
