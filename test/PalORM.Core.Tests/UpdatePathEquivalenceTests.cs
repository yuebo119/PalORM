using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>§5.4 第 2 条第三组（2026-12-05）：<c>UpdateColumnsAsync</c> 与
/// <c>Set(...).ExecuteUpdateAsync()</c> 的等价子集。
/// <para>等价面：同一行、同一新值时两条路径都返回受影响行数 1 且落库值一致。
/// 差异面（按主键定位 vs 动态 WHERE、并发令牌自增）不在本测试断言内，见 API 参考选择矩阵。</para></summary>
public sealed class UpdatePathEquivalenceTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync(
            $"CREATE TABLE bulk_rename_items (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO bulk_rename_items (id, label) VALUES (1, 'a'), (2, 'a')");
        return session;
    }

    [Test]
    public async Task UpdateColumns_And_SetExecuteUpdate_ProduceSameResult()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        int viaColumns = await session.UpdateColumnsAsync(
            new BulkRenameItem { Id = 1, Label = "x" }, [static e => e.Label]);
        int viaBuilder = await session.From<BulkRenameItem>()
            .Set(static e => e.Label, "x")
            .Where($"id = {2L}")
            .ExecuteUpdateAsync();

        await Assert.That(viaColumns).IsEqualTo(1);
        await Assert.That(viaBuilder).IsEqualTo(1);
        await Assert.That((await session.GetAsync<BulkRenameItem>(1))!.Label).IsEqualTo("x");
        await Assert.That((await session.GetAsync<BulkRenameItem>(2))!.Label).IsEqualTo("x");
    }
}

[Table("bulk_rename_items")]
internal sealed partial class BulkRenameItem
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("label")]
    public string Label { get; set; } = string.Empty;
}
