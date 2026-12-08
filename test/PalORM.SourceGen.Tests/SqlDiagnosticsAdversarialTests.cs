using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace PalORM.SourceGen.Tests;

/// <summary>方案改动的对抗性测试：专攻词法器状态机边界、生成器诊断的开关/缓存语义、
/// 分析器调用形态覆盖与文档门禁的判别力。每个用例都对应一个可被攻破的假设。</summary>
public sealed class SqlDiagnosticsAdversarialTests
{
    [Test]
    [Arguments("SELECT \"don't panic\"", "pg")]
    [Arguments("SELECT 'a \"b'", "mysql")]
    [Arguments("SELECT `a'b`", "mysql")]
    [Arguments("SELECT 'a \"b\" c'", null)]
    [Arguments("SELECT \"a 'b' c\"", "sqlite")]
    [Arguments("", null)]
    [Arguments("   \n\t", "pg")]
    [Arguments("-- only comment\n/* block */", "mysql")]
    [Arguments("/* outer /* inner */ outer */", "pg")]
    public async Task CleanInputs_ProduceNoIssues(string sql, string? provider)
    {
        // 引号状态互斥 + 空/纯注释输入：合法形态必须零误报。
        var issues = SqlLexicalValidator.Validate(sql, provider, lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(Describe(issues));
    }

    [Test]
    [Arguments("SELECT 'a\\\\';", "mysql", false)]     // 两个反斜杠：偶数，引号正常闭合
    [Arguments("SELECT 'a\\\\\\'", "mysql", true)]    // 三个反斜杠：奇数，转义掉闭合引号
    [Arguments("SELECT E'a\\\\';", "pg", false)]      // PG E'' 两个反斜杠
    [Arguments("SELECT E'a\\\\\\'", "pg", true)]      // PG E'' 三个反斜杠
    public async Task BackslashEscapeParity_IsRespected(string sql, string provider, bool expectsUnclosed)
    {
        var issues = SqlLexicalValidator.Validate(sql, provider, lineMap: null).ToArray();
        await Assert.That(issues.Any(i => i.Code == "L2")).IsEqualTo(expectsUnclosed)
            .Because($"{sql} 的奇偶判定错误：{Describe(issues)}");
    }

    [Test]
    [Arguments("SELECT \"\"\"\"", 0)]   // 开 + "" 转义 + 关：合法
    [Arguments("SELECT \"\"\"", 1)]     // 开 + "" 转义，无关闭引号
    [Arguments("SELECT `a``b`", 0)]     // 反引号内转义一个反引号
    public async Task QuoteRuns_ArePaired(string sql, int expectedL3OrL4)
    {
        var issues = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null)
            .ToArray()
            .Where(i => i.Code is "L3" or "L4")
            .ToArray();
        await Assert.That(issues.Length).IsEqualTo(expectedL3OrL4).Because(Describe(issues));
    }

    [Test]
    [Arguments("SELECT $Tag1$ x $Tag1$")]
    [Arguments("SELECT $1tag$ x $1tag$")]
    [Arguments("SELECT $a$ $b$ $a$")]
    public async Task DollarTag_Edges_DoNotProduceIssues(string sql)
    {
        var issues = SqlLexicalValidator.Validate(sql, "pg", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(Describe(issues));
    }

    [Test]
    public async Task MySql_QuotedUserVariables_AreNotMalformedPlaceholders()
    {
        // MySQL 合法用户变量：@'my-var'、@"my-var"、@`my-var`；引号内转义按字符串规则处理。
        const string sql = "SELECT @'my-var', @'my''var', @\"my-var\", @`my-var`";
        var issues = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(Describe(issues));
    }

    [Test]
    public async Task SectionLineMap_WithLeadingAndTrailingBlankLines()
    {
        // 段首空白行被跳过、段尾空白行被 TrimEnd；诊断仍指向原始文件的真实行。
        const string content = "-- @pg\n\n\nSELECT 'open\n\n\n-- @mysql\nSELECT 2";
        SqlLexicalValidator.SqlIssue issue = RenderSingleIssue(content, "pg");
        await Assert.That(issue.SourceLine).IsEqualTo(3);
        await Assert.That(issue.SourceColumn).IsEqualTo(7);
    }

    [Test]
    public async Task SectionLineMap_MultipleSectionsAndCrLf()
    {
        const string content = "-- @pg\r\nSELECT 1;\r\n-- @mysql\r\nSELECT 2;\r\n-- @all\r\nSELECT 'open\r\n";
        SqlLexicalValidator.SqlIssue issue = RenderSingleIssue(content, "pg");
        // @all 段与 @pg 段都包含；错误在原始文件第 6 行（0 基 5）。
        await Assert.That(issue.SourceLine).IsEqualTo(5);
        await Assert.That(issue.SourceColumn).IsEqualTo(7);
    }

    [Test]
    public async Task IncrementalCache_ReplaysGeneratorDiagnostics()
    {
        // 增量缓存命中时诊断必须重放，否则第二次构建静默丢失 061。
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-adversarial");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "IncrementalDiagConsumer");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.Single().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()],
            [new TestAdditionalText(fullPath, "SELECT 'open")],
            parseOptions: parseOptions,
            optionsProvider: TestConfigOptionsProvider.Create(options));

        driver = driver.RunGenerators(compilation);
        int first = driver.GetRunResult().Diagnostics.Count(d => d.Id == "PALORM061");
        driver = driver.RunGenerators(compilation);
        int second = driver.GetRunResult().Diagnostics.Count(d => d.Id == "PALORM061");

        await Assert.That(first).IsEqualTo(1);
        await Assert.That(second).IsEqualTo(1).Because("缓存命中时诊断必须随输出重放");
    }

    [Test]
    public async Task FullSwitch_StillReportsStructuralErrors()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 'open", sqlChecks: "full");
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsTrue();
    }

    [Test]
    public async Task UnknownSwitchValue_DefaultsToEnabled()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 'open", sqlChecks: "lexcial-typo");
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsTrue();
    }

    [Test]
    public async Task EditorConfigSeverityNone_DoesNotSuppressGeneratorDiagnostic()
    {
        // 真实 MSBuild 探针（2026-12-08）确认：Roslyn 不把源生成器诊断纳入 .editorconfig
        // 严重度配置。061/062 的关闭通道是 PalORMSqlChecks=off（全局）或
        // <NoWarn>PALORM061</NoWarn>（逐条，NoWarn 实测有效）；本测试锁定该实际行为，
        // 若 Roslyn 未来支持应用错误，这里会先红并提醒更新文档。
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            "SELECT 'open",
            fileConfig: new Dictionary<string, string>
            {
                ["dotnet_diagnostic.PALORM061.severity"] = "none",
            });
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsTrue()
            .Because("生成器诊断不参与 .editorconfig 严重度过滤，不应被 none 关闭");
    }

    [Test]
    public async Task EditorConfigSeverityError_DoesNotAffectDegradedInfo()
    {
        // 同前：生成器诊断不参与 .editorconfig，降级 Info 不会被同 ID 的 error 配置提升。
        // 若未来 Roslyn 支持，本测试与上一条一起提醒重新评估同 ID 双描述符的耦合风险。
        string sql = new string('a', SqlLexicalValidator.LargeFileThreshold) + " @1";
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            sql,
            fileConfig: new Dictionary<string, string>
            {
                ["dotnet_diagnostic.PALORM061.severity"] = "error",
            });
        var degraded = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(degraded.Severity).IsEqualTo(DiagnosticSeverity.Info);
    }

    [Test]
    public async Task MultiByteBeforeError_DoesNotShiftColumn()
    {
        // 列按 UTF-16 码元计数（与 Roslyn LinePosition.Character 一致），中文字符不额外占位。
        const string sql = "SELECT '中文' AS a, 'open";
        var issue = SqlLexicalValidator.Validate(sql, null, lineMap: null)
            .ToArray()
            .Single(i => i.Code == "L2");
        await Assert.That(issue.SourceColumn).IsEqualTo(18);
    }

    [Test]
    public async Task ChangingSqlChecksOption_InvalidatesIncrementalPipeline()
    {
        // 总开关从 off 改回默认值必须让管线失效并重新报 061；否则开关只影响首次运行。
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-adversarial");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        var baseOptions = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var offOptions = new Dictionary<string, string>(baseOptions)
        {
            ["build_property.PalORMSqlChecks"] = "off",
        };
        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "SqlChecksSwitchConsumer");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.Single().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()],
            [new TestAdditionalText(fullPath, "SELECT 'open")],
            parseOptions: parseOptions,
            optionsProvider: TestConfigOptionsProvider.Create(offOptions));

        driver = driver.RunGenerators(compilation);
        int offCount = driver.GetRunResult().Diagnostics.Count(d => d.Id == "PALORM061");

        driver = driver.WithUpdatedAnalyzerConfigOptions(TestConfigOptionsProvider.Create(baseOptions));
        driver = driver.RunGenerators(compilation);
        int defaultCount = driver.GetRunResult().Diagnostics.Count(d => d.Id == "PALORM061");

        await Assert.That(offCount).IsEqualTo(0);
        await Assert.That(defaultCount).IsEqualTo(1)
            .Because("属性变化必须让增量管线失效并重新执行检查");
    }

    private static SqlLexicalValidator.SqlIssue RenderSingleIssue(string sqlContent, string provider)
    {
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-render-adversarial");
        string fullPath = Path.Combine(projectDir, "q.sql");
        var model = new SqlFileEmitter.SqlFileMethodModel(
            "hint", null, "Queries", "Get", "q.sql", provider);
        var texts = ImmutableArray.Create(
            new SqlFileEmitter.SqlFileContent(fullPath, Normalize(sqlContent), sqlContent));
        SqlFileEmitter.SqlFileRenderResult result =
            SqlFileEmitter.Render(model, texts, projectDir, sqlChecksEnabled: true);
        return result.Issues.ToArray().Single(i => i.Code == "L2");
    }

    private static string Normalize(string content)
        => content.Contains('\r', StringComparison.Ordinal)
            ? content.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
            : content;

    private static GeneratorTestHost.GeneratorResult RunWithSql(
        string sql,
        string? sqlChecks = null,
        IReadOnlyDictionary<string, string>? fileConfig = null)
    {
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-adversarial");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        if (sqlChecks is not null)
            options["build_property.PalORMSqlChecks"] = sqlChecks;

        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "SqlFileAdversarialConsumer");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.Single().Options;
        AnalyzerConfigOptionsProvider configProvider = fileConfig is null
            ? TestConfigOptionsProvider.Create(options)
            : new AdditionalTextConfigOptionsProvider(options, fileConfig);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()],
            [new TestAdditionalText(fullPath, sql)],
            parseOptions: parseOptions,
            optionsProvider: configProvider);
        driver = driver.RunGenerators(compilation);

        return new GeneratorTestHost.GeneratorResult(
            compilation,
            driver.GetRunResult().Results
                .SelectMany(static r => r.GeneratedSources)
                .ToDictionary(static g => g.HintName, static g => g.SourceText.ToString(), StringComparer.Ordinal),
            driver.GetRunResult().Diagnostics);
    }

    private static string Describe(IReadOnlyList<SqlLexicalValidator.SqlIssue> issues)
        => string.Join("; ", issues.Select(issue =>
            $"{issue.Code}@{issue.SourceLine}:{issue.SourceColumn} {issue.Message}"));

    /// <summary>为 AdditionalText 提供 .editorconfig 风格选项（severity 配置按文件生效）。</summary>
    private sealed class AdditionalTextConfigOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _global;
        private readonly AnalyzerConfigOptions _file;

        public AdditionalTextConfigOptionsProvider(
            IReadOnlyDictionary<string, string> global, IReadOnlyDictionary<string, string> file)
        {
            _global = new DictionaryOptions(global);
            _file = new DictionaryOptions(file);
        }

        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _global;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _file;
    }

    private sealed class DictionaryOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            if (values.TryGetValue(key, out string? found))
            {
                value = found;
                return true;
            }
            value = "";
            return false;
        }
    }
}
