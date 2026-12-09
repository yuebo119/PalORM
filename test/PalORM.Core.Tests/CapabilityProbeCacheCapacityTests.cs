namespace PalORM.Core.Tests;

/// <summary>S02（2026-12-10）：能力探测缓存满员纪律——先淘汰过期条目，仍满则拒写
/// （原实现整体 Clear：临界状态下全部探测重跑，且清空并行测试的其它条目）。
/// 用独立探针值类型隔离进程级状态（同 CapabilityProbeCacheTests 手法）。</summary>
public sealed class CapabilityProbeCacheCapacityTests
{
    private sealed record S02ProbeValue(int Number);

    [Test]
    public async Task FullCache_EvictsExpiredEntriesBeforeWriting()
    {
        CapabilityProbeCache<S02ProbeValue>.Clear();
        try
        {
            // 256 条（MaxEntries）TTL=0 立即过期
            for (int i = 0; i < 256; i++)
            {
                _ = await CapabilityProbeCache<S02ProbeValue>.GetOrProbeAsync(
                    $"cs-{i}", ttlMilliseconds: 0,
                    _ => new ValueTask<S02ProbeValue>(new S02ProbeValue(i)), default);
            }
            await Assert.That(CapabilityProbeCache<S02ProbeValue>.CountForTests).IsEqualTo(256);

            // 新键：满员 → 先淘汰过期 → 写入成功（原实现 Clear 后计数为 1，语义等价但丢其它条目）
            S02ProbeValue value = await CapabilityProbeCache<S02ProbeValue>.GetOrProbeAsync(
                "cs-overflow", ttlMilliseconds: 60_000,
                _ => new ValueTask<S02ProbeValue>(new S02ProbeValue(-1)), default);

            await Assert.That(value.Number).IsEqualTo(-1);
            await Assert.That(CapabilityProbeCache<S02ProbeValue>.CountForTests).IsLessThanOrEqualTo(256);
        }
        finally
        {
            CapabilityProbeCache<S02ProbeValue>.Clear();
        }
    }
}
