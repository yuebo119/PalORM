using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>T02（2026-12-12 测试盲区 2）：租户 + 软删组合守卫的三方言行为——
/// 默认查询同时按租户和 deleted_at 过滤；跨租户读/软删不命中他租户行；
/// IgnoreFilters 可见软删行与其租户标记。单个会话用 WithTenant 切换租户视图
/// （SQLite 内存库不跨连接共享，故不用双会话形态）。</summary>
public sealed class TenantSoftDeleteGuardDialectTests
{
    [Test]
    public async Task Sqlite_TenantAndSoftDeleteGuards_Compose()
    {
        await using var db = await TestDb.SqliteAsync();
        await VerifyAsync(db);
    }

    [Test]
    public async Task PostgreSql_TenantAndSoftDeleteGuards_Compose()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await VerifyAsync(db);
    }

    [Test]
    public async Task MySql_TenantAndSoftDeleteGuards_Compose()
    {
        await using var db = await TestDb.MySqlAsync();
        await VerifyAsync(db);
    }

    private static async Task VerifyAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await db.MigrateAsync();
        await db.ExecuteAsync($"DELETE FROM t02_tenant_soft_probe");

        db.WithTenant(1);
        T02TenantSoftProbe row = await db.InsertAsync(new T02TenantSoftProbe
        {
            Name = "T02", TenantId = 1
        });
        await Assert.That(await db.GetAsync<T02TenantSoftProbe>(row.Id)).IsNotNull()
            .Because("本租户可见");

        db.WithTenant(2);
        await Assert.That(await db.GetAsync<T02TenantSoftProbe>(row.Id)).IsNull()
            .Because("跨租户主键读不到");
        int foreignDelete = await db.DeleteAsync<T02TenantSoftProbe>(row.Id);
        await Assert.That(foreignDelete).IsEqualTo(0)
            .Because("跨租户软删不得命中他租户行");

        db.WithTenant(1);
        int deleted = await db.DeleteAsync<T02TenantSoftProbe>(row.Id);
        await Assert.That(deleted).IsEqualTo(1);
        await Assert.That(await db.GetAsync<T02TenantSoftProbe>(row.Id)).IsNull()
            .Because("软删行从默认查询中消失");

        T02TenantSoftProbe? raw = await db.IgnoreFilters()
            .GetAsync<T02TenantSoftProbe>(row.Id);
        await Assert.That(raw).IsNotNull();
        await Assert.That(raw!.DeletedAt).IsNotNull();
        await Assert.That(raw.TenantId).IsEqualTo(1);
    }
}

[TenantAware]
[SoftDelete]
[Table("t02_tenant_soft_probe")]
internal sealed partial class T02TenantSoftProbe
{
    [Key] public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("tenant_id")]
    public long TenantId { get; set; }

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}
