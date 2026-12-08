namespace PalORM.SourceGen.Tests;

/// <summary>G-05/G-06/G-07 生成器自守卫（2026-12-04）：PALORM020/021/052/051/057 对应的
/// 分析器规则被 .editorconfig/ruleset 降级或分析器未加载时，生成器必须以 PALORM045 兜底
/// 跳过该实体——不得产出重复列/重复索引/引用不存在列/超长索引名/控制字符类型名/生成列自增
/// 这类在迁移期才失败的非法 DDL。</summary>
public sealed class GeneratorSelfGuardTests
{
    private static async Task AssertSkippedAsync(string source, string expectedReasonMarker, string assemblyName)
    {
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, assemblyName);

        await Assert.That(result.Diagnostics
                .Any(d => d.Id == "PALORM045"
                    && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
                        .Contains(expectedReasonMarker, System.StringComparison.Ordinal)))
            .IsTrue()
            .Because($"坏实体应被生成器跳过并给出含 {expectedReasonMarker} 的 PALORM045 兜底诊断");
        await Assert.That(result.GeneratedSources.Keys
                .Any(k => k.StartsWith("RowFactory", System.StringComparison.Ordinal)))
            .IsFalse()
            .Because("被跳过的实体不应产出 RowFactory/CommandFactory/Migration 源文件");
    }

    [Test]
    public Task DuplicateColumnName_IsSkippedWithPalorm021() => AssertSkippedAsync("""
        using PalORM;
        namespace Models
        {
            [Table("dup_columns")]
            public sealed class DuplicateColumns
            {
                [Key] public long Id { get; set; }
                [Column("value")] public string First { get; set; } = "";
                [Column("Value")] public string Second { get; set; } = "";
            }
        }
        """, "PALORM021", "SelfGuardDuplicateColumns");

    [Test]
    public Task IndexColumnMissing_IsSkippedWithPalorm020() => AssertSkippedAsync("""
        using PalORM;
        namespace Models
        {
            [Table("missing_index_column")]
            [Index("ix_missing", "NoSuchColumn")]
            public sealed class MissingIndexColumn
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
        }
        """, "PALORM020", "SelfGuardMissingIndexColumn");

    [Test]
    public Task DuplicateIndexName_IsSkippedWithPalorm020() => AssertSkippedAsync("""
        using PalORM;
        namespace Models
        {
            [Table("duplicate_index_name")]
            [Index("ix_dup", "name")]
            [Index("IX_DUP", "code")]
            public sealed class DuplicateIndexName
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("code")] public string Code { get; set; } = "";
            }
        }
        """, "PALORM020", "SelfGuardDuplicateIndexName");

    [Test]
    public Task IndexNameTooLong_IsSkippedWithPalorm052() => AssertSkippedAsync($$"""
        using PalORM;
        namespace Models
        {
            [Table("long_index_name")]
            [Index("{{new string('x', 64)}}", "name")]
            public sealed class LongIndexName
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
        }
        """, "PALORM052", "SelfGuardLongIndexName");

    [Test]
    public Task UniqueDerivedIndexNameTooLong_IsSkippedWithPalorm052() => AssertSkippedAsync($$"""
        using PalORM;
        namespace Models
        {
            [Table("{{new string('t', 40)}}")]
            public sealed class LongUniqueColumn
            {
                [Key] public long Id { get; set; }
                [Column("{{new string('c', 40)}}")]
                [Unique]
                public string Value { get; set; } = "";
            }
        }
        """, "PALORM052", "SelfGuardLongUniqueName");

    [Test]
    public Task TypeNameWithControlCharacter_IsSkippedWithPalorm051() => AssertSkippedAsync("""
        using PalORM;
        namespace Models
        {
            [Table("bad_type_name")]
            public sealed class BadTypeName
            {
                [Key] public long Id { get; set; }
                [Column("payload", TypeName = "VARCHAR(10)\u0001")]
                public string Payload { get; set; } = "";
            }
        }
        """, "PALORM051", "SelfGuardTypeNameControlChar");

    [Test]
    public Task ComputedAutoIncrementKey_IsSkippedWithPalorm057() => AssertSkippedAsync("""
        using PalORM;
        namespace Models
        {
            [Table("computed_key")]
            public sealed class ComputedKey
            {
                [Key]
                [Computed("Id + 1")]
                public long Id { get; set; }
            }
        }
        """, "PALORM057", "SelfGuardComputedKey");

    [Test]
    public async Task ValidIndexedEntity_IsNotSkipped()
    {
        const string source = """
            using PalORM;
            namespace Models
            {
                [Table("valid_indexed")]
                [Index("ix_valid_name", "name")]
                public sealed class ValidIndexed
                {
                    [Key] public long Id { get; set; }
                    [Column("name", Length = 64)] public string Name { get; set; } = "";
                }
            }
            """;
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "SelfGuardValid");

        await Assert.That(result.Diagnostics.Any(d => d.Id == "PALORM045")).IsFalse();
        await Assert.That(result.GeneratedSources.Keys
            .Any(k => k.StartsWith("RowFactory", System.StringComparison.Ordinal))).IsTrue();
    }
}
