using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>A（7.9.0）：[Projection] 构造器物化、name-bound 行工厂与 PALORM067 诊断。
/// <para>位置 record class / 只读构造类是原生 SQL 的常见不可变投影；生成器按构造参数名匹配
/// 映射列并发射 <c>new T(...)</c>，同时为每个实体/投影发射 <c>ReadByName</c>（按列名解析下标）。</para></summary>
public sealed class ProjectionConstructorTests
{
    [Test]
    public async Task PositionalRecordClass_GeneratesConstructorRowFactoryAndNameBoundFactory()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed record OrderRow(long Id, string Name);
            """;
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "CtorRecordConsumer");

        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
        string rowFactory = result.GeneratedSources
            .Single(static pair => pair.Key.StartsWith("RowFactory_", System.StringComparison.Ordinal)).Value;
        await Assert.That(rowFactory).Contains("ReadByName");
        await Assert.That(rowFactory).Contains("index[0]");
        await Assert.That(rowFactory).Contains("new global::OrderRow(");
        string projectionRegistry = result.GeneratedSources["PalORM_ProjectionRegistry.g.cs"];
        await Assert.That(projectionRegistry).Contains("NameBoundRowFactories");
        await Assert.That(projectionRegistry).Contains(".ReadByName");
    }

    [Test]
    public async Task ReadonlyClassWithConstructor_GeneratesCompilableRowFactory()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed class ReadonlyRow
            {
                public ReadonlyRow(long id, string name) { Id = id; Name = name; }
                public long Id { get; }
                public string Name { get; }
            }
            """;
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "ReadonlyCtorConsumer");

        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
        string rowFactory = result.GeneratedSources
            .Single(static pair => pair.Key.StartsWith("RowFactory_", System.StringComparison.Ordinal)).Value;
        await Assert.That(rowFactory).Contains("new global::ReadonlyRow(");
    }

    [Test]
    public async Task PositionalRecordClass_ColumnOrderFollowsConstructorParameters()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed record OrderedRow(long Id, string Name);
            """;
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "CtorOrderConsumer");

        string projectionRegistry = result.GeneratedSources["PalORM_ProjectionRegistry.g.cs"];
        await Assert.That(projectionRegistry).Contains("\"Id\", \"Name\"");
    }

    [Test]
    public async Task PALORM067_UncoveredColumn_ReportsError()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed class MissingColumnRow
            {
                public MissingColumnRow(long id) { Id = id; }
                public long Id { get; }
                public string Name { get; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM067")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM067").Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task PALORM067_AmbiguousConstructors_ReportsError()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed class AmbiguousRow
            {
                public AmbiguousRow(long id, string name) { Id = id; Name = name; }
                public AmbiguousRow(string name, long id) { Id = id; Name = name; }
                public long Id { get; }
                public string Name { get; }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM067")).IsTrue();
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM067")
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("AmbiguousRow");
    }

    [Test]
    public async Task PALORM067_ParameterlessProjection_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed class MutableRow
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM067")).IsFalse();
    }

    [Test]
    public async Task PALORM067_ValidConstructors_DoesNotReport()
    {
        const string source = """
            using PalORM;
            [Projection]
            public sealed record ValidRow(long Id, string Name);
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM067")).IsFalse();
    }
}
