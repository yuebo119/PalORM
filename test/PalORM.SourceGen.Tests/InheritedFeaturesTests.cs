using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>
/// S-03：实体级特性的基类继承。
/// <para>Roslyn 的 <c>GetAttributes()</c> 只返回本类声明上的特性；<c>[TenantAware]</c>/<c>[SoftDelete]</c>
/// 标在基类时，生成器与分析器必须显式沿 <c>BaseType</c> 链收集，否则派生实体的软删/租户语义
/// 静默消失。本测试用"特性标在中间基类、实体在孙类"的形态锁定沿链收集，不依赖直接基类。</para>
/// </summary>
public sealed class InheritedFeaturesTests
{
    private const string _inheritedAnnotationSource = """
        using PalORM;

        // 中间基类携带两个实体级特性；实体在孙类——只查直接基类同样会漏。
        public abstract class FeatureColumnsBase
        {
            [Column("tenant_id")] public string TenantId { get; set; } = "";
            [Column("deleted_at")] public System.DateTime? DeletedAt { get; set; }
        }

        [TenantAware]
        [SoftDelete]
        public abstract class FeatureAnnotationBase : FeatureColumnsBase
        {
        }

        [Table("inherited_features")]
        public sealed partial class InheritedFeatureEntity : FeatureAnnotationBase
        {
            [Key] public long Id { get; set; }
            [Column("name")] public string Name { get; set; } = "";
        }
        """;

    [Test]
    public async Task BaseClassAttributes_AreCollectedIntoEntityFeatures()
    {
        GeneratorTestHost.GeneratorResult result =
            GeneratorTestHost.RunGenerator(_inheritedAnnotationSource, "InheritedFeaturesConsumer");

        string registry = result.GeneratedSources
            .First(static pair => pair.Key.StartsWith("PalORM_Registry", StringComparison.Ordinal))
            .Value;

        // Registry 的特性位是运行时软删/租户过滤的单一入口：两位都在即派生实体获得继承语义。
        await Assert.That(registry).Contains(
            "global::PalORM.EntityFeatures.SoftDelete | global::PalORM.EntityFeatures.TenantAware");
    }

    [Test]
    public async Task BaseClassTenantAware_WithoutTenantColumn_ReportsPalorm018()
    {
        const string source = """
            using PalORM;

            [TenantAware]
            public abstract class TenantAnnotationBase
            {
            }

            [Table("derived_t")]
            public sealed class DerivedTenantEntity : TenantAnnotationBase
            {
                [Key] public long Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM018")).IsTrue()
            .Because("基类标注 [TenantAware] 的派生实体缺 tenant_id 列必须报 PALORM018（与生成器同口径）");
    }

    [Test]
    public async Task BaseClassSoftDelete_WithoutDeletedAtColumn_ReportsPalorm014()
    {
        const string source = """
            using PalORM;

            [SoftDelete]
            public abstract class SoftDeleteAnnotationBase
            {
            }

            [Table("derived_s")]
            public sealed class DerivedSoftDeleteEntity : SoftDeleteAnnotationBase
            {
                [Key] public long Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM014")).IsTrue()
            .Because("基类标注 [SoftDelete] 的派生实体缺 deleted_at 列必须报 PALORM014（与生成器同口径）");
    }
}
