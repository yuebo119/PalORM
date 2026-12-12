#pragma warning disable PALORM065 // 本文件刻意锁定非主键唯一索引冲突在 MySQL/PG 上的 SaveAsync 行为差异
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>C02（2026-12-12 全量重读审计缺陷 3）：<c>SaveAsync</c>（UPSERT）在实体带**非主键
/// 唯一索引**时的三方言行为差异——探针确认与行为锁定。
/// <para><b>MySQL</b>：<c>INSERT ... ON DUPLICATE KEY UPDATE</c> 对**任意**唯一键冲突生效——
/// 主键不冲突但 email 唯一键冲突时，更新的是既有行（Id 保持原值），不抛错。
/// <b>PG / SQLite</b>：<c>ON CONFLICT (主键)</c> 只处理主键冲突，非主键唯一冲突照常抛
/// 唯一约束异常。</para>
/// <para>该差异不可由分析器按方言判定（分析器无 Provider 信息），PALORM065 按 Warning
/// 提示调用方在 MySQL 上审阅；本组用例锁定两侧实际行为。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class SaveUniqueIndexConflictDialectTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_SaveAsync_NonPrimaryUniqueConflict_UpdatesConflictingRow()
    {
        await using DataSession<PalORM.MySql.MySqlProvider> db = await TestDb.MySqlAsync();
        try
        {
            await PrepareAsync(db);
            await db.ExecuteAsync(
                $"INSERT INTO save_unique_conflict_probe (id, email, name) VALUES ({1L}, {"a@example.com"}, {"old"})");

            _ = await db.SaveAsync(new SaveUniqueConflictEntity
            {
                Id = 2,
                Email = "a@example.com",
                Name = "overwrite",
            });

            List<SaveUniqueConflictEntity> rows = await db
                .From<SaveUniqueConflictEntity>().OrderBy(static x => x.Id).ToListAsync();
            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Id).IsEqualTo(1L);
            await Assert.That(rows[0].Name).IsEqualTo("overwrite");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS save_unique_conflict_probe");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_SaveAsync_NonPrimaryUniqueConflict_Throws()
    {
        await using DataSession<PalORM.PostgreSql.PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await PrepareAsync(db);
            await db.ExecuteAsync(
                $"INSERT INTO save_unique_conflict_probe (id, email, name) VALUES ({1L}, {"a@example.com"}, {"old"})");

            await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
            {
                await db.SaveAsync(new SaveUniqueConflictEntity
                {
                    Id = 2,
                    Email = "a@example.com",
                    Name = "overwrite",
                });
            });

            SaveUniqueConflictEntity row = (await db
                .From<SaveUniqueConflictEntity>().ToListAsync())[0];
            await Assert.That(row.Id).IsEqualTo(1L);
            await Assert.That(row.Name).IsEqualTo("old");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS save_unique_conflict_probe");
            await db.DisposeAsync();
        }
    }

    private static async Task PrepareAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS save_unique_conflict_probe");
        await db.ExecuteAsync(
            $"CREATE TABLE save_unique_conflict_probe (id BIGINT PRIMARY KEY, email VARCHAR(64) NOT NULL, name VARCHAR(64) NOT NULL)");
        await db.ExecuteAsync(
            $"CREATE UNIQUE INDEX ux_save_unique_conflict_email ON save_unique_conflict_probe (email)");
    }
}

[Table("save_unique_conflict_probe")]
internal sealed partial class SaveUniqueConflictEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("email")]
    [Unique]
    public string Email { get; set; } = "";
    [Column("name")]
    public string Name { get; set; } = "";
}
