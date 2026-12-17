using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P0-2（2026-12-14）：<c>IgnoreFilters()</c> 只影响之后创建的 builder；已创建的
/// builder 保持 <c>From&lt;T&gt;()</c> 时的过滤快照。终结符执行时检测到会话过滤状态与快照
/// 不一致会显式失败（原实现静默带回软删/跨租户行）。</summary>
[NotInParallel("IgnoreFiltersSnapshot")]
internal sealed class IgnoreFiltersSnapshotTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    private static async Task SeedAsync(DataSession<SqliteProvider> db)
        => await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS snapshot_soft (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, deleted_at TEXT NULL)");

    [Test]
    public async Task IgnoreFilters_AfterBuilderCreated_TerminalThrows()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        QueryBuilder<SnapshotSoftEntity> stale = db.From<SnapshotSoftEntity>();
        db.IgnoreFilters();

        await Assert.That(async () => await stale.ToListAsync())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task IgnoreFilters_BeforeBuilderCreated_ExecutesWithoutFilters()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);
        await db.InsertAsync(new SnapshotSoftEntity { Name = "gone" });
        await db.DeleteAsync<SnapshotSoftEntity>(1L);

        List<SnapshotSoftEntity> rows = await db.IgnoreFilters()
            .From<SnapshotSoftEntity>()
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1)
            .Because("IgnoreFilters 在 From 之前调用，已软删行可见");
    }
}

[Table("snapshot_soft")]
[SoftDelete]
internal sealed partial class SnapshotSoftEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
