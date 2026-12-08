using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>测试宿主的统一故障防线（2026-12-08 测试系统审计）。
/// <para>两类静默故障会让负向用例假绿：分析器抛异常时 Roslyn 产出 AD0001，而测试只查
/// 目标 ID 不出现；生成器抛异常时 CS8785 只出现在被丢弃的 driver 诊断里，生成源为空。
/// 两处都在宿主入口抛出，任何正/负向用例都不会把"崩溃"读成"行为正确"。</para></summary>
internal static class TestGuards
{
    internal const string AnalyzerCrashId = "AD0001";

    /// <summary>分析器驱动报告 AD0001（Analyzer threw an exception）时立即失败。
    /// 该诊断的存在意味着本次分析结果不可信，而不是"没有目标诊断"。</summary>
    internal static void ThrowIfAnalyzerCrashed(IEnumerable<Diagnostic> diagnostics)
    {
        Diagnostic[] crashes = [.. diagnostics.Where(
            static diagnostic => string.Equals(diagnostic.Id, AnalyzerCrashId, StringComparison.Ordinal))];
        if (crashes.Length == 0) return;
        throw new InvalidOperationException(
            "分析器抛出异常（AD0001），本次诊断结果不可信：" + string.Join("\n", crashes.Select(static d => d.ToString())));
    }

    /// <summary>生成器运行结果携带异常时立即失败。生成器崩溃时 Roslyn 只给一条 CS8785
    /// 警告并跳过该生成器，任何"生成物为空/诊断缺失"的断言都可能被误读为预期行为。</summary>
    internal static void ThrowIfGeneratorThrew(Exception? exception, string generatorName)
    {
        if (exception is null) return;
        throw new InvalidOperationException($"生成器 '{generatorName}' 抛出异常，本次生成结果不可信。", exception);
    }

    /// <summary>取生成器类型名用于失败消息；取不到时退回程序集限定名。</summary>
    internal static string GeneratorName(ISourceGenerator generator)
        => generator.GetGeneratorType()?.FullName ?? generator.GetType().FullName ?? "unknown";
}
