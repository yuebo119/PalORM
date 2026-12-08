using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>批量 UPSERT 的软删护栏（三方言）：BulkMergeAsync 走集合化 UPSERT，冲突更新
/// 必须与 SaveAsync 同口径，只改写未软删行。单行 UPSERT 由 SaveSoftDeleteGuardTests 锁定；
/// 本组补批量入口，重点验证 PG/SQLite 的 WHERE 与 MySQL 的逐赋值项 IF 两条方言形态。</summary>
[NotInParallel("ExtBulkTable")]
public sealed class BulkMergeSoftDeleteGuardTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_BulkMerge_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.PostgreSqlAsync());

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_BulkMerge_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.MySqlAsync());

    [Test]
    public async Task Sqlite_BulkMerge_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.SqliteAsync());

    private static async Task RunAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_merge_sd_guard");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_merge_sd_guard (id BIGINT PRIMARY KEY, label VARCHAR(64) NOT NULL, deleted_at VARCHAR(64))");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_merge_sd_guard (id, label, deleted_at) VALUES ({1L}, {"seed"}, {null})");
            int deleted = await db.DeleteAsync<MergeSdEntity>(1L);
            await Assert.That(deleted).IsEqualTo(1);

            // 默认：批量 UPSERT 的冲突更新被护栏拦，label 保持 seed 且保持软删
            await db.BulkMergeAsync([new MergeSdEntity { Id = 1, Label = "hijacked", DeletedAt = null }]);
            MergeSdEntity? guarded = await db.IgnoreFilters()
                .From<MergeSdEntity>().Where($"id = {1L}").FirstOrDefaultAsync();
            await Assert.That(guarded).IsNotNull();
            await Assert.That(guarded!.Label).IsEqualTo("seed");
            await Assert.That(guarded.DeletedAt).IsNotNull();

            // 逃生口：IgnoreFilters() 下同一批量 UPSERT 放行并显式复活
            db.IgnoreFilters();
            await db.BulkMergeAsync([new MergeSdEntity { Id = 1, Label = "repaired", DeletedAt = null }]);
            MergeSdEntity? resurrected = await db.From<MergeSdEntity>()
                .Where($"id = {1L}").FirstOrDefaultAsync();
            await Assert.That(resurrected).IsNotNull();
            await Assert.That(resurrected!.Label).IsEqualTo("repaired");
            // "显式复活"必须验证 deleted_at 被写回 null；只断 label 时"行仍软删但 label 变了"
            // 也会通过（2026-12-08 审计发现的弱断言）。
            await Assert.That(resurrected.DeletedAt).IsNull();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_merge_sd_guard");
            await db.DisposeAsync();
        }
    }
}

[Table("palorm_merge_sd_guard")]
[SoftDelete]
internal sealed partial class MergeSdEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}
