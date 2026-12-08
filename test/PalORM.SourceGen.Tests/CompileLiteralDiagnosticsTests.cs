using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>PALORM063（方案 §5.5）：Compile&lt;T&gt; 字面量 SQL 形态检查。
/// 常量实参经 SemanticModel.GetConstantValue 判定；插值串/运行期变量不追；
/// Provider 从 DataSession&lt;TProvider&gt; 类型实参推断，自定义 Provider fail-open。</summary>
public sealed class CompileLiteralDiagnosticsTests
{
    [Test]
    public async Task UnclosedQuote_ReportsPalorm063()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var plan = session.Compile<Row>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        var diagnostic = diagnostics.Single(d => d.Id == "PALORM063");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Contains("line 1, column 8");
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .DoesNotContain("SELECT 'oops");
    }

    [Test]
    public async Task ConstFieldAndVerbatimString_AreCovered()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                private const string Sql = "SELECT 'oops";
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var a = session.Compile<Row>(Sql);
                    using var b = session.Compile<Row>(@"SELECT @1");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM063")).IsEqualTo(2);
    }

    [Test]
    public async Task NamedArgument_IsLocated()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var plan = session.Compile<Row>(sql: "SELECT (1");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsTrue();
    }

    [Test]
    public async Task RuntimeVariable_IsNotChecked()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session, string sql)
                {
                    using var plan = session.Compile<Row>(sql);
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task InterpolatedString_IsNotChecked()
    {
        // 插值串不是编译期常量，Convert 之后才成形——编译期不可知，不追（方案 §5.5）。
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session, long id)
                {
                    using var plan = session.Compile<Row>($"SELECT 'oops {@id}");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task NonPalormCompileMethod_IsNotChecked()
    {
        const string source = """
            public sealed class UserProbe
            {
                public void Compile<T>(string sql) { }
            }
            public static class Probe
            {
                public static void M(UserProbe probe)
                {
                    probe.Compile<object>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task SwitchOff_DisablesTheCheck()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var plan = session.Compile<Row>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(
            source,
            analyzerConfigOptions: new Dictionary<string, string>
            {
                ["build_property.PalORMSqlChecks"] = "off",
            });

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task LegalLiteral_IsNotReported()
    {
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var plan = session.Compile<Row>(
                        "SELECT id FROM rows WHERE id = @p0 AND name = 'it''s' /* note */", "@p0");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }
}
