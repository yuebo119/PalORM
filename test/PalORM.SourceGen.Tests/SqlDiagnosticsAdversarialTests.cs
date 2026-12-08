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
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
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
            .Because($"{sql} 的奇偶判定错误：{issues.Describe()}");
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
        await Assert.That(issues.Length).IsEqualTo(expectedL3OrL4).Because(issues.Describe());
    }

    [Test]
    [Arguments("SELECT $Tag1$ x $Tag1$")]
    [Arguments("SELECT $1tag$ x $1tag$")]
    [Arguments("SELECT $a$ $b$ $a$")]
    public async Task DollarTag_Edges_DoNotProduceIssues(string sql)
    {
        var issues = SqlLexicalValidator.Validate(sql, "pg", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
    }

    [Test]
    public async Task MySql_QuotedUserVariables_AreNotMalformedPlaceholders()
    {
        // MySQL 合法用户变量：@'my-var'、@"my-var"、@`my-var`；引号内转义按字符串规则处理。
        const string sql = "SELECT @'my-var', @'my''var', @\"my-var\", @`my-var`";
        var issues = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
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
    public async Task RepeatedRuns_KeepDiagnostics()
    {
        // 同一 driver 对同一编译连续运行两次，诊断不得丢失。本测试不声称"缓存命中"：
        // Roslyn 公开面没有稳定的缓存命中信号，只验证可观察的重复运行行为。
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

    [Test]
    [Arguments("SELECT @5 AS abs5")]
    [Arguments("SELECT @(-5) AS abs_neg")]
    [Arguments("SELECT @\"col\" FROM t")]
    [Arguments("SELECT @'5'::int AS abs_str")]
    public async Task PostgresPrefixOperatorForms_AreNotPlaceholders(string sql)
    {
        // PG 的 @ 是前缀运算符：@5、@(-5)、@"col"、@'5' 在真实 PG 18.6 实测可执行。
        // L8 在 pg 下必须排除这些操作数起始形态，否则合法 PG SQL 会被 062 误报。
        var l8 = SqlLexicalValidator.Validate(sql, "pg", lineMap: null)
            .ToArray()
            .Where(issue => issue.Code == "L8")
            .ToArray();
        await Assert.That(l8.Length).IsEqualTo(0).Because(l8.Describe());
    }

    [Test]
    public async Task MySqlDoubleQuotedString_SupportsBackslashEscapes()
    {
        // MySQL 默认模式下 "..." 是字符串且支持反斜杠转义；\" 不应被当作闭合引号。
        const string sql = "SELECT \"a\\\"b\" AS c";
        var issues = SqlLexicalValidator.Validate(sql, "mysql", lineMap: null).ToArray();
        await Assert.That(issues.Length).IsEqualTo(0).Because(issues.Describe());
    }

    [Test]
    public async Task TwoSqlFileMethods_SameInvalidFile_ReportOneDiagnostic()
    {
        // 同一 .sql 被两个 [SqlFile] 方法引用时，同一位置的 061 不应重复上报。
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            "SELECT 'open",
            extraMethod: """[SqlFile("Queries/get.sql")] public static partial string Get2();""");
        await Assert.That(result.Diagnostics.Count(d => d.Id == "PALORM061")).IsEqualTo(1);
    }

    [Test]
    public async Task TwoProviders_SameAllSectionError_ReportOneDiagnostic()
    {
        // 不同 Provider 解析同一 @all 段，同一位置的同一错误只报一次。
        const string extra = """[SqlFile("Queries/get.sql", Provider = "mysql")] public static partial string Get2();""";
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            "-- @all\nSELECT 'open", extraMethod: extra);
        await Assert.That(result.Diagnostics.Count(d => d.Id == "PALORM061")).IsEqualTo(1);
    }

    [Test]
    public async Task TwoProviders_DifferentSectionErrors_ReportBoth()
    {
        // 去重不能把不同 Provider 段里的不同问题合并。
        const string extra = """
            [SqlFile("Queries/get.sql", Provider = "pg")] public static partial string GetPg();
            [SqlFile("Queries/get.sql", Provider = "mysql")] public static partial string GetMy();
            """;
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            "-- @pg\nSELECT 'open\n-- @mysql\nSELECT @1", extraMethod: extra);
        await Assert.That(result.Diagnostics.Count(d => d.Id == "PALORM061")).IsEqualTo(1);
        await Assert.That(result.Diagnostics.Count(d => d.Id == "PALORM062")).IsEqualTo(1);
    }

    private static SqlLexicalValidator.SqlIssue RenderSingleIssue(string sqlContent, string provider)
    {
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-render-adversarial");
        string fullPath = Path.Combine(projectDir, "q.sql");
        var model = new SqlFileEmitter.SqlFileMethodModel(
            "hint", null, "Queries", "Get", "q.sql", provider);
        var texts = ImmutableArray.Create(
            new SqlFileEmitter.SqlFileContent(fullPath, SqlTestText.NormalizeNewlines(sqlContent), sqlContent));
        SqlFileEmitter.SqlFileRenderResult result =
            SqlFileEmitter.Render(model, texts, projectDir, sqlChecksEnabled: true);
        return result.Issues.ToArray().Single(i => i.Code == "L2");
    }

    private static GeneratorTestHost.GeneratorResult RunWithSql(
        string sql,
        string? sqlChecks = null,
        IReadOnlyDictionary<string, string>? fileConfig = null,
        string extraMethod = "",
        string? provider = null)
    {
        string sqlFileAttribute = provider is null
            ? """[SqlFile("Queries/get.sql")]"""
            : $$"""[SqlFile("Queries/get.sql", Provider = "{{provider}}")]""";
        string source = $$"""
            using PalORM;
            public static partial class Queries
            {
                {{sqlFileAttribute}}
                public static partial string Get();
                {{extraMethod}}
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
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out Compilation outputCompilation, out _);
        GeneratorDriverRunResult runResult = driver.GetRunResult();

        return new GeneratorTestHost.GeneratorResult(
            (CSharpCompilation)outputCompilation,
            runResult.Results
                .SelectMany(static r => r.GeneratedSources)
                .ToDictionary(static g => g.HintName, static g => g.SourceText.ToString(), StringComparer.Ordinal),
            runResult.Diagnostics);
    }

    [Test]
    public async Task ProviderWithSurroundingWhitespace_IsNormalized()
    {
        // 属性值两侧空白不应被当成未识别 Provider；与 NormalizeProvider 的 Trim 同口径。
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 1;", provider: " pg ");

        string source = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];
        await Assert.That(source).DoesNotContain("Obsolete(");
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsFalse();
    }

    [Test]
    public async Task BlankProvider_BehavesAsUnspecified()
    {
        // 空白 Provider 等价于未指定：只取 @all 段，不把空串当成非法 Provider。
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            "-- @all\nSELECT 1;\n-- @pg\nSELECT 2;",
            provider: "   ");

        string source = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];
        await Assert.That(source).DoesNotContain("Obsolete(");
        await Assert.That(source).Contains("SELECT 1;");
        await Assert.That(source).DoesNotContain("SELECT 2;");
    }

    [Test]
    public async Task TwoMethods_SameLargeFile_EmitOneDegradedInfo()
    {
        // 降级提示也按文件去重，避免同一大文件被两个方法引用时出现两条 Info。
        string sql = new string('a', SqlLexicalValidator.LargeFileThreshold) + " @1";
        GeneratorTestHost.GeneratorResult result = RunWithSql(
            sql,
            extraMethod: """[SqlFile("Queries/get.sql")] public static partial string Get2();""");
        int infoCount = result.Diagnostics.Count(
            d => d.Id == "PALORM061" && d.Severity == DiagnosticSeverity.Info);
        await Assert.That(infoCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("pg")]
    [Arguments("mysql")]
    [Arguments("sqlite")]
    public async Task ProviderQueryAsset_ForEachProvider_HasNoIssues(string provider)
    {
        // 仓库真实资产回归：ProviderQuery.sql 的三方言段分别解析后都必须零误报。
        string projectDir = Path.Combine(TestRepo.Root(), "test", "PalORM.Integration.Tests");
        string fullPath = Path.Combine(projectDir, "Queries", "ProviderQuery.sql");
        string original = await File.ReadAllTextAsync(fullPath);
        string normalized = SqlTestText.NormalizeNewlines(original);
        var model = new SqlFileEmitter.SqlFileMethodModel(
            "hint", null, "Queries", "Get", "Queries/ProviderQuery.sql", provider);
        var texts = ImmutableArray.Create(
            new SqlFileEmitter.SqlFileContent(fullPath, normalized, original));

        SqlFileEmitter.SqlFileRenderResult render =
            SqlFileEmitter.Render(model, texts, projectDir, sqlChecksEnabled: true);

        await Assert.That(render.Issues.ToArray().Length).IsEqualTo(0)
            .Because($"{provider}: {render.Issues.ToArray().Describe()}");
    }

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
