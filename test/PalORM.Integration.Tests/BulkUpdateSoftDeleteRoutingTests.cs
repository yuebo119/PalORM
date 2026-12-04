using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>B7（2026-10-12 审读重开）+ M15 批量面（2026-12-04）：BulkUpdateAsync 软删实体的
/// 自动路由放开与更新护栏。
/// <para><b>路由放开的依据（B7，未变）</b>：逐条与单语句批量对软删实体的 SET 列集同源
/// （生成器 UpdateColumns），路由切换纯属性能改善（软删实体不再被强制 N 次往返）。</para>
/// <para><b>契约演进（M15 批量面）</b>：2026-12-03 起单行 <c>UpdateAsync</c>/<c>UpdateColumnsAsync</c>
/// 默认追加 <c>deleted_at IS NULL</c>；本版把同一护栏接入批量族（单语句与逐条池化），
/// 消除「单行拦、批量放」的契约分叉。显式更新/复活软删行须走逃生口
/// （<c>IgnoreFilters()</c> 或 <c>DbOptions.IgnoreSoftDeleteOnUpdate = true</c>）——
/// B7 原本依赖调用方"携带自身 deleted_at"的文档约定，该约定对默认 null 的实体不构成强制，
/// 静默复活风险由护栏兜底。</para>
/// <para><b>本组用例锁定</b>：默认为护栏形态（软删行 0 行、值不变）；逃生口下三行全更新
/// （B7 能力保留）；活跃行更新后默认过滤仍可见。</para>
/// <para><b>串行槽</b>：与全库真库测试共享 "ExtBulkTable" 槽（建表竞态，同
/// BulkUpdateTenantRoutingTests 的登记理由）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class BulkUpdateSoftDeleteRoutingTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_BulkUpdate_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.PostgreSqlAsync());

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_BulkUpdate_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.MySqlAsync());

    [Test]
    public async Task Sqlite_BulkUpdate_SoftDeletedRow_GuardedByDefault()
        => await RunAsync(await TestDb.SqliteAsync());

    /// <summary>三行：两行活跃、一行已软删（deleted_at 已置值）。默认会话 BulkUpdate 全部三行：
    /// 断言受影响行数恰为 2（软删行被 <c>deleted_at IS NULL</c> 排除）、软删行 label 与
    /// deleted_at 均不变、活跃行经默认过滤查询仍可见；随后 IgnoreFilters() 重放同一批，
    /// 断言三行全更新（显式逃生口保留 B7 的复活能力）。</summary>
    private static async Task RunAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_bulk_sd_upd");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_bulk_sd_upd (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL, deleted_at VARCHAR(64))");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_bulk_sd_upd (id, label, deleted_at) VALUES ({1L}, {"one-seed"}, {null})");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_bulk_sd_upd (id, label, deleted_at) VALUES ({2L}, {"two-seed"}, {null})");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_bulk_sd_upd (id, label, deleted_at) VALUES ({3L}, {"three-seed"}, {"2026-10-12T00:00:00Z"})");

            // 实体按真实契约携带自身 deleted_at（两路径的 SET 都从实体绑定该列——
            // SQLite 恒逐条与 PG/MySQL 批量对此逐位等价，本组三方言实测一致）：
            // 活跃行 null、软删行保留原值
            var rows = new List<SoftDelUpdEntity>
            {
                new() { Id = 1, Label = "one-upd", DeletedAt = null },
                new() { Id = 2, Label = "two-upd", DeletedAt = null },
                new() { Id = 3, Label = "three-upd", DeletedAt = "2026-10-12T00:00:00Z" },
            };
            long affected = await db.BulkUpdateAsync(rows);
            await Assert.That(affected).IsEqualTo(2L);

            // 活跃行更新后经默认过滤（排除软删）仍可见——必须在 IgnoreFilters() 之前断言：
            // 该方法就地改写会话过滤状态（ITM-568 门禁内），之后的查询恒跨过滤
            List<SoftDelUpdEntity> visible = await db.From<SoftDelUpdEntity>().ToListAsync();
            await Assert.That(visible.Count).IsEqualTo(2);

            // 软删行被护栏排除：label 与 deleted_at 均保持种子值（跨过滤直查）
            db.IgnoreFilters();
            SoftDelUpdEntity? guarded = await db.From<SoftDelUpdEntity>()
                .Where($"id = {3L}").FirstOrDefaultAsync();
            await Assert.That(guarded!.Label).IsEqualTo("three-seed");
            await Assert.That(guarded.DeletedAt).IsEqualTo("2026-10-12T00:00:00Z");

            // 逃生口：IgnoreFilters() 下重放同一批，三行全更新（B7 的显式复活能力保留）
            long unguarded = await db.BulkUpdateAsync(rows);
            await Assert.That(unguarded).IsEqualTo(3L);
            SoftDelUpdEntity? resurrected = await db.From<SoftDelUpdEntity>()
                .Where($"id = {3L}").FirstOrDefaultAsync();
            await Assert.That(resurrected!.Label).IsEqualTo("three-upd");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_bulk_sd_upd");
            await db.DisposeAsync();
        }
    }
}

[Table("palorm_bulk_sd_upd")]
[SoftDelete]
internal sealed partial class SoftDelUpdEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}
