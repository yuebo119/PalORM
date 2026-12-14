using System.Threading;

namespace PalORM;

/// <summary>C10（2026-12-12 全量重读审计缺陷 10 / 结构问题 S4）：能力探测统一底座——会话侧
/// 两处引擎探测（json_each、JSON_TABLE）收敛到本入口：
/// <list type="bullet">
/// <item><b>按服务器指纹键控</b>：能力位经 <see cref="CapabilityProbeCache{T}"/> 以连接串
/// 指纹为键——同一进程连不同 SQLite 文件 / MySQL 服务器不再共享结论（原按 (TProvider, T)
/// 的静态位会让第二台服务器沿用第一台的判定）。</item>
/// <item><b>失败进负窗口并计数</b>：连接级失败进入短负窗口（窗口内直接降级、TTL 后重试），
/// 每次失败计入 <c>palorm.capability.probe_failures</c> 与
/// <see cref="ProbeFailuresForTests"/>——覆盖全部回退点（json_each 与 JSON_TABLE）。</item>
/// <item><b>静态探测函数</b>：探测委托只捕获连接串/选项/超时等值参数，不持有会话实例；
/// 探测在独立临时连接上执行（不占用主连接/读租约，保留原 F09 纪律）。</item>
/// </list>
/// <para>正结果 TTL 60s（引擎能力进程内基本恒定，短 TTL 让换库/升级后的结论一分钟内刷新）；
/// 探测返回"不支持"是正常结论，按正 TTL 缓存；只有抛异常（连接失败等瞬态故障）才进负窗口。</para></summary>
internal static class CapabilityProbes
{
    internal const int PositiveTtlMilliseconds = 60_000;

    /// <summary>负窗口长度：与 local_infile 探测既有口径一致（R3，2026-10-12）。</summary>
    internal const int NegativeTtlMilliseconds = 10_000;

    private static long _probeFailures;

    /// <summary>探测失败累计数（测试观测点：全部回退点共用）。</summary>
    internal static long ProbeFailuresForTests => Interlocked.Read(ref _probeFailures);

    private static readonly System.Diagnostics.Metrics.Counter<long> _failureCounter =
        PalORMMetrics.Meter.CreateCounter<long>(
            "palorm.capability.probe_failures",
            description: "Capability probe failures (connection-level); the probe retries after a short negative window.");

    /// <summary>统一探测：负窗口短路 → 正缓存/探测 → 异常进负窗口并计数（返回 false 降级）。
    /// 缓存值类型 <typeparamref name="TResult"/> 同时充当分片键（每类探测一个结果记录类型，
    /// 与 <see cref="CapabilityProbeCache{T}"/> 的按 T 分字典语义一致）。</summary>
    internal static async ValueTask<bool> ProbeAsync<TResult>(
        string connectionString,
        Func<CancellationToken, ValueTask<TResult>> probe,
        Func<TResult, bool> isSupported,
        CancellationToken ct)
        where TResult : class
    {
        if (CapabilityProbeCache<TResult>.IsNegativeFresh(connectionString))
        {
            return false;
        }
        try
        {
            TResult result = await CapabilityProbeCache<TResult>.GetOrProbeAsync(
                connectionString, PositiveTtlMilliseconds, probe, ct).ConfigureAwait(false);
            return isSupported(result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            and not OperationCanceledException)
        {
            Interlocked.Increment(ref _probeFailures);
            _failureCounter.Add(1);
            CapabilityProbeCache<TResult>.MarkNegative(connectionString, NegativeTtlMilliseconds);
            return false;
        }
    }
}

/// <summary>json_each 引擎探测结果（同时是 <see cref="CapabilityProbeCache{T}"/> 的分片键）。</summary>
/// <param name="Supported">引擎提供 JSON1 的 json_each 表函数（false = 旧 e_sqlite3 bundle 未编译）。</param>
internal sealed record JsonEachProbeResult(bool Supported);

/// <summary>JSON_TABLE 引擎探测结果（分片键，与 json_each 互不共享）。</summary>
/// <param name="Supported">MySQL 8.0.4+ 提供 JSON_TABLE 表函数（false = 5.7/MariaDB）。</param>
internal sealed record JsonTableProbeResult(bool Supported);
