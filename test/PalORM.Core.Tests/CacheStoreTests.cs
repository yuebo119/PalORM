namespace PalORM.Core.Tests;

// CacheStore 已于 v7.x 标 Obsolete（v8 删除，P2-2/D8）——本文件专测兼容壳的既有行为，
// 是唯一应当继续调用它的地方（证明过渡期不回归）。
#pragma warning disable CS0618

[NotInParallel("CacheStore")]
public sealed class CacheStoreTests
{
    [Test]
    public async Task TryGet_ExpiredEntry_IsRemovedFromStore()
    {
        const string key = "cache-store-expired";
        CacheStore.Set(key, new List<string> { "a" }, TimeSpan.FromMilliseconds(1));
        await Task.Delay(30);

        bool hit = CacheStore.TryGet(key, out List<string>? value);

        await Assert.That(hit).IsFalse();
        await Assert.That(value).IsNull();
        // 二次读取仍未命中且不抛（条目已被移除，非仅判定过期）
        await Assert.That(CacheStore.TryGet(key, out List<string>? _)).IsFalse();
    }

    [Test]
    public async Task Set_ThenTryGet_WithinTtl_ReturnsValue()
    {
        const string key = "cache-store-live";
        var stored = new List<string> { "a", "b" };
        CacheStore.Set(key, stored, TimeSpan.FromMinutes(5));

        bool hit = CacheStore.TryGet(key, out List<string>? value);

        await Assert.That(hit).IsTrue();
        await Assert.That(value!.Count).IsEqualTo(2);
        CacheStore.Clear();
    }

    [Test]
    public async Task Set_BeyondCapacity_StopsAtLimit()
    {
        // CACHE-001（2026-09-23）：容量判定从 ConcurrentDictionary.Count（全分段锁扫描）改为
        // Interlocked 近似计数——上限仍必须硬性成立，且满员时既有键的更新不被拒。
        var cache = new BoundedQueryCache(maxEntries: 8);
        for (int i = 0; i < 50; i++)
            cache.Set($"cap-{i}", new List<string> { "v" });

        int hits = 0;
        for (int i = 0; i < 50; i++)
        {
            if (cache.TryGet($"cap-{i}", out List<string>? _)) hits++;
        }

        await Assert.That(hits).IsEqualTo(8);   // 前 8 个入表，其余拒写（无过期条目可淘汰）

        // 满员时更新既有键仍允许（原语义：只拒新键）
        cache.Set("cap-0", new List<string> { "updated" });
        await Assert.That(cache.TryGet("cap-0", out List<string>? value)).IsTrue();
        await Assert.That(value![0]).IsEqualTo("updated");
    }

    [Test]
    public async Task Set_AfterEviction_AdmitsNewKeyAndKeepsCapacityCountConsistent()
    {
        var cache = new BoundedQueryCache(maxEntries: 2);
        cache.Set("a", new List<string> { "a" });
        cache.Set("b", new List<string> { "b" });

        // 类型不符触发 TryRemove + Decrement（ITM-558/ITM-808 的移除路径）
        _ = cache.TryGet("a", out List<int>? wrongType);
        await Assert.That(wrongType).IsNull();
        cache.Set("c", new List<string> { "c" });

        await Assert.That(cache.TryGet("c", out List<string>? c)).IsTrue();
        await Assert.That(c![0]).IsEqualTo("c");

        // 计数已回到上限 2（b、c）：d 必须被拒。Set 的 TryAdd/索引器竞态修复前，
        // 计数可能少一次，导致 d 被错误接纳。
        cache.Set("d", new List<string> { "d" });
        await Assert.That(cache.TryGet("d", out List<string>? d)).IsFalse();
        await Assert.That(d).IsNull();
    }

    // ITM-558 下沉：同 key 不同类型按 miss 处理并移除旧条目——不抛 InvalidCastException
    [Test]
    public async Task TryGet_TypeMismatch_TreatedAsMissAndEvicts()
    {
        var cache = new BoundedQueryCache();
        cache.Set("shared-key", new List<string> { "a" });

        bool hit = cache.TryGet("shared-key", out List<int>? wrongType);

        await Assert.That(hit).IsFalse();
        await Assert.That(wrongType).IsNull();
        // 旧条目已被移除：原类型再读也 miss（后写者胜语义）
        bool originalHit = cache.TryGet("shared-key", out List<string>? original);
        await Assert.That(originalHit).IsFalse();
        await Assert.That(original).IsNull();
    }

    [Test]
    public async Task Set_MaxValueTtl_DoesNotOverflowAndImmediatelyExpire()
    {
        // H5（2026-12-03）：TimeSpan.MaxValue 毫秒相加不得溢出回绕为负立即过期
        var cache = new BoundedQueryCache(maxEntries: 8);
        cache.Set("max-ttl", new List<string> { "ok" }, TimeSpan.MaxValue);

        bool hit = cache.TryGet("max-ttl", out List<string>? value);
        await Assert.That(hit).IsTrue();
        await Assert.That(value![0]).IsEqualTo("ok");
    }

    [Test]
    public async Task NegativeCapabilityCache_IsBoundedAt256()
    {
        // H6（2026-12-03）：NegativeUntil 超过 256 上限时必须清空，不得无界增长
        CapabilityProbeCache<BoundedNegativeMarker>.Clear();
        for (int i = 0; i < 300; i++)
            CapabilityProbeCache<BoundedNegativeMarker>.MarkNegative($"neg-key-{i}", 60_000);

        await Assert.That(CapabilityProbeCache<BoundedNegativeMarker>.NegativeCountForTests)
            .IsLessThanOrEqualTo(256);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
        Justification = "Generic type marker for CapabilityProbeCache<T>.")]
    private sealed record BoundedNegativeMarker;
}
