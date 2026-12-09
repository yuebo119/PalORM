namespace PalORM;

/// <summary>字符串键控的能力探测缓存（EPSL 2026-10-11 审计 B 批 #2 底座）——local_infile
/// 能力探测（MySqlProvider）与 MySQL 版本形态探测（<c>ResolveMySqlUpdateFormAsync</c>）共用。
/// <para><b>为什么键是连接串而不是连接实例</b>：探测结果是「同一连接串所指服务端 + 账号」的
/// 事实（服务端变量/版本），不是单个连接包装实例的事实——每操作自建会话形态
/// （<c>DataSession.CreateAsync</c> per op）下每次都是新包装实例，按实例键控的
/// ConditionalWeakTable 永不命中，每次批量操作重付一次探测往返（local_infile 的
/// SHOW VARIABLES 跨网段 0.3~2ms，短事务场景可占总延迟三成，量测见 MySqlProvider L1）。
/// 键取改写后连接串（<c>CreateConnection</c> 的完整输出，与
/// RewrittenConnectionStringCache 的键控先例同族语义）。</para>
/// <para><b>键存 64 位指纹而非连接串原文（S-08，2026-12-04）</b>：连接串可含明文密码，
/// 以原文作静态字典键会让凭据常驻进程堆并可被 dump 读出。入口处即经
/// <see cref="ConnectionStringFingerprint"/>（与 <see cref="CircuitBreakerRegistry"/> 同一算法）
/// 收敛为 ulong 键；<see cref="Invalidate"/>、<see cref="MarkNegative"/>、
/// <see cref="IsNegativeFresh"/> 的 string 参数同样立即转指纹，字典与条目不再持有明文。
/// 相等语义与原文键等价到 2^-64 碰撞概率（碰撞仅表现为两条连接串共享探测结论）。</para>
/// <para><b>TTL 与失效</b>：TTL 由调用方传入（既有两处均 60s——服务端变量可运行时变更，
/// 短 TTL 让配置刷新在一分钟内生效）；<see cref="Invalidate"/> 供失败后强制重探测路径
/// （ITM-892 族）。探测委托抛异常 = 本次不写缓存、异常原样上抛（探测故障不固化为能力
/// 结论，调用方自行降级）。键空间 = 连接串变体数（应用内通常个位数）；过期条目残留至
/// 同键覆盖（与 RewrittenConnectionStringCache 的无淘汰口径一致，不做持锁清理）。</para>
/// <para><b>泛型静态类按 T 分字典</b>：两类探测共用底座而不互撞（local_infile 与版本形态
/// 的键同为连接串），且与泛型会话的闭合类型绝缘（MySqlUpdateFormCacheHolder 注释的
/// S2743 同因）。internal：消费方为 Core 与 Provider 程序集探测路径（IVT 见 csproj）。</para></summary>
internal static class CapabilityProbeCache<T>
    where T : class
{
    private sealed record ProbeEntry(T Value, long ExpiresAtTicks);

    /// <summary>容量上限（2026-10-31）：探测结果键是连接串，多租户逐租户连接串时无界增长。
    /// 满员整体清空（探测是幂等纯函数，重建成本远低于无界驻留；与 FormattableSqlFormatter
    /// 的自愈式清空同纪律）。</summary>
    private const int MaxEntries = 256;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2743:StaticFieldInGenericType",
        Justification = "按 T 分字典正是本底座的设计语义（local_infile 与版本形态两类探测互不共享、"
        + "互不互撞，类文档第三段）；消费面封闭于本程序集与 Provider 程序集的两处探测点，"
        + "不存在需要跨闭合类型共享字典的场景。")]
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, ProbeEntry> Cache = new();

    /// <summary>当前条目数（测试观测点，2026-10-31）。</summary>
    internal static int CountForTests => Cache.Count;

    /// <summary>正结果缓存键快照（S-08 测试观测点）——键是 64 位指纹，类型本身即证明
    /// 连接串原文不驻留在字典中；测试据此断言"仅密码不同 → 两个键"。
    /// 方法形态而非属性（S2365）：每次访问都复制集合，属性会暗示零成本访问。</summary>
    internal static ulong[] CacheFingerprintKeysForTests() => [.. Cache.Keys];

    /// <summary>命中未过期条目直接返回；否则执行 <paramref name="probe"/> 并写入缓存后返回。
    /// 并发同键未命中时可能各探一次（幂等探测，与原 ConditionalWeakTable.AddOrUpdate 同
    /// 竞态面），最后写入者胜。</summary>
    public static async ValueTask<T> GetOrProbeAsync(
        string key,
        int ttlMilliseconds,
        Func<CancellationToken, ValueTask<T>> probe,
        CancellationToken ct)
    {
        ulong fingerprint = ConnectionStringFingerprint.Compute(key);
        if (Cache.TryGetValue(fingerprint, out ProbeEntry? cached)
            && PalORMClock.Now < cached.ExpiresAtTicks)
        {
            return cached.Value;
        }

        T value = await probe(ct).ConfigureAwait(false);
        // S02（2026-12-10）：满员纪律与 BoundedQueryCache/SqlShapeCache 对齐——先淘汰过期条目，
        // 仍满则拒写（本次探测结果不缓存，下一次重新探测，正确性中性）。
        // 原实现整体 Clear：临界状态下全部探测重跑（抖动），且把并行测试的其它 T 条目一并清空。
        if (Cache.Count >= MaxEntries)
        {
            long now = PalORMClock.Now;
            foreach (KeyValuePair<ulong, ProbeEntry> pair in Cache)
            {
                if (now >= pair.Value.ExpiresAtTicks)
                    Cache.TryRemove(pair.Key, out _);
            }
            if (Cache.Count >= MaxEntries)
                return value;
        }
        Cache[fingerprint] = new ProbeEntry(value, PalORMClock.Now + ttlMilliseconds);
        NegativeUntil.TryRemove(fingerprint, out _);   // R3：探测成功清除负结果标记
        return value;
    }

    /// <summary>强制失效单键（ITM-892 族：TTL 窗口内服务端状态变化，失败后重探测）。
    /// 2026-11-24 补救：<see cref="Clear"/> 两表都清，本方法此前只清正结果表——调用方
    ///（MySQL BulkCopy 失败后的 P2-5 回退）先 Invalidate 再重探测，却被仍生效的 10s 负窗口
    /// 直接短路为 ProbeFailed，强制失效静默失效。这里同步清负标记，与 Clear 语义对齐。</summary>
    public static void Invalidate(string key)
    {
        ulong fingerprint = ConnectionStringFingerprint.Compute(key);
        Cache.TryRemove(fingerprint, out _);
        NegativeUntil.TryRemove(fingerprint, out _);
    }

    /// <summary>清空全部缓存（测试基础设施用：真库用例会在运行中修改服务端全局变量，改回原值后
    /// 缓存仍可能持有旧结论直到 TTL 到期，使后续用例静默走降级分支——2026-10-18 审计实测
    /// <c>MySqlBulkCopyInserter</c> 集成覆盖率长期 0%，根因即此。</summary>
    public static void Clear()
    {
        Cache.Clear();
        NegativeUntil.Clear();
    }

    /// <summary>R3（2026-10-12）：负结果短 TTL 标记表——探测持续失败形态（受限账号/网络分区）
    /// 下，原每次调用重付探测往返 + 超时（local_infile 探测 CommandTimeout=3s 是最坏延迟洞）。
    /// 窗口内调用方经 <see cref="IsNegativeFresh"/> 直接走降级路径；探测成功时由
    /// <see cref="GetOrProbeAsync"/> 自动清除标记。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2743:StaticFieldInGenericType",
        Justification = "与 Cache 字段同因：按 T 分表是设计语义（类文档第三段）。")]
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, long> NegativeUntil = new();

    /// <summary>标记探测失败（负结果窗口开始；H6：与正缓存同口径施加 MaxEntries=256 上限防泄漏）。</summary>
    public static void MarkNegative(string key, int negativeTtlMilliseconds)
    {
        ulong fingerprint = ConnectionStringFingerprint.Compute(key);
        if (!NegativeUntil.ContainsKey(fingerprint) && NegativeUntil.Count >= MaxEntries)
            NegativeUntil.Clear();
        NegativeUntil[fingerprint] = PalORMClock.Now + negativeTtlMilliseconds;
    }

    /// <summary>负缓存当前条目数（测试观测点）。</summary>
    internal static int NegativeCountForTests => NegativeUntil.Count;

    /// <summary>负结果窗口是否仍在生效（窗口内调用方应跳过探测直接降级）。</summary>
    public static bool IsNegativeFresh(string key)
        => NegativeUntil.TryGetValue(ConnectionStringFingerprint.Compute(key), out long until)
            && PalORMClock.Now < until;
}
