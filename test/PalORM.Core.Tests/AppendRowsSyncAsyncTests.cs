using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P05（2026-12-25）：多键读跨批追加（AppendRows）的同步/异步逐行读取分流一致性。
/// 两 Provider 仅 PreferSynchronousIo 不同（SqliteProvider=true 走同步；ReadManySqliteProvider=false
/// 走异步），同一 20,001 键跨批输入（末键重复首键）必须得到逐项一致的去重结果。</summary>
[NotInParallel("ReadManyFixtures")]
public sealed class AppendRowsSyncAsyncTests
{
    private const int BatchBoundary = 20_000;

    private static List<object> CrossBatchDuplicateKeys()
    {
        var keys = new List<object>(BatchBoundary + 1);
        for (int i = 1; i <= BatchBoundary; i++)
            keys.Add((long)i);
        keys.Add(1L);   // 落在第二批，与第一批已返回的 id=1 重复
        return keys;
    }

    private static async Task<List<long>> ReadIdsAsync<TProvider>()
        where TProvider : IDbProvider
    {
        await using DataSession<TProvider> session = await DataSession<TProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=appendrows_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MaxRetries = 0,
            });
        await session.ExecuteAsync(
            $"CREATE TABLE read_many_rows (Id INTEGER PRIMARY KEY, name TEXT NOT NULL, qty INTEGER NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO read_many_rows (Id, name, qty) VALUES (1, 'a', 1), (2, 'b', 2), (3, 'c', 3)");

        List<ReadManyRow> rows = await session.GetByKeyManyAsync<ReadManyRow>(CrossBatchDuplicateKeys());
        return rows.Select(static r => r.Id).OrderBy(static id => id).ToList();
    }

    [Test]
    public async Task AppendRows_SyncVsAsync_DeduplicateIdentically()
    {
        // SQLite：SqliteProvider.PreferSynchronousIo=true → PreferSynchronousRowRead=true（同步逐行）；
        // ReadManySqliteProvider 不声明同步能力 → 异步逐行。
        List<long> syncIds = await ReadIdsAsync<SqliteProvider>();
        List<long> asyncIds = await ReadIdsAsync<ReadManySqliteProvider>();

        await Assert.That(string.Join(",", syncIds)).IsEqualTo("1,2,3")
            .Because("P05：跨批重复键（第二批的 id=1）必须按主键去重；同步路径结果正确");
        await Assert.That(string.Join(",", asyncIds)).IsEqualTo("1,2,3")
            .Because("P05：异步路径共用同一去重规则，结果逐项一致");
    }
}
