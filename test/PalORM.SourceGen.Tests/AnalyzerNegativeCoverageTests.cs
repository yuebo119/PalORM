using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>诊断负向覆盖补齐（2026-12-08 测试系统审计）：下列规则此前只有正向
/// 触发用例，没有"合法形状不误报"的独立用例，属于覆盖假绿。每条用例只断言目标
/// 诊断不出现，不承担其他规则的回归。
/// <para>负向恒真防线：负向断言在源码编译失败时也会通过（分析器根本没跑），
/// 因此每条用例同时断言零编译错误——本文件的夹具是纯实体声明，应完整编译。</para></summary>
public sealed class AnalyzerNegativeCoverageTests
{
    [Test]
    public async Task ForeignKeyWithOnDelete_DoesNotReportPalorm004()
    {
        const string source = """
            using PalORM;
            [Table("customers")]
            public sealed class Customer { [Key] public long Id { get; set; } }
            [Table("orders")]
            public sealed class Order
            {
                [Key] public long Id { get; set; }
                [Column("customer_id")]
                [ForeignKey("customers", "id", OnDelete = DeleteAction.Cascade)]
                public long CustomerId { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM004")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }

    [Test]
    public async Task SingleValidConcurrencyToken_DoesNotReportPalorm012Or013()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] public int Version { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM012")).IsFalse();
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM013")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }

    [Test]
    public async Task SinglePrimaryKey_DoesNotReportPalorm019()
    {
        const string source = """
            using PalORM;
            [Table("order_lines")]
            public sealed class OrderLine
            {
                [Key] public long OrderId { get; set; }
                [Column("line_no")] public long LineNo { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM019")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }

    [Test]
    public async Task RequiredOnNonNullableString_DoesNotReportPalorm037()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Required] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(
                source, nullableContextOptions: NullableContextOptions.Enable);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM037")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }

    [Test]
    public async Task ProjectionWithoutTable_DoesNotReportPalorm049()
    {
        const string source = """
            using PalORM;
            [Projection]
            public readonly record struct ProjectionRow(long Id, string Name);
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM049")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }

    [Test]
    public async Task ProjectionWithoutOwnedJson_DoesNotReportPalorm050()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed class ProjectionRow
            {
                [Column("id")] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM050")).IsFalse();
        await Assert.That(compileErrors).IsEmpty().Because("负向断言在编译失败时会恒真");
    }
}
