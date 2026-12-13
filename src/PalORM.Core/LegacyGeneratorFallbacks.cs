using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PalORM;

/// <summary>B06（2026-12-12）过渡期可观测通道：旧生成器程序集缺少新委托时命中回退路径，
/// 此处记一次进程级计数；配了 <c>LoggerFactory</c> 的调用方还会按成员记一次 Warning
/// （每成员每进程一次，避免高频路径刷屏）。v8 移除回退面后本类一并删除。
/// <para>计数是「无日志时」的唯一可见信号，由 <see cref="TotalCount"/> 暴露供诊断与测试读取；
/// 线程安全：计数用 Interlocked，去重表用 ConcurrentDictionary。</para></summary>
internal static class LegacyGeneratorFallbacks
{
    private static readonly ConcurrentDictionary<string, byte> Reported = new();
    private static long _totalCount;
    private static int _distinctMembers;

    private static readonly Action<ILogger, string, Exception?> LogFallback =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(1, "LegacyGeneratorFallback"),
            "Source generator fallback for {Member} was exercised; regenerate the model assembly with the current PalORM.SourceGen before v8 removes the fallback.");

    /// <summary>进程级命中总数（所有成员累计）。</summary>
    internal static long TotalCount => Interlocked.Read(ref _totalCount);

    /// <summary>已命中的不同成员数（去重后）。</summary>
    internal static int DistinctMemberCount => Volatile.Read(ref _distinctMembers);

    /// <summary>记录一次回退命中。<paramref name="logger"/> 为 null 时只计数。</summary>
    internal static void Record(string member, ILogger? logger = null)
    {
        Interlocked.Increment(ref _totalCount);
        if (Reported.TryAdd(member, 0))
        {
            Interlocked.Increment(ref _distinctMembers);
            if (logger is not null)
                LogFallback(logger, member, null);
        }
    }

    /// <summary>值（委托）为 null 时记录一次——供回退分支调用点用，避免在已接近
    /// S3776 预算的方法内再添条件分支。</summary>
    internal static void RecordIfNull(object? value, string member, ILogger? logger = null)
    {
        if (value is null)
            Record(member, logger);
    }

    /// <summary>仅测试使用：清零计数与去重表（进程级静态态，用例需串行）。</summary>
    internal static void ResetForTests()
    {
        Interlocked.Exchange(ref _totalCount, 0);
        Interlocked.Exchange(ref _distinctMembers, 0);
        Reported.Clear();
    }
}
