using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>T03（2026-12-12 测试盲区 3）：池会话状态机此前只在 SQLite 上验证——
/// 把「租出（Idle）→ 探活可用 → 归还（Pooled）→ 再租复用同一状态」这条转移链
/// 在三方言上各跑一遍（Conformance/StateTransitionTests 的 80 格分类表仍保留，
/// 本组补方言覆盖而非重复所有格）。</summary>
public sealed class PoolSessionStateDialectTests
{
    [Test]
    public async Task Sqlite_RentHealthCheckReturnAndReuse()
        => await VerifyAsync<SqliteProvider>(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveSqliteConnectionString()
        });

    [Test]
    public async Task PostgreSql_RentHealthCheckReturnAndReuse()
        => await VerifyAsync<PostgreSqlProvider>(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString()
        });

    [Test]
    public async Task MySql_RentHealthCheckReturnAndReuse()
        => await VerifyAsync<MySqlProvider>(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString()
        });

    private static async Task VerifyAsync<TProvider>(DbOptions options)
        where TProvider : IDbProvider
    {
        await using DataSessionPool<TProvider> pool = DataSessionPool<TProvider>.Create(
            options, maxIdleSize: 1);
        await Assert.That(pool.IdleCount).IsEqualTo(0);

        await using (DataSession<TProvider> first = await pool.RentAsync())
        {
            _ = await first.HealthCheckAsync();
        }
        await Assert.That(pool.IdleCount).IsEqualTo(1)
            .Because("归还后会话进入池的 Pooled 态");

        await using (DataSession<TProvider> reused = await pool.RentAsync())
        {
            _ = await reused.HealthCheckAsync();
        }
        await Assert.That(pool.IdleCount).IsEqualTo(1)
            .Because("再租复用同一池会话，归还后仍回到 Pooled 态");
    }
}
