using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>C02（2026-12-12 全量重读审计缺陷 3）：SaveAsync（UPSERT）对带非主键唯一索引的
/// 实体报 PALORM065（Warning）——MySQL 的 ON DUPLICATE KEY UPDATE 命中任意唯一键（可能更新
/// 主键不同的既有行），PG/SQLite 抛唯一约束异常；分析器无 Provider 信息，按 Warning 提示。
/// 三方言实际行为由 <c>SaveUniqueIndexConflictDialectTests</c> 锁定。</summary>
public sealed class SaveWithSecondaryUniqueIndexTests
{
    private const string CallSite = """
        public static class C
        {
            static void M<TProvider>(DataSession<TProvider> s, E entity)
                where TProvider : IDbProvider
            {
                _ = s.SaveAsync(entity);
            }
        }
        """;

    [Test]
    public async Task PALORM065_UniqueColumn_SaveAsync_ReportsWarning()
    {
        string source = $$"""
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Unique] public string Email { get; set; } = "";
            }
            {{CallSite}}
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM065")).IsTrue();
        await Assert.That(diagnostics.Single(static d => d.Id == "PALORM065").Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
    }

    [Test]
    public async Task PALORM065_UniqueCompositeIndex_SaveAsync_ReportsWarning()
    {
        string source = $$"""
            using PalORM;
            [Table("t")]
            [Index("ux_t_a_b", "A", "B", Unique = true)]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("A")] public string A { get; set; } = "";
                [Column("B")] public string B { get; set; } = "";
            }
            {{CallSite}}
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM065")).IsTrue();
    }

    [Test]
    public async Task PALORM065_PlainEntity_SaveAsync_IsSilent()
    {
        string source = $$"""
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            {{CallSite}}
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM065")).IsFalse();
    }
}
