using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>PALORM061/062 的生成器集成测试（方案 §7 验证层）：用 GeneratorTestHost 构造
/// 错误 AdditionalText 夹具，断言触发/不触发、位置（.sql 行列）、失败语义与总开关。</summary>
public sealed class SqlFileDiagnosticsTests
{
    [Test]
    public async Task StructuralError_ReportsPalorm061_AtSqlFileLine()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 1;\nSELECT 'open");

        var diagnostic = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(1);
        await Assert.That(diagnostic.Location.GetLineSpan().Path).EndsWith("get.sql");
        // 原则 9：消息不嵌 SQL 原文
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .DoesNotContain("SELECT 'open");
    }

    [Test]
    public async Task StructuralError_KeepsOriginalSourceInsteadOfObsoletePlaceholder()
    {
        // 方案 §4.5：词法 Error 时生成物保持原文，不叠加 GenerateError 的 Obsolete 占位
        //（否则同一根因出现 061 + CS0619 两处错误）。
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 1;\nSELECT 'open");

        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];
        await Assert.That(generated).Contains("SELECT 'open");
        await Assert.That(generated).DoesNotContain("Obsolete(");
    }

    [Test]
    public async Task MalformedPlaceholder_ReportsPalorm062_Warning()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT @1");

        var diagnostic = result.Diagnostics.Single(d => d.Id == "PALORM062");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsFalse();
    }

    [Test]
    public async Task LegalSql_WithProviderSections_IsWarningFree()
    {
        const string sql = """
            -- @pg
            SELECT E'it\'s', $$body$$ FROM "Weird Table" WHERE id = @p0;
            -- @mysql
            SELECT 'it\'s', `col` FROM `tbl` WHERE id = @p0;
            -- @sqlite
            SELECT 'it''s', @p0;
            """;

        GeneratorTestHost.GeneratorResult result = RunWithSql(sql, provider: "pg");

        await Assert.That(result.Diagnostics.Length).IsEqualTo(0)
            .Because(string.Join("; ", result.Diagnostics.Select(d => d.ToString())));
    }

    [Test]
    public async Task ProviderSectionLineMap_MapsDiagnosticToOriginalFileLine()
    {
        // Resolved 只含 @pg 段；未闭合引号在原始文件第 3 行（0 基 2）。
        const string sql = """
            -- @pg
            SELECT 1;
            SELECT 'open
            -- @mysql
            SELECT 2;
            """;

        GeneratorTestHost.GeneratorResult result = RunWithSql(sql, provider: "pg");

        var diagnostic = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(2);
    }

    [Test]
    public async Task CrLfFile_DiagnosticSpanUsesOriginalOffsets()
    {
        // 内容在生成器内归一为 LF，但诊断 TextSpan 必须按原始 CRLF 文件回算，
        // 否则 IDE 高亮错位（CRLF 每行多 1 字节）。引号绝对偏移 = 9 + 2 + 7 = 18。
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 1;\r\nSELECT 'open");

        var diagnostic = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(1);
        await Assert.That(diagnostic.Location.SourceSpan.Start).IsEqualTo(18);
    }

    [Test]
    public async Task ChecksCanBeDisabled_WithPalORMSqlChecksOff()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 'open", sqlChecks: "off");

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsFalse();
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM062")).IsFalse();
    }

    [Test]
    public async Task UnrecognizedProvider_UsesExistingObsoleteChannel_NotPalorm061()
    {
        // L9：Provider 名非法走既有 GenerateError 通道（Obsolete 占位 + CS0619），
        // 不新增诊断 ID，也不进入 061 用例（方案 §4.2）。
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT 1;", provider: "postgres");

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM061")).IsFalse();
        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];
        await Assert.That(generated).Contains("Obsolete(");
    }

    [Test]
    public async Task LargeFile_DegradesChecksAndEmitsInfo()
    {
        // 方案 §4.6：超过 256KB 只跑 L1/L2/L7，并发一条 Info 说明已降级。
        string sql = new string('a', SqlLexicalValidator.LargeFileThreshold) + " @1";

        GeneratorTestHost.GeneratorResult result = RunWithSql(sql);

        var info = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(info.Severity).IsEqualTo(DiagnosticSeverity.Info);
        await Assert.That(info.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("256 KB");
        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM062")).IsFalse();
    }

    [Test]
    public async Task ControlCharacter_ReportsPalorm061()
    {
        GeneratorTestHost.GeneratorResult result = RunWithSql("SELECT\u0001 1");

        var diagnostic = result.Diagnostics.Single(d => d.Id == "PALORM061");
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Contains("control character");
    }

    private static GeneratorTestHost.GeneratorResult RunWithSql(
        string sql,
        string? provider = null,
        string? sqlChecks = null)
    {
        string source = provider is null
            ? """
              using PalORM;
              public static partial class Queries
              {
                  [SqlFile("Queries/get.sql")]
                  public static partial string Get();
              }
              """
            : $$"""
               using PalORM;
               public static partial class Queries
               {
                   [SqlFile("Queries/get.sql", Provider = "{{provider}}")]
                   public static partial string Get();
               }
               """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-diagnostics");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        if (sqlChecks is not null)
            options["build_property.PalORMSqlChecks"] = sqlChecks;

        return GeneratorTestHost.RunGenerator(
            source, "SqlFileDiagnosticsConsumer", options,
            [new TestAdditionalText(fullPath, sql)]);
    }
}
