using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace PalORM.SourceGen.Tests;

/// <summary>PALORM002-005 与 PALORM017 诊断负向测试——验证触发条件且不级联生成错误。
/// PALORM006/007 当前无 Analyzer 报告点（006 由 SqlFileEmitter 的 Obsolete-error 机制承担，
/// 见 SqlFile_MissingAdditionalFile_EmitsObsoleteErrorPlaceholder）。</summary>
public sealed class AnalyzerDiagnosticsTests
{
    /// <summary>T08b（2026-12-12 线索 B13）探针：PALORM058 对派生类覆盖基类主键属性的
    /// 形态——枚举按属性名去重且派生优先，基类 [Key] 属性被派生覆盖后不再枚举，
    /// MySQL 字符串主键未声明 Length 会漏报。先以正向断言验证，红即证实漏报。</summary>
    [Test]
    public async Task OverrideKeyProperty_OnDerivedEntity_ReportsPalorm058()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public class EntityBase
            {
                [Key][Column("id")] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            [Table("entities_derived")]
            public sealed class Entity : EntityBase
            {
                public override string Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM058")).IsTrue()
            .Because("派生覆盖的基类 [Key] 字符串列未声明 Length 应报 PALORM058");
    }

    /// <summary>G06（2026-12-14 缺陷 19）：枚举列未声明 [Column(StoreAs)] 报 PALORM066（Info），
    /// 默认字符串存储行为不变。</summary>
    [Test]
    public async Task EnumColumnWithoutStoreAs_ReportsPalorm066()
    {
        const string source = """
            using PalORM;
            public enum ProbeStatus { A = 0, B = 1 }
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("status")] public ProbeStatus Status { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM066")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM066").Severity)
            .IsEqualTo(DiagnosticSeverity.Info);
        await Assert.That(compileErrors).IsEmpty();
    }

    /// <summary>G06 负向：显式 StoreAs 时不报 PALORM066。</summary>
    [Test]
    public async Task EnumColumnWithStoreAs_DoesNotReportPalorm066()
    {
        const string source = """
            using PalORM;
            public enum ProbeStatus { A = 0, B = 1 }
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("status", StoreAs = StoreAs.AsInt32)] public ProbeStatus Status { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM066")).IsFalse();
    }

    [Test]
    public async Task PropertyWithoutColumn_ReportsPalorm002_WithoutCascadingErrors()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM002")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM002").Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task StructProjectionWithTable_ReportsPalorm049()
    {
        // E6-02（2026-11-24）：[Projection] 允许 struct（AttributeUsage = Class|Struct），
        // PALORM049/050 注册此前只取 TypeKind.Class，struct 投影的冲突静默漏报。
        const string source = """
            using PalORM;
            [Projection]
            [Table("p")]
            public readonly record struct ProjRow(long Id, string Name);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM049")).IsTrue()
            .Because("struct 投影同标 [Table] 应报 PALORM049（与 class 同口径）");
    }

    [Test]
    public async Task PropertyNamedIdOrWithColumn_DoesNotReportPalorm002()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM002")).IsFalse();
    }

    [Test]
    public async Task ForeignKeyToUnknownTable_ReportsPalorm003_WithoutCascadingErrors()
    {
        const string source = """
            using PalORM;
            [Table("orders")]
            public sealed class Order
            {
                [Key] public long Id { get; set; }
                [Column("customer_id")]
                [ForeignKey("no_such_table", "id", OnDelete = DeleteAction.Cascade)]
                public long CustomerId { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM003")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task ForeignKeyToKnownTable_DoesNotReportPalorm003()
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

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM003")).IsFalse();
    }

    [Test]
    public async Task ForeignKeyToImplicitTableName_DoesNotReportPalorm003()
    {
        // r19/ITM-685：表名回退到类型名的形态（[Table(null)]）与 TableModel 同口径——
        // FK 指向类型名时必须按已知表处理，不得误报 PALORM003。
        const string source = """
            using PalORM;
            [Table(null)]
            public sealed class Customer { [Key] public long Id { get; set; } }
            [Table("orders")]
            public sealed class Order
            {
                [Key] public long Id { get; set; }
                [Column("customer_id")]
                [ForeignKey("Customer", "id", OnDelete = DeleteAction.Cascade)]
                public long CustomerId { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM003")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task ForeignKeyWithoutOnDelete_ReportsPalorm004_WithoutCascadingErrors()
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
                [ForeignKey("customers", "id")]
                public long CustomerId { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM004")).IsTrue();
        Diagnostic palorm004 = diagnostics.First(d => d.Id == "PALORM004");
        // 2026-10-22 审计 N2：FK DDL 已内联生成，诊断文案必须描述默认 NO ACTION，
        // 不能再声称“FK DDL 不生成/无运行时效果”。
        await Assert.That(palorm004.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Contains("ON DELETE NO ACTION");
        await Assert.That(palorm004.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .DoesNotContain("not generated");
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task CompositePrimaryKey_ReportsPalorm019()
    {
        // ITM-311：复合主键的 BindDelete 单 key 语义无法表达，必须明确拒绝
        const string source = """
            using PalORM;
            [Table("order_lines")]
            public sealed class OrderLine
            {
                [Key] public long OrderId { get; set; }
                [Key] public long LineNo { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM019")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task InheritedKey_DoesNotReportPalorm001()
    {
        // ITM-559：[Key] 在基类时，计数走基类链——不得误报"无 [Key]"
        const string source = """
            using PalORM;
            public abstract class AuditBase
            {
                [Key] public long Id { get; set; }
            }
            [Table("audited")]
            public sealed class Audited : AuditBase
            {
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM001")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task NullableValueTypeKey_ReportsPalorm022()
    {
        // ITM-560：long? 主键生成 CS0037 不编译代码——编译期明确拒绝
        const string source = """
            using PalORM;
            [Table("nullable_keyed")]
            public sealed class NullableKeyed
            {
                [Key] public long? Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task InitOnlyKey_ReportsPalorm022()
    {
        // ITM-561：init-only 主键此前零诊断静默跳过，运行期才报 not registered
        const string source = """
            using PalORM;
            [Table("init_keyed")]
            public sealed class InitKeyed
            {
                [Key] public long Id { get; init; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    // ─── PALORM022：非整型主键 + AutoIncrement（ITM-589 → F03 三态判定）───

    [Test]
    public async Task KeyWithoutExplicitAutoIncrement_GuidOrStringKey_DoesNotReportPALORM022()
    {
        // F03（2026-12-25）：裸 [Key] 的 Guid/string 主键由生成器按应用赋值键处理
        //（TableModel.isAutoIncrement 仅 int/long 为自增）——不得误报 PALORM022。
        const string source = """
            using PalORM;
            [Table("guid_default")]
            public sealed class GuidDefault
            {
                [Key] public System.Guid Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            [Table("string_default")]
            public sealed class StringDefault
            {
                [Key] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task KeyWithExplicitAutoIncrementTrue_NonIntegerKey_StillReportsPALORM022()
    {
        // 显式 [Key(AutoIncrement = true)] 配非 int/long：用户意图自增却会被生成器静默忽略，仍报 Error。
        const string source = """
            using PalORM;
            [Table("guid_explicit")]
            public sealed class GuidExplicit
            {
                [Key(AutoIncrement = true)] public System.Guid Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            [Table("string_explicit")]
            public sealed class StringExplicit
            {
                [Key(AutoIncrement = true)] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM022")).IsEqualTo(2);
        await Assert.That(diagnostics
            .Where(d => d.Id == "PALORM022")
            .All(d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task KeyInitOnlyOrNullableValueType_StillReportsPALORM022()
    {
        // 其余拦截不因三态判定放宽：init-only 与可空值类型主键对任意键类型一律报 PALORM022。
        const string source = """
            using PalORM;
            [Table("init_only_guid")]
            public sealed class InitOnlyGuid
            {
                [Key] public System.Guid Id { get; init; }
            }
            [Table("nullable_long")]
            public sealed class NullableLong
            {
                [Key] public long? Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM022")).IsEqualTo(2);
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task StringKeyWithAutoIncrementFalse_DoesNotReportPalorm022()
    {
        // ITM-589 正向：string 主键 + AutoIncrement=false（应用侧赋值，如雪花 ID/外部 ID）合法。
        const string source = """
            using PalORM;
            [Table("string_app_assigned")]
            public sealed class StringAppAssigned
            {
                [Key(AutoIncrement = false)] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task LongKeyWithAutoIncrement_DoesNotReportPalorm022()
    {
        // ITM-589 正向：long 主键 + AutoIncrement=true 是合法默认（数据库自增）。
        const string source = """
            using PalORM;
            [Table("long_autoinc")]
            public sealed class LongAutoInc
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task IndexOnUnknownColumn_ReportsPalorm020()
    {
        // ITM-565：索引列拼错此前编译期静默，MigrateAsync 运行期才报列不存在
        const string source = """
            using PalORM;
            [Table("indexed_entities")]
            [Index("ix_typo", "typo_col")]
            public sealed class IndexedEntity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d =>
            d.Id == "PALORM020" && d.GetMessage(null).Contains("typo_col", System.StringComparison.Ordinal))).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task OrmCallInsideLoop_ReportsPalorm005_WithoutCascadingErrors()
    {
        // ITM-574：语义判定后仅 PalORM 命名空间的方法参与 N+1 检测——测试方法置于 PalORM 命名空间
        const string source = """
            using System.Collections.Generic;
            using PalORM.TestSupport;
            namespace PalORM.TestSupport
            {
                public static class RepoExtensions
                {
                    public static object From<T>(this object receiver) => new();
                }
            }
            namespace PalORM.TestSupport.Consumer
            {
                public sealed class Repo
                {
                    public void LoadAll(List<long> ids)
                    {
                        foreach (long id in ids)
                        {
                            _ = this.From<object>();
                        }
                    }
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM005")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task NonPalormOrmLikeCallInsideLoop_DoesNotReportPalorm005()
    {
        // ITM-574 负向：EF Core 等第三方库的同名方法（非 PalORM 命名空间）循环内调用不误报
        const string source = """
            using System.Collections.Generic;
            public sealed class Repo
            {
                public void LoadAll(List<long> ids)
                {
                    foreach (long id in ids)
                    {
                        _ = this.From<object>();
                    }
                }
                private object From<T>() => new();
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM005")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task PalormCallInLambdaInsideLoop_DoesNotReportPalorm005()
    {
        // ITM-574 负向：循环体内定义、循环外执行的 lambda 不是 N+1
        const string source = """
            using System;
            using System.Collections.Generic;
            using PalORM.TestSupport;
            namespace PalORM.TestSupport
            {
                public static class RepoExtensions
                {
                    public static object From<T>(this object receiver) => new();
                }
            }
            namespace PalORM.TestSupport.Consumer
            {
                public sealed class Repo
                {
                    public void BuildLoaders(List<long> ids, List<Func<object>> loaders)
                    {
                        foreach (long id in ids)
                        {
                            loaders.Add(() => this.From<object>());
                        }
                    }
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM005")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task OrmCallOutsideLoop_DoesNotReportPalorm005()
    {
        const string source = """
            public sealed class Repo
            {
                public void LoadOne()
                {
                    _ = this.From<object>();
                }
                private object From<T>() => new();
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM005")).IsFalse();
    }

    [Test]
    public async Task IndexAndUnique_AfterAdrB_DoNotReportPalorm017()
    {
        // ADR-B 后 [Index]/[Unique] 参与索引 DDL 生成，PALORM017 停报
        const string source = """
            using PalORM;
            [Table("entities")]
            [Index("idx_name", "name")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")]
                [Unique]
                public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM017")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task DefaultValueAndColumnSchemaArgs_ReportPalorm017()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name", Length = 128)]
                public string Name { get; set; } = "";
                [Column("created_at")]
                [DefaultValue("NOW()")]
                public string CreatedAt { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        int count = diagnostics.Count(d => d.Id == "PALORM017");
        // v6.0 R2 起 [DefaultValue] 参与列 DEFAULT 子句停报、R3 起 [Column(Length=…)] 参与类型
        // 细化停报——StoreAs 是仅存告警面，本源无 StoreAs 则零告警
        //（[Unique] ADR-B 停报、[DefaultValue] R2 停报、Length 等 R3 停报）
        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task PlainEntity_DoesNotReportPalorm017()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM017")).IsFalse();
    }

    // PALORM006/007 已删除（v2.1.0）——006 由 SqlFileEmitter Obsolete-error 承担，
    // 007 无 schema 对照数据源。编号不复用。原测试 DiagnosticDescriptors_006And007_RemainRegisteredWithoutAnalyzerTrigger 已删。

    // ─── PALORM020：索引声明有效性（ITM-203）───

    [Test]
    public async Task EmptyColumnsIndex_ReportsPalorm020_WithoutCascadingErrors()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            [Index("idx_orphan")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM020")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task DuplicateIndexName_SameEntity_ReportsPalorm020()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            [Index("idx_x", "name")]
            [Index("idx_x", "value")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("value")] public long Value { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM020")).IsEqualTo(1);
    }

    [Test]
    public async Task ExplicitIndexCollidingWithDerivedUniqueName_ReportsPalorm020()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ux_t_code", "name")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("code")]
                [Unique]
                public string Code { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        // [Unique] 派生 ux_t_code 与显式 [Index("ux_t_code")] 冲突
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM020")).IsTrue();
    }

    [Test]
    public async Task ValidIndexDeclarations_DoNotReportPalorm020()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            [Index("idx_name", "name")]
            [Index("idx_value", "value")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("value")] public long Value { get; set; }
                [Column("code")]
                [Unique]
                public string Code { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM020")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    // ─── PALORM021：列名唯一性（ITM-409）───

    [Test]
    public async Task DuplicateColumnName_ReportsPalorm021()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("name")] public string DisplayName { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM021")).IsEqualTo(1);
    }

    [Test]
    public async Task DuplicateColumnName_CaseInsensitive_ReportsPalorm021()
    {
        // 三方言标识符默认大小写不敏感（PG 折叠小写/MySQL 依 OS/SQLite 不敏感）——统一按不敏感判定
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("Name")] public string Name { get; set; } = "";
                [Column("name")] public string DisplayName { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM021")).IsTrue();
    }

    [Test]
    public async Task DistinctColumnNames_DoNotReportPalorm021()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("display_name")] public string DisplayName { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM021")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    // ─── 基类链判定口径漂移（ITM-587/588/601）───
    // 派生类继承 AuditBase/TenantBase 放列、用 new 隐藏基类同名属性时，
    // PALORM014/018/021 必须走 EnumerateMappedProperties（同 TableModel）——不得误报。

    [Test]
    public async Task SoftDeleteColumnInBase_DoesNotReportPalorm014()
    {
        // ITM-587：派生类继承 AuditBase（基类含 deleted_at）+ [SoftDelete] ——不得误报 PALORM014。
        const string source = """
            using PalORM;
            public abstract class AuditBase
            {
                [Column("deleted_at")] public System.DateTime? DeletedAt { get; set; }
            }
            [Table("orders_softdelete_base")]
            [SoftDelete]
            public sealed class OrderSoftDeleteBase : AuditBase
            {
                [Key] public long Id { get; set; }
                [Column("status")] public string Status { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM014")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task TenantColumnInBase_DoesNotReportPalorm018()
    {
        // ITM-588：派生类继承 TenantBase（基类含 tenant_id）+ [TenantAware] ——不得误报 PALORM018。
        const string source = """
            using PalORM;
            public abstract class TenantBase
            {
                [Column("tenant_id")] public string TenantId { get; set; } = "";
            }
            [Table("docs_tenant_base")]
            [TenantAware]
            public sealed class DocTenantBase : TenantBase
            {
                [Key] public long Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM018")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task NewHiddenBaseColumn_DoesNotReportPalorm021()
    {
        // ITM-601：派生类用 new 隐藏基类同名属性——EnumerateMappedProperties 的 seen 集合
        // 按派生优先跳过基类版本，与 TableModel 列收集口径一致，不得误报 PALORM021。
        const string source = """
            using PalORM;
            public abstract class NamedBase
            {
                [Column("name")] public virtual string Name { get; set; } = "";
            }
            [Table("derived_named")]
            public sealed class DerivedNamed : NamedBase
            {
                [Column("name")] public new string Name { get; set; } = "";
                [Key] public long Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM021")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task ConcurrencyTokenInBase_ReportsPalorm013()
    {
        // ITM-607：派生类继承 AuditBase.Version（基类 [ConcurrencyCheck]）+ 自身 RowVer——
        // 走 EnumerateMappedProperties 后看到 2 个令牌应报 PALORM013。
        // 此前 type.GetMembers() 只查声明类型漏掉基类令牌，与 TableModel 列收集口径不一致。
        const string source = """
            using PalORM;
            public abstract class AuditVersioned
            {
                [ConcurrencyCheck] public long Version { get; set; }
            }
            [Table("double_versioned")]
            public sealed class DoubleVersioned : AuditVersioned
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] public long RowVer { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM013")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task ForeignKeyInBase_ReportsPalorm003_WithBaseChain()
    {
        // ITM-607（290 行块）：基类属性的 [ForeignKey] 同样需被 PALORM003 检查。
        // 基类声明 FK 引用未知表，派生类继承应触发——此前 type.GetMembers() 漏掉基类 FK。
        const string source = """
            using PalORM;
            [Table("known_target")]
            public sealed class KnownTarget
            {
                [Key] public long Id { get; set; }
            }
            public abstract class FkBase
            {
                [Column("parent_id")]
                [ForeignKey("no_such_table", "id")]
                public long ParentId { get; set; }
            }
            [Table("derived_fk")]
            public sealed class DerivedFk : FkBase
            {
                [Key] public long Id { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM003")).IsTrue();
        await Assert.That(compileErrors).IsEmpty();
    }

    // ITM-510：索引名大小写碰撞（MySQL 大小写不敏感）——ix_Foo/ix_foo 应报 PALORM020。
    [Test]
    public async Task IndexNames_DifferingOnlyByCase_ReportsPalorm020()
    {
        const string source = """
            using PalORM;
            [Table("entities")]
            [Index("ix_Foo", "name")]
            [Index("ix_foo", "value")]
            public sealed class Entity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("value")] public long Value { get; set; }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM020")).IsEqualTo(1);
    }

    // ITM-512：命名空间校验——非 PalORM 命名空间的同名注解不得被当 PalORM 注解处理。
    [Test]
    public async Task NonPalORMTableAttribute_DoesNotTriggerDiagnostics()
    {
        const string source = """
            namespace Other
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class TableAttribute : System.Attribute
                {
                    public TableAttribute(string name) { }
                }
            }
            namespace Consumer
            {
                // 挂的是 Other.TableAttribute（非 PalORM）——不应触发 PALORM001（缺主键）等
                [Other.Table("plain")]
                public sealed class PlainPoco
                {
                    public long Id { get; set; }
                    public string Name { get; set; } = "";
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id.StartsWith("PALORM", System.StringComparison.Ordinal))).IsFalse();
    }

    // ITM-512 下沉：DataAnnotations 的同名 [Table]/[Key]/[Column] 混挂不得被 PalORM 误判。
    [Test]
    public async Task DataAnnotationsAttributes_AreNotTreatedAsPalORM()
    {
        const string source = """
            using System.ComponentModel.DataAnnotations;
            using System.ComponentModel.DataAnnotations.Schema;
            [Table("da_table")]
            public sealed class DaPoco
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        // 挂的全是 DataAnnotations（非 PalORM 命名空间）——不应触发任何 PALORM 诊断
        await Assert.That(diagnostics.Any(d => d.Id.StartsWith("PALORM", System.StringComparison.Ordinal))).IsFalse();
    }

    private static readonly Dictionary<string, string> PgDialects = new()
    {
        ["build_property.PalORMTargetDialects"] = "postgresql",
    };

    private static readonly Dictionary<string, string> MySqlDialects = new()
    {
        ["build_property.PalORMTargetDialects"] = "mysql",
    };

    internal static async Task<(ImmutableArray<Diagnostic> AnalyzerDiagnostics, ImmutableArray<Diagnostic> CompileErrors)>
        AnalyzeAsync(string source,  // r17：internal 供 record 三支锁定测试复用
            NullableContextOptions nullableContextOptions = NullableContextOptions.Disable,
            IReadOnlyDictionary<string, string>? analyzerConfigOptions = null)
    {
        var compilation = CSharpCompilation.Create(
            "AnalyzerDiagnosticsConsumer",
            [CSharpSyntaxTree.ParseText(source)],
            TestReferences.AnalyzerReferences,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: nullableContextOptions));

        var analyzerOptions = new AnalyzerOptions(
            ImmutableArray<AdditionalText>.Empty,
            TestConfigOptionsProvider.Create(analyzerConfigOptions ?? new Dictionary<string, string>()));
        ImmutableArray<Diagnostic> analyzerDiagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()], analyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
        // 分析器崩溃（AD0001）时目标 ID 必然缺席，负向用例会把"崩溃"读成"不误报"。
        TestGuards.ThrowIfAnalyzerCrashed(analyzerDiagnostics);
        ImmutableArray<Diagnostic> compileErrors = [.. compilation.GetDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)];
        return (analyzerDiagnostics, compileErrors);
    }

    // === v5.0 新规则测试（PALORM023-027, 031-033, 034-037, 040）===

    [Test]
    public async Task PALORM023_EntityWithNoInsertableColumns_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [IgnoreOnInsert] public string A { get; set; } = "";
                [Timestamp] public System.DateTimeOffset Updated { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM023")).IsTrue();
    }

    [Test]
    public async Task PALORM023_EntityWithInsertableColumn_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string A { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM023")).IsFalse();
    }

    [Test]
    public async Task PALORM024_EntityWithNoUpdatableColumns_Reports()
    {
        // r8-D-A：无可更新列用真源真排除形态构造（Computed/Timestamp/Key）——
        // 纯 [IgnoreOnInsert] 实体的旧断言锁定的是误报行为（运行时 UPDATE 正常：
        // IsUpdatableColumn 真源不排除 IgnoreOnInsert），随谓词对齐反转
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Computed("1")] public string A { get; set; } = "";
                [Timestamp] public System.DateTimeOffset B { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM024")).IsTrue();
    }

    [Test]
    public async Task PALORM024_IgnoreOnlyEntity_DoesNotReport()
    {
        // r8-D-A 锁定：纯 [IgnoreOnInsert] 列在 UPDATE 真源中可更新——不报 024
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [IgnoreOnInsert] public string A { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM024")).IsFalse();
    }

    [Test]
    public async Task PALORM024_EntityWithUpdatableColumn_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string A { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM024")).IsFalse();
    }

    [Test]
    public async Task PALORM025_TimestampOnNonTemporalType_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Timestamp] public int Version { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM025")).IsTrue();
    }

    [Test]
    public async Task PALORM025_TimestampOnDateTime_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Timestamp] public System.DateTime Updated { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM025")).IsFalse();
    }

    [Test]
    public async Task PALORM026_NotMappedWithKey_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [NotMapped] [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM026")).IsTrue();
    }

    [Test]
    public async Task PALORM026_NotMappedAlone_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [NotMapped] public string Transient { get; set; } = "";
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM026")).IsFalse();
    }

    [Test]
    public async Task PALORM027_ConverterWithOwnedJson_Reports()
    {
        const string source = """
            using PalORM;
            public sealed class IdConv : IValueConverter<string, string>
            {
                public string ToProvider(string v) => v;
                public string FromProvider(string v) => v;
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [OwnedJson] [Converter(typeof(IdConv))] public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM027")).IsTrue();
    }

    [Test]
    public async Task PALORM027_ConverterAlone_DoesNotReport()
    {
        const string source = """
            using PalORM;
            public sealed class IdConv : IValueConverter<string, string>
            {
                public string ToProvider(string v) => v;
                public string FromProvider(string v) => v;
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Converter(typeof(IdConv))] public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM027")).IsFalse();
    }

    [Test]
    public async Task PALORM034_KeyWithNonDefaultValue_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; } = -1;
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM034")).IsTrue();
    }

    [Test]
    public async Task PALORM034_KeyWithAutoIncrementFalse_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key(AutoIncrement = false)] public long Id { get; set; } = 12345;
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM034")).IsFalse();
    }

    [Test]
    public async Task KeyWithoutExplicitAutoIncrement_NonIntegerKeyWithInitializer_DoesNotReportPALORM034()
    {
        // F03（2026-12-25）：裸 [Key] Guid 主键带 Guid.NewGuid() 初值是合法应用赋值键形态，
        // 不得再报 PALORM034（原豁免只看显式 AutoIncrement=false）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public System.Guid Id { get; set; } = System.Guid.NewGuid();
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM034")).IsFalse();
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsFalse();
    }

    [Test]
    public async Task PALORM035_ConcurrencyCheckWithIgnoreOnInsert_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] [IgnoreOnInsert] public int Version { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM035")).IsTrue();
    }

    [Test]
    public async Task PALORM035_ConcurrencyCheckAlone_DoesNotReport()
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
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM035")).IsFalse();
    }

    [Test]
    public async Task PALORM037_RequiredWithNullableAnnotation_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Required] public string? Name { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM037")).IsTrue();
    }

    [Test]
    public async Task PALORM040_TenantColumnNullableString_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")] [TenantAware]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("tenant_id")] public string? TenantId { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM040")).IsTrue();
    }

    [Test]
    public async Task PALORM040_TenantColumnValueType_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")] [TenantAware]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("tenant_id")] public long TenantId { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM040")).IsFalse();
    }

    [Test]
    public async Task PALORM054_SaveAsyncOnVersionedEntity_ReportsError()
    {
        // D5：UPSERT 无条件覆盖、无法遵守乐观锁，产品在所有方言上显式抛 NotSupportedException，
        // 因此取 Error（与 PALORM031 的 Warning 区别：那条只在 PG/MySQL 批量路径上成立）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] public long Version { get; set; }
            }
            public static class C
            {
                static void M<TProvider>(DataSession<TProvider> s, E entity)
                    where TProvider : IDbProvider
                {
                    _ = s.SaveAsync(entity);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM054")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM054").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
        // Error 级诊断本身就是编译错误，只要求除它之外没有别的错误
        await Assert.That(compileErrors.Count(d => d.Id != "PALORM054")).IsEqualTo(0);
    }

    [Test]
    public async Task PALORM054_SaveAsyncOnPlainEntity_IsSilent()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            public static class C
            {
                static void M<TProvider>(DataSession<TProvider> s, E entity)
                    where TProvider : IDbProvider
                {
                    _ = s.SaveAsync(entity);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM054")).IsFalse();
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task PALORM031_InferredGenericCall_Reports_VersionedEntity()
    {
        // ITM-752(r21)：严重级由 Error 降为 Warning——SQLite 方言回退逐条路径使
        // BulkUpdateBatchAsync 在该方言合法（方法文档明写"SQLite 回退则支持"），
        // 分析器无 Provider 信息，按 Error 会阻断纯 SQLite 项目的合法编译。
        const string source = """
            using PalORM;
            using System.Collections.Generic;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] public long Version { get; set; }
            }
            public static class C
            {
                static void M<TProvider>(DataSession<TProvider> s, List<E> list)
                    where TProvider : IDbProvider
                {
                    _ = s.BulkUpdateSetBasedAsync(list);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM031")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM031").Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(compileErrors).IsEmpty();
    }

    [Test]
    public async Task PALORM031_ExplicitGenericCall_StillReports_VersionedEntity()
    {
        // 对照组：显式 <E> 形态在修复前后都应报告（语义层判定不得回归）
        const string source = """
            using PalORM;
            using System.Collections.Generic;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [ConcurrencyCheck] public long Version { get; set; }
            }
            public static class C
            {
                static void M<TProvider>(DataSession<TProvider> s, List<E> list)
                    where TProvider : IDbProvider
                {
                    _ = s.BulkUpdateSetBasedAsync<E>(list);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM031")).IsTrue();
    }

    [Test]
    public async Task PALORM032_InferredGenericInclude_ReportsUnregisteredEntity()
    {
        // ITM-662 锁定 032 语义层修复（推断式 Include 引用未注册实体应报）
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public long AuthorId { get; set; }
            }
            public sealed class Author { public long Id { get; set; } }
            public static class C
            {
                static void M<TProvider>(DataSession<TProvider> s)
                    where TProvider : IDbProvider
                {
                    _ = s.From<E>().JoinRelated((E e) => e.AuthorId, (Author a) => a.Id);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> errors) =
            await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM032")).IsTrue();
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task PALORM032_NonPalORMInclude_DoesNotReport()
    {
        // ITM-716(r20)：消费者同时引用 EF Core 时，EF 的 Include/ThenInclude 与 PalORM 同名——
        // 原按方法名直接分派会对 EF 查询误报（实体是 EF 实体、无 PalORM [Table]）。
        const string source = """
            using System.Linq;
            namespace FakeOrm
            {
                public sealed class DbSet<T> { }
                public static class Ext
                {
                    public static DbSet<T> Include<T>(this DbSet<T> set, System.Func<T, object?> path) => set;
                }
            }
            public sealed class Blog { public long Id { get; set; } }
            public static class C
            {
                static void M(FakeOrm.DbSet<Blog> blogs)
                {
                    _ = blogs.Include(b => b.Id);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM032")).IsFalse();
    }

    [Test]
    public async Task PALORM031_NonPalORMBulkUpdateSetBasedAsync_DoesNotReport()
    {
        // ITM-716(r20)：同型面——非 PalORM 接收者的同名 BulkUpdateSetBasedAsync 不得误报
        const string source = """
            namespace FakeOrm
            {
                public sealed class Repo
                {
                    public void BulkUpdateSetBasedAsync<T>(System.Collections.Generic.List<T> list) { }
                }
            }
            [PalORM.Table("t")]
            public sealed class E
            {
                [PalORM.Key] public long Id { get; set; }
                [PalORM.ConcurrencyCheck] public long Version { get; set; }
            }
            public static class C
            {
                static void M(FakeOrm.Repo r, System.Collections.Generic.List<E> list)
                {
                    r.BulkUpdateSetBasedAsync(list);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, ImmutableArray<Diagnostic> compileErrors) =
            await AnalyzeAsync(source);
        // 输入源码必须真实可编译：旧假类只声明旧名而调用新名 → CS1061，
        // 分析器不进入目标分支，"无 PALORM031" 恒真（2026-12-07 审计发现）
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM031")).IsFalse();
    }

    [Test]
    public async Task PALORM033_ReassignedBuilder_DoesNotReport()
    {
        // ITM-717(r20)：变量重赋值后终端调用属于新 builder——原按"同名标识符 + 后 5 条语句"
        // 匹配会对第二处合法调用误报 Error（阻断编译）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            public static class C
            {
                static async System.Threading.Tasks.Task M<TProvider>(DataSession<TProvider> s)
                    where TProvider : IDbProvider
                {
                    var b = s.From<E>();
                    b.Select(x => x.Id);
                    b = s.From<E>();
                    await b.ToListAsync();
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM033")).IsFalse();
    }

    [Test]
    public async Task PALORM033_SameBuilderProjectionThenToList_StillReports()
    {
        // ITM-717 对照组：同一 builder（无重赋值）——修复后仍须报告（不得回归漏报）
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            public static class C
            {
                static async System.Threading.Tasks.Task M<TProvider>(DataSession<TProvider> s)
                    where TProvider : IDbProvider
                {
                    var b = s.From<E>();
                    b.Select(x => x.Id);
                    await b.ToListAsync();
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM033")).IsTrue();
    }

    [Test]
    public async Task PALORM033_SameBuilderProjectionThenToPage_Reports()
    {
        // DIG-B2（2026-11-24）：ToPageAsync 是 entity 查询的另一个终端——Select 投影后调用同样必抛
        // NotSupportedException（运行期守卫与 PALORM033 诊断此前都只覆盖 ToList/First/Single）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            public static class C
            {
                static async System.Threading.Tasks.Task M<TProvider>(DataSession<TProvider> s)
                    where TProvider : IDbProvider
                {
                    var b = s.From<E>();
                    b.Select(x => x.Id);
                    await b.ToPageAsync(10, x => x.Id);
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM033")).IsTrue();
    }

    [Test]
    public async Task PALORM040_NonNullableStringWithoutRequired_DoesNotReport()
    {
        // ITM-718(r20)：非可空 NRT string 无 [Required]——MigrationEmitter 判据
        // (IsRequired || !IsNullable || IsPrimaryKey) 落地 NOT NULL，DB 层不可能 NULL；
        // 原判据对该形态报 Error，阻断合法代码。
        const string source = """
            using PalORM;
            [Table("t")] [TenantAware]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("tenant_id")] public string TenantId { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM040")).IsFalse();
    }

    [Test]
    public async Task PALORM040_NullableWithRequired_DoesNotReport()
    {
        // ITM-718(r20)：可空注解 + [Required] → DDL 落地 NOT NULL，DB 层不可能 NULL
        const string source = """
            using PalORM;
            [Table("t")] [TenantAware]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("tenant_id")] [Required] public string? TenantId { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM040")).IsFalse();
    }

    [Test]
    public async Task PALORM033_PalORMFooNamespace_DoesNotReport()
    {
        // ITM-649/662 锁定：用户命名空间 PalORMFoo 下自建 QueryBuilder 的 Select 不误报
        const string source = """
            namespace PalORMFoo
            {
                public sealed class QueryBuilder<T> where T : class, new()
                {
                    public QueryBuilder<T> Select(System.Linq.Expressions.Expression<System.Func<T, object?>> m) => this;
                    public QueryBuilder<T> ToListAsync() => this;
                }
                public sealed class E { public long Id { get; set; } }
                public static class C
                {
                    static void M(QueryBuilder<E> b) { _ = b.Select(x => x.Id); _ = b.ToListAsync(); }
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM033")).IsFalse();
    }

    [Test]
    public async Task PALORM036_ValueOnlyEntityInDisabledContext_DoesNotReport()
    {
        // ITM-648/662 锁定：纯值类型实体（无引用属性）在 NRT 禁用项目不报（噪音消除）
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public int Count { get; set; }
                public System.DateTime When { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM036")).IsFalse();
    }

    [Test]
    public async Task PALORM036_WarningsOnlyContext_WithReferenceProperty_Reports()
    {
        // ITM-706(r20)：Warnings-only(1) 未启用注解上下文——string 属性 NullableAnnotation 为 None、
        // RowFactory 不生成 IsDBNull 守卫，正是本诊断要报的场景。原掩码 `Enable|Annotations`（值=Enable=3）
        // 对 1 取与非 0 会误豁免而漏报；判据收敛为 Annotations 位后必须报。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, NullableContextOptions.Warnings);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM036")).IsTrue();
    }

    [Test]
    public async Task PALORM036_AnnotationsContext_WithReferenceProperty_DoesNotReport()
    {
        // ITM-648(r4) 保留：Annotations-only(2) 下 NullableAnnotation.Annotated 仍生效、守卫仍生成——须豁免
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string? Name { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, NullableContextOptions.Annotations);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM036")).IsFalse();
    }

    [Test]
    public async Task PALORM034_DefaultBangInitializer_DoesNotReport()
    {
        // ITM-650/662 锁定：default! 等等价默认写法白名单
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; } = default!;
                public string Name { get; set; } = default!;
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM034")).IsFalse();
    }

    // === ITM-640 收口测试（PALORM042-044）——生成器 throw/静默跳过的编译期定位面 ===

    [Test]
    public async Task PALORM042_TimestampWithComputed_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Timestamp]
                [Computed("now()")]
                public System.DateTime Updated { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM042")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM042").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM042_TimestampAlone_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Timestamp] public System.DateTime Updated { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM042")).IsFalse();
    }

    [Test]
    public async Task PALORM043_ColumnNameWithControlCharacter_Reports()
    {
        // 列名含换行（U+000A，C0 控制字符）——运行时 IdentifierSafety 拒绝范围，
        // 此前发射期 QuoteIdentifier throw（CS8785），现编译期定位报错
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("na\u000Ame")] public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM043")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM043").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM043_EmptyTableName_Reports()
    {
        const string source = """
            using PalORM;
            [Table("")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM043")).IsTrue();
    }

    [Test]
    public async Task PALORM043_SafeIdentifiers_DoesNotReport()
    {
        // 负向锁定：保留字列名经引号转义是合法形态；DEL/C1 之外的扩展区字符放行
        const string source = """
            using PalORM;
            [Table("\"order\"")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("\"class\"")] public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM043")).IsFalse();
    }

    [Test]
    public async Task PALORM044_ComputedWithUnbalancedParentheses_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Computed("lower(name")]
                public string Slug { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM044")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM044").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM044_ComputedWithParenthesesInsideStringLiteral_DoesNotReport()
    {
        // R11 词法扫描语义保持：单引号字符串内的括号不计入配对
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Computed("lower(')foo')")]
                public string Slug { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM044")).IsFalse();
    }

    [Test]
    public async Task PALORM020_PgTarget_IndexColumnCaseMismatch_Reports()
    {
        // P2-7：PG 引号标识符大小写敏感；同一输入在 MySQL 目标下不报
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_name", "Name")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: PgDialects);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM020")).IsTrue();

        (ImmutableArray<Diagnostic> mySqlDiagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);
        await Assert.That(mySqlDiagnostics.Any(d => d.Id == "PALORM020")).IsFalse();
    }

    [Test]
    public async Task PALORM003_PgTarget_ForeignKeyTableCaseMismatch_Reports()
    {
        // P2-7：PG 表名大小写敏感；同一输入在 MySQL 目标下不报
        const string source = """
            using PalORM;
            [Table("Users")]
            public sealed class User
            {
                [Key] public long Id { get; set; }
            }
            [Table("orders")]
            public sealed class Order
            {
                [Key] public long Id { get; set; }
                [Column("user_id")]
                [ForeignKey("users", "id", OnDelete = DeleteAction.Cascade)]
                public long UserId { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: PgDialects);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM003")).IsTrue();

        (ImmutableArray<Diagnostic> mySqlDiagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);
        await Assert.That(mySqlDiagnostics.Any(d => d.Id == "PALORM003")).IsFalse();
    }

    // === G-02：IsPalORMAttribute 符号级命名空间快判的等价性 ===

    [Test]
    public async Task ForeignTableAttribute_IsNotTreatedAsPalormEntity()
    {
        // 同名 [Table] 在非 PalORM 命名空间——旧实现按 ToDisplayString 比对、新实现按
        // ContainingNamespace.Name + 父级全局判定，两者都必须拒绝。
        const string source = """
            namespace Other
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class TableAttribute : System.Attribute
                {
                    public TableAttribute(string name) { }
                }
            }
            namespace Models
            {
                [Other.Table("t")]
                public sealed class NotAnEntity { public long Id { get; set; } }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d =>
            d.Id is "PALORM001" or "PALORM002" or "PALORM015")).IsFalse();
    }

    [Test]
    public async Task NestedPalormNamespaceAttribute_IsNotTreatedAsPalormEntity()
    {
        // namespace Fake.PalORM 的末段名也是 "PalORM"，但父级不是全局命名空间——
        // 只有全局下的一级 PalORM 命名空间才算 PalORM 契约。
        const string source = """
            namespace Fake.PalORM
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class TableAttribute : System.Attribute
                {
                    public TableAttribute(string name) { }
                }
            }
            namespace Models
            {
                [Fake.PalORM.Table("t")]
                public sealed class NotAnEntity { public long Id { get; set; } }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d =>
            d.Id is "PALORM001" or "PALORM002" or "PALORM015")).IsFalse();
    }

    // === G-03：实体诊断两个 NamedType 回调合并为单次遍历 ===

    [Test]
    public async Task EntityDiagnostics_AreReportedOncePerEntity()
    {
        // 合并后同一实体仍只走一遍：缺 [Key] 报一次 PALORM001，属性级 PALORM002 也只报一次。
        const string source = """
            using PalORM;
            [Table("no_key")]
            public sealed class NoKey
            {
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM001")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "PALORM002")).IsEqualTo(1);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM015")).IsFalse();
    }

    // === G-06：[Column(TypeName)] 控制字符 + MySQL 索引键长度 ===

    [Test]
    public async Task PALORM051_TypeNameWithControlCharacter_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", TypeName = "VARCHAR(10)\u0001")]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM051").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM051_TypeNameWithoutControlCharacters_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", TypeName = "DOUBLE PRECISION")]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task PALORM056_MySqlTarget_IndexedStringLengthOverLimit_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_payload", "payload")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", Length = 769)]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM056").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    /// <summary>G15（2026-12-10，P2）：[Column(TypeName)] 直通路径绕过索引键长检查——
    /// VARCHAR(4000) 索引列必然在迁移期报 1071，编译期须与 Length 路径同口径拦截。</summary>
    [Test]
    public async Task PALORM056_MySqlTarget_TypeNameOverLimit_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_payload", "payload")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", TypeName = "VARCHAR(4000)")]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsTrue()
            .Because("TypeName 直通路径必须与 Length 路径同口径（VARCHAR(4000) 索引列迁移期 1071）");
    }

    [Test]
    public async Task PALORM056_MySqlTarget_TypeNameAtLimit_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_payload", "payload")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", TypeName = "VARCHAR(768)")]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsFalse();
    }

    /// <summary>G14（2026-12-10，P2）：外键被引用列交叉校验——表存在但列名拼错是确定用户错误
    ///（迁移期 FK 约束引用不存在的列，DDL 失败），编译期按 Error 定位。</summary>
    [Test]
    public async Task PALORM064_KnownTableUnknownColumn_ReportsError()
    {
        const string source = """
            using PalORM;
            [Table("fk_parent")]
            public sealed class FkParent
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Column("code")] public string Code { get; set; } = "";
            }
            [Table("fk_child")]
            public sealed class FkChild
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Column("parent_code")]
                [ForeignKey("fk_parent", "nope", OnDelete = "Cascade")]
                public string ParentCode { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM064")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM064").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM064_KnownTableKnownColumn_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("fk_parent2")]
            public sealed class FkParent2
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Column("code")] public string Code { get; set; } = "";
            }
            [Table("fk_child2")]
            public sealed class FkChild2
            {
                [Key(AutoIncrement = false)] public long Id { get; set; }
                [Column("parent_code")]
                [ForeignKey("fk_parent2", "code", OnDelete = "Cascade")]
                public string ParentCode { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM064")).IsFalse();
    }

    [Test]
    public async Task PALORM058_MySqlTarget_IndexedStringWithoutLength_Reports()
    {
        // F13（2026-12-04）：MySQL 上字符串主键/索引列无 [Column(Length)]——隐式 VARCHAR(255)
        // 会让超长值被拒/截断。Info 级（既有实体大量命中，Warning 会断 TreatWarningsAsErrors 项目）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key(AutoIncrement = false)] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM058")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM058").Severity)
            .IsEqualTo(DiagnosticSeverity.Info);
    }

    [Test]
    public async Task PALORM058_WithExplicitLength_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key(AutoIncrement = false)] [Column("id", Length = 64)] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(string.Join("|",
                diagnostics.Where(d => d.Id == "PALORM058").Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))))
            .IsEmpty();
    }

    [Test]
    public async Task PALORM058_NonIndexedStringWithoutLength_DoesNotReport()
    {
        // 非主键、未被索引引用的字符串列落 TEXT，不受 InnoDB 索引键约束——不报。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("note")] public string Note { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM058")).IsFalse();
    }

    [Test]
    public async Task PALORM056_AtOrBelowLimit_DoesNotReport()
    {
        // 768 × 4 = 3072 恰好不超上限；只有严格超过才报。
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_payload", "payload")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", Length = 768)]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsFalse();
    }

    [Test]
    public async Task PALORM056_NonMySqlTarget_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            [Index("ix_payload", "payload")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", Length = 769)]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: PgDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsFalse();
    }

    [Test]
    public async Task PALORM056_MySqlTarget_UniqueDerivedIndexOverLimit_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("payload", Length = 769)]
                [Unique]
                public string Payload { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(
            source, analyzerConfigOptions: MySqlDialects);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM056")).IsTrue();
    }

    // === G-07：[Computed] × 自增 [Key] 互斥 ===

    [Test]
    public async Task PALORM057_ComputedWithAutoIncrementKey_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key]
                [Computed("Id + 1")]
                public long Id { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM057")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM057").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM057_ComputedWithApplicationAssignedKey_DoesNotReport()
    {
        // [Key(AutoIncrement = false)] 不是自增列，[Computed] 可与之共存（应用侧赋值主键）。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key(AutoIncrement = false)]
                [Computed("Id + 1")]
                public long Id { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM057")).IsFalse();
    }
}
