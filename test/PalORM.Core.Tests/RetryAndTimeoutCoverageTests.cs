using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目覆盖补测（2026-12-07）：<b>事务级重试</b>与<b>写路径超时包装</b>。
/// <para><b>为什么必须覆盖</b>：<c>WithTransactionRetry</c> 是整事务重放的公共入口（幂等事务的
/// 瞬时故障恢复），两个重载的重试循环从未执行；<c>ExecuteWithTimeoutAsync</c> 是写路径统一的
/// 超时契约（<c>TimeoutException</c> + <c>PalORM.InfrastructureTimeout</c> 标记），其超时分支
/// 与驱动级超时解包分支都没有用例——这两个契约坏了，调用方的重试/超时策略会静默失效。</para>
/// <para><b>手法</b>：SQLITE_BUSY 注入触发重试；Cts 超时用亚秒 CommandTimeout 与长延迟
/// operation；驱动级超时用带 TimeoutException 内层的包装异常。</para></summary>
internal sealed class RetryAndTimeoutCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "包装连接的所有权移交给会话（ownsConnection），随会话释放")]
    private static async Task<(DataSession<SqliteProvider> Session, TestSupport.FaultInjection.FaultyConnection Wrapper, SqliteConnection Keeper)>
        CreateWithTransientFaultAsync(int ordinal)
    {
        var keeper = new SqliteConnection("Data Source=:memory:");   // 所有权移交调用方（helper 返回后仍需打开）
        await keeper.OpenAsync();
        await using (DbCommand ddl = keeper.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_retry_rows (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)";
            await ddl.ExecuteNonQueryAsync();
        }
        var wrapper = new TestSupport.FaultInjection.FaultyConnection(keeper)
            .FailOnceOnCommand(ordinal, new SqliteException("database is locked", 5));
        var session = new DataSession<SqliteProvider>(wrapper, new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 2,
            CircuitBreakerThreshold = 0,
        }, [], null);
        return (session, wrapper, keeper);
    }

    /// <summary>返回值重载：首次事务命令撞 SQLITE_BUSY → 整事务重放 → 成功返回。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "keeper 由 Created 元组持有并在用例末尾释放；会话拥有 wrapper")]
    public async Task WithTransactionRetry_TransientFailure_RetriesAndSucceeds()
    {
        (DataSession<SqliteProvider> session, _, SqliteConnection keeper) = await CreateWithTransientFaultAsync(1);
        await using (session)
        await using (keeper)
        {
            int result = await session.WithTransactionRetry(async ct =>
            {
                await session.ExecuteAsync(Sql("INSERT INTO tx_retry_rows (id, v) VALUES (1, 10)"), ct);
                return 42;
            }, maxRetries: 2);

            await Assert.That(result).IsEqualTo(42);
            await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM tx_retry_rows"))).IsEqualTo(1L);
        }
    }

    /// <summary>void 重载：同一重试语义。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "keeper 由 Created 元组持有并在用例末尾释放；会话拥有 wrapper")]
    public async Task WithTransactionRetry_VoidOverload_RetriesAndSucceeds()
    {
        (DataSession<SqliteProvider> session, _, SqliteConnection keeper) = await CreateWithTransientFaultAsync(1);
        await using (session)
        await using (keeper)
        {
            await session.WithTransactionRetry(async ct =>
            {
                await session.ExecuteAsync(Sql("INSERT INTO tx_retry_rows (id, v) VALUES (2, 20)"), ct);
            }, maxRetries: 2);

            await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM tx_retry_rows"))).IsEqualTo(1L);
        }
    }

    /// <summary>重试预算为 0：瞬时失败直接抛出（不重放）。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "keeper 由 Created 元组持有并在用例末尾释放；会话拥有 wrapper")]
    public async Task WithTransactionRetry_MaxRetriesZero_ThrowsOriginal()
    {
        (DataSession<SqliteProvider> session, _, SqliteConnection keeper) = await CreateWithTransientFaultAsync(1);
        await using (session)
        await using (keeper)
        {
            Exception? ex = await Assert.ThrowsAsync<SqliteException>(async () =>
                await session.WithTransactionRetry(async ct =>
                {
                    await session.ExecuteAsync(Sql("INSERT INTO tx_retry_rows (id, v) VALUES (3, 30)"), ct);
                    return 1;
                }, maxRetries: 0));

            await Assert.That(ex!.Message).Contains("database is locked");
            await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM tx_retry_rows"))).IsEqualTo(0L);
        }
    }

    /// <summary>Cts 超时：亚秒 CommandTimeout + 长延迟 operation → 包装为带标记的 TimeoutException。</summary>
    [Test]
    public async Task ExecuteWithTimeoutAsync_CtsTimeout_WrapsWithInfrastructureMarker()
    {
        var executor = new ResilienceExecutor(new DbOptions
        {
            ConnectionString = "timeout-cov",
            CommandTimeout = TimeSpan.FromMilliseconds(50),
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

        Exception? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await executor.ExecuteWithTimeoutAsync(async token =>
            {
                await Task.Delay(5_000, token);
                return 1;
            }));

        await Assert.That(ex!.Data.Contains("PalORM.InfrastructureTimeout")).IsTrue();
        await Assert.That(ex.Message).Contains("non-idempotent write");
    }

    /// <summary>驱动级超时：operation 抛出内层为 TimeoutException 的包装异常 → 统一解包为带标记的
    /// TimeoutException（调用方可用统一模式匹配）。F05（2026-12-09）起载体必须是 DbException
    /// （真实驱动形态；用户业务异常内层超时不再改写）。</summary>
    [Test]
    public async Task ExecuteWithTimeoutAsync_DriverTimeout_UnwrapsAndMarks()
    {
        var executor = new ResilienceExecutor(new DbOptions
        {
            ConnectionString = "timeout-cov",
            CommandTimeout = TimeSpan.FromSeconds(30),
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

        Exception? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await executor.ExecuteWithTimeoutAsync<int>(_ =>
                throw new DriverLikeDbException("driver reported timeout", new TimeoutException("inner"))));

        await Assert.That(ex!.Data.Contains("PalORM.InfrastructureTimeout")).IsTrue();
        await Assert.That(ex.InnerException).IsAssignableTo<TimeoutException>();
    }

    /// <summary>F05：非驱动载体（用户业务异常）内层超时原样传播，不改写为基础设施超时。</summary>
    [Test]
    public async Task ExecuteWithTimeoutAsync_UserExceptionWithTimeoutInner_Propagates()
    {
        var executor = new ResilienceExecutor(new DbOptions
        {
            ConnectionString = "timeout-cov",
            CommandTimeout = TimeSpan.FromSeconds(30),
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await executor.ExecuteWithTimeoutAsync<int>(_ =>
                throw new InvalidOperationException("user reported timeout", new TimeoutException("inner"))));
    }

    private sealed class DriverLikeDbException : DbException
    {
        public DriverLikeDbException() { }

        public DriverLikeDbException(string message) : base(message) { }

        public DriverLikeDbException(string message, Exception? inner) : base(message, inner) { }
    }

    /// <summary>无限超时且不可取消：完全直通（不建 CTS、不包装），操作异常原样传播。</summary>
    [Test]
    public async Task ExecuteWithTimeoutAsync_InfiniteTimeout_PassesThrough()
    {
        var executor = new ResilienceExecutor(new DbOptions
        {
            ConnectionString = "timeout-cov",
            CommandTimeout = TimeSpan.Zero,
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

        int result = await executor.ExecuteWithTimeoutAsync(_ => Task.FromResult(7));
        await Assert.That(result).IsEqualTo(7);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await executor.ExecuteWithTimeoutAsync<int>(_ => throw new InvalidOperationException("plain")));
        await Assert.That(ex!.Message).IsEqualTo("plain");
    }
}
