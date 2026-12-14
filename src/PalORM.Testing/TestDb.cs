using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Testing;

/// <summary>测试数据库 Fixture——三行代码写集成测试，零 Docker。
/// <para>PG/MySQL 连接串通过 <see cref="TestEnvironment"/> 双层解析：
/// 环境变量 <c>PALORM_*_CONNECTION</c> &gt; appsettings.test.json 模板占位符。
/// 配置缺失时显式失败，不静默回退 localhost（ITM-428 凭据卫生）。</para></summary>
public static class TestDb
{
    /// <summary>创建 SQLite :memory: 数据会话。</summary>
    public static async Task<DataSession<SqliteProvider>> SqliteAsync(CancellationToken ct = default)
    {
        var options = new DbOptions { ConnectionString = TestEnvironment.ResolveSqliteConnectionString() };
        return await DataSession<SqliteProvider>.CreateAsync(options, ct).ConfigureAwait(false);
    }

    /// <summary>创建 PostgreSQL 数据会话。
    /// 连接串从 <see cref="TestEnvironment.ResolvePostgreSqlConnectionString"/> 解析；
    /// 配置缺失时显式失败——缺省回退系统库（postgres）会让测试 DDL 写进系统库（ITM-428）。</summary>
    public static async Task<DataSession<PostgreSqlProvider>> PostgreSqlAsync(CancellationToken ct = default)
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        return await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions { ConnectionString = cs }, ct).ConfigureAwait(false);
    }

    /// <summary>创建 MySQL 数据会话。同 PG 的配置解析规则（ITM-428）。</summary>
    public static async Task<DataSession<MySqlProvider>> MySqlAsync(CancellationToken ct = default)
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        return await DataSession<MySqlProvider>.CreateAsync(new DbOptions { ConnectionString = cs }, ct).ConfigureAwait(false);
    }

    /// <summary>真库 DDL 并发重试（2026-12-14）：同组测试已互斥，仍偶发 MySQL
    /// <c>Table ... already exists</c> 与 PG <c>23505 duplicate key</c>（pg_type 唯一索引）——
    /// 竞态窗口在 DROP IF EXISTS 与 CREATE 之间。DDL 对象由测试自建，重试不改变断言语义。</summary>
    public static async Task ExecuteDdlAsync<TProvider>(
        DataSession<TProvider> db, string ddl, int attempts = 3, CancellationToken ct = default)
        where TProvider : IDbProvider
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrEmpty(ddl);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                await db.ExecuteAsync(
                    System.Runtime.CompilerServices.FormattableStringFactory.Create(ddl), ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (System.Data.Common.DbException ex)
                when (attempt < attempts && IsConcurrentDdlRace(ex))
            {
                await Task.Delay(50 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsConcurrentDdlRace(System.Data.Common.DbException ex) =>
        ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
}
