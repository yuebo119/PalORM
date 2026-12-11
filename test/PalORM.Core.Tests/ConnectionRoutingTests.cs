namespace PalORM.Core.Tests;

/// <summary>M1（2026-12-10）：连接路由判定的 16 组真值表锁定。
/// 主连接的充分条件：有事务 / 写操作 / 无读路由 / 未开并行读（后两者合并为
/// <c>!useReadRoute &amp;&amp; !parallelReadsEnabled</c>）。
/// 反向验证：把谓词的 <c>||</c> 改成 <c>&amp;&amp;</c>，本文件的多组用例必须变红。
/// 语义分量：写操作误走读路由 = 写进副本库（静默数据丢失），因此 16 组全覆盖。</summary>
public sealed class ConnectionRoutingTests
{
    [Test]
    [Arguments(false, false, false, true, false)]   // 已显式选读路由 + 并行读 → 读连接
    [Arguments(false, false, true, false, false)]   // 显式读路由（未开并行读）→ 读连接
    [Arguments(false, false, true, true, false)]    // 显式读路由 + 并行读 → 读连接
    [Arguments(false, false, false, false, true)]   // 无读路由且未开并行读 → 主连接
    [Arguments(false, true, false, false, true)]    // 写操作 → 主连接
    [Arguments(false, true, false, true, true)]
    [Arguments(false, true, true, false, true)]
    [Arguments(false, true, true, true, true)]
    [Arguments(true, false, false, false, true)]    // 事务 → 主连接
    [Arguments(true, false, false, true, true)]
    [Arguments(true, false, true, false, true)]
    [Arguments(true, false, true, true, true)]
    [Arguments(true, true, false, false, true)]
    [Arguments(true, true, false, true, true)]
    [Arguments(true, true, true, false, true)]
    [Arguments(true, true, true, true, true)]
    public async Task ShouldUsePrimaryConnection_CoversFullTruthTable(
        bool hasTransaction, bool writeOperation, bool useReadRoute, bool parallelReadsEnabled,
        bool expectedPrimary)
    {
        bool actual = ConnectionRouting.ShouldUsePrimaryConnection(
            hasTransaction, writeOperation, useReadRoute, parallelReadsEnabled);
        await Assert.That(actual).IsEqualTo(expectedPrimary);
    }

    [Test]
    public async Task ShouldUsePrimaryConnection_WriteAlwaysBeatsReadRoute()
    {
        // 写 + 读路由 + 并行读 + 无事务：唯一可能误配的组合，必须主连接
        await Assert.That(ConnectionRouting.ShouldUsePrimaryConnection(false, true, true, false)).IsTrue();
        await Assert.That(ConnectionRouting.ShouldUsePrimaryConnection(false, true, true, true)).IsTrue();
    }
}
