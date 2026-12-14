using Npgsql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Table("s07_migration_probe")]
internal sealed partial class S07ProbeRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("name")] public string name { get; set; } = "";
}

/// <summary>S07（2026-12-12 全量重读审计缺陷 7）：PG 迁移锁在调用方事务内的事务级化。
/// <para><b>防什么</b>：原实现用会话级 <c>pg_try_advisory_lock</c>——调用方事务内迁移失败/回滚后，
/// 锁仍留在池化连接上（事务回滚不释放会话级锁），直到 lease 释放或连接关闭。
/// 现在调用方事务存在时改用 <c>pg_try_advisory_xact_lock</c>，锁随事务提交/回滚自动释放。</para></summary>
[NotInParallel("ExtBulkTable")]
internal sealed class PgMigrationLockScopeTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task MigrationInsideCallerTransaction_RollbackLeavesNoAdvisoryLock()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions { ConnectionString = cs });
        NpgsqlConnection raw = (NpgsqlConnection)db.BatchConnection;
        try
        {
            await using (NpgsqlCommand drop = raw.CreateCommand())
            {
                drop.CommandText = "DROP TABLE IF EXISTS s07_migration_probe";
                await drop.ExecuteNonQueryAsync();
            }

            await using (var transaction = await db.BeginTransactionAsync())
            {
                await db.MigrateAsync();
                long held = await CountAdvisoryLocksAsync(raw);
                await Assert.That(held).IsGreaterThanOrEqualTo(1L)
                    .Because("迁移事务内应持有 advisory 锁（事务级）");
                await transaction.RollbackAsync();
            }

            long after = await CountAdvisoryLocksAsync(raw);
            await Assert.That(after).IsEqualTo(0L)
                .Because("事务回滚必须自动释放事务级迁移锁（S07；会话级锁会残留到连接关闭）");
        }
        finally
        {
            // 断言失败或迁移半途时表可能残留，无条件清理（T6 要求 finally）。
            await db.ExecuteAsync($"DROP TABLE IF EXISTS s07_migration_probe");
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "测试内固定 SQL 字面量，无用户输入。")]
    private static async Task<long> CountAdvisoryLocksAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()";
        return Convert.ToInt64(await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture);
    }
}
