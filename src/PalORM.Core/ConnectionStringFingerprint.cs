namespace PalORM;

/// <summary>连接串指纹（FNV-1a 64）——进程级缓存/登记表以它替代连接串原文作键。
/// <para><b>为什么是指纹而不是原文</b>：连接串可含明文密码（P0 凭据红线），把它放进静态
/// 字典的键等于让明文常驻进程堆并可被内存 dump 读出；指纹不可逆，字典只驻留 64 位值。
/// 相等语义与原文键等价到 2^-64 碰撞概率（碰撞仅表现为两个不同连接串共享缓存或熔断状态）。</para>
/// <para><b>边界（S01，2026-12-12 全量重读审计缺陷 17）</b>：指纹本身不可逆，但两个 Provider
/// 的连接串改写缓存（<c>RewrittenConnectionStringCache</c>）以指纹为键、以<b>改写后的连接串
/// （含明文凭据）</b>为值——明文常驻堆的范围由该缓存的总量上限（256 条）约束，不是
/// 「指纹化」能消除的。改写结果的缓存键用指纹只为避免键重复持有一份明文。</para>
/// <para><b>非安全哈希</b>：FNV-1a 只保证确定性与零分配，不抗碰撞攻击；调用方不得把它用于
/// 验证或授权（连接串本身仍是凭据）。确定性使同串跨调用、跨进程一致。</para>
/// <para><b>消费方</b>：<see cref="CircuitBreakerRegistry"/>（P3-8）与
/// <see cref="CapabilityProbeCache{T}"/>（S-08，2026-12-04）——两处键控语义相同
/// （同连接串 = 同服务端 + 账号），共享单一实现防止两份算法漂移。</para></summary>
internal static class ConnectionStringFingerprint
{
    /// <summary>FNV-1a 64 位 offset basis（官方常量，勿改）。</summary>
    private const ulong OffsetBasis = 14695981039346656037UL;

    /// <summary>FNV-1a 64 位 prime（官方常量，勿改）。</summary>
    private const ulong Prime = 1099511628211UL;

    /// <summary>计算连接串的 64 位指纹——确定性、零分配（仅按字符推进哈希）。</summary>
    internal static ulong Compute(string connectionString)
    {
        Interlocked.Increment(ref _computations);
        ulong hash = OffsetBasis;
        foreach (char c in connectionString)
        {
            hash ^= c;
            hash *= Prime;
        }
        return hash;
    }

    /// <summary>Q11（2026-12-12）：进程内累计计算次数（测试观测点——验证"会话内只算一次"）。</summary>
    internal static long ComputationsForTests => Volatile.Read(ref _computations);

    private static long _computations;
}
