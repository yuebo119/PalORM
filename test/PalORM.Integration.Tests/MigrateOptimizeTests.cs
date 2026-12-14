using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>MigrateAsync 收尾的计划器统计刷新（2026-09-26，step5 §九/§九-E）：
/// <para>① SQLite：索引 DDL 后跑 <c>PRAGMA optimize</c>（SQLite 官方对 schema 变更的建议；
/// 引擎无 STAT4，sqlite_stat1 是计划器唯一统计来源）。实效断言：表有数据 + 索引 → migrate →
/// optimize 应产出 sqlite_stat1 统计行（空表场景 ANALYZE 无对象不写，属 SQLite 语义）。</para>
/// <para>② PostgreSQL：ANALYZE 的 PG 侧断言由 <c>PgMigrationAnalyzeTests</c> 覆盖——C08
///（2026-12-12）起 ANALYZE 只分析本次新建表，而新建表恒为空表（PG 对空表不写
/// pg_statistic），旧的"手工表 + 数据 + 全库 ANALYZE"实效断言与该语义不再兼容。</para></summary>
/// <para>③ <b>B63 守卫（2026-09-27 复现）</b>：MigrateAsync 在 PG/MySQL 上是 registry 全量建表，
/// 多用例并行执行会在系统目录撞 23505（pg_type_typname_nsp_index）——本地并行复现、CI 同因
/// 失败卡过发布。本类挂 ExtBulkTable 组与其余 PG 建表用例串行。</para>
[NotInParallel("ExtBulkTable")]
public sealed class MigrateOptimizeTests
{
    [Test]
    public async Task MigrateAsync_Sqlite_OptimizePopulatesStat1AfterData()
    {
        await using var db = await TestDb.SqliteAsync();

        // 先建索引表与数据（不走 registry）——migrate 建 registry 索引 + 末尾 optimize
        await db.ExecuteAsync(
            $"CREATE TABLE mig_opt_probe (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL)");
        await db.ExecuteAsync($"CREATE INDEX ix_mig_opt_probe_name ON mig_opt_probe(Name)");
        await db.ExecuteAsync($"INSERT INTO mig_opt_probe(Name) VALUES ('a'), ('b')");

        await db.MigrateAsync();

        long stat1Rows = await db.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM sqlite_stat1");
        await Assert.That(stat1Rows).IsGreaterThanOrEqualTo(1);
    }
}
