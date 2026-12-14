using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>J04（2026-12-12 全量重读审计）：JOIN 与默认过滤组合的行为防线。
/// <para><b>契约（I5）</b>：实体入口自动附加软删与租户条件——JOIN 下的每个参与实体同样生效。
/// 修复前四类偏差：主实体默认过滤不带表限定导致两个带过滤实体 JOIN 报 ambiguous column；
/// 被连接的软删实体已删行经 JOIN 可见；被连接的租户实体跨租户行可见；RIGHT JOIN 无法在
/// ON 中过滤保留侧。</para>
/// <para><b>本组用例在基线提交上运行失败</b>（歧义异常 / 泄漏行 / 不抛异常），修复后全绿。</para></summary>
public sealed class JoinDefaultFilterBehaviorTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    private static async Task SeedAsync(DataSession<SqliteProvider> db)
    {
        // 手写 DDL（DefaultFilterBehaviorTests 先例）：MigrateAsync 无参版遍历注册表全部实体
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS jdf_soft_a (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, deleted_at TEXT NULL)");
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS jdf_soft_b (Id INTEGER PRIMARY KEY AUTOINCREMENT, AId INTEGER NOT NULL, name TEXT NOT NULL, deleted_at TEXT NULL)");
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS jdf_plain_c (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS jdf_tenant_b (Id INTEGER PRIMARY KEY AUTOINCREMENT, CId INTEGER NOT NULL, name TEXT NOT NULL, tenant_id TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS jdf_tenant_d (Id INTEGER PRIMARY KEY AUTOINCREMENT, BId INTEGER NOT NULL, name TEXT NOT NULL, tenant_id TEXT NOT NULL)");

        await db.InsertAsync(new JdfSoftA { Name = "a-keep" });
        await db.InsertAsync(new JdfSoftB { AId = 1, Name = "b-live" });
        await db.InsertAsync(new JdfSoftB { AId = 2, Name = "b-deleted", DeletedAt = DateTime.UtcNow });
        await db.InsertAsync(new JdfPlainC { Name = "c1" });
        await db.InsertAsync(new JdfPlainC { Name = "c2" });
        await db.InsertAsync(new JdfTenantB { CId = 1, Name = "tb-tenant2", TenantId = "b" });
        await db.InsertAsync(new JdfTenantB { CId = 2, Name = "tb-tenant1", TenantId = "a" });
        await db.InsertAsync(new JdfTenantD { BId = 1, Name = "td-tenant2", TenantId = "b" });
        await db.InsertAsync(new JdfTenantD { BId = 2, Name = "td-tenant1", TenantId = "a" });
    }

    /// <summary>J01 文本契约：单表形态的默认过滤不带表限定（与旧共享节点逐字一致），
    /// 且租户参数仍占 @__tenant0 编号 0——用户条件从 @p1 起排，SQL 快照不变。</summary>
    [Test]
    public async Task SingleTable_DefaultFilterSqlText_Unchanged()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);
        db.WithTenant("a");

        string softSql = db.From<JdfSoftA>().AsDryRun().Sql;
        await Assert.That(softSql).Contains("WHERE \"deleted_at\" IS NULL");
        await Assert.That(softSql).DoesNotContain("\"jdf_soft_a\".\"deleted_at\" IS NULL");

        string tenantSql = db.From<JdfTenantB>().AsDryRun().Sql;
        await Assert.That(tenantSql).Contains("WHERE \"tenant_id\" = @__tenant0");

        string userSql = db.From<JdfTenantB>()
            .Where($"name = {"tb-tenant1"}")
            .AsDryRun().Sql;
        // 手写 Where 片段原样保留（无引用符），锁定参数编号：租户占 @__tenant0，用户条件 @p1
        await Assert.That(userSql).Contains("name = @p1");
    }

    /// <summary>Q3：主实体的软删默认过滤不带表限定——两个带过滤实体 JOIN 报
    /// <c>ambiguous column name: deleted_at</c>。修复后按主表名限定，结果 1 行。</summary>
    [Test]
    public async Task TwoSoftDeleteEntities_InnerJoin_DoesNotProduceAmbiguousColumn()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        var rows = await db.From<JdfSoftA>()
            .InnerJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_soft_a.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("a-keep");
    }

    /// <summary>J1：被连接的软删实体不应用软删过滤——已删行经 JOIN 可见。修复后只剩 live 行。</summary>
    [Test]
    public async Task JoinedSoftDeletedEntity_ExcludesDeletedRows()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        var rows = await db.From<JdfPlainC>()
            .InnerJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_plain_c.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("c1");
    }

    /// <summary>J2：被连接的租户实体不应用租户过滤——会话租户 a 经 JOIN 查到租户 b 的行。
    /// 修复后只返回租户 a 对应行。</summary>
    [Test]
    public async Task JoinedTenantEntity_DoesNotLeakOtherTenantRows()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);
        db.WithTenant("a");

        var rows = await db.From<JdfPlainC>()
            .InnerJoin<JdfTenantB>($"jdf_tenant_b.CId = jdf_plain_c.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("c2");
    }

    /// <summary>Q3 的租户形态：两个租户实体 JOIN 时主实体的 tenant_id 条件同样歧义；
    /// 修复后按主表限定且只返回本租户行。</summary>
    [Test]
    public async Task TwoTenantEntities_InnerJoin_NoAmbiguity_AndTenantIsolated()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);
        db.WithTenant("a");

        var rows = await db.From<JdfTenantB>()
            .InnerJoin<JdfTenantD>($"jdf_tenant_d.BId = jdf_tenant_b.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("tb-tenant1");
    }

    /// <summary>决策 10：LEFT JOIN 的过滤放 ON，保留侧左行不被过滤掉。
    /// 修复前无过滤同样 2 行；本用例锁定修复不引入内连接退化。</summary>
    [Test]
    public async Task LeftJoin_KeepsLeftRowsWhenJoinedFilterApplied()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        var rows = await db.From<JdfPlainC>()
            .LeftJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_plain_c.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows[0].Name).IsEqualTo("c1");
        await Assert.That(rows[1].Name).IsEqualTo("c2");
    }

    /// <summary>J02 验收：IgnoreFilters 对所有参与实体生效——被连接的已删行重新可见。</summary>
    [Test]
    public async Task IgnoreFilters_DisablesFiltersOnJoinedEntities()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);
        db.IgnoreFilters();

        var rows = await db.From<JdfPlainC>()
            .InnerJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_plain_c.Id")
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(2);
    }

    /// <summary>决策 10：RIGHT JOIN 的保留侧相反，ON 无法过滤保留行——任一侧有默认过滤
    /// 必须显式拒绝（基线不抛，属红用例）。</summary>
    [Test]
    public async Task RightJoin_WithDefaultFilterOnPrimarySide_Throws()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await db.From<JdfSoftA>()
                .RightJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_soft_a.Id")
                .ToListAsync();
        });
    }

    /// <summary>决策 10：被连接实体任一侧有默认过滤即拒绝（本用例触发 JOIN 侧）。</summary>
    [Test]
    public async Task RightJoin_WithDefaultFilterOnJoinedSide_Throws()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await db.From<JdfPlainC>()
                .RightJoin<JdfSoftB>($"jdf_soft_b.AId = jdf_plain_c.Id")
                .ToListAsync();
        });
    }

    /// <summary>J3：导航 JOIN 走同一路径——被连接的软删实体同样过滤。</summary>
    [Test]
    public async Task JoinRelated_AppliesJoinedEntityFilters()
    {
        await using DataSession<SqliteProvider> db = await CreateSessionAsync();
        await SeedAsync(db);

        var rows = await db.From<JdfPlainC>()
            .JoinRelated<JdfSoftB>(static c => c.Id, static b => b.AId)
            .OrderBy(static x => x.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("c1");
    }
}

[SoftDelete]
[Table("jdf_soft_a")]
internal sealed partial class JdfSoftA
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}

[SoftDelete]
[Table("jdf_soft_b")]
internal sealed partial class JdfSoftB
{
    [Key]
    public long Id { get; set; }
    [Column("AId")]
    public long AId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}

[Table("jdf_plain_c")]
internal sealed partial class JdfPlainC
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}

[TenantAware]
[Table("jdf_tenant_b")]
internal sealed partial class JdfTenantB
{
    [Key]
    public long Id { get; set; }
    [Column("CId")]
    public long CId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("tenant_id")]
    public string TenantId { get; set; } = "";
}

[TenantAware]
[Table("jdf_tenant_d")]
internal sealed partial class JdfTenantD
{
    [Key]
    public long Id { get; set; }
    [Column("BId")]
    public long BId { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("tenant_id")]
    public string TenantId { get; set; } = "";
}
