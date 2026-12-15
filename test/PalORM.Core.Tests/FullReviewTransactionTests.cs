using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>2026-12-15 全量代码复核：T1/T2/T3/T4/M2 的事务与内存状态回归锁定。</summary>
public sealed class FullReviewTransactionTests
{
    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:;Pooling=False",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
            RetryBackoff = _ => TimeSpan.Zero,
        });

    [Test]
    public async Task NestedTransactionRejection_DoesNotDisableOuterDeferredBackfill()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_items(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var entity = new FrTxItem { Name = "x" };
        bool nestedRejected = false;

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await db.WithTransaction(async ct =>
            {
                try
                {
                    await db.WithTransaction(_ => Task.CompletedTask, ct: ct);
                }
                catch (InvalidOperationException)
                {
                    nestedRejected = true;
                }
                await db.InsertAsync(entity, ct);
                throw new NotSupportedException("probe rollback");
            });
        });

        await Assert.That(nestedRejected).IsTrue();
        await Assert.That(entity.Id).IsEqualTo(0L);
        await Assert.That(await db.From<FrTxItem>().CountAsync()).IsEqualTo(0L);
    }

    [Test]
    public async Task NestedTransactionRejected_ThenOuterCommit_BackfillsId()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_items(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var entity = new FrTxItem { Name = "x" };
        bool nestedRejected = false;

        await db.WithTransaction(async ct =>
        {
            try
            {
                await db.WithTransaction(_ => Task.CompletedTask, ct: ct);
            }
            catch (InvalidOperationException)
            {
                nestedRejected = true;
            }
            await db.InsertAsync(entity, ct);
            await Assert.That(entity.Id).IsEqualTo(0L);
        });

        await Assert.That(nestedRejected).IsTrue();

        await Assert.That(entity.Id).IsEqualTo(1L);
        await Assert.That(await db.From<FrTxItem>().CountAsync()).IsEqualTo(1L);
    }

    [Test]
    public async Task OldTransactionDerivedTask_CannotUseSessionDuringNextTransaction()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_items(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> DeferredRead(Task gate) => Task.Run(async () =>
        {
            await gate;
            return await Observe(async () =>
                (await db.From<FrTxItem>().CountAsync()).ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
        Task<string> outside = DeferredRead(first.Task);
        Task<string>? old = null;
        await db.WithTransaction(_ =>
        {
            old = DeferredRead(second.Task);
            return Task.CompletedTask;
        });
        await db.WithTransaction(async ct =>
        {
            await db.InsertAsync(new FrTxItem { Name = "txB" }, ct);
            first.SetResult();
            await Assert.That(await outside).IsEqualTo("InvalidOperationException");
            second.SetResult();
            await Assert.That(await old!).IsEqualTo("InvalidOperationException");
        });
        await Assert.That(await old!).IsEqualTo("InvalidOperationException");
    }

    [Test]
    public async Task Version_IsRestoredOnRollback_AndRetrySucceeds()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_versions(id TEXT PRIMARY KEY, name TEXT NOT NULL, version INTEGER NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO fr_tx_versions(id,name,version) VALUES('AbC','row',8)");
        var versioned = (await db.GetAsync<FrTxVersioned>("AbC"))!;

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await db.WithTransaction(async ct =>
            {
                versioned.Name = "rolled";
                await db.UpdateAsync(versioned, ct);
                throw new NotSupportedException("probe rollback");
            });
        });
        await Assert.That(versioned.Version).IsEqualTo(8L);
        await Assert.That(await db.ScalarAsync<long>($"SELECT version FROM fr_tx_versions")).IsEqualTo(8L);

        int attempts = 0;
        await db.WithTransactionRetry(async ct =>
        {
            ++attempts;
            versioned.Name = "retry";
            await db.UpdateAsync(versioned, ct);
            if (attempts == 1)
                throw new SqliteException("injected busy", 5);
        }, maxRetries: 1);

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(versioned.Version).IsEqualTo(9L);
        await Assert.That(await db.ScalarAsync<long>($"SELECT version FROM fr_tx_versions")).IsEqualTo(9L);
    }

    [Test]
    public async Task PostCommitLocalFailure_DoesNotReplayCommittedTransaction()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_retry(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var post = new FrTxPostCommit { Name = "retry" };
        int attempts = 0;
        Exception? failure = await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await db.WithTransactionRetry(async ct =>
            {
                attempts++;
                await db.InsertAsync(post, ct);
            }, maxRetries: 1);
        });

        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM fr_tx_retry")).IsEqualTo(1L);
        await Assert.That(failure!.Data.Contains("PalORM.CommittedWithPostCommitFailure")).IsTrue();
    }

    [Test]
    public async Task PreCommitTransientFailure_StillRetriesWholeTransaction()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_tx_items(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        int attempts = 0;
        var entity = new FrTxItem { Name = "retry" };
        await db.WithTransactionRetry(async ct =>
        {
            attempts++;
            await db.InsertAsync(entity, ct);
            if (attempts == 1)
                throw new SqliteException("pre-commit busy", 5);
        }, maxRetries: 1);

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(await db.From<FrTxItem>().CountAsync()).IsEqualTo(1L);
        await Assert.That(entity.Id).IsGreaterThan(0L);
    }

    [Test]
    public async Task IntAutoIncrementOverflow_ThrowsBeforeBackfill_AndLeavesRowStateReported()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_short_ids(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO fr_short_ids(id,name) VALUES(2147483647,'last')");
        var over = new FrShortId { Name = "over" };

        Exception? failure = await Assert.ThrowsAsync<OverflowException>(async () => await db.InsertAsync(over));

        await Assert.That(failure!.Message).Contains("2147483648");
        await Assert.That(over.Id).IsEqualTo(0);
        // 自动提交已写入：数据库实际主键为 2147483648，内存实体保持默认值不被回绕成负数。
        await Assert.That(await db.ScalarAsync<long>($"SELECT max(id) FROM fr_short_ids")).IsEqualTo(2147483648L);
    }

    [Test]
    public async Task IntAutoIncrementOverflow_InOwnedTransaction_RollsBackBeforeCommit()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_short_ids(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO fr_short_ids(id,name) VALUES(2147483647,'last')");
        var over = new FrShortId { Name = "over" };

        await Assert.ThrowsAsync<OverflowException>(async () =>
            await db.WithTransaction(async ct => await db.InsertAsync(over, ct)));

        await Assert.That(over.Id).IsEqualTo(0);
        await Assert.That(await db.From<FrShortId>().CountAsync()).IsEqualTo(1L);
    }

    [Test]
    public async Task IntAutoIncrementOverflow_AcrossBatchRollsBackWholeBatch()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_short_ids(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO fr_short_ids(id,name) VALUES(2147483646,'last')");
        FrShortId[] batch = [new FrShortId { Name = "ok" }, new FrShortId { Name = "over" }];

        await Assert.ThrowsAsync<OverflowException>(async () => await db.BulkInsertReturningAsync(batch));

        await Assert.That(batch[0].Id).IsEqualTo(0);
        await Assert.That(batch[1].Id).IsEqualTo(0);
        await Assert.That(await db.From<FrShortId>().CountAsync()).IsEqualTo(1L);
    }

    private static async Task<string> Observe(Func<Task<string>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception exception)
        {
            return exception.GetType().Name;
        }
    }
}

[Table("fr_tx_items")]
public sealed partial class FrTxItem
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("fr_tx_versions")]
public sealed partial class FrTxVersioned
{
    [Key(AutoIncrement = false), Column("id")] public string Id { get; set; } = "";
    [Column("name")] public string Name { get; set; } = "";
    [ConcurrencyCheck, Column("version")] public long Version { get; set; }
}

[Table("fr_tx_retry")]
public sealed partial class FrTxPostCommit
{
    private long _id;
    private int _writes;

    [Key, Column("id")]
    public long Id
    {
        get => _id;
        set
        {
            if (++_writes == 1)
                throw new SqliteException("injected postcommit error", 5);
            _id = value;
        }
    }

    [Column("name")] public string Name { get; set; } = "";
}

[Table("fr_short_ids")]
public sealed partial class FrShortId
{
    [Key, Column("id")] public int Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
