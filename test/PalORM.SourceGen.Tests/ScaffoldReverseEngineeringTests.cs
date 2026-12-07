using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using PalORM.Scaffold;

namespace PalORM.SourceGen.Tests;

/// <summary>Scaffold → PalORM 反向工程链路回归（BLOB/byte[]）。
/// <para>背景：Scaffold.TypeMapper 早已把 BLOB/bytea/varbinary 全族映射为 byte[]，
/// 但白名单放行前生成的实体被 PALORM016 整体拒绝——"生成即不可用"。byte[] 原生支持后
/// 本测试锁定全链路：DB 类型名 → C# 实体 → 源生成零诊断 → CRUD/BLOB DDL 齐。</para></summary>
internal sealed class ScaffoldReverseEngineeringTests
{
    [Test]
    public async Task TypeMapper_BinaryFamily_MapsToByteArray_AcrossDialects()
    {
        // SQLite 类型亲和性：BLOB 精确匹配
        await AssertBinaryAsync("BLOB", SchemaDialect.Sqlite);

        // PG/MySQL 二进制族（含长度后缀剥离：varbinary(8000) → varbinary）
        foreach ((string dbType, SchemaDialect dialect) in new[]
                 {
                     ("bytea", SchemaDialect.PostgreSql),
                     ("blob", SchemaDialect.PostgreSql),
                     ("binary", SchemaDialect.PostgreSql),
                     ("bytea", SchemaDialect.MySql),
                     ("varbinary(8000)", SchemaDialect.MySql),
                     ("binary(16)", SchemaDialect.MySql),
                     ("tinyblob", SchemaDialect.MySql),
                     ("mediumblob", SchemaDialect.MySql),
                     ("longblob", SchemaDialect.MySql),
                 })
        {
            await AssertBinaryAsync(dbType, dialect);
        }

        // 非二进制对照——防映射表被误改波及
        (string textType, _) = TypeMapper.Map("TEXT", SchemaDialect.Sqlite);
        await Assert.That(textType).IsEqualTo("string");
        (string varcharType, _) = TypeMapper.Map("varchar(255)", SchemaDialect.MySql);
        await Assert.That(varcharType).IsEqualTo("string");
    }

    [Test]
    public async Task ScaffoldedBlobEntity_PassesGeneration_WithCrudAndBlobDdl()
    {
        SchemaTable table = new("doc_blobs",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true, IsNullable: false),
            new SchemaColumn("title", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("content", "BLOB", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("thumb", "BLOB", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: true),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        // 生成物含 byte[] 属性与表注解；可空 BLOB 列带 ? 后缀（#nullable enable 下驱动 IsDBNull 守卫）
        await Assert.That(source).Contains("#nullable enable");
        await Assert.That(source).Contains("[Table(\"doc_blobs\")]");
        await Assert.That(source)
            .Contains("[Column(\"content\")] public byte[] Content { get; set; } = default!;");
        await Assert.That(source)
            .Contains("[Column(\"thumb\")] public byte[]? Thumb { get; set; } = default!;");

        // PalORM 分析器：零错误诊断（白名单放行前此处报 PALORM016、实体整体跳过生成）
        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "ScaffoldConsumer");
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)).IsEmpty();

        // 源生成器：产物可编译 + CRUD 绑定 + 三方言 BLOB DDL
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source);
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
        string generated = string.Join("\n", result.GeneratedSources.Values);
        await Assert.That(generated).Contains("GetFieldValue<byte[]>");
        await Assert.That(generated).Contains("BYTEA");
        await Assert.That(generated).Contains("LONGBLOB");
        await Assert.That(generated).Contains("BLOB NOT NULL");
    }

    [Test]
    public async Task ScaffoldedNonIdentityPrimaryKeys_DeclareAutoIncrementFalse_AndKeepColumnMapping()
    {
        SchemaTable table = new("accounts",
        [
            new SchemaColumn("user_id", "TEXT", IsPrimaryKey: true, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("display_name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        // 非自增主键必须显式 AutoIncrement=false；主键列名与属性名不同时仍要保留 [Column]。
        await Assert.That(source).Contains("[Key(AutoIncrement = false)]");
        await Assert.That(source).Contains("[Column(\"user_id\")]");
        await Assert.That(source).Contains("public string UserId { get; set; }");

        // 旧形态 [Key] 默认 AutoIncrement=true，字符串主键会触发 PALORM022。
        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "ScaffoldConsumer");
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)).IsEmpty();

        // 源生成器同样应接受该实体（字符串主键 + 列映射）。
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source);
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ScaffoldedIdentityAndAssignedLongKeys_EmitCorrectAutoIncrementFlags()
    {
        SchemaTable identity = new("identity_rows",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true, IsNullable: false),
            new SchemaColumn("name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string identitySource = EntityGenerator.Generate(identity, SchemaDialect.Sqlite, "Scaffolded");
        await Assert.That(identitySource).Contains("[Key(AutoIncrement = true)]");

        SchemaTable assigned = new("assigned_rows",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string assignedSource = EntityGenerator.Generate(assigned, SchemaDialect.Sqlite, "Scaffolded");
        await Assert.That(assignedSource).Contains("[Key(AutoIncrement = false)]");
    }

    [Test]
    public async Task ScaffoldedGuidPrimaryKey_DeclaresAutoIncrementFalse_AndCompiles()
    {
        SchemaTable table = new("guid_rows",
        [
            new SchemaColumn("id", "UUID", IsPrimaryKey: true, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.PostgreSql, "Scaffolded");

        await Assert.That(source).Contains("[Key(AutoIncrement = false)]");
        await Assert.That(source).Contains("public System.Guid Id { get; set; }");

        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "GuidScaffoldConsumer");
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source);
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task TypeMapper_MySqlUnsigned_LiftsToSignedWideType()
    {
        // PALORM016 白名单不含 uint/ulong/ushort：无符号列必须提升为覆盖完整值域的有符号类型
        await AssertMappedAsync("bigint(20) unsigned", SchemaDialect.MySql, "decimal");
        await AssertMappedAsync("int(10) unsigned", SchemaDialect.MySql, "long");
        await AssertMappedAsync("smallint(5) unsigned", SchemaDialect.MySql, "int");
        await AssertMappedAsync("tinyint(3) unsigned", SchemaDialect.MySql, "short");
        // 非 unsigned 不受影响
        await AssertMappedAsync("bigint(20)", SchemaDialect.MySql, "long");
        await AssertMappedAsync("varchar(255)", SchemaDialect.MySql, "string");
    }

    [Test]
    public async Task TypeMapper_PostgresArrayAndUnknownType_MarkedAsFallback()
    {
        // 实体列不支持非 byte[] 数组（PALORM016）：回退 string 且必须标记，供生成器加人工确认注释
        (string arrayType, bool _, bool arrayFallback) =
            TypeMapper.MapDetailed("_int4", SchemaDialect.PostgreSql);
        await Assert.That(arrayType).IsEqualTo("string");
        await Assert.That(arrayFallback).IsTrue();

        (string textArrayType, _, bool textArrayFallback) =
            TypeMapper.MapDetailed("text[]", SchemaDialect.PostgreSql);
        await Assert.That(textArrayType).IsEqualTo("string");
        await Assert.That(textArrayFallback).IsTrue();

        // PG domain / tsvector 等未识别类型同样标记
        (string domainType, _, bool domainFallback) =
            TypeMapper.MapDetailed("USER-DEFINED", SchemaDialect.PostgreSql);
        await Assert.That(domainType).IsEqualTo("string");
        await Assert.That(domainFallback).IsTrue();

        // 已知类型不标记 fallback
        (string jsonType, _, bool jsonFallback) =
            TypeMapper.MapDetailed("jsonb", SchemaDialect.PostgreSql);
        await Assert.That(jsonType).IsEqualTo("string");
        await Assert.That(jsonFallback).IsFalse();
    }

    [Test]
    public async Task ScaffoldedCompositePrimaryKey_MarksEveryKeyColumn()
    {
        SchemaTable table = new("order_items",
        [
            new SchemaColumn("order_id", "BIGINT", IsPrimaryKey: true, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("line_no", "BIGINT", IsPrimaryKey: true, IsAutoIncrement: false, IsNullable: false),
            new SchemaColumn("qty", "INTEGER", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.PostgreSql, "Scaffolded");

        // 两列主键都要标 [Key]（此前只标第一列，第二列被当成普通列——生成物 INSERT/WHERE 语义错误）；
        // 同时必须写明 PalORM 不支持复合主键（PALORM019 编译期 error），避免"生成即不可用"无人知晓
        int keyAnnotations = source.Split("[Key(").Length - 1;
        await Assert.That(keyAnnotations).IsEqualTo(2);
        await Assert.That(source).Contains("[Key(AutoIncrement = false)]");
        await Assert.That(source).Contains("PALORM019");
        await Assert.That(source).Contains("复合主键");
    }

    [Test]
    public async Task ScaffoldedKeylessTable_EmitsPalorm001Warning()
    {
        // 无主键表（真实库存在：bench_tenant_seed / perf_s1_seed / sp_probe_log）：
        // 生成物必须自带 PALORM001 警告，不能静默产出不可用实体
        SchemaTable table = new("seed_rows",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: true),
            new SchemaColumn("name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: true),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        await Assert.That(source).Contains("PALORM001");
        await Assert.That(source).Contains("该表未声明主键");
        await Assert.That(source).DoesNotContain("[Key(");
    }

    [Test]
    public async Task ScaffoldedReservedKeywordAndLeadingDigitIdentifiers_EscapeAndCompile()
    {
        SchemaTable table = new("weird_names",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true, IsNullable: false),
            // 列名 'class'：PascalCase 后是 Class（C# 大小写敏感，不冲突）；'1st_place' 数字开头需转义
            new SchemaColumn("class", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: true),
            new SchemaColumn("1st_place", "INTEGER", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        await Assert.That(source).Contains("public string? Class { get; set; }");
        await Assert.That(source).Contains("public long _1stPlace { get; set; }");
        // 原名必须保留在列映射里
        await Assert.That(source).Contains("[Column(\"class\")]");
        await Assert.That(source).Contains("[Column(\"1st_place\")]");

        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "WeirdScaffoldConsumer");
        await Assert.That(compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task ScaffoldedColumnNamedLikeTable_AvoidsCs0542()
    {
        // 表 user + 列 user：属性名与类名相同会触发 CS0542（member names cannot be the same
        // as their enclosing type）——生成物必须自动改名并保留 [Column] 映射。
        SchemaTable table = new("user",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true, IsNullable: false),
            new SchemaColumn("user", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        await Assert.That(source).Contains("public partial class User");
        await Assert.That(source).Contains("public string UserValue { get; set; }");
        await Assert.That(source).Contains("[Column(\"user\")]");

        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "UserTableConsumer");
        await Assert.That(compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task ScaffoldedSqliteAutoincrement_EmitsPreventIdReuse()
    {
        // AUTOINCREMENT 语义 = ROWID 永不复用；生成物应带 PreventIdReuse（否则重建 DDL 丢语义）
        SchemaTable table = new("seq_rows",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true,
                IsNullable: false, PreventIdReuse: true),
            new SchemaColumn("name", "TEXT", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: false),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.Sqlite, "Scaffolded");

        await Assert.That(source).Contains("[Key(AutoIncrement = true, PreventIdReuse = true)]");
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source);
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ScaffoldedFallbackColumn_EmitsManualConfirmationComment()
    {
        SchemaTable table = new("docs",
        [
            new SchemaColumn("id", "INTEGER", IsPrimaryKey: true, IsAutoIncrement: true, IsNullable: false),
            new SchemaColumn("search_vector", "tsvector", IsPrimaryKey: false, IsAutoIncrement: false, IsNullable: true),
        ]);
        string source = EntityGenerator.Generate(table, SchemaDialect.PostgreSql, "Scaffolded");

        await Assert.That(source).Contains("待人工确认");
        await Assert.That(source).Contains("tsvector");
        await Assert.That(source).Contains("public string? SearchVector { get; set; }");
    }

    private static async Task AssertMappedAsync(string dbType, SchemaDialect dialect, string expected)
    {
        (string csharpType, bool _) = TypeMapper.Map(dbType, dialect);
        await Assert.That(csharpType).IsEqualTo(expected);
    }

    private static async Task AssertBinaryAsync(string dbType, SchemaDialect dialect)
    {
        (string csharpType, bool isReferenceType) = TypeMapper.Map(dbType, dialect);
        await Assert.That(csharpType).IsEqualTo("byte[]");
        await Assert.That(isReferenceType).IsTrue();
    }
}
