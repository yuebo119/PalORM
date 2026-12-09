using System.Collections.Concurrent;

namespace PalORM;

/// <summary>进程级熔断器登记表（RES-002，2026-09-23）——<see cref="CircuitBreakerScope.Process"/>
/// 下按 (Provider, 连接串指纹, 阈值, 冷却) 共享同一熔断器实例。
/// <para><b>为什么需要</b>：会话级熔断器的失败计数随会话销毁，"一个请求一个会话"的推荐用法下
/// 默认阈值 5 几乎不可能触发（数据库真挂时每个请求各自重试再失败），熔断器形同虚设。</para>
/// <para><b>键含配置</b>：阈值/冷却不同视为不同熔断器——否则 WithCircuitBreaker 改配置后会复用
/// 旧阈值的实例，配置静默失效。旧配置实例留在表中，键空间受配置组合数约束。</para>
/// <para><b>敏感信息</b>：P3-8 起键只存连接串的 64 位指纹（FNV-1a），不再驻留连接串原文；
/// 指纹不写日志、不进异常消息、不参与 ToString 输出。相等语义与原字符串键等价到 2^-64
/// 碰撞概率（碰撞仅表现为两个不同连接串共享熔断状态）。</para>
/// <para><b>容量（S02，2026-12-10 修订）</b>：改为<b>软上限</b>——不再淘汰既有条目（删任一键
/// 会把活跃熔断状态重置为 Closed，使快速失败窗口失效，比超限更危险）。键空间由
/// （Provider, 连接指纹, 阈值, 冷却）决定，真实部署远小于任何硬上限；多租户轮换连接串
/// 时条目数随租户数收敛，无增长失控面。</para></summary>
internal static class CircuitBreakerRegistry
{
    private static readonly ConcurrentDictionary<Key, CircuitBreaker> Breakers = new();

    internal static CircuitBreaker GetOrAdd(Type providerType, DbOptions options)
    {
        var key = new Key(
            providerType,
            ConnectionStringFingerprint.Compute(options.ResolveConnectionString()),
            options.CircuitBreakerThreshold,
            options.CircuitBreakerResetAfter);
        if (Breakers.TryGetValue(key, out CircuitBreaker? existing))
            return existing;
        // S02（2026-12-10）：满员不再淘汰既有熔断器——删除任一键会把活跃熔断状态重置为
        // Closed，使快速失败窗口失效（删除活跃状态比超限更危险）。上限改为软上限：
        // 键空间由（Provider, 连接指纹, 阈值, 重置期）决定，真实部署远小于 MaxEntries；
        // 超限的新键照常登记（随连接串变体收敛，无增长失控面）。
        return Breakers.GetOrAdd(
            key,
            static k => new CircuitBreaker(k.Threshold, k.ResetAfter));
    }

    private readonly record struct Key(
        Type Provider,
        ulong ConnectionStringFingerprint,
        int Threshold,
        TimeSpan ResetAfter)
    {
        // ITM-816（r23 实修）：显式覆写排除键载荷——编译器合成 ToString 输出全部字段，
        // 连接串明文（含凭据）会进日志/异常消息/diagnostic dump，与类注释"不参与 ToString
        // 输出"的承诺相反。相等语义不受影响（仍按全部字段）。
        public override string ToString()
            => $"{Provider.Name}, Threshold={Threshold}, ResetAfter={ResetAfter}";
    }
}
