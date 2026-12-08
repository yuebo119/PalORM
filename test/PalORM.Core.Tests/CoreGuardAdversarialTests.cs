using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>护栏组合对抗：软删更新护栏在批量 UPSERT、集合更新与 fluent UPDATE 三条路径上是否
/// 与单行更新同口径；IgnoreFilters 是否仍是唯一显式逃生口。</summary>
public sealed class CoreGuardAdversarialTests
{
    [Test]
    public async Task BulkUpdateSetBased_SoftDeletedRow_IsGuarded()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        long affected = await session.BulkUpdateSetBasedAsync(
            [new AdvGuardRow { Id = 1L, Name = "hijacked" }]);

        await Assert.That(affected).IsEqualTo(0);
        await AssertRowUnchangedAsync(session);
    }

    [Test]
    public async Task BulkMerge_SoftDeletedRow_IsGuarded()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        await session.BulkMergeAsync([new AdvGuardRow { Id = 1L, Name = "hijacked" }]);

        await AssertRowUnchangedAsync(session);
    }

    [Test]
    public async Task FluentUpdate_SoftDeletedRow_IsGuarded()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        int affected = await session.From<AdvGuardRow>()
            .Set(static row => row.Name, "hijacked")
            .Where($"Id = {1L}")
            .ExecuteUpdateAsync();

        await Assert.That(affected).IsEqualTo(0);
        await AssertRowUnchangedAsync(session);
    }

    [Test]
    public async Task FluentDelete_AlreadyDeletedRow_IsIdempotent()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        int affected = await session.From<AdvGuardRow>()
            .Where($"Id = {1L}")
            .ExecuteDeleteAsync();

        await Assert.That(affected).IsEqualTo(0);
        await AssertRowUnchangedAsync(session);
    }

    [Test]
    public async Task IgnoreFilters_AllowsExplicitRevival_ForBulkSetBased()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedSoftDeletedRowAsync(session);

        long affected = await session.IgnoreFilters().BulkUpdateSetBasedAsync(
            [new AdvGuardRow { Id = 1L, Name = "repaired" }]);

        await Assert.That(affected).IsEqualTo(1);
        AdvGuardRow? stored = await session.IgnoreFilters().GetAsync<AdvGuardRow>(1L);
        await Assert.That(stored!.Name).IsEqualTo("repaired");
        // 逃生口保留"显式复活"能力：全实体更新把 deleted_at 写回 null（B7 既有契约）。
        await Assert.That(stored.DeletedAt).IsNull();
    }

    private static async Task AssertRowUnchangedAsync(DataSession<SqliteProvider> session)
    {
        AdvGuardRow? stored = await session.IgnoreFilters().GetAsync<AdvGuardRow>(1L);
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!.Name).IsEqualTo("before");
        await Assert.That(stored.DeletedAt).IsNotNull();
    }

    private static async Task SeedSoftDeletedRowAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync(
            $"CREATE TABLE adv_guard_rows (Id INTEGER PRIMARY KEY, name TEXT NOT NULL, deleted_at TEXT NULL)");
        await session.InsertAsync(new AdvGuardRow { Id = 1L, Name = "before" });
        int deleted = await session.DeleteAsync<AdvGuardRow>(1L);
        if (deleted != 1)
            throw new InvalidOperationException($"seed soft delete affected {deleted} rows, expected 1");
    }

    private static Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });
}

[SoftDelete]
[Table("adv_guard_rows")]
public sealed class AdvGuardRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("deleted_at")] public DateTime? DeletedAt { get; set; }
}
