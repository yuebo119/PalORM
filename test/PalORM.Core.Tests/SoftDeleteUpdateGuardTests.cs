using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>
/// M15 锁定测试（2026-12-03）：普通 UPDATE 的软删护栏与显式逃生口。
/// <para><b>契约</b>：<c>[SoftDelete]</c> 实体的 <c>UpdateAsync</c>/<c>UpdateColumnsAsync</c>
/// 默认在 WHERE 追加 <c>deleted_at IS NULL</c>——已软删行命中 0 行，数据不得被写活；
/// 命中 0 行按现有更新结果语义返回（无并发令牌返回 0）。
/// <c>DbOptions.IgnoreSoftDeleteOnUpdate = true</c> 是显式逃生口（离线数据修复场景），
/// 开启后可更新已软删行。</para>
/// <para>护栏位参与 UPDATE SQL 形状缓存键：本测试同时覆盖"默认 / 逃生口"两种会话在同一进程内
/// 交替执行（静态 SQL 槽不会把一种形状的 SQL 复用给另一种会话）。</para>
/// </summary>
[NotInParallel("SoftDeleteUpdateGuard")]
internal sealed class SoftDeleteUpdateGuardTests
{
    [Test]
    public async Task UpdateAsync_SoftDeletedRow_ReturnsZeroAndDataUnchanged()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        // 普通更新：WHERE 追加 deleted_at IS NULL → 0 行，软删行不被写活
        int affected = await session.UpdateAsync(new SoftGuardRow { Id = 1L, Name = "hijacked" });
        await Assert.That(affected).IsEqualTo(0);

        SoftGuardRow? stored = await session.IgnoreFilters().GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("before");
        await Assert.That(stored.DeletedAt).IsNotNull();
    }

    [Test]
    public async Task UpdateColumnsAsync_SoftDeletedRow_ReturnsZeroAndDataUnchanged()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        int affected = await session.UpdateColumnsAsync(
            new SoftGuardRow { Id = 1L, Name = "hijacked" },
            [static row => row.Name]);
        await Assert.That(affected).IsEqualTo(0);

        SoftGuardRow? stored = await session.IgnoreFilters().GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("before");
    }

    [Test]
    public async Task IgnoreSoftDeleteOnUpdate_True_AllowsUpdatingSoftDeletedRow()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(
            ignoreSoftDeleteOnUpdate: true);
        await SeedSoftDeletedRowAsync(session);

        int affected = await session.UpdateAsync(new SoftGuardRow { Id = 1L, Name = "repaired" });
        await Assert.That(affected).IsEqualTo(1);

        int columnsAffected = await session.UpdateColumnsAsync(
            new SoftGuardRow { Id = 1L, Name = "repaired-again" },
            [static row => row.Name]);
        await Assert.That(columnsAffected).IsEqualTo(1);

        SoftGuardRow? stored = await session.IgnoreFilters().GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("repaired-again");
    }

    [Test]
    public async Task BulkUpdateAsync_SoftDeletedRow_GuardedByDefault()
    {
        // M15 批量面（2026-12-04）：BulkUpdate 与单行 Update 同契约——软删行被
        // deleted_at IS NULL 排除，活跃行照常更新。
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);
        await session.InsertAsync(new SoftGuardRow { Id = 2L, Name = "active" });

        long affected = await session.BulkUpdateAsync(new List<SoftGuardRow>
        {
            new() { Id = 1L, Name = "hijacked" },
            new() { Id = 2L, Name = "active-upd" },
        });
        await Assert.That(affected).IsEqualTo(1L);

        SoftGuardRow? deleted = await session.IgnoreFilters().GetAsync<SoftGuardRow>(1L);
        await Assert.That(deleted).IsNotNull();
        await Assert.That(deleted!.Name).IsEqualTo("before");
        await Assert.That(deleted.DeletedAt).IsNotNull();
    }

    [Test]
    public async Task BulkUpdateAsync_IgnoreFilters_AllowsUpdatingSoftDeletedRow()
    {
        // 逃生口：IgnoreFilters() 下批量族放行软删行（B7 的显式复活能力保留）
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);
        session.IgnoreFilters();

        long affected = await session.BulkUpdateAsync(new List<SoftGuardRow>
        {
            new() { Id = 1L, Name = "repaired" },
        });
        await Assert.That(affected).IsEqualTo(1L);

        SoftGuardRow? stored = await session.GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("repaired");
    }

    [Test]
    public async Task SaveAsync_SoftDeletedRow_GuardedByDefault()
    {
        // M15 UPSERT 面（2026-12-04）：非默认键走 ON CONFLICT DO UPDATE，冲突更新的
        // WHERE deleted_at IS NULL 使软删行不被改写；返回回显实体（PG/SQLite 语义）。
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        await session.SaveAsync(new SoftGuardRow { Id = 1L, Name = "hijacked" });

        SoftGuardRow? stored = await session.IgnoreFilters().GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("before");
        await Assert.That(stored.DeletedAt).IsNotNull();
    }

    [Test]
    public async Task SaveAsync_IgnoreFilters_AllowsUpdatingSoftDeletedRow()
    {
        // 逃生口：IgnoreFilters() 下 UPSERT 放行软删行（B7 的显式复活能力在 UPSERT 面同样保留）
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);
        session.IgnoreFilters();

        await session.SaveAsync(new SoftGuardRow { Id = 1L, Name = "repaired" });

        SoftGuardRow? stored = await session.GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("repaired");
    }

    [Test]
    public async Task UpdateAsync_NonDeletedRow_StillUpdatesWithGuardEnabled()
    {
        // 护栏只排除已软删行——deleted_at IS NULL 的普通行照常更新
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync(
            $"CREATE TABLE soft_guard_rows (Id INTEGER PRIMARY KEY, name TEXT NOT NULL, deleted_at TEXT NULL)");
        await session.InsertAsync(new SoftGuardRow { Id = 1L, Name = "before" });

        int affected = await session.UpdateAsync(new SoftGuardRow { Id = 1L, Name = "after" });
        await Assert.That(affected).IsEqualTo(1);

        SoftGuardRow? stored = await session.GetAsync<SoftGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("after");
    }

    private static async Task SeedSoftDeletedRowAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync(
            $"CREATE TABLE soft_guard_rows (Id INTEGER PRIMARY KEY, name TEXT NOT NULL, deleted_at TEXT NULL)");
        await session.InsertAsync(new SoftGuardRow { Id = 1L, Name = "before" });
        // 走真实软删路径（UPDATE ... SET deleted_at = CURRENT_TIMESTAMP），不是手工造 deleted_at 值
        int deleted = await session.DeleteAsync<SoftGuardRow>(1L);
        if (deleted != 1)
            throw new InvalidOperationException($"seed soft delete affected {deleted} rows, expected 1");
    }

    private static Task<DataSession<SqliteProvider>> CreateSessionAsync(
        bool ignoreSoftDeleteOnUpdate = false)
        => DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
            IgnoreSoftDeleteOnUpdate = ignoreSoftDeleteOnUpdate,
        });
}

#region Test Entities
[SoftDelete]
[Table("soft_guard_rows")]
internal sealed partial class SoftGuardRow
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
#endregion
