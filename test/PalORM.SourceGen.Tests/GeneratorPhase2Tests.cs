using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace PalORM.SourceGen.Tests;

internal sealed class GeneratorPhase2Tests
{
    [Test]
    public async Task ExternalConsumer_CompilesWithoutImplicitUsings_AndSupportsSameNamedEntities()
    {
        const string source = """
            using PalORM;

            public readonly record struct Ulid(string Value);

            public sealed class UlidConverter : IValueConverter<Ulid, string>
            {
                public string ToProvider(Ulid value) => value.Value;
                public Ulid FromProvider(string value) => new(value);
            }

            [Table("root_users")]
            public sealed partial class RootUser
            {
                [Key] public long Id { get; set; }
                [Column("created_at")] public System.DateTimeOffset CreatedAt { get; set; }
            }

            namespace Alpha
            {
                [Table("alpha_users")]
                public sealed partial class User
                {
                    [Key] public long Id { get; set; }
                    [Column("created_at")] public System.DateTimeOffset CreatedAt { get; set; }
                    [Column("updated_at")] public System.DateTimeOffset UpdatedAt { get; set; }
                    [Column("external_id")]
                    [Converter(typeof(global::UlidConverter))]
                    public global::Ulid ExternalId { get; set; }
                    [Column("secondary_id")]
                    [Converter(typeof(global::UlidConverter))]
                    public global::Ulid SecondaryId { get; set; }
                }
            }

            namespace Beta
            {
                [Table("beta_users")]
                public sealed partial class User
                {
                    [Key] public long Id { get; set; }
                    [Column("created_at")] public System.DateTimeOffset CreatedAt { get; set; }
                }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string errors = FormatErrors(result.OutputCompilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);
        string[] helperNames =
        [
            .. result.GeneratedSources.Values
                .SelectMany(static text => CSharpSyntaxTree.ParseText(text).GetRoot()
                    .DescendantNodes().OfType<ClassDeclarationSyntax>())
                .Select(static declaration => declaration.Identifier.ValueText)
                .Where(static name => name.StartsWith("RowFactory_", StringComparison.Ordinal)
                    || name.StartsWith("CommandFactory_", StringComparison.Ordinal)
                    || name.StartsWith("Migration_", StringComparison.Ordinal)
                    || name.StartsWith("TypeMapper_", StringComparison.Ordinal))
        ];

        await Assert.That(errors).IsEmpty();
        await Assert.That(generated).Contains("global::RootUser");
        await Assert.That(generated).Contains("global::Alpha.User");
        await Assert.That(generated).Contains("global::Beta.User");
        await Assert.That(helperNames.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(helperNames.Length);
    }

    [Test]
    public async Task InsertMetadata_UsesOneColumnPredicateAndOrder()
    {
        const string source = """
            using PalORM;

            namespace Models
            {
                [Table("items")]
                public sealed partial class Item
                {
                    [Key] public long Id { get; set; }
                    [Column("name")] public string Name { get; set; } = "";
                    [Column("ignored")]
                    [IgnoreOnInsert]
                    public string Ignored { get; set; } = "";
                    [Column("timestamp")]
                    [Timestamp]
                    public long Timestamp { get; set; }
                    [Column("computed")]
                    [Computed("name || '-computed'")]
                    public string Computed { get; set; } = "";
                }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string errors = FormatErrors(result.OutputCompilation);
        string commandFactory = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("CommandFactory_", StringComparison.Ordinal)).Value;
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];
        string bindInsert = ExtractMethod(commandFactory, "BindInsertToBatch(", "BindInsertValues(");

        await Assert.That(errors).IsEmpty();
        // 评审 2026-09-02：legacy InsertSql const 已删除——断言 Registry 的方言 SQL（SQLite 集，
        // 标识符经方言引号转义），与 BindInsert 同谓词同序（IsUpdatableColumn 单一真源）。
        await Assert.That(registry).Contains(
            "INSERT INTO \\\"items\\\" (\\\"name\\\") VALUES (@p0)");
        await Assert.That(bindInsert).Contains("entity.Name");
        await Assert.That(bindInsert).DoesNotContain("entity.Ignored");
        await Assert.That(bindInsert).DoesNotContain("entity.Timestamp");
        await Assert.That(bindInsert).DoesNotContain("entity.Computed");
        // v4.6：BindInsertValues 是参数复用路径，已重新引入
        await Assert.That(commandFactory).Contains("BindInsertValues");
        await Assert.That(registry).Contains("new[] { \"name\" }");
    }

    [Test]
    public async Task InvalidOwnedJson_ReportsOnlyPalormDiagnostic_AndIsNotGenerated()
    {
        const string source = """
            using PalORM;

            [Table("invalid_json")]
            public sealed partial class InvalidJsonEntity
            {
                [Key] public long Id { get; set; }
                [Column("payload")]
                [OwnedJson]
                public Payload Payload { get; set; } = new();
            }

            public sealed class Payload
            {
                public string Value { get; set; } = "";
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM008"]);
        await Assert.That(generated).DoesNotContain("InvalidJsonEntity");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ComputedColumn_GeneratesStoredExpression()
    {
        const string source = """
            using PalORM;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("computed")]
                [Computed("\"name\" || '-computed'")]
                public string Computed { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(migration).Contains(
            "\\\"computed\\\" TEXT GENERATED ALWAYS AS (\\\"name\\\" || '-computed') STORED");
    }

    [Test]
    public async Task Converter_UsesProviderTypeForDdlBindingAndMaterialization()
    {
        const string source = """
            using PalORM;

            public readonly record struct Ulid(string Value);

            public sealed class UlidConverter : IValueConverter<Ulid, string>
            {
                public string ToProvider(Ulid value) => value.Value;
                public Ulid FromProvider(string value) => new(value);
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")]
                [Converter(typeof(UlidConverter))]
                public Ulid ExternalId { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string generated = string.Join("\n", result.GeneratedSources.Values);
        string commandFactory = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("CommandFactory_", StringComparison.Ordinal)).Value;
        string rowFactory = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("RowFactory_", StringComparison.Ordinal)).Value;
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // v4.0 优化 A：CommandFactory emit 从 `new Converter()` 内联改为类级 static readonly 单例字段，
        // 与 RowFactory 模式对齐（百万行 BulkInsert 含 Converter 列省 ~N 万 Gen0 分配）。
        await Assert.That(commandFactory).Contains(
            "global::UlidConverter _conv_ExternalId = new global::UlidConverter()");
        await Assert.That(commandFactory).Contains("_conv_ExternalId.ToProvider(entity.ExternalId)");
        await Assert.That(commandFactory).DoesNotContain("new global::UlidConverter()).ToProvider(entity");
        // v3.1: RowFactory emit 从 `new Converter()` 内联改为类级 static readonly 单例字段。
        // 断言 emit 同时含：(1) 类级 _conv_<prop> 字段声明；(2) Read lambda 内引用字段调用 FromProvider。
        await Assert.That(rowFactory).Contains(
            "global::UlidConverter _conv_ExternalId = new global::UlidConverter()");
        await Assert.That(rowFactory).Contains("_conv_ExternalId!.FromProvider(r.GetString(1))");
        await Assert.That(rowFactory).DoesNotContain("new global::UlidConverter()).FromProvider");
        await Assert.That(migration).Contains("\\\"external_id\\\" TEXT");
        await Assert.That(generated).DoesNotContain("ReadUlidFromBlob");
        await Assert.That(generated).DoesNotContain("ReadGuidFromBlob");
    }

    [Test]
    public async Task UlidWithoutConverter_ReportsPalorm016_AndIsNotGenerated()
    {
        const string source = """
            using PalORM;

            public readonly struct Ulid;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")] public Ulid ExternalId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016"]);
        await Assert.That(generated).DoesNotContain("global::Item");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task InvalidAndMissingConverters_ReportPalorm016_AndAreNotGenerated()
    {
        const string source = """
            using PalORM;

            public readonly struct Ulid;

            public sealed class WrongConverter : IValueConverter<string, int[]>
            {
                public int[] ToProvider(string value) => [];
                public string FromProvider(int[] value) => "";
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("optional_id")] public Ulid? OptionalId { get; set; }
                [Column("external_id")]
                [Converter(typeof(WrongConverter))]
                public Ulid ExternalId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016", "PALORM016"]);
        await Assert.That(generated).DoesNotContain("global::Item");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task NotMappedUlid_DoesNotBlockEntityGeneration()
    {
        const string source = """
            using PalORM;

            public readonly struct Ulid;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [NotMapped] public Ulid TransientId { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        // PALORM024 不应触发（加了 Name 列后实体有可更新列）；PALORM016 不应触发（NotMapped 排除了 Ulid）
        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            .IsEmpty();
        await Assert.That(generated).Contains("global::Item");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ConverterPrimaryKey_BindDeleteUsesProviderValue()
    {
        const string source = """
            using PalORM;

            public readonly record struct Ulid(string Value);

            public sealed class UlidConverter : IValueConverter<Ulid, string>
            {
                public string ToProvider(Ulid value) => value.Value;
                public Ulid FromProvider(string value) => new(value);
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key]
                [Converter(typeof(UlidConverter))]
                public Ulid Id { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string commandFactory = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("CommandFactory_", StringComparison.Ordinal)).Value;
        string bindDelete = ExtractMethod(commandFactory, "BindDelete(", "SetId(");

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // v4.0 优化 A：BindDelete 也走单例字段 _conv_<prop>，不再每次 new Converter。
        // UNNEST 阶段 B：cast 加外层括号（((global::Ulid)key)）——与 BuildDeleteKeyArray 同源。
        await Assert.That(bindDelete).Contains("_conv_Id.ToProvider(((global::Ulid)key))");
        await Assert.That(bindDelete).DoesNotContain("new global::UlidConverter()).ToProvider((global::Ulid)key)");
    }

    [Test]
    public async Task ExternalConverterWithInternalConstructor_ReportsPalorm016()
    {
        const string converterSource = """
            using PalORM;

            public readonly record struct ExternalId(string Value);

            public sealed class ExternalConverter
                : IValueConverter<ExternalId, string>
            {
                internal ExternalConverter() { }
                public string ToProvider(ExternalId value) => value.Value;
                public ExternalId FromProvider(string value) => new(value);
            }
            """;
        CSharpCompilation converterCompilation = CreateCompilation(
            converterSource,
            assemblyName: "ExternalConverters");
        using var image = new MemoryStream();
        await Assert.That(converterCompilation.Emit(image).Success).IsTrue();
        MetadataReference converterReference =
            MetadataReference.CreateFromImage(image.ToArray());

        const string consumerSource = """
            using PalORM;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")]
                [Converter(typeof(ExternalConverter))]
                public ExternalId ExternalId { get; set; }
            }
            """;
        CSharpCompilation consumerCompilation = CreateCompilation(
            consumerSource,
            [converterReference]);
        ImmutableArray<Diagnostic> diagnostics = await consumerCompilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(consumerCompilation);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task UnknownGuidLikeType_ReportsPalorm016_WithoutGeneratedErrors()
    {
        const string source = """
            using PalORM;

            public readonly struct OrderGuid;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("order_guid")] public OrderGuid OrderGuid { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task NullablePrimitive_UsesUnderlyingProviderType()
    {
        const string source = """
            using PalORM;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("optional_count")] public int? OptionalCount { get; set; }
                [Column("small_value")] public short SmallValue { get; set; }
                [Column("byte_value")] public byte ByteValue { get; set; }
                [Column("character")] public char Character { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;
        string rowFactory = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("RowFactory_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(migration).Contains("\\\"optional_count\\\" INTEGER");
        await Assert.That(migration).Contains("\\\"small_value\\\" SMALLINT");
        await Assert.That(migration).Contains("\\\"byte_value\\\" SMALLINT");
        await Assert.That(migration).Contains("\\\"character\\\" TEXT");
        await Assert.That(rowFactory).Contains(
            "r.IsDBNull(1) ? null : r.GetInt32(1)");
    }

    [Test]
    public async Task NullableProviderConverter_ReportsPalorm016_WithoutGeneration()
    {
        const string source = """
            using PalORM;

            public readonly record struct ExternalId(long Value);

            public sealed class NullableProviderConverter
                : IValueConverter<ExternalId, long?>
            {
                public long? ToProvider(ExternalId value) => value.Value;
                public ExternalId FromProvider(long? value) => new(value ?? 0);
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")]
                [Converter(typeof(NullableProviderConverter))]
                public ExternalId ExternalId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016"]);
        await Assert.That(generated).DoesNotContain("global::Item");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task GenericAndNestedEntities_ReportPalorm015_AndAreNotGenerated()
    {
        const string source = """
            using PalORM;

            [Table("generic_entities")]
            public sealed partial class GenericEntity<T>
            {
            }

            public static class Container
            {
                [Table("nested_entities")]
                public sealed partial class NestedEntity
                {
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM015", "PALORM015"]);
        await Assert.That(generated).DoesNotContain("GenericEntity");
        await Assert.That(generated).DoesNotContain("NestedEntity");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task UnsupportedPortableProviderTypes_ReportPalorm016()
    {
        // byte[] 一维数组已放行（白名单收窄），此处用 int[]/TimeSpan 继续锁定"无 DDL
        // 契约的 provider 类型仍拒绝"——含直接属性、converter 出口、多维数组三种形态。
        const string source = """
            using PalORM;

            public readonly record struct BinaryId(int[] Value);

            public sealed class BinaryIdConverter
                : IValueConverter<BinaryId, int[]>
            {
                public int[] ToProvider(BinaryId value) => value.Value;
                public BinaryId FromProvider(int[] value) => new(value);
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("payload")] public int[] Payload { get; set; } = [];
                [Column("duration")] public System.TimeSpan Duration { get; set; }
                [Column("matrix")] public byte[,] Matrix { get; set; } = new byte[1, 1];
                [Column("external_id")]
                [Converter(typeof(BinaryIdConverter))]
                public BinaryId ExternalId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016", "PALORM016", "PALORM016", "PALORM016"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ByteArrayColumns_GenerateCrudAndBlobDdl()
    {
        // byte[] 白名单放行后的正向全链路：零诊断 + 生成物可编译 + 读取走 GetFieldValue<byte[]>
        // + 三方言 DDL 均为 BLOB 语义（BYTEA/BLOB/LONGBLOB），不再落 TEXT 兜底。
        const string source = """
            using PalORM;

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("payload")] public byte[] Payload { get; set; } = [];
                [Column("preview")] public byte[]? Preview { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)).IsEmpty();
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(generated).Contains("GetFieldValue<byte[]>");
        await Assert.That(generated).Contains("BYTEA");
        await Assert.That(generated).Contains("LONGBLOB");
        await Assert.That(generated).Contains("BLOB NOT NULL");
        // 参数绑定显式化：byte[] 列发射 DbType.Binary（PG COPY 据此推导 NpgsqlDbType.Bytea）
        await Assert.That(generated).Contains("p.DbType = global::System.Data.DbType.Binary;");
    }

    [Test]
    public async Task NullableReferenceProviderConverter_ReportsPalorm016()
    {
        const string source = """
            #nullable enable
            using PalORM;

            public readonly record struct ExternalId(string Value);

            public sealed class NullableStringConverter
                : IValueConverter<ExternalId, string?>
            {
                public string? ToProvider(ExternalId value) => value.Value;
                public ExternalId FromProvider(string? value) => new(value ?? "");
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")]
                [Converter(typeof(NullableStringConverter))]
                public ExternalId ExternalId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ExplicitInterfaceConverter_GeneratesCompilableInterfaceCalls()
    {
        const string source = """
            using PalORM;

            public readonly record struct ExternalId(string Value);

            public sealed class ExplicitConverter
                : IValueConverter<ExternalId, string>
            {
                string IValueConverter<ExternalId, string>.ToProvider(ExternalId value)
                    => value.Value;

                ExternalId IValueConverter<ExternalId, string>.FromProvider(string value)
                    => new(value);
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("external_id")]
                [Converter(typeof(ExplicitConverter))]
                public ExternalId ExternalId { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string generated = string.Join("\n", result.GeneratedSources.Values);

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // v4.0 优化 A：CommandFactory 也走单例字段——显式接口实现仍可通过类级字段调用。
        await Assert.That(generated).Contains(
            "IValueConverter<global::ExternalId, string> _conv_ExternalId = new global::ExplicitConverter()");
        await Assert.That(generated).Contains("_conv_ExternalId.ToProvider(entity.ExternalId)");
    }

    [Test]
    public async Task NotMappedProperties_DoNotSatisfyMappedEntityContracts()
    {
        const string source = """
            using PalORM;

            [SoftDelete]
            [Table("items")]
            public sealed partial class Item
            {
                [NotMapped]
                [Key]
                public long Id { get; set; }

                [NotMapped]
                [Column("deleted_at")]
                public string? DeletedAt { get; set; }

                [NotMapped]
                [ConcurrencyCheck]
                public string Version { get; set; } = "";

                [NotMapped]
                [OwnedJson]
                public object Payload { get; set; } = new();

                [NotMapped]
                [ForeignKey("missing", "id")]
                public long ParentId { get; set; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        // ITM-587/590 后 PALORM001/014 触发顺序变化（分析器注册结构改为 CompilationStartAction），
        // 用 Contains 替代 IsEquivalentTo 避免对执行顺序敏感——语义是"两者都触发"。
        // v5.0 PALORM026：[NotMapped]+映射特性互斥——此测试故意构造 4 个冲突属性，每个触发 PALORM026。
        // 不再断言 errorIds.Count（随 PALORM026 触发数变化，测试语义改为"两个核心规则都触发"）。
        var errorIds = diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)
            .ToList();
        await Assert.That(errorIds).Contains("PALORM001");
        await Assert.That(errorIds).Contains("PALORM014");
        // v5.0：[NotMapped]+映射特性冲突应触发 PALORM026（至少 4 次——Column/ConcurrencyCheck/OwnedJson/ForeignKey）
        await Assert.That(errorIds.Count(id => id == "PALORM026")).IsGreaterThanOrEqualTo(4);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task OwnedJsonWithConverter_ReportsPalorm016_WithoutGeneration()
    {
        const string source = """
            using PalORM;

            public sealed class PayloadConverter
                : IValueConverter<string, string>
            {
                public string ToProvider(string value) => value;
                public string FromProvider(string value) => value;
            }

            [Table("items")]
            public sealed partial class Item
            {
                [Key] public long Id { get; set; }
                [Column("payload")]
                [OwnedJson]
                [Converter(typeof(PayloadConverter))]
                public string Payload { get; set; } = "";
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        // v5.0：PALORM027（[Converter]+[OwnedJson] 互斥）也会触发——消息比 PALORM016 更精准
        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM016", "PALORM027"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task UnsupportedEntityShape_ReportsPalorm015_WithoutGeneratedErrors()
    {
        const string source = """
            using PalORM;

            [Table("abstract_items")]
            public abstract partial class AbstractItem
            {
                [Key] public long Id { get; set; }
            }

            [Table("private_ctor_items")]
            public sealed partial class PrivateConstructorItem
            {
                private PrivateConstructorItem() { }
                [Key] public long Id { get; set; }
            }

            [Table("readonly_items")]
            public sealed partial class ReadonlyItem
            {
                [Key] public long Id { get; }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new PalORMAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorResult result = RunGenerator(compilation);

        await Assert.That(diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id))
            .IsEquivalentTo(["PALORM015", "PALORM015", "PALORM015"]);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task ProviderSpecificDdl_UsesDialectTypesAndQuotedIdentifiers()
    {
        const string source = """
            using PalORM;

            [Table("order")]
            public sealed partial class ReservedEntity
            {
                [Key] [Required] public long Id { get; set; }
                [Column("select")] public string Value { get; set; } = "";
                [Column("created_at")] public System.DateTimeOffset CreatedAt { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(migration).Contains("CreateTableSqlite");
        await Assert.That(migration).Contains("\\\"order\\\"");
        // P1-2（2026-11-26）：SQLite 自增主键默认不带 AUTOINCREMENT（opt-in 见
        // [Key(PreventIdReuse = true)]），故此处断言裸 INTEGER PRIMARY KEY。
        await Assert.That(migration).Contains(
            "\\\"Id\\\" INTEGER PRIMARY KEY NOT NULL");
        await Assert.That(migration).Contains("CreateTablePostgreSql");
        await Assert.That(migration).Contains(
            "\\\"Id\\\" BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY");
        await Assert.That(migration).Contains("TIMESTAMPTZ");
        await Assert.That(migration).Contains("CreateTableMySql");
        await Assert.That(migration).Contains("`order`");
        await Assert.That(migration).Contains("`Id` BIGINT AUTO_INCREMENT PRIMARY KEY");
        await Assert.That(migration).Contains("DATETIME(6)");
        await Assert.That(registry).Contains("CreateTableSqlByDialect");
    }

    [Test]
    public async Task GeneratedCrudSql_QuotesReservedIdentifiersForEachDialect()
    {
        const string source = """
            using PalORM;

            [Table("order")]
            public sealed partial class ReservedEntity
            {
                [Key] public string Id { get; set; } = "";
                [Column("select")] public string Value { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(registry).Contains("CommandSqlsByDialect");
        await Assert.That(registry).Contains(
            "INSERT INTO \\\"order\\\" (\\\"Id\\\", \\\"select\\\")");
        await Assert.That(registry).Contains(
            "UPDATE \\\"order\\\" SET \\\"select\\\" = @p0 WHERE \\\"Id\\\" = @p1");
        await Assert.That(registry).Contains(
            "DELETE FROM \\\"order\\\" WHERE \\\"Id\\\" = @p0");
        await Assert.That(registry).Contains(
            "INSERT INTO `order` (`Id`, `select`)");
        await Assert.That(registry).Contains(
            "UPDATE `order` SET `select` = @p0 WHERE `Id` = @p1");
        await Assert.That(registry).Contains(
            "DELETE FROM `order` WHERE `Id` = @p0");
    }

    [Test]
    public async Task IdentifierLiterals_AreEncodedWithoutChangingValues()
    {
        const string source = """
            using PalORM;

            [Table("order\"archive\\2026")]
            public sealed partial class EscapedEntity
            {
                [Key]
                [Column("id`\"value\\part")]
                public string Id { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // 评审 2026-09-02：CommandFactory 的 legacy const 已删除——转义字面量断言改锁
        // Registry（方言 SQL 是唯一真源，ToCSharpLiteral 转义路径不变）。
        await Assert.That(registry).Contains("order\\\"archive\\\\2026");
        await Assert.That(registry).Contains("id`\\\"value\\\\part");
    }

    [Test]
    public async Task NonNumericPrimaryKeys_AreNotMarkedAsGenerated()
    {
        const string source = """
            using PalORM;

            public readonly record struct ExternalId(string Value);

            public sealed class ExternalIdConverter
                : IValueConverter<ExternalId, string>
            {
                public string ToProvider(ExternalId value) => value.Value;
                public ExternalId FromProvider(string value) => new(value);
            }

            [Table("string_entities")]
            public sealed partial class StringEntity
            {
                [Key] public string Id { get; set; } = "";
                [Column("name")] public string Name { get; set; } = "";
            }

            [Table("converted_entities")]
            public sealed partial class ConvertedEntity
            {
                [Key]
                [Converter(typeof(ExternalIdConverter))]
                public ExternalId Id { get; set; }

                [Column("name")] public string Name { get; set; } = "";
            }

            [Table("generated_entities")]
            public sealed partial class GeneratedEntity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        // 注册代码按 IL 预算分块后，SetIdDelegates 的条目不再是一段连续区块——按行提取。
        // 必须先断言提取到内容：定位失效时下面"不含某实体"的负向断言会在空集上静默通过。
        string[] setIdDelegates = [.. registry.Split('\n')
            .Where(static line => line.Contains("draft.SetIdDelegates[", StringComparison.Ordinal))];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(setIdDelegates.Length).IsEqualTo(1);
        await Assert.That(setIdDelegates[0]).Contains("global::GeneratedEntity");
        await Assert.That(setIdDelegates[0]).DoesNotContain("global::StringEntity");
        await Assert.That(setIdDelegates[0]).DoesNotContain("global::ConvertedEntity");
    }

    [Test]
    public async Task IndexAnnotations_GenerateDialectIndexDdlAndRegistryEntry()
    {
        const string source = """
            using PalORM;
            [Table("idx_items")]
            [Index("idx_items_status_total", "status", "total")]
            public sealed partial class IndexedItem
            {
                [Key] public long Id { get; set; }
                [Column("status")] public string Status { get; set; } = "";
                [Column("total")] public long Total { get; set; }
                [Column("code")]
                [Unique]
                public string Code { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // 复合索引三方言：SQLite/PG 带 IF NOT EXISTS，MySQL 不带（幂等由运行时兜底）
        await Assert.That(migration).Contains(
            "CREATE INDEX IF NOT EXISTS \\\"idx_items_status_total\\\" ON \\\"idx_items\\\" (\\\"status\\\", \\\"total\\\")");
        await Assert.That(migration).Contains(
            "CREATE INDEX `idx_items_status_total` ON `idx_items` (`status`, `total`)");
        await Assert.That(migration).DoesNotContain("CREATE INDEX IF NOT EXISTS `");
        // [Unique] 升为单列唯一索引
        await Assert.That(migration).Contains(
            "CREATE UNIQUE INDEX IF NOT EXISTS \\\"ux_idx_items_code\\\" ON \\\"idx_items\\\" (\\\"code\\\")");
        // 注册链接入
        await Assert.That(registry).Contains("CreateIndexSqlByDialect");
        await Assert.That(registry).Contains("CreateIndexesSqlite");
    }

    [Test]
    public async Task EntityWithoutIndexes_GeneratesEmptyIndexArraysAndEmptyRegistryEntry()
    {
        const string source = """
            using PalORM;
            [Table("plain_items")]
            public sealed partial class PlainItem
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;
        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(migration).Contains("CreateIndexesSqlite = global::System.Array.Empty<string>()");
        // r18/ITM-672：零索引实体也必须进入 CreateIndexSqlByDialect（值为空集）——
        // 运行时"缺键即拒绝"据此区分无索引（空集）与旧生成器/手工片段（键缺失）
        await Assert.That(registry).Contains("[typeof(global::PlainItem)] = new global::PalORM.CreateIndexSqlSet");
    }

    [Test]
    public async Task DecimalColumn_EmitsExplicitPrecision_AllDialects()
    {
        // ITM-303：MySQL 裸 DECIMAL 即 DECIMAL(10,0)，小数静默截断
        const string source = """
            using PalORM;

            [Table("prices")]
            public sealed partial class Price
            {
                [Key] public long Id { get; set; }
                [Column("amount")] public decimal Amount { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // r19/T-P3-13：逐方言段各自断言——原单 Contains 只证明至少一方言有显式精度
        // 三方言（列名带引用符）统一显式精度；legacy CreateTable 走 DbTypeName 不在断言范围
        string sqliteSection = ExtractMethod(migration, "CreateTableSqlite", "CreateTablePostgreSql");
        string pgSection = ExtractMethod(migration, "CreateTablePostgreSql", "CreateTableMySql");
        string mySqlSection = ExtractMethod(migration, "CreateTableMySql", "CreateIndexesSqlite");
        await Assert.That(sqliteSection).Contains("DECIMAL(18,6)");
        await Assert.That(pgSection).Contains("DECIMAL(18,6)");
        await Assert.That(mySqlSection).Contains("DECIMAL(18,6)");
        await Assert.That(sqliteSection).DoesNotContain("DECIMAL ");
    }

    [Test]
    public async Task MySqlIndexedStringColumn_EmitsVarchar_NotText()
    {
        // ITM-201：MySQL 对 TEXT 列建索引报 1170（非 1061，不被幂等兜底吞）
        const string source = """
            using PalORM;

            [Table("indexed_items")]
            [Index("ux_indexed_items_sku", "sku", Unique = true)]
            public sealed partial class IndexedItem
            {
                [Key] public long Id { get; set; }
                [Column("sku")] [Required] public string Sku { get; set; } = "";
                [Column("note")] public string? Note { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // MySQL 方言：被索引列 VARCHAR(255)，未被索引列保持 TEXT（MySQL 列名用反引号引用）
        string mysqlSection = ExtractMethod(migration, "CreateTableMySql", "CreateIndexesSqlite");
        await Assert.That(mysqlSection).Contains("`sku` VARCHAR(255)");
        await Assert.That(mysqlSection).Contains("`note` TEXT");
    }

    [Test]
    public async Task MySqlIndexedStringColumn_WithExplicitLength_EmitsDeclaredVarchar()
    {
        // F13 锁定（2026-12-04，P1-09）：显式 [Column(Length)] 优先于隐式 VARCHAR(255)——
        // 原实现无条件落 255，声明的 Length 在有索引/主键时不生效（用户以为 64，
        // 实际 DDL 是 255）。
        const string source = """
            using PalORM;

            [Table("indexed_items")]
            [Index("ux_indexed_items_sku", "sku", Unique = true)]
            public sealed partial class IndexedItem
            {
                [Key] public long Id { get; set; }
                [Column("sku", Length = 64)] [Required] public string Sku { get; set; } = "";
                [Column("note")] public string? Note { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        string mysqlSection = ExtractMethod(migration, "CreateTableMySql", "CreateIndexesSqlite");
        await Assert.That(mysqlSection).Contains("`sku` VARCHAR(64)");
    }

    [Test]
    public async Task NonNullableAnnotatedColumn_EmitsNotNull_WithoutRequired()
    {
        // ITM-312：DDL NOT NULL 与 RowFactory 的 IsDBNull 守卫必须共用可空性语义源——
        // 非空注解列若建成可空，外部写入 NULL 后物化直接抛异常
        const string source = """
            using PalORM;

            [Table("annotated_items")]
            public sealed partial class AnnotatedItem
            {
                [Key] public long Id { get; set; }
                [Column("plain_name")] public string PlainName { get; set; } = "";
                [Column("optional_note")] public string? OptionalNote { get; set; }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string migration = result.GeneratedSources.Single(pair =>
            pair.Key.StartsWith("Migration_", StringComparison.Ordinal)).Value;

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(migration).Contains("\\\"plain_name\\\" TEXT NOT NULL");
        await Assert.That(migration).DoesNotContain("\\\"optional_note\\\" TEXT NOT NULL");
    }

    [Test]
    public async Task SqlTemplate_MultipleTemplates_PartialClassAndCleanSqlConstant()
    {
        // ITM-305：① 非 partial 固定类名使第二个模板 CS0101；② SQL 提取混入边界引号
        const string source = """
            using PalORM;

            public static class Queries
            {
                [SqlTemplate("ActiveUsers")]
                public static System.FormattableString ActiveUsersTemplate()
                    => $"SELECT * FROM users WHERE active = 1";

                [SqlTemplate("RecentOrders")]
                public static System.FormattableString RecentOrdersTemplate()
                    => $"SELECT * FROM orders ORDER BY id DESC";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        var templates = result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .ToList();

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(templates.Count).IsEqualTo(2);
        string combined = string.Join("\n", templates.Select(pair => pair.Value));
        await Assert.That(combined).Contains("public static partial class SqlTemplates");
        // SQL 常量不得含边界引号字符（ITM-411 后生成物原样搬运插值表达式语法）
        await Assert.That(combined).Contains(@"ActiveUsers = $""SELECT * FROM users WHERE active = 1"";");
        await Assert.That(combined).Contains(@"RecentOrders = $""SELECT * FROM orders ORDER BY id DESC"";");
    }

    /// <summary>T08a（2026-12-12 线索 B12）探针：非常量洞（方法内局部变量）不能提升为
    /// 静态模板字段——生成器静默跳过模板（宿主方法保留手写实现），不产生 .g.cs 错误，
    /// 证实线索所述「固化」实为「不生成」且与设计一致。</summary>
    [Test]
    public async Task SqlTemplate_NonConstantHole_DoesNotGenerateAndCompiles()
    {
        const string source = """
            using PalORM;

            public static class Queries
            {
                [SqlTemplate("WithLocal")]
                public static System.FormattableString WithLocalTemplate()
                {
                    int limit = 10;
                    return $"SELECT * FROM t LIMIT {limit}";
                }
            }
            """;

        GeneratorResult result = RunGenerator(source);
        var templates = result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .ToList();

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty()
            .Because("跳过生成后宿主方法照常编译");
        await Assert.That(templates.Count).IsEqualTo(0)
            .Because("运行期变量洞不提升为静态字段，模板不生成");
    }

    [Test]
    public async Task SqlTemplate_CommentContainingDollarQuote_DoesNotConfuseExtraction()
    {
        // ITM-411 负向：方法前注释含 $" 时文本扫描会取错内容——语法树提取免疫
        const string source = """
            using PalORM;

            public static class Queries
            {
                // 旧格式示例: $"SELECT wrong FROM comment"
                [SqlTemplate("RealQuery")]
                public static System.FormattableString RealQueryTemplate()
                    => $"SELECT id FROM real_table";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        string combined = string.Join("\n", result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .Select(pair => pair.Value));

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(combined).Contains("real_table");
        await Assert.That(combined).DoesNotContain("comment");
    }

    [Test]
    public async Task SqlTemplate_EscapedQuoteInSql_GeneratesValidCode()
    {
        // ITM-411 负向：SQL 含转义引号时文本扫描按 \" 截断——语法树原样搬运保持合法
        const string source = """
            using PalORM;

            public static class Queries
            {
                [SqlTemplate("Quoted")]
                public static System.FormattableString QuotedTemplate()
                    => $"SELECT \"col\" FROM t";
            }
            """;

        GeneratorResult result = RunGenerator(source);

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // r19/T-P3-12：仅编译零错不证明生成了模板——生成被跳过同样绿。补生成物内容断言。
        string combined = string.Join("\n", result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .Select(pair => pair.Value));
        await Assert.That(combined).Contains("Quoted");
        await Assert.That(combined).Contains("FROM t");
    }

    [Test]
    public async Task SqlTemplate_ReferencingMethodParameter_IsSkippedInsteadOfCs0103()
    {
        // ITM-411 负向：插值洞引用方法参数——提升为静态字段会 CS0103，正确行为是跳过生成
        const string source = """
            using PalORM;

            public static class Queries
            {
                [SqlTemplate("ByStatus")]
                public static System.FormattableString ByStatusTemplate(string status)
                    => $"SELECT * FROM orders WHERE status = {status}";
            }
            """;

        GeneratorResult result = RunGenerator(source);

        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(result.GeneratedSources.Any(pair =>
            pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal)
            && pair.Value.Contains("ByStatus", StringComparison.Ordinal))).IsFalse();
    }

    private static GeneratorResult RunGenerator(string source)
        => RunGenerator(CreateCompilation(source));

    private static GeneratorResult RunGenerator(CSharpCompilation compilation)
    {
        GeneratorDriver driver = GeneratorTestHost.CreateDriver(
            compilation,
            additionalTexts: null,
            TestConfigOptionsProvider.Create(new Dictionary<string, string>()));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out _);
        GeneratorTestHost.ThrowIfAnyGeneratorThrew(driver.GetRunResult());

        var generatedSources = driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .ToDictionary(
                static source => source.HintName,
                static source => source.SourceText.ToString(),
                StringComparer.Ordinal);
        return new GeneratorResult((CSharpCompilation)outputCompilation, generatedSources);
    }

    private static CSharpCompilation CreateCompilation(
        string source,
        IEnumerable<MetadataReference>? additionalReferences = null,
        string assemblyName = "GeneratorPhase2Consumer")
    {
        string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<MetadataReference> references = trustedAssemblies
            .Select(static path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location));
        if (additionalReferences is not null)
            references = references.Concat(additionalReferences);
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);

        return CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references.DistinctBy(static reference => reference.Display, StringComparer.Ordinal),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    private static string FormatErrors(Compilation compilation)
        => string.Join("\n", compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.ToString()));

    private static string ExtractMethod(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        return source[start..end];
    }

    private sealed record GeneratorResult(
        CSharpCompilation OutputCompilation,
        IReadOnlyDictionary<string, string> GeneratedSources);

    [Test]
    public async Task SqlTemplate_UnqualifiedStaticField_DoesNotGenerate()
    {
        // r11.5-D1/r12-A1 锁定：非限定静态引用（{TablePrefix}）在生成类 SqlTemplates 内
        // CS0103 不可解析——拒绝生成（ITM-573 家族）；限定引用（Repos.X）放行对照
        // r12-A1 修正：非限定静态的真实形态是"方法所在类自己的静态字段"（用户源码合法，
        // 生成到 namespace 级 SqlTemplates 才 CS0103）——跨类引用在用户源码就编译不过
        const string source = """
            using PalORM;
            public static class C
            {
                public static string TablePrefix = "t";
                [SqlTemplate("bad")]
                public static System.FormattableString Bad()
                    => $"SELECT * FROM {TablePrefix}";
                [SqlTemplate("good")]
                public static System.FormattableString Good()
                    => $"SELECT * FROM {C.TablePrefix}";
            }
            """;

        GeneratorResult result = RunGenerator(source);
        var templates = result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .ToList();

        // 限定引用可编译生成；非限定被拒（不产生 CS0103 的非法生成物）
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        string combined = string.Join(System.Environment.NewLine, templates.Select(pair => pair.Value));
        await Assert.That(combined.Contains("{TablePrefix}", StringComparison.Ordinal)).IsFalse();
        await Assert.That(combined.Contains("C.TablePrefix", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task SqlTemplate_UnqualifiedStaticMethod_DoesNotGenerate()
    {
        // r14-S1/r13-A 锁定：非限定静态方法 {M()} 与字段同族拒绝
        const string source = """
            using PalORM;
            public static class C
            {
                public static long NextId() => 1;
                [SqlTemplate("m")]
                public static System.FormattableString M()
                    => $"SELECT {NextId()}";
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string combined = string.Join(System.Environment.NewLine, result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .Select(pair => pair.Value));
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        await Assert.That(combined.Contains("{NextId()}", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task SqlTemplate_QualifiedMathReference_CompilesWithoutImplicitUsings()
    {
        // r14-S1/r13-B 锁定：{Math.PI} 限定引用在无 ImplicitUsings 宿主可解析（global using System）
        const string source = """
            using PalORM;
            public static class C
            {
                [SqlTemplate("pi")]
                public static System.FormattableString Pi()
                    => $"SELECT {System.Math.PI}";
            }
            """;
        GeneratorResult result = RunGenerator(source);
        // 生成物编译零错（CS0246 已被 global using System 消除）
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // r19/T-P3-12：补生成物内容断言——模板被跳过同样"编译零错"
        string combined = string.Join(System.Environment.NewLine, result.GeneratedSources
            .Where(pair => pair.Key.StartsWith("SqlTemplate", StringComparison.Ordinal))
            .Select(pair => pair.Value));
        await Assert.That(combined).Contains("System.Math.PI");
    }

    [Test]
    public async Task SqlFile_GenericContainingType_SkipsGeneration_WithCs8795AtMethod()
    {
        // r19/ITM-686：泛型类不支持发射 partial（arity/约束无法逐字匹配）——
        // 跳过生成后宿主在方法处得到 CS8795，而非 .g.cs 的 CS0261
        const string source = """
            using PalORM;
            public partial class Repo<T>
            {
                [SqlFile("queries/get.sql")]
                public static partial string Get();
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string errors = FormatErrors(result.OutputCompilation);

        await Assert.That(result.GeneratedSources.Keys
            .Any(k => k.StartsWith("SqlFile", StringComparison.Ordinal))).IsFalse();
        await Assert.That(errors).Contains("CS8795");
        await Assert.That(errors).DoesNotContain("CS0261");
    }

    [Test]
    public async Task SqlFile_NestedContainingType_SkipsGeneration_WithCs8795AtMethod()
    {
        // r19/ITM-686：嵌套类同型——发射顶层 partial 会产生 CS0260 指向 .g.cs
        const string source = """
            using PalORM;
            public partial class Outer
            {
                public partial class Inner
                {
                    [SqlFile("queries/get.sql")]
                    public static partial string Get();
                }
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string errors = FormatErrors(result.OutputCompilation);

        await Assert.That(result.GeneratedSources.Keys
            .Any(k => k.StartsWith("SqlFile", StringComparison.Ordinal))).IsFalse();
        await Assert.That(errors).Contains("CS8795");
        await Assert.That(errors).DoesNotContain("CS0260");
    }

    [Test]
    [Arguments("public partial string Get();")]                              // 实例方法
    [Arguments("public static partial string Get(int id);")]                 // 带参数
    [Arguments("public static partial int Get();")]                          // 非 string 返回
    [Arguments("internal static partial string Get();")]                     // 非 public
    [Arguments("public static partial string Get<T>();")]                    // 泛型方法
    [Arguments("public static partial ref string Get();")]                   // ref 返回
    public async Task SqlFile_InvalidMethodShape_SkipsGeneration_WithCs8795AtMethod(string member)
    {
        // P2-10 残余：生成实现固定 `public static partial string Name()`，形状不匹配时
        // 冲突落在 .g.cs（CS0759/CS0111）。跳过生成后 CS8795 指向用户声明。
        string source = $$"""
            using PalORM;
            public partial class Repo
            {
                [SqlFile("queries/get.sql")]
                {{member}}
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string errors = FormatErrors(result.OutputCompilation);

        await Assert.That(result.GeneratedSources.Keys
            .Any(k => k.StartsWith("SqlFile", StringComparison.Ordinal))).IsFalse();
        await Assert.That(errors).Contains("CS8795");
        await Assert.That(errors).DoesNotContain("CS0111");
        await Assert.That(errors).DoesNotContain("CS0759");
    }

    [Test]
    public async Task SqlFile_ContentFromAdditionalFiles_IsEmbedded()
    {
        // 评审 2026-09-02：.sql 内容经 AdditionalFiles 进管线（模拟 targets 注入 **/*.sql）——
        // 生成器零磁盘 IO，内容成为增量缓存键。零 provider 指令的普通文件原样嵌入。
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-tests");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var texts = new AdditionalText[] { new TestAdditionalText(fullPath, "SELECT * FROM users;") };

        // 显式限定 GeneratorTestHost——本文件的私有 RunGenerator 不支持 AdditionalTexts 注入
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileConsumer", options, texts);

        string sqlFileKey = result.GeneratedSources.Keys
            .Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal));
        await Assert.That(result.GeneratedSources[sqlFileKey]).Contains("SELECT * FROM users;");
        // partial 实现已生成，宿主无 CS8795
        await Assert.That(FormatErrors(result.OutputCompilation)).DoesNotContain("CS8795");
    }

    [Test]
    public async Task SqlFile_RecordHost_GeneratesPartialRecord()
    {
        // 2026-10-22 终审 P2-10：record class 宿主的 TypeKind 仍是 Class，旧的硬编码
        // partial class 会与 partial record 冲突（CS0261 落 .g.cs）。
        const string source = """
            using PalORM;
            public partial record RecordQueries
            {
                [SqlFile("RecordQueries/get.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-record-tests");
        string fullPath = Path.Combine(projectDir, "RecordQueries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var texts = new AdditionalText[] { new TestAdditionalText(fullPath, "SELECT 1;") };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileRecordConsumer", options, texts);

        string sqlFileKey = result.GeneratedSources.Keys
            .Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal));
        string generated = result.GeneratedSources[sqlFileKey];
        await Assert.That(generated).Contains("partial record RecordQueries");
        await Assert.That(generated).DoesNotContain("partial class RecordQueries");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task DialectGating_NonPgTarget_OmitsPgFamily_AndRegistryPassesNull()
    {
        // R3-S4（2026-10-12）：PalORMTargetDialects=mysql 时——CommandFactory 不发射 PG 专属
        // 方法族（COPY 写入器 / 删除键数组 / UNNEST 逐列数组三件套 ×2），注册侧对应参数为
        // null（运行时回退路径既有）；三方言共有的 ConvertDeleteKey 不门控。缺省全发射由
        // 快照基线锁定（本套件快照未设该属性，逐位包含全家族）。
        const string source = """
            using PalORM;
            [Table("gate_probe")]
            public sealed partial class GateProbeEntity
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
                [Column("qty")] public int Qty { get; set; }
            }
            """;
        var options = new Dictionary<string, string>
        {
            ["build_property.PalORMTargetDialects"] = "mysql",
        };
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "DialectGateConsumer", options, []);

        string commandFactory = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("CommandFactory", StringComparison.Ordinal))];
        await Assert.That(commandFactory).DoesNotContain("CopyWriteRow");
        await Assert.That(commandFactory).DoesNotContain("BuildDeleteKeyArray");
        await Assert.That(commandFactory).DoesNotContain("FillUpdateColumnArrays");
        await Assert.That(commandFactory).DoesNotContain("FillUpsertColumnArrays");
        await Assert.That(commandFactory).DoesNotContain("CreateUpdateColumnArrays");
        await Assert.That(commandFactory).DoesNotContain("CreateUpsertColumnArrays");
        await Assert.That(commandFactory).DoesNotContain("ColumnArrayElementTypes");
        await Assert.That(commandFactory).Contains("ConvertDeleteKey");

        string registry = result.GeneratedSources["PalORM_Registry.g.cs"];
        await Assert.That(registry).Contains("copyWriteRow: null");
        await Assert.That(registry).Contains("buildDeleteKeyArray: null");
        await Assert.That(registry).Contains("fillUpdateColumnArrays: null");
        await Assert.That(registry).Contains("fillUpsertColumnArrays: null");

        // 编译零错误：门控后生成物不得有悬空方法引用（CS0103 等）
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task CopyRowWrite_ByteAndCharColumns_EmittedWithWidenedMapping()
    {
        // R4（2026-10-12 扩面）：byte → WriteInt16（PG SMALLINT 直写）、char → WriteString
        //（值表达式包 .ToString()）；含 byte/char 但无其他不支持列的实体不再整体回退参数池。
        const string source = """
            using PalORM;
            [Table("copy_widen_probe")]
            public sealed partial class CopyWidenEntity
            {
                [Key] public long Id { get; set; }
                [Column("b")] public byte B { get; set; }
                [Column("c")] public char C { get; set; }
                [Column("n")] public char? N { get; set; }
                [Column("s")] public string S { get; set; } = "";
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string commandFactory = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("CommandFactory", StringComparison.Ordinal))];

        await Assert.That(commandFactory).Contains("CopyWriteRow");
        // 自增键不参与 INSERT：B/C/N/S 的 COPY 序号为 0/1/2/3
        await Assert.That(commandFactory).Contains("sink.WriteInt16(0, entity.B)");
        await Assert.That(commandFactory).Contains("sink.WriteString(1, entity.C.ToString())");
        // nullable char：null 分流 WriteNull，非 null 侧 ToString（char?.ToString() 在非空
        // 分支等价 char.ToString()）
        await Assert.That(commandFactory).Contains("sink.WriteString(2, entity.N.ToString())");
        await Assert.That(commandFactory).Contains("sink.WriteNull(2)");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task CopyRowWrite_DateOnlyTimeOnlyColumns_EmittedWithTypedWrites()
    {
        // P2-2（2026-10-12 全量重读扩面）：DateOnly → WriteDateOnly、TimeOnly → WriteTimeOnly
        //（Npgsql 6+ 的 PG date/time 即 DateOnly/TimeOnly）；含 DateOnly/TimeOnly 但无其他
        // 不支持列（TimeSpan 等）的实体不再整体回退参数池。nullable 分支 null→WriteNull、
        // 非 null 侧 .Value 解包（NeedsValueUnwrap 对非 string/bytes 定型方法自动适用）。
        const string source = """
            using System;
            using PalORM;
            [Table("copy_dot_probe")]
            public sealed partial class CopyDotEntity
            {
                [Key] public long Id { get; set; }
                [Column("d")] public DateOnly D { get; set; }
                [Column("t")] public TimeOnly T { get; set; }
                [Column("nd")] public DateOnly? Nd { get; set; }
                [Column("nt")] public TimeOnly? Nt { get; set; }
            }
            """;
        GeneratorResult result = RunGenerator(source);
        string commandFactory = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("CommandFactory", StringComparison.Ordinal))];

        await Assert.That(commandFactory).Contains("CopyWriteRow");
        // 自增键不参与 INSERT：D/T/Nd/Nt 的 COPY 序号为 0/1/2/3
        await Assert.That(commandFactory).Contains("sink.WriteDateOnly(0, entity.D)");
        await Assert.That(commandFactory).Contains("sink.WriteTimeOnly(1, entity.T)");
        await Assert.That(commandFactory).Contains("sink.WriteDateOnly(2, entity.Nd.Value)");
        await Assert.That(commandFactory).Contains("sink.WriteNull(2)");
        await Assert.That(commandFactory).Contains("sink.WriteTimeOnly(3, entity.Nt.Value)");
        await Assert.That(commandFactory).Contains("sink.WriteNull(3)");
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task SqlFile_GeneratedDoc_UsesRelativePath_NotAbsolute()
    {
        // E24（2026-10-12 确定性修复）：来源标注用特性声明的相对路径——绝对路径含开发机
        // 盘符/目录，同一源码在不同机器产出不同 .g.cs，破坏可复现构建与增量缓存。
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-tests");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var texts = new AdditionalText[] { new TestAdditionalText(fullPath, "SELECT 1;") };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileConsumer", options, texts);
        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];

        await Assert.That(generated).Contains("Queries/get.sql");
        await Assert.That(generated).DoesNotContain(projectDir);
    }

    [Test]
    public async Task SqlFile_ProviderSectionReassembly_UsesLfNewlines()
    {
        // E25（2026-10-12 确定性修复）：段重组显式 '\n'——AppendLine 的换行符随宿主 OS 变化
        //（Windows \r\n / Linux \n），同一 .sql 在不同 OS 产出不同的嵌入常量字节。
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/sections.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-tests");
        string fullPath = Path.Combine(projectDir, "Queries", "sections.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var texts = new AdditionalText[]
        {
            new TestAdditionalText(fullPath, "-- @all\nSELECT 1;\nSELECT 2;\n-- @pg\nSELECT pg;")
        };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileConsumer", options, texts);
        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal))];

        // 选中段（@all）逐行重组成嵌入内容：行间必须是 \n（旧实现在 Windows 上是 \r\n）
        await Assert.That(generated).Contains("SELECT 1;\nSELECT 2;");
        await Assert.That(generated).DoesNotContain("SELECT 1;\r\nSELECT 2;");
    }

    [Test]
    public async Task SqlFile_MissingAdditionalFile_EmitsObsoleteErrorPlaceholder()
    {
        // .sql 不在 AdditionalFiles（未注入或文件不存在）→ Obsolete(error) 占位可检索
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/missing.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-tests");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileConsumer", options, []);

        string sqlFileKey = result.GeneratedSources.Keys
            .Single(k => k.StartsWith("SqlFile", StringComparison.Ordinal));
        string generated = result.GeneratedSources[sqlFileKey];
        await Assert.That(generated).Contains("[global::System.Obsolete(");
        await Assert.That(generated).Contains("SQL file not found");
    }

    [Test]
    public async Task SqlFile_OutputFollowsContent_ExactlyPerRun()
    {
        // 评审 2026-09-02 第二批：独立双跑锁定"内容→嵌入产物"映射——同一路径两种内容各自
        // 嵌入自身内容、零串扰。增量失效由管线结构保证（SqlFileContent 值相等进缓存键；
        // 公共 Roslyn API 无 additional-text 变更注入面，不伪造 driver 级增量断言——
        // 见 GeneratorTestHost.RunGeneratorWithSqlContent 注释）。
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-tests");
        string sqlPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };

        string first = GeneratorTestHost.RunGeneratorWithSqlContent(
            source, "SqlFileIncrementalConsumer", options, sqlPath, "SELECT 1;");
        string second = GeneratorTestHost.RunGeneratorWithSqlContent(
            source, "SqlFileIncrementalConsumer", options, sqlPath, "SELECT 2;");

        await Assert.That(first).Contains("SELECT 1;");
        await Assert.That(first).DoesNotContain("SELECT 2;");
        await Assert.That(second).Contains("SELECT 2;");
        await Assert.That(second).DoesNotContain("SELECT 1;");
    }

    [Test]
    public async Task RecordEntity_WithGetSetProperties_GeneratesFully()
    {
        // r17-S3/r15-N1 锁定（形态 A）：[Table] record get;set 真生成——修复前静默跳过
        const string source = """
            using PalORM;
            [Table("rec_items")]
            public record RecordItem
            {
                [Key] public long Id { get; set; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;
        GeneratorResult result = RunGenerator(source);
        await Assert.That(FormatErrors(result.OutputCompilation)).IsEmpty();
        // T-P2-01：逐族断言（原仅聚合 Contains "RecordItem"——RowFactory 缺失也过）
        string rowFactoryKey = result.GeneratedSources.Keys
            .Single(k => k.Contains("RowFactory", StringComparison.Ordinal));
        string commandFactoryKey = result.GeneratedSources.Keys
            .Single(k => k.Contains("CommandFactory", StringComparison.Ordinal));
        string registryKey = result.GeneratedSources.Keys
            .Single(k => k.Contains("PalORM_Registry", StringComparison.Ordinal));
        await Assert.That(result.GeneratedSources[rowFactoryKey])
            .Contains("RecordItem", StringComparison.Ordinal);
        await Assert.That(result.GeneratedSources[commandFactoryKey])
            .Contains("RecordItem", StringComparison.Ordinal);
        await Assert.That(result.GeneratedSources[registryKey])
            .Contains("RecordItem", StringComparison.Ordinal);
    }

    [Test]
    public async Task RecordEntity_PositionalParams_ReportsPalorm015()
    {
        // r17-S3 锁定（形态 B）：位置参数 record 无 public 无参构造 → PALORM015 Error
        const string source = """
            using PalORM;
            [Table("rec_pos")]
            public record PositionalItem(string Name)
            {
                [Key] public long Id { get; set; }
            }
            """;
        var (diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        // T-P1-01：仿 PALORM020 锁定消息文本——4a31520 文案订正（r16-QA1 init-only 放行）
        // 必须参与断言，诊断 ID 存在但文案回退时本测试失败。
        await Assert.That(diagnostics.Any(d =>
            d.Id == "PALORM015"
            && d.GetMessage(null).Contains("r16-QA1 订正", System.StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task RecordEntity_InitOnlyKey_ReportsPalorm022()
    {
        // r17-S3 锁定（形态 C）：record init-only [Key] → PALORM022（CS8852 防护）
        const string source = """
            using PalORM;
            [Table("rec_init")]
            public record InitKeyRecord
            {
                [Key] public long Id { get; init; }
                [Column("name")] public string Name { get; set; } = "";
            }
            """;
        var (diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM022")).IsTrue();
    }
}
