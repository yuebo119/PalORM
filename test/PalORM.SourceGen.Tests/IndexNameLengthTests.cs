using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>
/// ITM-874（r23）+ G06（2026-12-09）：索引名长度上限 PALORM052——派生名 ux_{表}_{列} 与
/// 显式 [Index] 名超过最严方言上限（PG 63 字节 / MySQL 64）时编译期 <b>Error</b>。
/// G06 起按 UTF-8 字节数判定（CJK 每字符 3 字节）：字符数判定会放行 40 个 CJK 字符
/// （120 字节）的索引名，迁移期被 PG 截断（截断后可能撞名）或报 1059。
/// </summary>
public sealed class IndexNameLengthTests
{
    private const string LongTable = "very_long_table_name_padding_padding_padding_padding";
    private const string LongColumn = "extremely_long_column_name_padding_padding_padding";

    [Test]
    public async Task PALORM052_DerivedUniqueNameTooLong_ReportsAsError()
    {
        string source = $$"""
            using PalORM;
            [Table("{{LongTable}}")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Unique]
                public string {{LongColumn}} { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM052")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM052").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM052_ExplicitIndexNameTooLong_Reports()
    {
        string longIndexName = new('x', 64);
        string source = $$"""
            using PalORM;
            [Table("t")]
            [Index("{{longIndexName}}", "Name")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM052")).IsTrue();
    }

    /// <summary>G06：40 个 CJK 字符 = 120 UTF-8 字节 &gt; 63——字符数口径（40 &lt; 63）会误放行。</summary>
    [Test]
    public async Task PALORM052_MultibyteNameWithinCharLimit_ButOverByteLimit_Reports()
    {
        string cjkIndexName = new('索', 40);
        await Assert.That(cjkIndexName.Length).IsEqualTo(40);
        await Assert.That(System.Text.Encoding.UTF8.GetByteCount(cjkIndexName)).IsEqualTo(120);

        string source = $$"""
            using PalORM;
            [Table("t")]
            [Index("{{cjkIndexName}}", "Name")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM052")).IsTrue();
    }

    [Test]
    public async Task PALORM052_AtLimitNames_DoNotReport()
    {
        // 派生名恰好 63 字符（ASCII = 63 字节）不报——上限是"超过"而非"达到"；前提长度运行时断言钉住
        const string table = "tbl_63";
        string column = new('c', 53);   // 3 + 6 + 1 + 53 = 63
        await Assert.That($"ux_{table}_{column}".Length).IsEqualTo(63);
        string source = $$"""
            using PalORM;
            [Table("{{table}}")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Unique]
                public string {{column}} { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM052")).IsFalse();
    }
}
