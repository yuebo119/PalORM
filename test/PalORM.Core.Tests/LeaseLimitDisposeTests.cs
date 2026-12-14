using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>Q12 立案（2026-12-12 线索）的负向验证之一：并行读租约上限触发的
/// QueryMultiple 快速失败后，租约归还与作用域退出正常，会话 Dispose 在有界时间内完成
/// （线索称会等满 5 分钟活动操作超时）。</summary>
public sealed class LeaseLimitDisposeTests
{
    [Test]
    public async Task ParallelReadLeaseLimit_QueryMultipleFailsFast_AndDisposeCompletes()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=qm_lease_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync(
            $"CREATE TABLE qm_items (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO qm_items (id, label) VALUES (1, 'a')");

        var enumerators = new List<IAsyncEnumerator<QmItem>>();
        try
        {
            await using (session.ForParallelReads())
            {
                // 8 个未释放的流式枚举器占满 MaxParallelReads（每个 MoveNext 后持有租约）
                for (int i = 0; i < 8; i++)
                {
                    IAsyncEnumerator<QmItem> enumerator = session
                        .QueryAsyncEnumerable<QmItem>($"SELECT id, label FROM qm_items")
                        .GetAsyncEnumerator();
                    enumerators.Add(enumerator);
                    _ = await enumerator.MoveNextAsync();
                }

                await Assert.That(async () => await session.QueryMultipleAsync<QmItem>(
                        $"SELECT id, label FROM qm_items"))
                    .Throws<InvalidOperationException>();
            }
        }
        finally
        {
            foreach (IAsyncEnumerator<QmItem> enumerator in enumerators)
                await enumerator.DisposeAsync();
        }

        Task dispose = session.DisposeAsync().AsTask();
        TimeoutException? timeout = null;
        try
        {
            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException exception)
        {
            timeout = exception;
        }

        await Assert.That(timeout).IsNull()
            .Because("租约上限快速失败后不应残留租约登记，会话释放不得挂到 5 分钟超时");
    }
}