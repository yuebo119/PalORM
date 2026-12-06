using PalORM.Sqlite;

// 旧宿主守卫测试需调用 Obsolete 的 builder 版 QueryMultipleAsync（预期 CS0618）。
#pragma warning disable CS0618

namespace PalORM.Core.Tests;

/// <summary>API-10（2026-12-05）：多结果集入口从 builder 扩展开方法迁到会话。
/// <para>覆盖：单结果集、多结果集、释放后拒绝读取；旧宿主转发保留子句守卫。</para></summary>
public sealed class QueryMultipleSessionEntryTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync($"CREATE TABLE qm_items (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO qm_items (id, label) VALUES (1, 'a'), (2, 'b')");
        return session;
    }

    [Test]
    public async Task SessionEntry_SingleResultSet_ReadsRows()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await using GridReader grid = await session.QueryMultipleAsync<QmItem>(
            $"SELECT id, label FROM qm_items WHERE id = 1");

        List<QmItem> rows = await grid.ReadAsync<QmItem>();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Label).IsEqualTo("a");
    }

    [Test]
    public async Task SessionEntry_MultipleResultSets_ReadsSequentially()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await using GridReader grid = await session.QueryMultipleAsync<QmItem>(
            $"SELECT id, label FROM qm_items ORDER BY id; SELECT id, label FROM qm_items WHERE id = 2");

        List<QmItem> all = await grid.ReadAsync<QmItem>();
        QmItem? second = await grid.ReadFirstAsync<QmItem>();

        await Assert.That(all.Count).IsEqualTo(2);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Id).IsEqualTo(2);
    }

    [Test]
    public async Task SessionEntry_AfterDispose_RejectsRead()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        GridReader grid = await session.QueryMultipleAsync<QmItem>(
            $"SELECT id, label FROM qm_items; SELECT id, label FROM qm_items");
        _ = await grid.ReadAsync<QmItem>();
        await grid.DisposeAsync();

        await Assert.That(async () => await grid.ReadAsync<QmItem>())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SessionEntry_RejectsRawSqlWithSubstantiveBuilderClauses()
    {
        // 会话入口内部经 From<T>() 构造 builder；带用户子句时内核守卫必须明确失败（ITM-332）。
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(async () => await session.From<QmItem>()
                .Where($"id > 0")
                .QueryMultipleCoreAsync($"SELECT id, label FROM qm_items"))
            .Throws<InvalidOperationException>();
    }
}

[Table("qm_items")]
internal sealed partial class QmItem
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("label")]
    public string Label { get; set; } = string.Empty;
}
