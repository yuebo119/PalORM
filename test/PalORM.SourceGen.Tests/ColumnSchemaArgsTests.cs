using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>
/// R3（v6.0）：[Column] 架构参数（Length/Precision/Scale/TypeName）的编译期契约——
/// PALORM017 停报（四参数已参与 DDL；StoreAs 仍报）、PALORM051 值域。
/// DDL 形态（VARCHAR(n)/DECIMAL(p,s)/TypeName 直通）由 SnapshotTests 的 FullFeatureEntity
/// （sku/weight/raw_kind 列）锁定。
/// </summary>
public sealed class ColumnSchemaArgsTests
{
    [Test]
    public async Task PALORM051_NegativeLength_Reports()
    {
        // 0 = 未设置（int? 属性在 v6.0 前是 CS0655 不可达面，改 int 后 0 为 sentinel 不报）
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name", Length = -1)]
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM051").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM051_ScaleGreaterThanPrecision_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Precision = 5, Scale = 8)]
                public decimal Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsTrue();
    }

    [Test]
    public async Task PALORM051_WhitespaceTypeName_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name", TypeName = " ")]
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsTrue();
    }

    [Test]
    public async Task PALORM051_ScaleOnlyAboveDefaultPrecision_Reports()
    {
        // C05（2026-12-12 缺陷 13）：只给 Scale 时 DDL 用默认精度 18——Scale=20 会生成
        // DECIMAL(18,20)，原实现只在两者都显式给出时比较，该组合漏报。
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Scale = 20)]
                public decimal Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsTrue();
    }

    [Test]
    public async Task PALORM051_ScaleOnlyWithinDefaultPrecision_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Scale = 6)]
                public decimal Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    [Arguments(4, true)]
    [Arguments(6, false)]
    [Arguments(18, false)]
    public async Task PALORM051_PrecisionOnly_UsesDefaultScale(int precision, bool expectError)
    {
        // M3（2026-12-15）：只给 Precision 时发射侧会补默认 Scale=6——Precision=4 实际生成
        // DECIMAL(4,6) 非法组合，必须在分析器阶段按同一共享纯函数拦截。
        string source = $$"""
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Precision = {{precision}})]
                public decimal Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM051")).IsEqualTo(expectError);
    }

    [Test]
    public async Task PALORM051_Precision4Scale2_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Precision = 4, Scale = 2)]
                public decimal Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task PALORM051_ValidArgs_DoNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name", Length = 128)]
                public string Name { get; set; } = "";
                [Column("amount", Precision = 10, Scale = 2)]
                public decimal Amount { get; set; }
                [Column("raw", TypeName = "JSONB")]
                public string Raw { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task PALORM017_ColumnSchemaArgs_StopReporting()
    {
        // v6.0 R3 起 Length/Precision/Scale/TypeName 参与 DDL——PALORM017 对四参数停报
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name", Length = 128, Precision = 10, Scale = 2, TypeName = "TEXT")]
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM017")).IsFalse();
    }

    [Test]
    public async Task PALORM051_LengthOnNonTextColumn_Reports()
    {
        // 适用面：Length 仅对 string/char 生效——byte[]/数值/时间列标注静默无效，051 一并拦截
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("data", Length = 512)]
                public byte[] Data { get; set; } = [];
                [Column("count", Precision = 10)]
                public int Count { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Count(d => d.Id == "PALORM051")).IsEqualTo(2);
    }

    [Test]
    public async Task PALORM051_NullableDecimalWithPrecision_DoesNotReport()
    {
        // 2026-10-22 终审 P1：decimal? 的 SpecialType 是 Nullable<T>，适用面必须 UnwrapNullable
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("amount", Precision = 10, Scale = 2)]
                public decimal? Amount { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task PALORM051_EnumWithLengthAsStringProvider_DoesNotReport()
    {
        // E9-01（2026-11-24）：enum 默认按 AsString 存储（provider=string），Length 合法。
        // 旧诊断只看 member.Type（enum 非 string/char）误报；这里锁定与 TableModel 覆写口径一致。
        const string source = """
            using PalORM;
            public enum Status { Active, Inactive }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("status", Length = 32)]
                public Status Status { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse()
            .Because("enum 默认 AsString 存储，provider=string，Length 适用");
    }

    [Test]
    public async Task PALORM051_NullableCharWithLength_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("code", Length = 8)]
                public char? Code { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task PALORM051_ConverterMappedStringWithLength_DoesNotReport()
    {
        // 值域按 provider 类型判定：模型类型不是 string，但 [Converter] 映射到 string 时 Length 合法
        const string source = """
            using PalORM;
            public sealed class ModelId { public int Value { get; set; } }
            public sealed class ModelIdConverter : IValueConverter<ModelId, string>
            {
                public string ToProvider(ModelId value) => value.Value.ToString();
                public ModelId FromProvider(string value) => new ModelId { Value = int.Parse(value) };
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("model_id", Length = 32)]
                [Converter(typeof(ModelIdConverter))]
                public ModelId ModelId { get; set; } = new();
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM051")).IsFalse();
    }

    [Test]
    public async Task StoreAs_OnEnum_NoPalorm017_Or_053()
    {
        // ITM-553（v6.1）：StoreAs 参与读写双路径——PALORM017 停报（旧断言"仍告警"随之作废，
        // 基线提升理由=特性实施），枚举属性零诊断
        const string source = """
            using PalORM;
            public enum Kind { A, B }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("kind", StoreAs = StoreAs.AsInt32)]
                public Kind Kind { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id is "PALORM017" or "PALORM053")).IsFalse();
    }

    [Test]
    public async Task PALORM053_StoreAsOnNonEnum_Reports()
    {
        const string source = """
            using PalORM;
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("name", StoreAs = StoreAs.AsString)]
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM053")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM053").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM053_StoreAsWithConverter_Reports()
    {
        const string source = """
            using PalORM;
            public enum Kind { A, B }
            public sealed class KindConverter : PalORM.IValueConverter<Kind, string>
            {
                public string ToProvider(Kind value) => value.ToString();
                public Kind FromProvider(string value) => Kind.A;
            }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("kind", StoreAs = StoreAs.AsInt32)]
                [Converter(typeof(KindConverter))]
                public Kind Kind { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM053")).IsTrue();
    }

    [Test]
    public async Task PALORM053_AsInt32OnWideEnum_Reports()
    {
        // 底层 long 的枚举 + AsInt32 = 值截断 → Error
        const string source = """
            using PalORM;
            public enum WideKind : long { A = 1, B = 1L << 40 }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("kind", StoreAs = StoreAs.AsInt32)]
                public WideKind Kind { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM053")).IsTrue();
    }

    [Test]
    public async Task PALORM053_AsInt64OnWideEnum_DoesNotReport()
    {
        const string source = """
            using PalORM;
            public enum WideKind : long { A = 1, B = 1L << 40 }
            [Table("t")]
            public sealed class E
            {
                [Key] public long Id { get; set; }
                [Column("kind", StoreAs = StoreAs.AsInt64)]
                public WideKind Kind { get; set; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(static d => d.Id is "PALORM053" or "PALORM016")).IsFalse();
    }
}
