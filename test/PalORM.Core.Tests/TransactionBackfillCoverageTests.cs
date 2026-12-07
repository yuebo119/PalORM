using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目审计 A3：<b>提交后回填的裁决与聚合</b>（TX-004 / ITM-810① / F22）。
/// <para><b>为什么必须覆盖</b>：COMMIT 超时下服务端状态未知——回填让已提交行拿到内存 ID，
/// 丢弃则上层重试会重复插入；回滚成功时又必须丢弃（数据库无行，回填即错）。F22 还要求
/// 单个回填委托抛异常不阻断其余实体。写错属数据损坏级。</para>
/// <para><b>手法</b>：回填委托经 <c>OperationStateForTests</c> 手工注册（生成器的 SetId 不会抛，
/// F22 聚合只能由此触发）。COMMIT 超时下「重放 vs 丢弃」的裁决无法注入：Microsoft.Data.Sqlite 的
/// <c>SqliteCommand.DbTransaction</c> 要求内部 <c>SqliteTransaction</c> 类型，包装事务被强转拒绝；
/// 该分支登记为 Not-Tested（需产品侧事务工厂钩子，评估后不做）。</para></summary>
internal sealed class TransactionBackfillCoverageTests
{
    /// <summary>F22：单个回填委托抛异常不阻断其余回填，首个异常在全部执行后重抛。</summary>
    [Test]
    public async Task WithTransaction_OneBackfillThrows_OthersStillRunAndFirstRethrown()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=txagg_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        int secondRan = 0;
        var entity = new object();

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.WithTransaction(async ct =>
            {
                // 手工注册两条回填：第一条抛，第二条必须仍执行
                session.OperationStateForTests.AddPostCommitBackfill(
                    static (_, _) => throw new InvalidOperationException("backfill boom (test)"), entity, 1);
                session.OperationStateForTests.AddPostCommitBackfill(
                    (_, id) => { Volatile.Write(ref secondRan, (int)id); }, entity, 2);
                await Task.CompletedTask;
                return true;
            }, ct: CancellationToken.None));

        await Assert.That(ex!.Message).Contains("backfill boom");
        await Assert.That(secondRan).IsEqualTo(2);
    }
}

