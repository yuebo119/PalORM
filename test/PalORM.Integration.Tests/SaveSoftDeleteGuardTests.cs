using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>M15 UPSERT 面（2026-12-04）：SaveAsync 对 [SoftDelete] 实体的冲突更新护栏。
/// <para><b>契约</b>：非默认键走 UPSERT，冲突更新在 PG/SQLite 追加
/// <c>WHERE deleted_at IS NULL</c>、MySQL 逐赋值项包 <c>IF(deleted_at IS NULL, …)</c>——
/// 已软删行不被写活；<c>IgnoreFilters()</c> 下放行（显式复活/修复能力保留）。</para>
/// <para><b>本组用例锁定</b>：三方言默认拦截 + 显式放行两态。MySQL 分支重点验证 IF 包装
/// （ODKU 无 WHERE 的等价形态）。</para>
/// <para><b>串行槽</b>：与全库真库测试共享 "ExtBulkTable" 槽（建表竞态）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class SaveSoftDeleteGuardTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_SaveAsync_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.PostgreSqlAsync());

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_SaveAsync_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.MySqlAsync());

    [Test]
    public async Task Sqlite_SaveAsync_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.SqliteAsync());

    private static async Task RunAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_save_sd_guard");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_save_sd_guard (id BIGINT PRIMARY KEY, label VARCHAR(64) NOT NULL, deleted_at VARCHAR(64))");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_save_sd_guard (id, label, deleted_at) VALUES ({1L}, {"seed"}, {null})");
            int deleted = await db.DeleteAsync<SaveSdEntity>(1L);
            await Assert.That(deleted).IsEqualTo(1);

            // 默认：UPSERT 冲突更新被护栏拦，label 保持 seed
            await db.SaveAsync(new SaveSdEntity { Id = 1, Label = "hijacked", DeletedAt = null });
            SaveSdEntity? guarded = await db.IgnoreFilters()
                .From<SaveSdEntity>().Where($"id = {1L}").FirstOrDefaultAsync();
            await Assert.That(guarded).IsNotNull();
            await Assert.That(guarded!.Label).IsEqualTo("seed");
            await Assert.That(guarded.DeletedAt).IsNotNull();

            // 逃生口：IgnoreFilters() 下同一 UPSERT 放行
            db.IgnoreFilters();
            await db.SaveAsync(new SaveSdEntity { Id = 1, Label = "repaired", DeletedAt = null });
            SaveSdEntity? resurrected = await db.From<SaveSdEntity>()
                .Where($"id = {1L}").FirstOrDefaultAsync();
            await Assert.That(resurrected).IsNotNull();
            await Assert.That(resurrected!.Label).IsEqualTo("repaired");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_save_sd_guard");
            await db.DisposeAsync();
        }
    }
}

[Table("palorm_save_sd_guard")]
[SoftDelete]
internal sealed partial class SaveSdEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}
