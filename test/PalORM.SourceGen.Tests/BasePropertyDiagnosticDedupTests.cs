using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>G11（2026-12-10，P2）：属性级诊断的编译级去重——基类属性被多个派生实体映射时，
/// 其自身缺陷只按属性声明位置报一次（原实现按派生实体数重复上报）。
/// 用 PALORM025（[Timestamp] 非时间类型）作探针缺陷：诊断由属性自身决定、与实体上下文无关。</summary>
public sealed class BasePropertyDiagnosticDedupTests
{
    [Test]
    public async Task TimestampOnBaseClass_ReportedOnceForTwoDerivedEntities()
    {
        string source = """
            using PalORM;
            public abstract class TimestampBase
            {
                [Timestamp] public long Version { get; set; }
            }
            [Table("dedup_t1")]
            public sealed class DedupFirst : TimestampBase
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
            }
            [Table("dedup_t2")]
            public sealed class DedupSecond : TimestampBase
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        int timestampDiagnostics = diagnostics.Count(d => d.Id == "PALORM025");
        await Assert.That(timestampDiagnostics).IsEqualTo(1)
            .Because("同一基类属性的缺陷按声明位置只报一次（G11 前为每个派生实体各一条）");
    }

    [Test]
    public async Task DerivedOwnProperty_StillReportsPerEntity()
    {
        // 去重只针对同一属性符号；两个实体各自声明的同类缺陷仍各报一条
        string source = """
            using PalORM;
            [Table("dedup_t3")]
            public sealed class DedupThird
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Timestamp] public long VersionA { get; set; }
            }
            [Table("dedup_t4")]
            public sealed class DedupFourth
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Timestamp] public long VersionB { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM025")).IsEqualTo(2)
            .Because("不同属性符号各自报一条——去重不得吞掉独立缺陷");
    }
}
