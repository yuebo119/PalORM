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
    /// <summary>A3：重放裁决真值表（纯逻辑）——提交成功必重放；提交尝试且为基础设施超时必重放
    /// （数据可能已提交，丢弃会让内存 ID 缺失）；非超时失败与未尝试必丢弃。
    /// 超时的真实注入被 SqliteTransaction（sealed）与命令强转双重挡住，判定面直测锁定。</summary>
    [Test]
    public async Task ShouldReplayPostCommitActions_TruthTable()
    {
        var timeout = new TimeoutException("commit timed out");
        timeout.Data["PalORM.InfrastructureTimeout"] = true;
        var ordinary = new InvalidOperationException("commit failed");
        var timeoutWithoutMarker = new TimeoutException("application timeout");

        await Assert.That(DataSession<SqliteProvider>.ShouldReplayPostCommitActions(
            commitAttempted: true, commitSucceeded: true, ordinary)).IsTrue();
        await Assert.That(DataSession<SqliteProvider>.ShouldReplayPostCommitActions(
            commitAttempted: true, commitSucceeded: false, timeout)).IsTrue();
        await Assert.That(DataSession<SqliteProvider>.ShouldReplayPostCommitActions(
            commitAttempted: true, commitSucceeded: false, ordinary)).IsFalse();
        await Assert.That(DataSession<SqliteProvider>.ShouldReplayPostCommitActions(
            commitAttempted: true, commitSucceeded: false, timeoutWithoutMarker)).IsFalse();
        await Assert.That(DataSession<SqliteProvider>.ShouldReplayPostCommitActions(
            commitAttempted: false, commitSucceeded: false, timeout)).IsFalse();
    }

    /// <summary>A3：COMMIT 以<b>非超时</b>形态失败（提交前连接被关）→ 事务必未提交，
    /// 回填必须丢弃（实体不得拿到未提交行的 ID）。覆盖「丢弃」裁决的另一入口。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "连接在用例内显式释放；会话不拥有外部连接")]
    public async Task WithTransaction_CommitFailsNonTimeout_DiscardsBackfill()
    {
        var keeper = new SqliteConnection("Data Source=:memory:");
        await keeper.OpenAsync();
        await using (var ddl = keeper.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_discard2_rows (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)";
            await ddl.ExecuteNonQueryAsync();
        }
        await using var session = new DataSession<SqliteProvider>(keeper, new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        }, [], null);

        TxDiscard2Row row = new() { Name = "closed-before-commit" };
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.WithTransaction(async ct =>
            {
                _ = await session.InsertAsync(row, ct);
                await keeper.CloseAsync();   // 提交前关连接：Commit 抛非超时异常
                return true;
            }, ct: CancellationToken.None));

        await Assert.That(row.Id).IsEqualTo(0L);
        await keeper.DisposeAsync();
    }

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

[Table("tx_discard2_rows")]
internal sealed partial class TxDiscard2Row
{
    [Key] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
