using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F10（2026-12-25）：清理合集的回归锁定。
/// <para>提交后本地失败路径用 ExceptionDispatchInfo 重抛，保留原始异常栈（原 <c>throw exception;</c>
/// 把栈顶重置到 HandleTransactionResultFailureAsync，丢失原始抛出点）。</para></summary>
public sealed class T15ConsistencyTests
{
    [Test]
    public async Task PostCommitLocalFailure_PreservesOriginalStackTrace()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await db.ExecuteAsync($"CREATE TABLE fr_tx_retry(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var post = new FrTxPostCommit { Name = "stack" };

        Exception? failure = await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await db.WithTransactionRetry(async ct =>
            {
                await db.InsertAsync(post, ct);
            }, maxRetries: 1);
        });

        await Assert.That(failure!.Data.Contains("PalORM.CommittedWithPostCommitFailure")).IsTrue();
        await Assert.That(failure.StackTrace ?? "").Contains("FrTxPostCommit")
            .Because("F10（2026-12-25）：提交后本地失败用 ExceptionDispatchInfo 重抛，原始异常栈必须保留");
    }
}
