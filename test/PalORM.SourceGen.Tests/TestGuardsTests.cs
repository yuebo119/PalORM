using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>测试宿主故障防线的判别力自检：没有这两条合成用例，"守卫存在"与
/// "守卫恒真"无法区分（2026-12-08 测试系统审计）。</summary>
public sealed class TestGuardsTests
{
    [Test]
    public async Task AnalyzerCrashGuard_ThrowsOnAd0001()
    {
        Diagnostic crash = Diagnostic.Create(
            new DiagnosticDescriptor(
                TestGuards.AnalyzerCrashId, "崩溃", "分析器异常", "test", DiagnosticSeverity.Warning, isEnabledByDefault: true),
            Location.None);

        await Assert.That(() => TestGuards.ThrowIfAnalyzerCrashed([crash]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AnalyzerCrashGuard_PassesOrdinaryDiagnostics()
    {
        Diagnostic ordinary = Diagnostic.Create(
            new DiagnosticDescriptor("PALORM001", "实体", "消息", "test", DiagnosticSeverity.Warning, isEnabledByDefault: true),
            Location.None);

        await Assert.That(() => TestGuards.ThrowIfAnalyzerCrashed([ordinary])).ThrowsNothing();
    }

    [Test]
    public async Task GeneratorFaultGuard_ThrowsOnException()
    {
        await Assert.That(() => TestGuards.ThrowIfGeneratorThrew(
            new InvalidOperationException("probe"), "probe-generator")).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task GeneratorFaultGuard_PassesNullException()
    {
        await Assert.That(() => TestGuards.ThrowIfGeneratorThrew(null, "healthy-generator")).ThrowsNothing();
    }
}
