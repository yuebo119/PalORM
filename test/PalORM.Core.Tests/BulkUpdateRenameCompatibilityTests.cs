using System.Reflection;
using PalORM.Sqlite;

// 旧名转发测试需调用 Obsolete 的 BulkUpdateBatchAsync（预期 CS0618）。
#pragma warning disable CS0618

namespace PalORM.Core.Tests;

/// <summary>API-11（2026-12-05）：BulkUpdateBatchAsync → BulkUpdateSetBasedAsync 改名兼容层。
/// 旧名转发到新名（同一实现），返回行数与数据结果一致。</summary>
public sealed class BulkUpdateRenameCompatibilityTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync(
            $"CREATE TABLE bulk_rename_items (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await session.InsertAsync(new BulkRenameItem { Id = 1, Label = "a" });
        await session.InsertAsync(new BulkRenameItem { Id = 2, Label = "b" });
        return session;
    }

    [Test]
    public async Task LegacyName_ForwardsToSetBased_WithSameResult()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        long legacyRows = await session.BulkUpdateBatchAsync(
            [new BulkRenameItem { Id = 1, Label = "a1" }, new BulkRenameItem { Id = 2, Label = "b1" }]);
        long newRows = await session.BulkUpdateSetBasedAsync(
            [new BulkRenameItem { Id = 1, Label = "a2" }, new BulkRenameItem { Id = 2, Label = "b2" }]);

        await Assert.That(legacyRows).IsEqualTo(2);
        await Assert.That(newRows).IsEqualTo(2);
        BulkRenameItem? row = await session.GetAsync<BulkRenameItem>(1);
        await Assert.That(row!.Label).IsEqualTo("a2");
    }

    [Test]
    public async Task LegacyName_CarriesObsoleteWarning()
    {
        System.Reflection.MethodInfo method = typeof(DataSession<SqliteProvider>).GetMethods()
            .First(m => m.Name == "BulkUpdateBatchAsync");
        ObsoleteAttribute? obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
        await Assert.That(obsolete).IsNotNull();
        await Assert.That(obsolete!.IsError).IsFalse();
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
