using Microsoft.Data.Sqlite;
using PalORM.Core.Tests.TestSupport.FaultInjection;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("q07_items")]
internal sealed partial class Q07Item
{
    [Key] public long Id { get; set; }
    [Column("amount")] public long Amount { get; set; }
}

/// <summary>Q07（2026-12-12 全量重读审计缺陷 Q9）：builder 聚合的弹性编排。
/// <para><b>防什么</b>：聚合入口（Count/Any/Sum/Max/Min/Avg）直接执行一次，未接
/// <c>ExecuteWithResilienceAsync</c>——与列表入口不一致，瞬时故障（SQLITE_BUSY/LOCKED）下
/// 聚合立即失败而 ToList 会自动重试。</para>
/// <para><b>注入方式</b>：<see cref="FaultyConnection.FailOnceOnCommand"/> 在聚合命令上抛
/// <c>SqliteException(5)</c>（SQLITE_BUSY，<see cref="SqliteProvider.IsTransient"/> 判定为瞬时）。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接与会话生命周期移交测试方法（会话接管连接）；与 FLT 夹具同口径。")]
public sealed class AggregateResilienceTests
{
    private static async Task<(DataSession<SqliteProvider> Session, FaultyConnection Wrapper, SqliteConnection Keeper)>
        CreateAsync(int maxRetries)
    {
        string cs = $"Data Source=q07_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE q07_items (Id INTEGER PRIMARY KEY AUTOINCREMENT, amount INTEGER NOT NULL)";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var wrapper = new FaultyConnection(conn);
        var session = new DataSession<SqliteProvider>(
            wrapper,
            new DbOptions
            {
                ConnectionString = cs,
                MaxRetries = maxRetries,
                CircuitBreakerThreshold = 0,
            },
            [],
            null);
        return (session, wrapper, keeper);
    }

    [Test]
    public async Task Aggregate_TransientFailure_RetriesAndSucceeds()
    {
        (DataSession<SqliteProvider> session, FaultyConnection wrapper, SqliteConnection keeper) =
            await CreateAsync(maxRetries: 2);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.InsertAsync(new Q07Item { Amount = 5 });
            int commandsBefore = wrapper.CommandsCreated;
            _ = wrapper.FailOnceOnCommand(
                commandsBefore + 1, new SqliteException("database is locked", 5));

            decimal sum = await session.From<Q07Item>().SumAsync(static row => row.Amount);

            await Assert.That(sum).IsEqualTo(5m)
                .Because("瞬时故障后聚合应重试成功（Q07：原实现不接弹性编排，直接失败）");
            await Assert.That(wrapper.CommandsCreated).IsGreaterThan(commandsBefore)
                .Because("重试必须重建命令（第二次尝试）");
        }
    }

    [Test]
    public async Task Aggregate_InsideTransaction_DoesNotRetry()
    {
        (DataSession<SqliteProvider> session, FaultyConnection wrapper, SqliteConnection keeper) =
            await CreateAsync(maxRetries: 2);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.InsertAsync(new Q07Item { Amount = 7 });
            await using var transaction = await session.BeginTransactionAsync();
            int commandsBefore = wrapper.CommandsCreated;
            _ = wrapper.FailOnceOnCommand(
                commandsBefore + 1, new SqliteException("database is locked", 5));

            await Assert.That(async () => await session.From<Q07Item>().SumAsync(static row => row.Amount))
                .Throws<SqliteException>()
                .Because("事务内聚合直通不重试（与 ToListAsync 同口径，事务不可重放）");
        }
    }
}
