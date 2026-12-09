using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>F02/D02（2026-12-09，P0-02）：非池化会话释放后连接态不得被下一逻辑会话继承。
/// <para>驱动池复位默认被关闭（PG <c>NoResetOnClose=true</c>、MySQL <c>ConnectionReset=false</c>），
/// 旧实现在释放路径完全不复位：<c>SET search_path</c>/<c>SET SESSION sql_mode</c>/连接级 PRAGMA
/// 会跨逻辑会话泄漏。修复后释放路径按会话脏标记执行一次 Provider 复位（未脏路径零额外往返），
/// 复位失败清空驱动池。</para>
/// <para>三方言各一：PG 查 search_path、MySQL 查 sql_mode、SQLite 用文件库查连接级 PRAGMA
/// （Microsoft.Data.Sqlite 池化句柄复用，InitializeConnectionAsync 的脏句柄完整重跑）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class ConnectionStateLeakTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_ReleasedSession_DoesNotLeakSearchPath()
    {
        string connectionString = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using (var first = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString }))
        {
            await first.ExecuteAsync($"SET search_path TO pg_catalog");
        }   // 释放：脏会话 → 复位（RESET ALL）

        await using (var second = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString }))
        {
            string? path = await second.ScalarAsync<string>($"SELECT current_setting('search_path')");
            await Assert.That(path).IsNotEqualTo("pg_catalog");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ReleasedSession_DoesNotLeakSqlMode()
    {
        string connectionString = TestEnvironment.ResolveMySqlConnectionString();
        await using (var first = await DataSession<MySqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString }))
        {
            await first.ExecuteAsync($"SET SESSION sql_mode = 'ANSI'");
        }   // 释放：脏会话 → 复位（COM_RESET_CONNECTION）

        await using (var second = await DataSession<MySqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString }))
        {
            string? mode = await second.ScalarAsync<string>($"SELECT @@SESSION.sql_mode");
            await Assert.That(mode ?? "").DoesNotContain("ANSI");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Sqlite_ReleasedSession_DoesNotLeakConnectionPragma()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"palorm_leak_{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={dbFile}";
        try
        {
            await using (var first = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = connectionString }))
            {
                // 连接级 PRAGMA 改写（temp_store=FILE 与 Provider 默认 MEMORY 相反）
                await first.ExecuteAsync($"PRAGMA temp_store=1");
            }   // 释放：句柄已标脏 → 下次初始完整重跑 PRAGMA

            await using (var second = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = connectionString }))
            {
                long tempStore = await second.ScalarAsync<long>($"PRAGMA temp_store");
                await Assert.That(tempStore).IsEqualTo(2L);   // MEMORY（Provider 默认）
            }
        }
        finally
        {
            try { File.Delete(dbFile); } catch (IOException) { /* 文件被占用时由 OS 临时目录回收 */ }
            try { File.Delete(dbFile + "-wal"); } catch (IOException) { /* 同上 */ }
            try { File.Delete(dbFile + "-shm"); } catch (IOException) { /* 同上 */ }
        }
    }
}
