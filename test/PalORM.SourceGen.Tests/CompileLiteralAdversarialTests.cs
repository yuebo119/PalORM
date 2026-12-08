using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace PalORM.SourceGen.Tests;

/// <summary>PALORM063 的调用形态对抗性测试：条件访问、别名、命名实参乱序、泛型 Provider
/// 与常量折叠。目标是把"只检查最朴素调用"的实现漏洞暴露出来。</summary>
public sealed class CompileLiteralAdversarialTests
{
    [Test]
    public async Task ConditionalAccess_IsChecked()
    {
        // session?.Compile<Row>(...) 的表达式是 MemberBindingExpression，不是 MemberAccessExpression。
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    object? plan = session?.Compile<Row>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsTrue()
            .Because("条件访问不应绕过 Compile 字面量检查");
    }

    [Test]
    public async Task AliasedProvider_IsChecked()
    {
        const string source = """
            using PalORM;
            using P = PalORM.Sqlite.SqliteProvider;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<P> session)
                {
                    using var plan = session.Compile<Row>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsTrue();
    }

    [Test]
    public async Task NamedArgumentsOutOfOrder_IsChecked()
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
                        parameterNames: new[] { "@p0" }, sql: "SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsTrue();
    }

    [Test]
    public async Task RawStringAndConstantConcatenation_AreChecked()
    {
        const string source = """"
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                private const string Tail = " 'oops";
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var a = session.Compile<Row>("""SELECT 'oops""");
                    using var b = session.Compile<Row>("SELECT" + Tail);
                }
            }
            """";

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM063")).IsEqualTo(2);
    }

    [Test]
    public async Task GenericProviderParameter_FailsOpen()
    {
        // Provider 是类型参数时无法确定方言，按 fail-open 跳过（不误报）。
        const string source = """
            using PalORM;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M<TProvider>(DataSession<TProvider> session)
                    where TProvider : IDbProvider
                {
                    using var plan = session.Compile<Row>("SELECT 'oops");
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task EmptyOrNullLiteral_IsSkipped()
    {
        // 空串/空字面量由运行期 Core 构造器拒绝，063 只负责结构形态。
        const string source = """
            using PalORM;
            using PalORM.Sqlite;
            public sealed class Row { public long Id { get; set; } }
            public static class Probe
            {
                public static void M(DataSession<SqliteProvider> session)
                {
                    using var a = session.Compile<Row>("");
                    using var b = session.Compile<Row>(null!);
                }
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) =
            await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task EditorConfigSeverityNone_SuppressesAnalyzerDiagnostic()
    {
        // 063 是分析器诊断，参与 .editorconfig 严重度配置（与生成器诊断 061/062 不同）。
        ImmutableArray<Diagnostic> diagnostics =
            await AnalyzeWithSeverityAsync("none");

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM063")).IsFalse();
    }

    [Test]
    public async Task EditorConfigSeverityError_PromotesAnalyzerDiagnostic()
    {
        ImmutableArray<Diagnostic> diagnostics =
            await AnalyzeWithSeverityAsync("error");

        var diagnostic = diagnostics.Single(d => d.Id == "PALORM063");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeWithSeverityAsync(string severity)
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
        CSharpCompilation compilation = GeneratorTestHost.CreateCompilation(source, "CompileSeverityConsumer");
        // 严重度配置在编译层由 SyntaxTreeOptionsProvider 承载（MSBuild 的 .editorconfig 走同一入口）；
        // 仅给 AnalyzerOptions 传选项不会触发 AnalyzerDriver 的 DiagnosticFilter。
        var compilationOptions = compilation.Options;
        compilation = compilation.WithOptions(compilationOptions.WithSyntaxTreeOptionsProvider(
            new DiagnosticSeverityOptionsProvider(
                "PALORM063",
                severity == "none" ? ReportDiagnostic.Suppress : ReportDiagnostic.Error)));

        var analyzerOptions = new AnalyzerOptions(
            ImmutableArray<AdditionalText>.Empty,
            TestConfigOptionsProvider.Create(new Dictionary<string, string>()));
        return await compilation
            .WithAnalyzers([new PalORMAnalyzer()], analyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
    }

    /// <summary>把单个 ID 的严重度注入编译选项；.editorconfig 在 csc 内最终也归一到同一过滤器。</summary>
    private sealed class DiagnosticSeverityOptionsProvider(string diagnosticId, ReportDiagnostic severity)
        : SyntaxTreeOptionsProvider
    {
        public override bool TryGetDiagnosticValue(
            SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
            => TryResolve(diagnosticId, out severity);

        public override bool TryGetGlobalDiagnosticValue(
            string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
            => TryResolve(diagnosticId, out severity);

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken)
            => GeneratedKind.NotGenerated;

        private bool TryResolve(string id, out ReportDiagnostic value)
        {
            if (string.Equals(id, diagnosticId, StringComparison.Ordinal))
            {
                value = severity;
                return true;
            }
            value = ReportDiagnostic.Default;
            return false;
        }
    }
}
