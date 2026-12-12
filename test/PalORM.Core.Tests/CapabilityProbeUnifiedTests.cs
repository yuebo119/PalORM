using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>C10（2026-12-12 全量重读审计缺陷 10）：能力探测统一底座——失败进负窗口、窗口
/// 到期后重试、失败计数覆盖 json_each 与 JSON_TABLE 两类回退点、能力位按连接串指纹键控。
/// <para>"窗口到期"经 <see cref="CapabilityProbeCache{T}.Invalidate"/> 清除负标记模拟
///（与真实 TTL 到期后的状态等价：负标记与正缓存同被清除）；不覆盖进程级时钟，避免与
/// 并行测试的 <c>PalORMClock.OverrideForTests</c> 互相破坏。</para></summary>
public sealed class CapabilityProbeUnifiedTests
{
    [Test]
    public async Task FailedProbe_EntersNegativeWindow_RetriesAfterWindow_AndCounts()
    {
        string connectionString = "Data Source=cap-probe-" + Guid.NewGuid().ToString("N");
        int jsonEachCalls = 0;
        int jsonTableCalls = 0;
        long failuresBefore = CapabilityProbes.ProbeFailuresForTests;

        ValueTask<JsonEachProbeResult> JsonEachProbe(CancellationToken _)
        {
            Interlocked.Increment(ref jsonEachCalls);
            throw new InvalidOperationException("connection-level failure");
        }

        ValueTask<JsonTableProbeResult> JsonTableProbe(CancellationToken _)
        {
            Interlocked.Increment(ref jsonTableCalls);
            throw new InvalidOperationException("connection-level failure");
        }

        // 第一次：探测抛异常 → 降级 false、计数 +1、进入负窗口
        bool first = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            connectionString, JsonEachProbe, static r => r.Supported, CancellationToken.None);
        await Assert.That(first).IsFalse();
        await Assert.That(jsonEachCalls).IsEqualTo(1);
        await Assert.That(CapabilityProbes.ProbeFailuresForTests).IsEqualTo(failuresBefore + 1);

        // 负窗口内（真实时钟，10s 窗口远未到期）：直接降级、不再探测
        bool second = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            connectionString, JsonEachProbe, static r => r.Supported, CancellationToken.None);
        await Assert.That(second).IsFalse();
        await Assert.That(jsonEachCalls).IsEqualTo(1);

        // 清负标记（等价负窗口到期）：重新探测（TTL 后重试的验收面）
        CapabilityProbeCache<JsonEachProbeResult>.Invalidate(connectionString);
        bool third = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            connectionString, JsonEachProbe, static r => r.Supported, CancellationToken.None);
        await Assert.That(third).IsFalse();
        await Assert.That(jsonEachCalls).IsEqualTo(2);
        await Assert.That(CapabilityProbes.ProbeFailuresForTests).IsEqualTo(failuresBefore + 2);

        // 失败计数覆盖 JSON_TABLE 回退点（第二类标记同样计数）
        bool jsonTable = await CapabilityProbes.ProbeAsync<JsonTableProbeResult>(
            connectionString, JsonTableProbe, static r => r.Supported, CancellationToken.None);
        await Assert.That(jsonTable).IsFalse();
        await Assert.That(jsonTableCalls).IsEqualTo(1);
        await Assert.That(CapabilityProbes.ProbeFailuresForTests).IsEqualTo(failuresBefore + 3);
    }

    [Test]
    public async Task SuccessfulProbe_IsCachedPerConnectionString()
    {
        string connectionString = "Data Source=cap-probe-ok-" + Guid.NewGuid().ToString("N");
        int calls = 0;

        ValueTask<JsonEachProbeResult> Probe(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new JsonEachProbeResult(true));
        }

        bool first = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            connectionString, Probe, static r => r.Supported, CancellationToken.None);
        bool second = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            connectionString, Probe, static r => r.Supported, CancellationToken.None);
        await Assert.That(first).IsTrue();
        await Assert.That(second).IsTrue();
        await Assert.That(calls).IsEqualTo(1);   // 正 TTL 内命中缓存

        // 不同连接串（不同服务器/文件）不共享结论——重新探测一次
        string other = connectionString + "-other";
        bool third = await CapabilityProbes.ProbeAsync<JsonEachProbeResult>(
            other, Probe, static r => r.Supported, CancellationToken.None);
        await Assert.That(third).IsTrue();
        await Assert.That(calls).IsEqualTo(2);
    }
}
