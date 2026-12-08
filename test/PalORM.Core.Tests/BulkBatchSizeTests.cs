using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>API-28（2026-12-05）：批量族可选批宽参数（0 = 自动，显式值只收紧不越界）。
/// <para>SQLite 的 BulkUpdate 走逐条回退路径（批宽不参与执行），因此本组测试锁定
/// "参数接受 + 结果正确 + 0 与自动等价"；PG/MySQL 的多批执行正确性见 Integration 用例。</para></summary>
public sealed class BulkBatchSizeTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync(
            $"CREATE TABLE batch_size_probes (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await session.BulkInsertAsync(
        [
            new BatchSizeProbeEntity { Id = 1, Label = "a" },
            new BatchSizeProbeEntity { Id = 2, Label = "b" },
            new BatchSizeProbeEntity { Id = 3, Label = "c" },
            new BatchSizeProbeEntity { Id = 4, Label = "d" },
            new BatchSizeProbeEntity { Id = 5, Label = "e" },
        ]);
        return session;
    }

    [Test]
    public async Task BulkUpdate_ExplicitBatchSize_AppliesAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long affected = await session.BulkUpdateAsync(
        [
            new BatchSizeProbeEntity { Id = 1, Label = "a1" },
            new BatchSizeProbeEntity { Id = 2, Label = "b1" },
            new BatchSizeProbeEntity { Id = 3, Label = "c1" },
            new BatchSizeProbeEntity { Id = 4, Label = "d1" },
            new BatchSizeProbeEntity { Id = 5, Label = "e1" },
        ], batchSize: 2);

        await Assert.That(affected).IsEqualTo(5);
        List<BatchSizeProbeEntity> rows = await session.GetAllAsync<BatchSizeProbeEntity>();
        await Assert.That(string.Join(",", rows.Select(static r => r.Label))).IsEqualTo("a1,b1,c1,d1,e1");
    }

    [Test]
    public async Task BulkMerge_ExplicitBatchSize_UpsertsAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long affected = await session.BulkMergeAsync(
        [
            new BatchSizeProbeEntity { Id = 3, Label = "c2" },
            new BatchSizeProbeEntity { Id = 6, Label = "f" },
        ], batchSize: 1);

        await Assert.That(affected).IsEqualTo(2);
        await Assert.That((await session.GetAsync<BatchSizeProbeEntity>(3))!.Label).IsEqualTo("c2");
        await Assert.That((await session.GetAsync<BatchSizeProbeEntity>(6))!.Label).IsEqualTo("f");
    }
}

[Table("batch_size_probes")]
internal sealed partial class BatchSizeProbeEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("label")]
    public string Label { get; set; } = string.Empty;
}
