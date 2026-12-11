namespace PalORM;

/// <summary>执行连接路由的纯判定（2026-12-10 M1）——QueryBuilder 版（带写标记）与
/// QueryBuilderExtensions 版（只读路径）共用同一真值表，防止两处谓词各自漂移。
/// <para><b>为什么必须共享</b>：写操作误走读路由会把数据写进副本（读库），是静默数据丢失；
/// 16 组输入组合由测试逐组锁定，任何一处改成 &amp;&amp; 或漏项都会被测试抓住。</para></summary>
internal static class ConnectionRouting
{
    /// <summary>true = 走主连接；false = 走读路由连接。</summary>
    /// <param name="hasTransaction">当前绑定事务非空——事务连接固定是主连接。</param>
    /// <param name="writeOperation">写操作——无论读路由配置如何都必须走主连接。</param>
    /// <param name="useReadRoute">builder 显式选择了读路由（ForRead）。</param>
    /// <param name="parallelReadsEnabled">会话启用了并行读（同一连接不能承载并发 reader）。</param>
    internal static bool ShouldUsePrimaryConnection(
        bool hasTransaction, bool writeOperation, bool useReadRoute, bool parallelReadsEnabled)
        => hasTransaction || writeOperation || (!useReadRoute && !parallelReadsEnabled);
}
