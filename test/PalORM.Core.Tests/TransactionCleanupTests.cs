using System.Data;
using System.Data.Common;

namespace PalORM.Core.Tests;

/// <summary>T1/R1/R3（2026-09-20）：失败提交后的回滚裁决与有界回滚。
/// <para><b>背景</b>：原裁决是"方言非 SQLite 就跳过回滚"，依据只覆盖 PG/MySQL 文档的
/// "COMMIT 出错即服务端回滚"。但 COMMIT 因连接断开/取消/超时失败时，服务端最终状态未知，
/// 跳过回滚会让服务端事务悬置到连接归还，继续占锁与 undo 日志。裁决条件收紧为
/// "失败看起来是服务端错误"；同时回滚本身从无界等待改为有界（网络黑洞下不卡死调用方）。</para>
/// <para><b>为什么用假事务</b>：真实连接断开无法在单测里稳定制造，且裁决逻辑是纯异常形态
/// 分类；回滚的有界性用可编程延迟的假事务验证（延迟超过超时即应跳转而非无限等待）。</para></summary>
public sealed class TransactionCleanupTests
{
    // ─── R1：裁决只跳过"服务端已处理"的失败 ────────────────────
    // 注：方言矩阵只有"SQLite / 非 SQLite"两态——产品 TransactionCleanup 的
    // `if (dialect == SqlDialect.Sqlite) return false;` 之后无 MySQL 专属分支。
    // 原 ServerSideCommitError_OnMySql_IsSkipped 与 OnPg 走完全相同路径且断言更弱
    //（只断返回值，不断 Data 标记），已删除；MySQL 的服务端错误语义由本用例覆盖。

    [Test]
    public async Task ServerSideCommitError_OnPg_IsSkipped()
    {
        var primary = new InvalidOperationException("commit failed at server");
        bool skipped = TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.PostgreSql, primary);

        await Assert.That(skipped).IsTrue();
        await Assert.That(primary.Data.Contains(TransactionCleanup.RollbackSkippedDataKey)).IsTrue();
    }

    [Test]
    [Arguments(typeof(OperationCanceledException))]
    [Arguments(typeof(TimeoutException))]
    [Arguments(typeof(System.IO.IOException))]
    [Arguments(typeof(System.Net.Sockets.SocketException))]
    public async Task TransportOrCancellationCommitFailure_OnPg_IsRolledBack(Type failureType)
    {
        // R1：连接类失败下服务端状态未知——必须尝试回滚而不是跳过
        Exception failure = (Exception)Activator.CreateInstance(failureType)!;
        var primary = new InvalidOperationException("commit failed", failure);

        bool skipped = TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.PostgreSql, primary);

        await Assert.That(skipped).IsFalse();
        await Assert.That(primary.Data.Contains(TransactionCleanup.RollbackSkippedDataKey)).IsFalse();
    }

    [Test]
    public async Task WrappedTransportFailure_InsideDriverException_IsRolledBack()
    {
        // 驱动常把底层 IO 错误包在数据库异常里（NpgsqlException { Inner = IOException }）——
        // 只看外层类型会把"连接断裂"误判为"服务端错误"
        var primary = new InvalidOperationException(
            "commit failed", new System.IO.IOException("connection reset"));

        await Assert.That(TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.PostgreSql, primary)).IsFalse();
    }

    [Test]
    public async Task Sqlite_AlwaysRollsBack()
    {
        // SQLite 的失败 COMMIT（如 SQLITE_BUSY）保留活动事务，必须回滚释放写锁——即使
        // 失败形态看起来是服务端错误也不跳过
        await Assert.That(TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.Sqlite, new InvalidOperationException("busy"))).IsFalse();
    }

    [Test]
    public async Task NetworkDialectVariant_TransportFailure_IsRolledBack()
    {
        // 网络方言（PG/MySQL 共用语义）：只按异常形态裁决，传输类失败必须回滚
        var primary = new OperationCanceledException();
        await Assert.That(TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.PostgreSql, primary)).IsFalse();
    }

    [Test]
    public async Task NetworkDialectVariant_ServerError_IsSkipped()
    {
        var primary = new InvalidOperationException("deadlock detected");
        await Assert.That(TransactionCleanup.TrySkipRollbackAfterCommitFailure(
            SqlDialect.PostgreSql, primary)).IsTrue();
    }

    /// <summary>A3（2026-11-24）：BulkOperationFramework 的网络方言裁决委托——
    /// 固定 PG 语义，服务端错误跳过回滚、传输类失败照常回滚。</summary>
    [Test]
    public async Task BulkOperationFramework_CommitFailureDelegate_MatchesNetworkDialect()
    {
        await Assert.That(BulkOperationFramework.TrySkipRollbackAfterCommitFailure(
            new InvalidOperationException("deadlock detected"))).IsTrue();
        await Assert.That(BulkOperationFramework.TrySkipRollbackAfterCommitFailure(
            new OperationCanceledException())).IsFalse();
    }

    // ─── R3：回滚有界 ────────────────────────────────

    [Test]
    public async Task Rollback_Bounded_RecordsTimeoutInsteadOfHanging()
    {
        // 回滚永不返回时，超时上限必须把它变成主异常 Data 上的 TimeoutException，
        // 而不是让 finally 永久挂起
        var primary = new InvalidOperationException("original failure");
        await using var transaction = new SlowRollbackTransaction(delaySeconds: 30);

        await TransactionCleanup.RollbackPreservingAsync(transaction, primary, rollbackTimeoutSeconds: 1);

        await Assert.That(primary.Data.Contains("PalORM.RollbackTimeoutException")).IsTrue();
        await Assert.That(primary.Data.Contains("PalORM.RollbackException")).IsFalse();
    }

    [Test]
    public async Task Rollback_CompletesWithinBounds_NoTimeoutRecorded()
    {
        var primary = new InvalidOperationException("original failure");
        await using var transaction = new SlowRollbackTransaction(delaySeconds: 0);

        await TransactionCleanup.RollbackPreservingAsync(transaction, primary, rollbackTimeoutSeconds: 5);

        await Assert.That(primary.Data.Contains("PalORM.RollbackTimeoutException")).IsFalse();
        await Assert.That(primary.Data.Contains("PalORM.RollbackException")).IsFalse();
    }

    [Test]
    public async Task Rollback_Failure_IsPreservedOnPrimaryException()
    {
        var primary = new InvalidOperationException("original failure");
        await using var transaction = new FailingRollbackTransaction();

        await TransactionCleanup.RollbackPreservingAsync(transaction, primary, rollbackTimeoutSeconds: 5);

        await Assert.That(primary.Data["PalORM.RollbackException"]).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task Rollback_ZeroTimeout_IsUnbounded()
    {
        // Zero = 调用方显式要求无限等待（CommandTimeout Zero 契约同口径）。
        // 夹具必须有非零延迟，否则「无界」与「有界」不可区分：SlowRollbackTransaction
        // 在 delaySeconds <= 0 时直接 Task.CompletedTask，超时判定根本不会被触发，
        // 断言恒绿。此处用 2 秒延迟 + rollbackTimeoutSeconds: 0，证明不施加超时。
        var primary = new InvalidOperationException("original failure");
        await using var transaction = new SlowRollbackTransaction(delaySeconds: 2);

        await TransactionCleanup.RollbackPreservingAsync(transaction, primary, rollbackTimeoutSeconds: 0);

        await Assert.That(primary.Data.Contains("PalORM.RollbackTimeoutException")).IsFalse();
        await Assert.That(primary.Data.Contains("PalORM.RollbackException")).IsFalse();
    }

    // ─── TX-003：提交超时统一包装 ────────────────────────────

    [Test]
    public async Task Commit_Bounded_RecordsInfrastructureTimeout()
    {
        // 提交不受 CommandTimeout 治理：ct == default 时网络黑洞会让提交永久挂起。
        // 包装后必须变成带 PalORM.InfrastructureTimeout 标记的 TimeoutException（与 Provider
        // 批量路径同口径），且耗时受 commandTimeoutSeconds 约束而非等满假事务的 30 秒。
        await using var transaction = new SlowCommitTransaction(delaySeconds: 30);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        Exception? thrown = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await TransactionCleanup.CommitWithTimeoutAsync(
                transaction, commandTimeoutSeconds: 1, ct: CancellationToken.None));

        await Assert.That((bool)thrown!.Data["PalORM.InfrastructureTimeout"]!).IsTrue();
        await Assert.That(elapsed.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task Commit_ZeroTimeout_IsUnboundedAndNotWrapped()
    {
        // Zero 契约：调用方显式要求无限等待时不设超时（与 CommandTimeout Zero 同口径）
        // ITM-868（r23）：补强为行为断言——Commit 被真实调用（原"无异常即绿"无法区分
        // "正常提交"与"被静默跳过"）
        await using var transaction = new SlowCommitTransaction(delaySeconds: 0);

        await TransactionCleanup.CommitWithTimeoutAsync(
            transaction, commandTimeoutSeconds: 0, ct: CancellationToken.None);
        await Assert.That(transaction.CommitCalls).IsEqualTo(1);
    }

    /// <summary>S09（2026-12-12 全量重读审计缺陷 6）：回滚超时与命令超时解耦——命令超时
    /// 0/负值归一为独立默认上界（30 秒），网络黑洞下异常传播路径的回滚不会无限等待。</summary>
    [Test]
    public async Task RollbackTimeout_IsIndependentOfZeroCommandTimeout()
    {
        await Assert.That(TransactionCleanup.ResolveRollbackTimeoutSeconds(0))
            .IsEqualTo(TransactionCleanup.DefaultRollbackTimeoutSeconds)
            .Because("命令超时 0 时回滚仍用独立上界（S09）");
        await Assert.That(TransactionCleanup.ResolveRollbackTimeoutSeconds(-5))
            .IsEqualTo(TransactionCleanup.DefaultRollbackTimeoutSeconds);
        await Assert.That(TransactionCleanup.ResolveRollbackTimeoutSeconds(5)).IsEqualTo(5)
            .Because("正的命令超时仍沿用调用方值");
    }

    [Test]
    public async Task Commit_CallerCancellation_PropagatesCancellation_NotTimeout()
    {
        // 调用方取消与超时必须可区分：前者原样上抛 OCE，不得被包装成 InfrastructureTimeout
        await using var transaction = new SlowCommitTransaction(delaySeconds: 30);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await TransactionCleanup.CommitWithTimeoutAsync(
                transaction, commandTimeoutSeconds: 30, ct: cts.Token));
    }
}

/// <summary>回滚延迟可编程的假事务——用于验证有界回滚（真实连接断开无法稳定制造）。</summary>
internal sealed class SlowRollbackTransaction(int delaySeconds) : DbTransaction
{
    private readonly SlowRollbackConnection _connection = new();
    public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;
    protected override DbConnection DbConnection => _connection;

    public override void Commit() { }
    public override void Rollback() { }
    public override Task RollbackAsync(CancellationToken cancellationToken = default)
        => delaySeconds <= 0
            ? Task.CompletedTask
            : Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _connection.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class SlowRollbackConnection : DbConnection
{
    private string _connectionString = "";

    // CS8765：基类 ConnectionString 的 setter 形参标注为非空；测试夹具显式接受 null 并归一
#pragma warning disable CS8765
    public override string ConnectionString
    {
        get => _connectionString;
        set => _connectionString = value ?? "";
    }
#pragma warning restore CS8765
    public override string Database => "";
    public override string DataSource => "";
    public override string ServerVersion => "";
    public override ConnectionState State => ConnectionState.Open;
    public override void ChangeDatabase(string databaseName) { }
    public override void Close() { }
    public override void Open() { }
    public override Task OpenAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override Task CloseAsync() => Task.CompletedTask;
    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        => throw new NotSupportedException();
}
/// <summary>回滚必定失败的假事务——验证清理失败只挂 Data、不替换主异常。</summary>
internal sealed class FailingRollbackTransaction : DbTransaction
{
    private readonly SlowRollbackConnection _connection = new();
    public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;
    protected override DbConnection DbConnection => _connection;

    public override void Commit() { }
    public override void Rollback() => throw new InvalidOperationException("rollback failed");
    public override Task RollbackAsync(CancellationToken cancellationToken = default)
        => Task.FromException(new InvalidOperationException("rollback failed"));

    protected override void Dispose(bool disposing)
    {
        if (disposing) _connection.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>提交延迟可编程的假事务——验证提交的有界包装（真实网络黑洞无法在单测里制造）。</summary>
internal sealed class SlowCommitTransaction(int delaySeconds) : DbTransaction
{
    private readonly SlowRollbackConnection _connection = new();
    /// <summary>ITM-868（r23）：Commit 调用计数——Zero 契约测试从"无异常即绿"补强为
    /// 行为断言（Commit 确实被调用，而非被静默跳过）。</summary>
    public int CommitCalls { get; private set; }
    public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;
    protected override DbConnection DbConnection => _connection;

    public override void Commit() { }
    public override void Rollback() { }
    public override Task CommitAsync(CancellationToken cancellationToken = default)
    {
        CommitCalls++;
        return delaySeconds <= 0
            ? Task.CompletedTask
            : Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _connection.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
