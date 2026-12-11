using Microsoft.Extensions.Logging;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

// 迁移锁（2026-12-11）：用「外部连接持锁 + 零超时迁移」构造确定性判据，
// 不依赖两个 MigrateAsync 的时序竞争。持锁窗口毫秒级，finally 释放。
// 覆盖：PG/MySQL 超时、释放后可迁移、开关关闭忽略锁、SQLite no-op。
// 键必须是 ExtBulkTable（B63 家族唯一键，见 ExternalDbIsolationInvariantTests）：
// 外部库测试争同一组系统目录与表，第二把键等于放行跨键并行。

[NotInParallel("ExtBulkTable")]
public sealed class MigrationLockTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_TimesOutWhileHeld()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var holder = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        try
        {
            await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(
                new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.Zero });
            var thrown = await Assert.ThrowsAsync<MigrationLockTimeoutException>(
                async () => await db.MigrateAsync());
            await Assert.That(thrown!.Dialect).IsEqualTo("PostgreSql");
            await Assert.That(thrown!.LockKey).IsNotNullOrEmpty();
        }
        finally
        {
            await PostgreSqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_SucceedsAfterRelease()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using (var holder = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs }))
        {
            await holder.OpenAsync();
            string key = PostgreSqlProvider.GetMigrationLockKey(holder);
            await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
                holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
            await PostgreSqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
        }

        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.FromSeconds(5) });
        await db.MigrateAsync();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_TimesOutWhileHeld()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var holder = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = MySqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await MySqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        try
        {
            await using var db = await DataSession<MySqlProvider>.CreateAsync(
                new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.Zero });
            var thrown = await Assert.ThrowsAsync<MigrationLockTimeoutException>(
                async () => await db.MigrateAsync());
            await Assert.That(thrown!.Dialect).IsEqualTo("MySql");
            await Assert.That(thrown!.LockKey).IsNotNullOrEmpty();
        }
        finally
        {
            await MySqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_DisabledIgnoresHeldLock()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var holder = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = MySqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await MySqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        try
        {
            await using var db = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
            {
                ConnectionString = cs,
                EnableMigrationLock = false,
                MigrationLockTimeout = TimeSpan.Zero,
            });
            // 开关关闭：持锁方存在也不等待，退回旧的 IF NOT EXISTS 兜底行为。
            await db.MigrateAsync();
        }
        finally
        {
            await MySqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
        }
    }

    [Test]
    public async Task Sqlite_MigrationLock_IsNoop()
    {
        await using var db = await TestDb.SqliteAsync();
        // SQLite 无跨进程锁原语：Provider 声明不支持，迁移正常执行且不阻塞。
        MigrationResult result = await db.MigrateWithResultAsync();
        await Assert.That(result.Tables.Count).IsGreaterThan(0);
        await Assert.That(result.RolledBack).IsFalse();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_SequentialMigratesDoNotSelfBlock()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.FromSeconds(5) });
        MigrationResult first = await db.MigrateWithResultAsync();
        // 第二次：首次迁移若未释放锁，这里会等待到 5s 超时并抛 MigrationLockTimeoutException。
        // 这是 Release 生效的机械判据（unlock 参数不匹配、RELEASE_LOCK 未执行都会在此暴露）。
        MigrationResult second = await db.MigrateWithResultAsync();
        await Assert.That(first.Tables.Count).IsGreaterThan(0);
        await Assert.That(second.Tables.Count).IsGreaterThan(0);
        await Assert.That(second.RolledBack).IsFalse();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_SequentialMigratesDoNotSelfBlock()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var db = await DataSession<MySqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.FromSeconds(5) });
        MigrationResult first = await db.MigrateWithResultAsync();
        MigrationResult second = await db.MigrateWithResultAsync();
        await Assert.That(first.Tables.Count).IsGreaterThan(0);
        await Assert.That(second.Tables.Count).IsGreaterThan(0);
        await Assert.That(second.RolledBack).IsFalse();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_InfiniteTimeoutAcquiresWhenFree()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var holder = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, Timeout.InfiniteTimeSpan, default)).IsTrue();
        await PostgreSqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_InfiniteTimeoutAcquiresWhenFree()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var holder = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = MySqlProvider.GetMigrationLockKey(holder);
        // 锁空闲时 -1（无限等待）必须立即返回 1；若服务端把负值当作「立即超时」，
        // 这里返回 false，覆盖 GET_LOCK 负数语义的版本兼容性。
        await Assert.That(await MySqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, Timeout.InfiniteTimeSpan, default)).IsTrue();
        await MySqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_PollsUntilTimeoutWhenHeld()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var holder = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        try
        {
            await using var probe = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
            await probe.OpenAsync();
            // 非零超时走 elapsed 检查 + 100ms 轮询 delay 分支，超时返回 false。
            bool acquired = await PostgreSqlProvider.TryAcquireMigrationLockAsync(
                probe, null, key, TimeSpan.FromMilliseconds(100), default);
            await Assert.That(acquired).IsFalse();
        }
        finally
        {
            await PostgreSqlProvider.ReleaseMigrationLockAsync(holder, null, key, default);
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_ReleaseOnClosedConnectionIsNoop()
    {
        // Pooling=false：Close 必须物理断开，锁随会话释放。池化连接 Close 只是归还池，
        // advisory lock 会被池中会话继续持有，后续测试全部等锁超时（实测泄漏形态）。
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString() + ";Pooling=false";
        var connection = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await connection.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(connection);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            connection, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        await connection.CloseAsync();  // 物理断开，锁随会话释放
        await PostgreSqlProvider.ReleaseMigrationLockAsync(connection, null, key, default);
        await Assert.That(connection.State).IsEqualTo(System.Data.ConnectionState.Closed);
        await connection.DisposeAsync();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_ReleaseOnClosedConnectionIsNoop()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString() + ";Pooling=false";
        var connection = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await connection.OpenAsync();
        string key = MySqlProvider.GetMigrationLockKey(connection);
        await Assert.That(await MySqlProvider.TryAcquireMigrationLockAsync(
            connection, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        await connection.CloseAsync();  // 物理断开，锁随会话释放
        await MySqlProvider.ReleaseMigrationLockAsync(connection, null, key, default);
        await Assert.That(connection.State).IsEqualTo(System.Data.ConnectionState.Closed);
        await connection.DisposeAsync();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_OversizedNameIsRejected()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var connection = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await connection.OpenAsync();
        string oversized = new('x', 65);  // GET_LOCK 名称上限 64 字符
        // MySqlConnector 在客户端前置校验锁名长度（不发往服务端），故异常是驱动 MySqlException；
        // Provider 内的 NULL 分支保留为服务端拒绝时的防御（当前驱动下不可达）。
        var error = await Assert.ThrowsAsync<MySqlConnector.MySqlException>(async () =>
            await MySqlProvider.TryAcquireMigrationLockAsync(
                connection, null, oversized, TimeSpan.Zero, default));
        await Assert.That(error!.Message.Contains("64", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_MigratesInsideCallerTransaction()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions { ConnectionString = cs, MigrationLockTimeout = TimeSpan.FromSeconds(5) });
        await using var transaction = await db.BeginTransactionAsync();
        // 锁命令必须挂到调用方事务上（Npgsql 拒绝事务内执行未挂事务的命令）；
        // DDL 复用同一事务，提交后结果可见。
        MigrationResult result = await db.MigrateWithResultAsync();
        await transaction.CommitAsync();
        await Assert.That(result.Tables.Count).IsGreaterThan(0);
        await Assert.That(result.RolledBack).IsFalse();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_SecondReleaseThrows()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString() + ";Pooling=false";
        await using var connection = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await connection.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(connection);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            connection, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        await PostgreSqlProvider.ReleaseMigrationLockAsync(connection, null, key, default);
        // 二次释放：本会话已不持有，pg_advisory_unlock 返回 false → 抛出。
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await PostgreSqlProvider.ReleaseMigrationLockAsync(connection, null, key, default));
        await Assert.That(error!.Message.Contains("does not hold", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrationLock_SecondReleaseThrows()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString() + ";Pooling=false";
        await using var connection = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await connection.OpenAsync();
        string key = MySqlProvider.GetMigrationLockKey(connection);
        await Assert.That(await MySqlProvider.TryAcquireMigrationLockAsync(
            connection, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        await MySqlProvider.ReleaseMigrationLockAsync(connection, null, key, default);
        // 二次释放：RELEASE_LOCK 返回 NULL（锁不存在）→ 抛出。
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await MySqlProvider.ReleaseMigrationLockAsync(connection, null, key, default));
        await Assert.That(error!.Message.Contains("did not release", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrationLock_LogsWhenWaitExceedsOneSecond()
    {
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using var holder = PostgreSqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        await holder.OpenAsync();
        string key = PostgreSqlProvider.GetMigrationLockKey(holder);
        await Assert.That(await PostgreSqlProvider.TryAcquireMigrationLockAsync(
            holder, null, key, TimeSpan.FromSeconds(5), default)).IsTrue();
        var logs = new CapturingLoggerFactory();
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = cs,
            MigrationLockTimeout = TimeSpan.FromSeconds(10),
            LoggerFactory = logs,
        });
        Task release = Task.Run(async () =>
        {
            await Task.Delay(1200).ConfigureAwait(false);
            await PostgreSqlProvider.ReleaseMigrationLockAsync(holder, null, key, default).ConfigureAwait(false);
        });
        await db.MigrateAsync();
        await release;
        // 等待 1.2s 超过 1s 阈值：升级为 Information 的可归因信号。
        await Assert.That(logs.Messages.Any(
            m => m.Contains("Acquired migration lock", StringComparison.Ordinal))).IsTrue();
    }

    /// <summary>捕获日志消息的 ILoggerFactory——不依赖具体日志实现包，验证 Core 的可观测性分支。</summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        internal List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class CapturingLogger(CapturingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => owner.Messages.Add(formatter(state, exception));
        }
    }
}
