using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;
using static PalORM.Sqlite.SqliteProvider;

namespace PalORM.Core.Tests;

/// <summary>F-04（2026-12-20 全量审计）：SQLite <c>PRAGMA optimize</c> 状态机。
/// <para>旧实现先写「已执行」标记再执行，BUSY/LOCKED/READONLY 被吞后标记永久保留——瞬态失败
/// 使该库后续连接永不重试。本类用注入执行器覆盖：BUSY 后下一次可重试、成功不重复、
/// READONLY 永久跳过、并发首次打开不放大锁竞争、失败次数与执行次数有内部指标。</para>
/// <para>测试替换进程级钩子（执行器/时间戳/计数器），类级 NotInParallel 保证不与任何测试并行。</para></summary>
[NotInParallel]
public sealed class SqliteOptimizeStateMachineTests
{
    private sealed class TempDatabase : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"palorm-opt-{Guid.NewGuid():N}.db");

        public string ConnectionString => $"Data Source={Path};Pooling=False";

        public void Dispose()
        {
            using (var pooled = new SqliteConnection(ConnectionString))
                SqliteConnection.ClearPool(pooled);
            foreach (string file in new[] { Path, Path + "-wal", Path + "-shm" }.Where(File.Exists))
                File.Delete(file);
        }
    }

    private static void RunInitialize(TempDatabase db)
    {
        using var connection = new SqliteConnection(db.ConnectionString);
        connection.Open();
        SqliteProvider.InitializeConnection(connection);
    }

    private static async Task WithHooksAsync(
        Action<DbCommand>? executor, Func<long>? timestamp, Func<Task> body)
    {
        Action<DbCommand>? previousExecutor = SqliteProvider.OptimizeCommandExecutorForTests;
        Func<long>? previousTimestamp = SqliteProvider.OptimizeTimestampProviderForTests;
        SqliteProvider.OptimizeCommandExecutorForTests = executor;
        SqliteProvider.OptimizeTimestampProviderForTests = timestamp;
        try
        {
            await body();
        }
        finally
        {
            SqliteProvider.OptimizeCommandExecutorForTests = previousExecutor;
            SqliteProvider.OptimizeTimestampProviderForTests = previousTimestamp;
        }
    }

    [Test]
    public async Task BusyFailure_IsRetryable_AndNextConnectionRetriesAfterBackoff()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();
        long now = 1_000_000;
        int executions = 0;

        await WithHooksAsync(
            command =>
            {
                executions++;
                if (executions == 1)
                    throw new SqliteException("busy", 5, 5);
                command.ExecuteNonQuery();
            },
            () => now,
            async () =>
            {
                RunInitialize(db);
                (SqliteOptimizeStatus status, int failures) = SqliteProvider.OptimizeStateForTests(db.ConnectionString);
                await Assert.That(status).IsEqualTo(SqliteOptimizeStatus.RetryableFailure)
                    .Because("BUSY 后状态必须是可重试失败，而不是永久记忆");
                await Assert.That(failures).IsEqualTo(1);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(1);

                // 退避窗口内不重试
                RunInitialize(db);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(1)
                    .Because("退避窗口内不重复尝试");

                // 窗口过期后下一次连接重试并成功
                now += 1_000;
                RunInitialize(db);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(2)
                    .Because("BUSY 后下一次（退避到期）连接可再次尝试");
                await Assert.That(SqliteProvider.OptimizeStateForTests(db.ConnectionString).Status)
                    .IsEqualTo(SqliteOptimizeStatus.Succeeded);

                // 成功后再连接不重复执行
                RunInitialize(db);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(2)
                    .Because("成功后不重复执行 optimize");
            });
    }

    [Test]
    public async Task ReadOnlyFailure_IsPermanentSkip_AndNeverRetries()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();
        int executions = 0;

        await WithHooksAsync(
            _ =>
            {
                executions++;
                throw new SqliteException("readonly", 8, 8);
            },
            () => 1_000_000,
            async () =>
            {
                RunInitialize(db);
                await Assert.That(SqliteProvider.OptimizeStateForTests(db.ConnectionString).Status)
                    .IsEqualTo(SqliteOptimizeStatus.PermanentSkip);
                await Assert.That(SqliteProvider.OptimizeFailuresForTests).IsEqualTo(1);

                RunInitialize(db);
                RunInitialize(db);
                await Assert.That(executions).IsEqualTo(1)
                    .Because("READONLY 永久跳过，不进入无限重试");
            });
    }

    [Test]
    public async Task Success_RecordsSucceeded_AndDoesNotRepeat()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();
        int executions = 0;

        await WithHooksAsync(
            command =>
            {
                executions++;
                command.ExecuteNonQuery();
            },
            () => 1_000_000,
            async () =>
            {
                RunInitialize(db);
                RunInitialize(db);
                await Assert.That(executions).IsEqualTo(1)
                    .Because("成功执行后不再重复执行");
                await Assert.That(SqliteProvider.OptimizeStateForTests(db.ConnectionString).Status)
                    .IsEqualTo(SqliteOptimizeStatus.Succeeded);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(1);
                await Assert.That(SqliteProvider.OptimizeFailuresForTests).IsEqualTo(0);
            });
    }

    [Test]
    public async Task ConcurrentFirstOpen_DoesNotAmplifyLockContention()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int executions = 0;

        await WithHooksAsync(
            command =>
            {
                if (Interlocked.Increment(ref executions) == 1)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                command.ExecuteNonQuery();
            },
            () => 1_000_000,
            async () =>
            {
                Task[] tasks = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
                {
                    using var connection = new SqliteConnection(db.ConnectionString);
                    await connection.OpenAsync();
                    SqliteProvider.InitializeConnection(connection);
                }))];
                bool sawFirst = await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10)));
                await Assert.That(sawFirst).IsTrue();
                release.Set();
                await Task.WhenAll(tasks);
                await Assert.That(Volatile.Read(ref executions)).IsEqualTo(1)
                    .Because("并发首次打开只有一个线程执行 optimize（InProgress 互斥）");
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(1);
            });
    }

    [Test]
    public async Task AsyncInitialize_Success_RecordsSucceeded_AndDoesNotRepeat()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();

        await using (var first = new SqliteConnection(db.ConnectionString))
        {
            await first.OpenAsync();
            await SqliteProvider.InitializeConnectionAsync(first, CancellationToken.None);
        }
        await using (var second = new SqliteConnection(db.ConnectionString))
        {
            await second.OpenAsync();
            await SqliteProvider.InitializeConnectionAsync(second, CancellationToken.None);
        }

        await Assert.That(SqliteProvider.OptimizeStateForTests(db.ConnectionString).Status)
            .IsEqualTo(SqliteOptimizeStatus.Succeeded);
        await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(1)
            .Because("异步初始化路径同样只在成功前执行一次 optimize");
    }

    [Test]
    public async Task Counters_RecordAttemptsAndFailures_AcrossTransitions()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        using var db = new TempDatabase();
        long now = 1_000_000;
        int executions = 0;

        await WithHooksAsync(
            command =>
            {
                executions++;
                if (executions == 1)
                    throw new SqliteException("locked", 6, 6);
                command.ExecuteNonQuery();
            },
            () => now,
            async () =>
            {
                RunInitialize(db);
                now += 1_000;
                RunInitialize(db);
                await Assert.That(SqliteProvider.OptimizeAttemptsForTests).IsEqualTo(2);
                await Assert.That(SqliteProvider.OptimizeFailuresForTests).IsEqualTo(1);
                await Assert.That(SqliteProvider.OptimizeStateForTests(db.ConnectionString).Failures).IsEqualTo(1);
            });
    }
}
