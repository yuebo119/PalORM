using Npgsql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>S05（2026-12-12 全量重读审计缺陷 4）：PG 池化连接复位补齐会话级临时对象。
/// <para><b>防什么</b>：<c>RESET ALL; RESET ROLE</c> 只清 GUC 与角色——临时表、会话级
/// advisory lock 与 <c>LISTEN</c> 订阅会随池化连接泄漏给下一个租客。</para></summary>
[NotInParallel("ExtBulkTable")]
internal sealed class PgSessionResetTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Reset_ClearsTempTablesAdvisoryLocksAndListeners()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();

        await ExecuteAsync(conn, "CREATE TEMP TABLE s05_tmp (id INT)");
        await ExecuteAsync(conn, "SELECT pg_advisory_lock(424242)");
        await ExecuteAsync(conn, "LISTEN s05_chan");

        await Assert.That(await ScalarStringAsync(conn, "SELECT to_regclass('pg_temp.s05_tmp')::text"))
            .IsNotNull().Because("前置：临时表已建");
        await Assert.That(await ScalarLongAsync(conn,
            "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()"))
            .IsGreaterThanOrEqualTo(1L).Because("前置：会话级 advisory lock 已持有");
        await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM pg_listening_channels()"))
            .IsGreaterThanOrEqualTo(1L).Because("前置：LISTEN 已生效");

        await PostgreSqlProvider.ResetConnectionStateAsync(conn, 30, CancellationToken.None);

        await Assert.That(await ScalarStringAsync(conn, "SELECT to_regclass('pg_temp.s05_tmp')::text"))
            .IsNull().Because("DISCARD TEMP 必须清掉临时表（S05）");
        await Assert.That(await ScalarLongAsync(conn,
            "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()"))
            .IsEqualTo(0L).Because("pg_advisory_unlock_all 必须释放会话级锁（S05）");
        await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM pg_listening_channels()"))
            .IsEqualTo(0L).Because("UNLISTEN * 必须清掉订阅（S05）");
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "测试内固定 SQL 字面量，无用户输入。")]
    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql)
    {
        await using NpgsqlCommand command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "测试内固定 SQL 字面量，无用户输入。")]
    private static async Task<string?> ScalarStringAsync(NpgsqlConnection conn, string sql)
    {
        await using NpgsqlCommand command = conn.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() as string;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "测试内固定 SQL 字面量，无用户输入。")]
    private static async Task<long> ScalarLongAsync(NpgsqlConnection conn, string sql)
    {
        await using NpgsqlCommand command = conn.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
