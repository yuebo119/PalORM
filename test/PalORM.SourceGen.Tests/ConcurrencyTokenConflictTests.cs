using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>C06（2026-12-12 全量重读审计缺陷 15 核实）：并发令牌与 [Computed]/[Converter] 同列
/// 的互斥规则。
/// <para>核实结论：既有规则（PALORM012/013/024）没有拦这两种组合。【Computed】列由数据库
/// 生成、不可写，而令牌的 UPDATE 在 SQL 侧自增（SET token = token + 1）——三方言运行时均报
/// "生成列不可更新"；【Converter】把 int/long 令牌映射到非数值 provider 类型时，SQL 侧
/// token + 1 不可执行。两条都用 PALORM012（"Concurrency token is not supported"）报出，
/// 不新增诊断号（065/066 已分配给 C02/G06）。</para></summary>
public sealed class ConcurrencyTokenConflictTests
{
    [Test]
    public async Task PALORM012_ComputedToken_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("version")]
                [Computed("nextval('v')")]
                [ConcurrencyCheck]
                public int Version { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM012")).IsTrue();
    }

    [Test]
    public async Task PALORM012_ConverterToNonNumericProviderToken_Reports()
    {
        const string source = """
            using PalORM;
            public sealed class IntToStringConverter : IValueConverter<int, string>
            {
                public string ToProvider(int value) => value.ToString();
                public int FromProvider(string value) => int.Parse(value);
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("version")]
                [Converter(typeof(IntToStringConverter))]
                [ConcurrencyCheck]
                public int Version { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM012")).IsTrue();
    }

    [Test]
    public async Task PALORM012_ConverterToNumericProviderToken_DoesNotReport()
    {
        // 负向对照：int→long 的 Converter 仍是数值 provider 类型，SQL 侧 token + 1 可执行
        const string source = """
            using PalORM;
            public sealed class IntToLongConverter : IValueConverter<int, long>
            {
                public long ToProvider(int value) => value;
                public int FromProvider(long value) => (int)value;
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("version")]
                [Converter(typeof(IntToLongConverter))]
                [ConcurrencyCheck]
                public int Version { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM012")).IsFalse();
    }
}
