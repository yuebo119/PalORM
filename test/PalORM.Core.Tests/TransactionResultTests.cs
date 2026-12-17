using PalORM.Core.Tests.TestSupport.FaultInjection;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>M2（7.8.0）：<see cref="DataSession{TProvider}.WithTransactionResult{T}"/> 四态真库用例。
/// <para>正常提交与业务回调失败走真实 SQLite 内存库并核对库内行数；提交失败与回滚失败
/// 经 FLT 的 <see cref="FaultyConnection"/> 事务包装在真实事务上注入提交/回滚异常。</para></summary>
public sealed class TransactionResultTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSqliteAsync()
    {
        DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=txresult_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
        });
        await db.ExecuteAsync($"CREATE TABLE tx_result_rows (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL)");
        return db;
    }

    [Test]
    public async Task WithTransactionResult_Committed_ReturnsValueAndPersistsRow()
    {
        await using DataSession<SqliteProvider> db = await CreateSqliteAsync();

        TransactionResult<int> result = await db.WithTransactionResult(async ct =>
        {
            await db.ExecuteAsync($"INSERT INTO tx_result_rows (Name) VALUES ({"ok"})", ct);
            return 42;
        });

        await Assert.That(result.Outcome).IsEqualTo(TransactionOutcome.Committed);
        await Assert.That(result.Value).IsEqualTo(42);
        await Assert.That(result.Error).IsNull();
        await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM tx_result_rows")).IsEqualTo(1L);
    }

    [Test]
    public async Task WithTransactionResult_CallbackFailed_ReturnsBusinessErrorAndRollsBack()
    {
        await using DataSession<SqliteProvider> db = await CreateSqliteAsync();
        var business = new InvalidOperationException("business rule violated");

        TransactionResult<int> result = await db.WithTransactionResult<int>(async ct =>
        {
            await db.ExecuteAsync($"INSERT INTO tx_result_rows (Name) VALUES ({"rolled"})", ct);
            throw business;
        });

        await Assert.That(result.Outcome).IsEqualTo(TransactionOutcome.CallbackFailed);
        await Assert.That(result.Value).IsEqualTo(0);
        await Assert.That(result.Error).IsSameReferenceAs(business);
        await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM tx_result_rows")).IsEqualTo(0L);
    }

    [Test]
    public async Task WithTransactionResult_CommitTimeout_ReturnsCommitFailedWithMarkerAndRollsBack()
    {
        var timeout = new TimeoutException("commit timed out");
        timeout.Data["PalORM.InfrastructureTimeout"] = true;
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailCommit(timeout));
        await using DataSession<SqliteProvider> session = created.Session;

        TransactionResult<int> result = await session.WithTransactionResult(async ct =>
        {
            await session.InsertAsync(FaultInjectionFixtures.Row("timeout", 1), ct);
            return 1;
        });

        await Assert.That(result.Outcome).IsEqualTo(TransactionOutcome.CommitFailed);
        await Assert.That(result.Value).IsEqualTo(0);
        await Assert.That(result.Error).IsSameReferenceAs(timeout);
        await Assert.That(result.Error!.Data.Contains("PalORM.InfrastructureTimeout")).IsTrue();
        await Assert.That(await session.ScalarAsync<long>($"SELECT COUNT(*) FROM fault_row")).IsEqualTo(0L);
    }

    [Test]
    public async Task WithTransactionResult_RollbackFailure_ReturnsRolledBackWithCommitAsInner()
    {
        var commitFailure = new InvalidOperationException("commit rejected");
        var rollbackFailure = new InvalidOperationException("rollback failed");
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailCommit(commitFailure).FailRollback(rollbackFailure));
        await using DataSession<SqliteProvider> session = created.Session;

        TransactionResult<int> result = await session.WithTransactionResult(async ct =>
        {
            await session.InsertAsync(FaultInjectionFixtures.Row("rollback-fail", 2), ct);
            return 7;
        });

        await Assert.That(result.Outcome).IsEqualTo(TransactionOutcome.RolledBack);
        await Assert.That(result.Value).IsEqualTo(0);
        await Assert.That(result.Error).IsNotNull();
        await Assert.That(result.Error!.InnerException).IsSameReferenceAs(commitFailure);
        await Assert.That(result.Error.Data["PalORM.RollbackException"]).IsSameReferenceAs(rollbackFailure);
    }

    [Test]
    public async Task WithTransactionResult_CallbackFailureAndRollbackFailure_ReturnsRolledBackWithCallbackAsInner()
    {
        var callbackFailure = new InvalidOperationException("business rule violated");
        var rollbackFailure = new InvalidOperationException("rollback failed");
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailRollback(rollbackFailure));
        await using DataSession<SqliteProvider> session = created.Session;

        TransactionResult<int> result = await session.WithTransactionResult<int>(async ct =>
        {
            await session.InsertAsync(FaultInjectionFixtures.Row("callback-rollback-fail", 3), ct);
            throw callbackFailure;
        });

        await Assert.That(result.Outcome).IsEqualTo(TransactionOutcome.RolledBack);
        await Assert.That(result.Value).IsEqualTo(0);
        await Assert.That(result.Error).IsNotNull();
        await Assert.That(result.Error!.InnerException).IsSameReferenceAs(callbackFailure);
        await Assert.That(result.Error.Data["PalORM.RollbackException"]).IsSameReferenceAs(rollbackFailure);
    }
}
