using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>F01/D01（2026-12-09，P0-01）：池化会话 + 曾晋升复用命令 + 执行过 raw SQL 后，
/// 租出复位不得使驱动客户端预编译映射与服务端语句失配（MySQL 1243）。</summary>
/// <remarks>修复前红：旧实现租出复位走 <c>COM_RESET_CONNECTION</c>（服务端语句全部释放）
/// 但 MySqlConnector 客户端预编译映射不清、<c>PrepareAsync</c> 被短路，槽内命令的旧
/// statement id 发往服务端抛 1243。修复后按 <c>PreservesPreparedStatementsOnReset=false</c>
/// 改走关闭重开（驱动缓存与服务端状态同时归零）并清空复用槽。</remarks>
[NotInParallel("ExtBulkTable")]
public sealed class PoolPreparedResetTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_PooledDirtyRent_ReusedPromotedCommand_DoesNotHit1243()
    {
        var pool = DataSessionPool<MySqlProvider>.Create(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString()
        }, maxIdleSize: 1);
        try
        {
            await using (var session = await pool.RentAsync())
            {
                // 同 SQL 第 3 次触发直查槽晋升并 PrepareAsync（MySQL PrepareReusedCommands=true）；
                // ScalarAsync 属原生 SQL 入口，每次执行同时置会话级脏标记（P0-01 的最小触发形态：
                // 晋升 + 标脏在同一租期内完成）
                for (int i = 0; i < 3; i++)
                {
                    long probe = await session.ScalarAsync<long>($"SELECT 1");
                    await Assert.That(probe).IsEqualTo(1L);
                }
            }

            // 归还 → 再租出：复位后槽内已预编译命令与服务端语句必须一致
            await using (var session = await pool.RentAsync())
            {
                long value = await session.ScalarAsync<long>($"SELECT 1");
                await Assert.That(value).IsEqualTo(1L);
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    /// <summary>D01 能力位契约：三 Provider 的复位-预编译一致性声明（防止默认值被顺手改错）。
    /// static virtual 默认实现经接口约束访问（实现类未覆写时不可用类名直接调用）。</summary>
    [Test]
    public async Task ProviderResetCapabilities_AreDeclared()
    {
        await Assert.That(Preserves<MySqlProvider>()).IsFalse();
        await Assert.That(Preserves<PostgreSqlProvider>()).IsTrue();
        await Assert.That(Preserves<SqliteProvider>()).IsTrue();
    }

    /// <summary>S07（2026-12-10）策略声明契约：复位动作的单一声明（六格矩阵用例见
    /// PoolSessionStateResetTests / ConnectionStateLeakTests / SqliteConnectionStateTests）。
    /// 一致性判据：<c>Preserves=false</c> 必须对应非 ResetCommand 策略（否则复用槽会撞 1243）。</summary>
    [Test]
    public async Task ProviderResetStrategies_AreDeclaredAndConsistent()
    {
        await Assert.That(Strategy<MySqlProvider>()).IsEqualTo(SessionResetStrategy.CloseAndReopen);
        await Assert.That(Strategy<PostgreSqlProvider>()).IsEqualTo(SessionResetStrategy.ResetCommand);
        await Assert.That(Strategy<SqliteProvider>()).IsEqualTo(SessionResetStrategy.None);

        foreach (Type providerType in new[]
        {
            typeof(MySqlProvider), typeof(PostgreSqlProvider), typeof(SqliteProvider),
        })
        {
            // 策略与预编译一致性位的组合约束（ReplaceConnection 与 Reset 的语义前提）
            if (providerType == typeof(MySqlProvider))
            {
                await Assert.That(Preserves<MySqlProvider>()).IsFalse();
                await Assert.That(Strategy<MySqlProvider>())
                    .IsNotEqualTo(SessionResetStrategy.ResetCommand);
            }
        }
    }

    private static bool Preserves<TProvider>() where TProvider : IDbProvider
        => TProvider.PreservesPreparedStatementsOnReset;

    private static SessionResetStrategy Strategy<TProvider>() where TProvider : IDbProvider
        => TProvider.SessionResetStrategy;
}
