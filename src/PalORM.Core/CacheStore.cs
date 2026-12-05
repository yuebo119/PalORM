using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace PalORM;

/// <summary>查询缓存抽象（ADR-C）。经 <see cref="DbOptions.QueryCache"/> 注入到会话；
/// 未注入时的默认实例由 <see cref="CacheStore.Default"/> 内部持有（<c>ScopedQueryCache</c>，
/// 按连接指纹与方言分桶）——不是 <see cref="BoundedQueryCache"/> 单实例（P2-5/T28 订正：
/// 原摘要称"默认 BoundedQueryCache"，与分桶实现不符）。</summary>
public interface IQueryCache
{
    /// <summary>尝试获取缓存值。实现应在读取时清理过期条目。</summary>
    bool TryGet<T>(string key, out T? value) where T : class;

    /// <summary>设置缓存值。</summary>
    void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class;

    /// <summary>清除所有缓存。</summary>
    void Clear();
}

/// <summary>默认查询缓存——ConcurrentDictionary + TTL + 容量上限（默认 1024 条）。
/// 超出容量时先剔除全部过期条目；仍满则拒绝新条目（缓存未命中是正确性中性的，
/// 拒绝写入优于无界增长或引入 LRU 锁开销）。
/// <para><b>软上限</b>：容量检查与写入非原子（check-then-act），并发 Set 可短暂超出上限
/// （幅度 ≤ 并发写入者数，有界且随 TTL 回落）——刻意不加锁换取写入路径无阻塞。
/// 另注：ConcurrentDictionary.Count 为全分段锁操作，每次 Set 付一次；查询缓存写频率低可接受，
/// 若未来成为热点可改 Interlocked 近似计数。</para>
/// <para><b>OpenTelemetry 指标</b>（对齐 .NET 11 MemoryCache 标准口径，ITM-P3A）：
/// 复用 <see cref="PalORMMetrics.Meter"/> 暴露 5 个指标（无 cache key 标签——ITM-539 教训）：
/// <c>palorm.cache.requests{outcome=hit|miss}</c>、<c>palorm.cache.evictions</c>、
/// <c>palorm.cache.entries</c>（ObservableGauge）、<c>palorm.cache.estimated_size</c>（ObservableGauge，未实现精确字节估算故恒为 Count）。
/// 通过 <c>PalORMMetrics.Meter</c> 上游 OTLP 导出即可观测。</para></summary>
public sealed class BoundedQueryCache : IQueryCache
{
    private static readonly Counter<long> _requests = PalORMMetrics.Meter.CreateCounter<long>(
        "palorm.cache.requests", description: "Cache lookup requests (outcome=hit|miss)");
    private static readonly Counter<long> _evictions = PalORMMetrics.Meter.CreateCounter<long>(
        "palorm.cache.evictions", description: "Cache entries evicted (expired or type mismatch)");

    // v4.4：预构造 hit/miss KVP，消除每次 TryGet 的 KeyValuePair 构造开销
    private static readonly KeyValuePair<string, object?> HitTag = new("outcome", "hit");
    private static readonly KeyValuePair<string, object?> MissTag = new("outcome", "miss");

    // ObservableGauge 在 Pull 模式下被 OTel 主动轮询——缓存读取路径零开销（不每次 Set/TryGet 计数）。
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();
    private readonly int _maxEntries;
    /// <summary>条目数近似计数（CACHE-001，2026-09-23）——容量判定用，避免每次 Set 付
    /// ConcurrentDictionary.Count 的全分段锁扫描。诊断口径（gauge）仍读精确的 <c>_cache.Count</c>。</summary>
    private int _approximateCount;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    // 评审 2026-09-02 结构化：gauge 注册从"每实例"改为"进程级单次 + 弱引用实例表"。
    // 原实现每实例在静态 Meter 上注册 2 个 ObservableGauge 且回调闭包持有缓存字典——
    // Meter 永久存活导致 instrument 与字典均不可 GC（review R8 登记的泄漏，靠
    // "推荐复用单例"缓解）。现在所有实例进入弱引用表，gauge 回调逐个读取 Count
    // 并顺带剪枝死引用——实例可正常 GC，指标名与 instance 标签形状保持不变。
    private static readonly Lock _gaugeRegistryLock = new();
    private static readonly List<WeakReference<BoundedQueryCache>> _liveInstances = [];
    private static bool _gaugesRegistered;

    /// <summary>创建有界缓存。
    /// <para><b>生命周期契约（review R8 + 评审 2026-09-02 结构化）</b>：ObservableGauge 进程内
    /// 单次注册（首个实例触发），回调经弱引用表读取全部存活实例并剪枝死引用——
    /// 实例可正常 GC，无 instrument 泄漏。高频创建场景仍推荐复用 <c>CacheStore.Default</c>
    /// 单例（避免 instance 标签基数随实例增长）。</para></summary>
    /// <param name="maxEntries">容量上限（默认 1024 条）。</param>
    public BoundedQueryCache(int maxEntries = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _maxEntries = maxEntries;
        RegisterGaugesAndTrackInstance(this);
    }

    private static void RegisterGaugesAndTrackInstance(BoundedQueryCache instance)
    {
        lock (_gaugeRegistryLock)
        {
            _liveInstances.RemoveAll(static weakRef => !weakRef.TryGetTarget(out _));
            _liveInstances.Add(new WeakReference<BoundedQueryCache>(instance));
            if (_gaugesRegistered) return;
            _gaugesRegistered = true;
            PalORMMetrics.Meter.CreateObservableGauge(
                "palorm.cache.entries",
                CollectCacheMeasurements,
                unit: "{entries}",
                description: "Current number of cache entries");
            PalORMMetrics.Meter.CreateObservableGauge(
                "palorm.cache.estimated_size",
                CollectCacheMeasurements,
                unit: "{entries}",
                description: "Estimated cache size (approximated as entry count; no per-entry byte accounting)");
        }
    }

    private static List<Measurement<int>> CollectCacheMeasurements()
    {
        // 先在锁内物化快照再返回——Lock.Scope 不得跨 yield 边界（CS4007）。
        var measurements = new List<Measurement<int>>();
        lock (_gaugeRegistryLock)
        {
            for (int i = _liveInstances.Count - 1; i >= 0; i--)
            {
                if (!_liveInstances[i].TryGetTarget(out BoundedQueryCache? instance))
                {
                    _liveInstances.RemoveAt(i);
                    continue;
                }
                measurements.Add(new Measurement<int>(
                    instance._cache.Count,
                    new KeyValuePair<string, object?>("instance", instance._instanceId)));
            }
        }
        return measurements;
    }

    /// <inheritdoc />
    public bool TryGet<T>(string key, out T? value) where T : class
    {
        if (_cache.TryGetValue(key, out CacheEntry? entry))
        {
            // S1066: 内层 if 不能与外层合并——TryRemove 必须在"条目存在但过期/类型不符"时执行，
            // 合并到外层条件会跳过 TryRemove。
#pragma warning disable S1066
            if (!entry.IsExpired(PalORMClock.Now))
            {
                // ITM-558：两个实体类型误用同一 WithCache key 时，硬强转会抛不含 key 的
                // InvalidCastException。类型不匹配按 miss 处理并移除旧条目——后写者胜，
                // 与"缓存未命中是正确性中性的"设计一致。
                if (entry.Value is T typed)
                {
                    _requests.Add(1, HitTag);
                    value = typed;
                    return true;
                }
                _evictions.Add(1);  // 类型不匹配淘汰
            }
#pragma warning restore S1066
            else
            {
                _evictions.Add(1);  // 过期淘汰
            }
            // ITM-808（r22 登记，r23 实修）：Decrement 只在 TryRemove 成功时执行——并发双命中
            // 同一条目时仅一个成功移除，无条件递减会让计数向下漂移且无自愈（唯一复位点是
            // Clear），累积后 Set 对新键永久拒绝。与同文件 EvictExpired 的按实际移除数
            // 递减对齐（原注释"漂移只偏保守"的方向判断也随本修复一并失效）。
            if (_cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry)))
                Interlocked.Decrement(ref _approximateCount);
        }
        _requests.Add(1, MissTag);
        value = default;
        return false;
    }

    /// <inheritdoc />
    public void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class
    {
        // CACHE-001（2026-09-23）：容量判定改用 Interlocked 近似计数——原实现每次 Set 付一次
        // ConcurrentDictionary.Count（全分段锁扫描）加一次 ContainsKey，是写入路径上唯一的全局争用点。
        // 计数在"新键成功入表"时自增、在移除成功时自减（ITM-808：各移除点按 TryRemove 成功
        // 与否递减），语义为近似值且无单向漂移累积。
        // 满员时只拒新键：既有键的更新必须放行（原语义——读路径依赖"后写者胜"，且
        // ContainsKey 是 O(1) 查表，比原实现每次付的 Count 全分段锁扫描便宜得多）。
        if (!TryEnsureCapacityForNewKey(key))
            return;
        var entry = new CacheEntry(value, ComputeExpiresAtTicks(ttl ?? TimeSpan.FromMinutes(5)));
        // 计数只在"新键成功入表"时自增。不能用 TryAdd 失败后直接索引器覆盖：
        // 失败与覆盖之间若另一线程移除该键（过期/类型不符），索引器会重新插入但不经过
        // TryAdd 分支，计数漏一次 Increment 且单向向下漂移（2026-10-22 审计 C4）。
        while (true)
        {
            if (_cache.TryAdd(key, entry))
            {
                Interlocked.Increment(ref _approximateCount);
                return;
            }
            if (!_cache.TryGetValue(key, out CacheEntry? current))
                continue;  // 键在两步之间被移除，重试 TryAdd
            if (_cache.TryUpdate(key, entry, current))
                return;  // 既有键覆盖，计数不变（满员时仍允许更新既有键）
            // current 已被其他线程替换，重试
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        _cache.Clear();
        Volatile.Write(ref _approximateCount, 0);
    }

    private bool TryEnsureCapacityForNewKey(string key)
    {
        if (Volatile.Read(ref _approximateCount) < _maxEntries || _cache.ContainsKey(key))
            return true;
        EvictExpired();
        if (Volatile.Read(ref _approximateCount) < _maxEntries)
            return true;
        int exact = _cache.Count;
        Volatile.Write(ref _approximateCount, exact);
        return exact < _maxEntries;
    }

    private static long ComputeExpiresAtTicks(TimeSpan effectiveTtl)
    {
        long now = PalORMClock.Now;
        if (effectiveTtl <= TimeSpan.Zero)
            return now;
        long maxDelta = long.MaxValue - now;
        if (effectiveTtl.TotalMilliseconds >= maxDelta)
            return long.MaxValue;
        return now + (long)effectiveTtl.TotalMilliseconds;
    }

    private void EvictExpired()
    {
        // H5 + OPT-13（2026-12-03）：ConcurrentDictionary 支持遍历期间安全 TryRemove，
        // 原地淘汰零 LINQ/List 分配，且按实际移除数上报 _evictions（避免多线程重复计数）。
        long now = PalORMClock.Now;
        int removed = 0;
        foreach (KeyValuePair<string, CacheEntry> pair in _cache)
        {
            if (!pair.Value.IsExpired(now))
                continue;
            if (_cache.TryRemove(pair))
                removed++;
        }
        if (removed > 0)
        {
            _evictions.Add(removed);
            Interlocked.Add(ref _approximateCount, -removed);
        }
    }

    private sealed class CacheEntry(object value, long expiresAtTicks)
    {
        public object Value { get; } = value;
        // A5（2026-10-01 全 API 逐项轮）：TTL 改单调时钟 Environment.TickCount64——原注释
        // "需处理 49.7 天回绕"只对 int TickCount 成立；TickCount64 为 64 位毫秒、不回绕，
        // 且消除 NTP 回拨下条目超期存活（墙钟回退时旧实现 IsExpired 读到更小 Now）。
        // 2026-10-31：时钟经 PalORMClock 注入，测试可推进时间而不真实等待。
        private long ExpiresAtTicks { get; } = expiresAtTicks;
        public bool IsExpired(long now) => now >= ExpiresAtTicks;
    }
}

/// <summary>按连接指纹与方言分桶的查询缓存（F02，2026-12-04，P0-02）。
/// <para><b>为什么需要分桶</b>：进程级默认缓存（<see cref="CacheStore.Default"/>）原为单一
/// <see cref="BoundedQueryCache"/> 实例——多库部署（同进程连多个数据库/多个连接串）下，
/// 两个库上的同名表 + 同 key 查询会互相命中对方的结果集（静默串库数据）。分桶后
/// 跨连接结构性不命中。</para>
/// <para><b>桶键</b>：连接串指纹（<see cref="ConnectionStringFingerprint"/>，不含明文）异或方言。
/// 指纹碰撞仅表现为两个连接共享桶（回退到现状语义，不会错误命中——桶内键仍含形状哈希与
/// 租户作用域；形状哈希含方言）。</para>
/// <para><b>容量纪律</b>：每桶继承 <see cref="BoundedQueryCache"/> 的 1024 上限；
/// 桶总数上限 <see cref="MaxBuckets"/>，超限的新连接回退到共享桶（退化为现状，不会更差）。
/// 桶表本身以 <see cref="ConcurrentDictionary{TKey,TValue}"/> 承载，稳态命中零锁。</para>
/// <para><b>v8 收敛（P2-6/T28）</b>：类型将改为 internal——公共形态误导外部注入
///（接口方法只读写共享桶，<c>Resolve</c> 是 internal，外部 <c>new ScopedQueryCache()</c>
/// 永远拿不到分桶能力）。默认实例由 <see cref="CacheStore.Default"/> 内部持有，用户无需创建。</para></summary>
[Obsolete("ScopedQueryCache is an implementation detail of the default cache; inject DbOptions.QueryCache "
    + "instead. The public type becomes internal in v8. Default instance is owned by CacheStore.Default.")]
public sealed class ScopedQueryCache : IQueryCache
{
    /// <summary>桶总数上限——超限的新连接回退共享桶。</summary>
    internal const int MaxBuckets = 32;

    private readonly ConcurrentDictionary<ulong, BoundedQueryCache> _buckets = new();
    private readonly BoundedQueryCache _shared = new();
    private readonly Lock _bucketGate = new();

    /// <summary>解析（或创建）连接指纹对应的桶。稳态路径零锁。</summary>
    internal IQueryCache Resolve(ulong scopeKey)
    {
        if (_buckets.TryGetValue(scopeKey, out BoundedQueryCache? existing))
            return existing;
        lock (_bucketGate)
        {
            if (_buckets.TryGetValue(scopeKey, out existing))
                return existing;
            if (_buckets.Count >= MaxBuckets)
                return _shared;
            var created = new BoundedQueryCache();
            _buckets[scopeKey] = created;
            return created;
        }
    }

    /// <summary>当前桶数（诊断与测试观测）。</summary>
    internal int BucketCount => _buckets.Count;

    /// <inheritdoc />
    public bool TryGet<T>(string key, out T? value) where T : class
        => _shared.TryGet(key, out value);

    /// <inheritdoc />
    public void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class
        => _shared.Set(key, value, ttl);

    /// <inheritdoc />
    public void Clear()
    {
        _shared.Clear();
        foreach (BoundedQueryCache bucket in _buckets.Values)
            bucket.Clear();
        _buckets.Clear();
    }
}

/// <summary>进程级静态缓存外观——<b>v8 删除</b>（P2-2/P2-5，D8）。
/// <para><b>与 DbOptions.QueryCache 不共享存储（D8 的关键差异）</b>：本类的
/// <see cref="Set{T}"/> / <see cref="TryGet{T}"/> 读写默认实例的<b>共享单桶</b>
///（<c>ScopedQueryCache</c> 的 <c>_shared</c>，无连接指纹），而 builder 的
/// <c>WithCache</c> 走按连接指纹分桶的桶（<see cref="ResolveDefaultBucket"/>）——老用户
/// <c>CacheStore.Set</c> 后期望 <c>WithCache</c> 命中会永远 miss。需要跨请求共享缓存时
/// 注入 <see cref="DbOptions.QueryCache"/>，或在每租户/每库上提供独立实例（ADR-C）。</para></summary>
public static class CacheStore
{
    /// <summary>未注入 QueryCache 的会话共享的默认实例（F02：按连接指纹与方言分桶）。
    /// 每个连接桶容量 1024；桶总数上限见 <see cref="ScopedQueryCache.MaxBuckets"/>。</summary>
#pragma warning disable CS0618 // ScopedQueryCache 标 Obsolete（v8 改 internal）——默认实例由本类内部持有，
                              // 用户不可创建；此处是唯一的框架内构造点。
    internal static ScopedQueryCache Default { get; } = new();
#pragma warning restore CS0618

    /// <summary>解析默认缓存的连接桶——QueryBuilder 构造时按主连接串指纹 + 方言调用。</summary>
    internal static IQueryCache ResolveDefaultBucket(ulong scopeKey) => Default.Resolve(scopeKey);

    /// <summary>尝试获取缓存值。过期条目在读取时移除，避免无界驻留。</summary>
    [Obsolete("CacheStore does not share storage with DbOptions.QueryCache/WithCache (the static entry reads "
        + "the shared bucket, not the per-connection bucket). Inject DbOptions.QueryCache instead. Removed in v8.")]
    public static bool TryGet<T>(string key, out T? value) where T : class
        => Default.TryGet(key, out value);

    /// <summary>设置缓存值。</summary>
    [Obsolete("CacheStore does not share storage with DbOptions.QueryCache/WithCache (the static entry reads "
        + "the shared bucket, not the per-connection bucket). Inject DbOptions.QueryCache instead. Removed in v8.")]
    public static void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class
        => Default.Set(key, value, ttl);

    /// <summary>清除所有缓存。</summary>
    [Obsolete("CacheStore is removed in v8; clear the DbOptions.QueryCache instance you own instead.")]
    public static void Clear() => Default.Clear();
}
