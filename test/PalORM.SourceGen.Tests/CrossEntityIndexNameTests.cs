using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>C04（2026-12-12 全量重读审计缺陷 8）：跨实体索引名唯一性——PG/SQLite 的索引名
/// 在 schema/库内唯一，两个实体声明同名索引时后建的 CREATE INDEX 被当作重复对象跳过，
/// 索引静默缺失（迁移返回成功）。分析器按最严格方言口径报 PALORM020；MySQL 的索引名
/// 只在表内唯一，消息中写明该差异。</summary>
public sealed class CrossEntityIndexNameTests
{
    [Test]
    public async Task CrossEntityDuplicateIndexName_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t1")]
            [Index("ix_shared_name", "A")]
            public sealed class E1
            {
                [Key] public long Id { get; set; }
                [Column("A")] public string A { get; set; } = "";
            }
            [Table("t2")]
            [Index("ix_shared_name", "B")]
            public sealed class E2
            {
                [Key] public long Id { get; set; }
                [Column("B")] public string B { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM020")).IsTrue();
    }

    [Test]
    public async Task DifferentIndexNamesAcrossEntities_DoNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t1")]
            [Index("ix_t1_name", "A")]
            public sealed class E1
            {
                [Key] public long Id { get; set; }
                [Column("A")] public string A { get; set; } = "";
            }
            [Table("t2")]
            [Index("ix_t2_name", "B")]
            public sealed class E2
            {
                [Key] public long Id { get; set; }
                [Column("B")] public string B { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM020")).IsFalse();
    }
}
