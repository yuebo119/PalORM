using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>2026-10-22 终审 P1-8：池化会话跨租期的连接级会话态复位。
/// PG 用 DISCARD ALL、MySQL 用 RESET CONNECTION，随后重放池基准 SessionSetupSql；
/// 上一租期的 SET search_path / SET SESSION sql_mode 不得进入下一租期。</summary>
[NotInParallel("ExtBulkTable")]
public sealed class PoolSessionStateResetTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_DirtyRent_ResetsSearchPath()
    {
        var pool = DataSessionPool<PostgreSqlProvider>.Create(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString()
        }, maxIdleSize: 1);
        try
        {
            await using (var session = await pool.RentAsync())
            {
                await session.ExecuteAsync($"SET search_path TO pg_catalog");
            }
            await using (var session = await pool.RentAsync())
            {
                string? path = await session.ScalarAsync<string>(
                    $"SELECT current_setting('search_path')");
                await Assert.That(path).IsNotEqualTo("pg_catalog");
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_DirtyRent_ReappliesSessionSetupSql()
    {
        var pool = DataSessionPool<PostgreSqlProvider>.Create(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
            SessionSetupSql = "SET search_path TO public"
        }, maxIdleSize: 1);
        try
        {
            await using (var session = await pool.RentAsync())
            {
                await session.ExecuteAsync($"SET search_path TO pg_catalog");
            }
            await using (var session = await pool.RentAsync())
            {
                string? path = await session.ScalarAsync<string>(
                    $"SELECT current_setting('search_path')");
                await Assert.That(path).IsEqualTo("public");
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_DirtyRent_ResetsSqlMode()
    {
        var pool = DataSessionPool<MySqlProvider>.Create(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString()
        }, maxIdleSize: 1);
        try
        {
            await using (var session = await pool.RentAsync())
            {
                await session.ExecuteAsync($"SET SESSION sql_mode = 'ANSI'");
            }
            await using (var session = await pool.RentAsync())
            {
                string? mode = await session.ScalarAsync<string>($"SELECT @@SESSION.sql_mode");
                await Assert.That(mode ?? "").DoesNotContain("ANSI");
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    /// <summary>S-01（2026-12-04）：读副本连接上的原生 SQL 同样可能改写会话态——主连接
    /// raw SQL 置会话级脏标记后，池租出前对读连接一并执行 Provider 复位（RESET ALL）。
    /// 读连接引用经反射取得（Integration 项目对 Core 无 IVT），脏值写入用公共 DbCommand。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_DirtyRent_ResetsReadReplicaConnectionState()
    {
        string connectionString = TestEnvironment.ResolvePostgreSqlConnectionString();
        var options = new DbOptions
        {
            ConnectionString = connectionString,
            ReadConnectionString = connectionString,
        };
        await using (var ddl = await DataSession<PostgreSqlProvider>.CreateAsync(options))
        {
            await ddl.ExecuteAsync($"DROP TABLE IF EXISTS palorm_read_reset_probe");
            await ddl.ExecuteAsync(
                $"CREATE TABLE palorm_read_reset_probe (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");
            await ddl.ExecuteAsync($"INSERT INTO palorm_read_reset_probe VALUES (1, 'a')");
        }

        var pool = DataSessionPool<PostgreSqlProvider>.Create(options, maxIdleSize: 1);
        try
        {
            await using (var session = await pool.RentAsync())
            {
                _ = await session.From<ReadResetProbe>().ForRead().ToListAsync();   // 建立读连接
                System.Data.Common.DbConnection readConnection = GetReadConnection(session);
                await using System.Data.Common.DbCommand dirty = readConnection.CreateCommand();
                dirty.CommandText = "SET search_path TO pg_catalog";
                await dirty.ExecuteNonQueryAsync();
                // 主连接会话命令置脏（S04 起只读 SELECT 不再标脏，须走写入/会话命令的保守面）
                await session.ExecuteAsync($"SET palorm.dirty_probe = '1'");
            }

            await using (var session = await pool.RentAsync())
            {
                System.Data.Common.DbConnection readConnection = GetReadConnection(session);
                await using System.Data.Common.DbCommand probe = readConnection.CreateCommand();
                probe.CommandText = "SELECT current_setting('search_path')";
                string? path = (string?)await probe.ExecuteScalarAsync();
                // 复位生效：读连接上的 SET search_path 不得跨租期存活
                await Assert.That(path).IsNotEqualTo("pg_catalog");
            }
        }
        finally
        {
            await pool.DisposeAsync();
            await using DataSession<PostgreSqlProvider> cleanup =
                await DataSession<PostgreSqlProvider>.CreateAsync(
                    new DbOptions { ConnectionString = connectionString });
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS palorm_read_reset_probe");
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011:AccessibilityBypass",
        Justification = "读连接是 internal 字段；Integration 项目对 Core 无 InternalsVisibleTo，"
            + "S-01 的可观测面只在物理读连接上（ForRead 的查询结果无法区分会话态是否复位）。")]
    private static System.Data.Common.DbConnection GetReadConnection(
        DataSession<PostgreSqlProvider> session)
    {
        System.Reflection.FieldInfo? field = typeof(DataSession<PostgreSqlProvider>).GetField(
            "_readConnection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return (System.Data.Common.DbConnection)field!.GetValue(session)!;
    }
}

[Table("palorm_read_reset_probe")]
public partial class ReadResetProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
