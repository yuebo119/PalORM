using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>J04（2026-12-12 全量重读审计）：JOIN 默认过滤的三方言真库矩阵。
/// <para><b>契约（I5）</b>：实体入口自动附加软删与租户条件——JOIN 下每个参与实体同样生效。
/// 主实体条件按主表名限定（两个带过滤实体 JOIN 不报 ambiguous column），被连接实体的条件
/// 注入 ON（LEFT JOIN 保留左行），RIGHT JOIN 任一侧有过滤时显式拒绝。</para>
/// <para><b>串行槽</b>：与全库真库测试共享 "ExtBulkTable" 槽（MigrateAsync 建全局注册表集，
/// 独立槽名会让本组与其它测试并行、触发 check-then-act 的建表竞态）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class JoinDefaultFilterDialectTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_JoinDefaultFilters_AppliedToAllJoinSides()
        => await RunAsync(await TestDb.PostgreSqlAsync());

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_JoinDefaultFilters_AppliedToAllJoinSides()
        => await RunAsync(await TestDb.MySqlAsync());

    [Test]
    public async Task Sqlite_JoinDefaultFilters_AppliedToAllJoinSides()
        => await RunAsync(await TestDb.SqliteAsync());

    private static async Task RunAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        try
        {
            await DropTablesAsync(db);
            await db.ExecuteAsync(
                $"CREATE TABLE jdfi_soft_a (id INT PRIMARY KEY, name VARCHAR(32) NOT NULL, deleted_at TIMESTAMP NULL)");
            await db.ExecuteAsync(
                $"CREATE TABLE jdfi_soft_b (id INT PRIMARY KEY, a_id INT NOT NULL, name VARCHAR(32) NOT NULL, deleted_at TIMESTAMP NULL)");
            await db.ExecuteAsync(
                $"CREATE TABLE jdfi_plain_c (id INT PRIMARY KEY, name VARCHAR(32) NOT NULL)");
            await db.ExecuteAsync(
                $"CREATE TABLE jdfi_tenant_b (id INT PRIMARY KEY, c_id INT NOT NULL, name VARCHAR(32) NOT NULL, tenant_id VARCHAR(16) NOT NULL)");
            await db.ExecuteAsync(
                $"CREATE TABLE jdfi_tenant_d (id INT PRIMARY KEY, b_id INT NOT NULL, name VARCHAR(32) NOT NULL, tenant_id VARCHAR(16) NOT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_soft_a (id, name, deleted_at) VALUES ({1}, {"a-keep"}, NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_soft_b (id, a_id, name, deleted_at) VALUES ({1}, {1}, {"b-live"}, NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_soft_b (id, a_id, name, deleted_at) VALUES ({2}, {2}, {"b-deleted"}, CURRENT_TIMESTAMP)");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_plain_c (id, name) VALUES ({1}, {"c1"})");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_plain_c (id, name) VALUES ({2}, {"c2"})");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_tenant_b (id, c_id, name, tenant_id) VALUES ({1}, {1}, {"tb-tenant2"}, {"b"})");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_tenant_b (id, c_id, name, tenant_id) VALUES ({2}, {2}, {"tb-tenant1"}, {"a"})");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_tenant_d (id, b_id, name, tenant_id) VALUES ({1}, {1}, {"td-tenant2"}, {"b"})");
            await db.ExecuteAsync(
                $"INSERT INTO jdfi_tenant_d (id, b_id, name, tenant_id) VALUES ({2}, {2}, {"td-tenant1"}, {"a"})");

            // Q3：两个带过滤实体 JOIN——主实体条件按主表限定，不报 ambiguous column
            List<JdfiSoftA> softRows = await db.From<JdfiSoftA>()
                .InnerJoin<JdfiSoftB>($"jdfi_soft_b.a_id = jdfi_soft_a.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(softRows.Count).IsEqualTo(1);
            await Assert.That(softRows[0].Name).IsEqualTo("a-keep");

            // J1：被连接软删实体的已删行经 JOIN 不可见
            List<JdfiPlainC> joinedSoft = await db.From<JdfiPlainC>()
                .InnerJoin<JdfiSoftB>($"jdfi_soft_b.a_id = jdfi_plain_c.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(joinedSoft.Count).IsEqualTo(1);
            await Assert.That(joinedSoft[0].Name).IsEqualTo("c1");

            // 决策 10：LEFT JOIN 的过滤在 ON，保留侧左行不丢
            List<JdfiPlainC> leftRows = await db.From<JdfiPlainC>()
                .LeftJoin<JdfiSoftB>($"jdfi_soft_b.a_id = jdfi_plain_c.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(leftRows.Count).IsEqualTo(2);

            // J3：导航 JOIN 走同一过滤路径
            List<JdfiPlainC> relatedRows = await db.From<JdfiPlainC>()
                .JoinRelated<JdfiSoftB>(static c => c.Id, static b => b.AId)
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(relatedRows.Count).IsEqualTo(1);
            await Assert.That(relatedRows[0].Name).IsEqualTo("c1");

            // J2：被连接租户实体不泄漏跨租户行
            db.WithTenant("a");
            List<JdfiPlainC> joinedTenant = await db.From<JdfiPlainC>()
                .InnerJoin<JdfiTenantB>($"jdfi_tenant_b.c_id = jdfi_plain_c.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(joinedTenant.Count).IsEqualTo(1);
            await Assert.That(joinedTenant[0].Name).IsEqualTo("c2");

            // Q3 租户形态：两个租户实体 JOIN 不歧义且只返回本租户
            List<JdfiTenantB> tenantRows = await db.From<JdfiTenantB>()
                .InnerJoin<JdfiTenantD>($"jdfi_tenant_d.b_id = jdfi_tenant_b.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(tenantRows.Count).IsEqualTo(1);
            await Assert.That(tenantRows[0].Name).IsEqualTo("tb-tenant1");

            // 决策 10：RIGHT JOIN 任一侧有默认过滤 → 显式拒绝
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
            {
                await db.From<JdfiPlainC>()
                    .RightJoin<JdfiSoftB>($"jdfi_soft_b.a_id = jdfi_plain_c.id")
                    .ToListAsync();
            });

            // J02：IgnoreFilters 对全部参与实体生效——被连接已删行重新可见
            db.IgnoreFilters();
            List<JdfiPlainC> unfiltered = await db.From<JdfiPlainC>()
                .InnerJoin<JdfiSoftB>($"jdfi_soft_b.a_id = jdfi_plain_c.id")
                .OrderBy(static x => x.Id)
                .ToListAsync();
            await Assert.That(unfiltered.Count).IsEqualTo(2);
        }
        finally
        {
            await DropTablesAsync(db);
            await db.DisposeAsync();
        }
    }

    private static async Task DropTablesAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS jdfi_tenant_d");
        await db.ExecuteAsync($"DROP TABLE IF EXISTS jdfi_tenant_b");
        await db.ExecuteAsync($"DROP TABLE IF EXISTS jdfi_plain_c");
        await db.ExecuteAsync($"DROP TABLE IF EXISTS jdfi_soft_b");
        await db.ExecuteAsync($"DROP TABLE IF EXISTS jdfi_soft_a");
    }
}

[SoftDelete]
[Table("jdfi_soft_a")]
internal sealed partial class JdfiSoftA
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}

[SoftDelete]
[Table("jdfi_soft_b")]
internal sealed partial class JdfiSoftB
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("a_id")]
    public long AId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}

[Table("jdfi_plain_c")]
internal sealed partial class JdfiPlainC
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}

[TenantAware]
[Table("jdfi_tenant_b")]
internal sealed partial class JdfiTenantB
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("c_id")]
    public long CId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("tenant_id")]
    public string TenantId { get; set; } = "";
}

[TenantAware]
[Table("jdfi_tenant_d")]
internal sealed partial class JdfiTenantD
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("b_id")]
    public long BId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("tenant_id")]
    public string TenantId { get; set; } = "";
}
