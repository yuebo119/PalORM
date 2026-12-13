using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace PalORM;

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    /// <summary>保存点名合法性校验（R4，v5.6.0）：空名/空白名/含 NUL 的名字经 QuoteIdentifier
    /// 转义后跨方言行为发散（PG 接受空引用标识符、MySQL 拒绝；NUL 截断命令文本）——
    /// 库内统一提前拒绝，错误消息指向参数而非驱动语法报错。</summary>
    private static void ValidateSavepointName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\0'))
            throw new ArgumentException("Savepoint name cannot contain NUL characters.", nameof(name));
    }

    /// <summary>见 DataSession 主文档。</summary>
    public async ValueTask SavepointAsync(DbTransaction tran, string name, CancellationToken ct = default)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        ArgumentNullException.ThrowIfNull(tran);
        ValidateSavepointName(name);
        // ITM-637 同型面（复检发现）：已释放事务（Connection null）先于归属检查——
        // 原统一报"不属于主连接"误导排查方向（与 WithTransaction 同口径）。
        // R4/T1（v5.6.0）：探测走 IsTransactionAlive——Npgsql 已释放事务取 Connection 抛
        // ObjectDisposedException，会抢在本 ArgumentException 之前崩溃
        if (!SessionOperationState.IsTransactionAlive(tran))
            throw new ArgumentException(
                "Cannot create a savepoint: the transaction has been disposed (its Connection is null).", nameof(tran));
        // ITM-575: 与 UseTransaction 对称——异连接事务在驱动层的错误形态不可控，库内明确失败
        if (!ReferenceEquals(tran.Connection, _conn))
            throw new ArgumentException(
                "The transaction must belong to the DataSession's primary connection.", nameof(tran));
        await using DbCommand cmd = CreateCommand();
        cmd.Transaction = tran;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        // S2077 报备（M1-5）：savepoint 名经 Provider QuoteIdentifier 标识符转义（标识符面，无值拼接）
#pragma warning disable S2077
        cmd.CommandText = $"SAVEPOINT {TProvider.QuoteIdentifier(name)}";
#pragma warning restore S2077
        // C09（2026-12-12 缺陷 9）：保存点命令走统一内核（判死标记/拦截器/观测）——
        // 原直执行在断连时不置位判死标记，会话不会自愈。CommandKind.Ddl 与迁移 DDL 同族：
        // 内部事务控制默认不进用户拦截器，打开 InterceptInternalCommands 时可见。
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Ddl, ct, isInternal: true).ConfigureAwait(false);
    }

    /// <summary>回滚到保存点。</summary>
    public async ValueTask RollbackToAsync(DbTransaction tran, string name, CancellationToken ct = default)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        ArgumentNullException.ThrowIfNull(tran);
        ValidateSavepointName(name);
        // ITM-637 同型面（复检发现，同 SavepointAsync）；R4/T1（v5.6.0）探测走
        // IsTransactionAlive，理由同 SavepointAsync 注释
        if (!SessionOperationState.IsTransactionAlive(tran))
            throw new ArgumentException(
                "Cannot roll back to a savepoint: the transaction has been disposed (its Connection is null).", nameof(tran));
        if (!ReferenceEquals(tran.Connection, _conn))
            throw new ArgumentException(
                "The transaction must belong to the DataSession's primary connection.", nameof(tran));
        await using DbCommand cmd = CreateCommand();
        cmd.Transaction = tran;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        // S2077 报备（M1-5）：同 SavepointAsync——标识符面，无值拼接
#pragma warning disable S2077
        cmd.CommandText = $"ROLLBACK TO SAVEPOINT {TProvider.QuoteIdentifier(name)}";
#pragma warning restore S2077
        // C09：同 SavepointAsync——回滚到保存点同样经内核（断连置位判死）。
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Ddl, ct, isInternal: true).ConfigureAwait(false);
    }

    /// <summary>开始事务（使用会话默认隔离级别或显式指定）。</summary>
    public ValueTask<DbTransaction> BeginTransactionAsync(
        IsolationLevel? level = null, CancellationToken ct = default)
        => BeginTransactionCoreAsync(level, null, ct);

    private async ValueTask<DbTransaction> BeginTransactionCoreAsync(
        IsolationLevel? level,
        object? operationOwner,
        CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation =
            EnterOperation(operationOwner);
        if (GetActiveTransaction() is not null)
            throw new InvalidOperationException("DataSession does not support nested transactions.");

        DbTransaction transaction = await _conn.BeginTransactionAsync(
            level ?? _isolationLevel, ct).ConfigureAwait(false);
        try
        {
            _operationState.PublishTransaction(
                transaction, operationOwner);
            return transaction;
        }
        catch (Exception exception)
        {
            await TransactionCleanup.DisposeTransactionPreservingAsync(
                transaction, exception).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>事务包裹执行——自动 commit/rollback。callback 内仅支持顺序数据库操作，不支持嵌套事务。</summary>
    public ValueTask WithTransaction(Func<CancellationToken, Task> action,
        IsolationLevel? level = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        // v5.4 精炼（L2）：无返回值重载委托泛型核心——此前两份 ~60 行逐字复制，
        // 是"commit/rollback/清理链修一处漏一处"的温床。包装委托每次事务分配一个，
        // 非热路径，可忽略。ValueTask<T> 无隐式转换，经 new ValueTask(Task) 桥接。
        return new ValueTask(WithTransaction<object?>(
            async token =>
            {
                await action(token).ConfigureAwait(false);
                return null;
            },
            level, ct).AsTask());
    }

    /// <summary>事务包裹执行（带返回值）。callback 内仅支持顺序数据库操作，不支持嵌套事务。</summary>
    public async ValueTask<T> WithTransaction<T>(Func<CancellationToken, Task<T>> action,
        IsolationLevel? level = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        // ITM-708(r20)：EnterTransactionFlow 与 GetActiveTransaction 必须都在 try 内——
        // GetActiveTransaction 在外部事务已被 Dispose 时会抛（ITM-640 响亮路径），
        // 若它（或 EnterTransactionFlow 之后的任何语句）在 try 之外抛出，finally 的
        // ExitTransactionFlow 永不执行 → _transactionOwner/_activeTransaction 永不清，
        // 会话后续操作永久失败且 DisposeAsync 挂到超时。owner 先置 null，仅在登记成功后赋值。
        object? owner = null;
        DbTransaction? previousTransaction = null;
        DbTransaction? transaction = null;
        Exception? primaryException = null;
        // T1（v5.6.0）：置于 CommitAsync 紧前——异常到达 catch 且此标志为 true 即"提交已尝试
        // 且失败"，与 action 失败可区分（提交成功不会进 catch）
        bool commitAttempted = false;
        // ITM-810①（r23）：提交成功标志——回放动作抛异常进 catch 时，回滚裁决对象是回放
        // 异常而非提交异常（TrySkip 对非服务端错误返回 false → 必走回滚），对已提交事务
        // 发起回滚只会得到 "transaction already completed" 噪音，且调用方误判执行失败
        // （数据已提交）后上层重试即重复写。
        bool commitSucceeded = false;
        try
        {
            owner = _operationState.EnterTransactionFlow();
            previousTransaction = GetActiveTransaction();
            transaction = await BeginTransactionAsync(level, ct).ConfigureAwait(false);
            // TX-004（2026-09-23）：本方法持有提交权——生成 ID 等回填延迟到提交成功后回放，
            // 否则 action 中途失败回滚会让实体持有已不存在行的 ID。
            _operationState.DefersPostCommitActions = true;
            try
            {
                T result = await action(ct).ConfigureAwait(false);
                await _operationState.DisposeTransactionResourcesAsync(null)
                    .ConfigureAwait(false);
                using SessionOperationState.SessionOperationLease operation =
                    _operationState.EnterTransactionOperation();
                commitAttempted = true;
                await TransactionCleanup.CommitWithTimeoutAsync(
                    transaction, _commandTimeoutSeconds, TProvider.PreferSynchronousIo, ct).ConfigureAwait(false);
                commitSucceeded = true;
                ReplayPostCommitActions();
                return result;
            }
            catch (Exception exception)
            {
                primaryException = exception;
                await _operationState.DisposeTransactionResourcesAsync(exception)
                    .ConfigureAwait(false);
                // H2（2026-12-03）：COMMIT 超时时先尝试回滚；若回滚成功说明服务端未提交，丢弃回填
                //（避免数据库无行但内存实体已被回填无效 ID）；仅回滚失败/跳过且满足重放条件时才重放。
                bool rollbackAttempted = false;
                if (!commitAttempted
                    || (!commitSucceeded
                        && !TransactionCleanup.TrySkipRollbackAfterCommitFailure(
                            TProvider.Dialect, exception)))
                {
                    rollbackAttempted = true;
                    await RollbackTransactionPreservingAsync(transaction, exception)
                        .ConfigureAwait(false);
                }
                bool rollbackSucceeded = DidRollbackSucceed(rollbackAttempted, exception);
                if (!rollbackSucceeded && ShouldReplayPostCommitActions(commitAttempted, commitSucceeded, exception))
                    ReplayPostCommitActions();
                else
                    _operationState.DiscardPostCommitBackfills();
                throw;
            }
        }
        finally
        {
            // TX-004：无论提交/回滚/异常，收口后必须复位——否则会话后续的无事务写入也会被延迟回填。
            _operationState.DefersPostCommitActions = false;
            try
            {
                if (transaction is not null)
                {
                    // r19/ITM-704：RestoreTransaction 若抛异常（如 previousTransaction 状态访问失败），
                    // 事务释放仍必须执行——嵌套 finally 保证清理链不可跳步。
                    try
                    {
                        _operationState.RestoreTransaction(
                            transaction, previousTransaction);
                    }
                    finally
                    {
                        await TransactionCleanup.DisposeTransactionPreservingAsync(
                            transaction, primaryException).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (owner is not null)
                    _operationState.ExitTransactionFlow(owner);
            }
        }
    }

    /// <summary>提交成功后回放延迟的提交后回填（TX-004）——空清单零开销。
    /// W2：回填以类型化元组存储，回放即逐条调 backfill(entity, id)（无闭包解包）。</summary>
    private void ReplayPostCommitActions()
    {
        if (_operationState.TakePostCommitBackfills() is not { } backfills)
            return;
        // F22（2026-12-04，P1-18）：单个回填委托抛异常不得阻断其余回填——原实现首项抛出
        // 即中止，剩余实体保留未提交的旧 ID（提交已发生，数据与内存不一致）。先全部执行，
        // 再抛首个异常（不静默）。
        Exception? firstFailure = null;
        foreach ((Action<object, long> backfill, object entity, long id) in backfills)
        {
            try
            {
                backfill(entity, id);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                firstFailure ??= exception;
            }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    /// <summary>ITM-810③（r23 实修）：提交后动作的重放/丢弃裁决——COMMIT 超时（带
    /// <c>PalORM.InfrastructureTimeout</c> 标记）时数据可能已提交，按文档承诺重放回填
    ///（丢弃会让已插入行的内存 ID 缺失，上层重试即重复插入）；其余失败形态丢弃
    ///（事务必回滚，回填必错）。两处事务收口（WithTransaction / RunInTransactionScopeAsync）共用。</summary>
    internal static bool ShouldReplayPostCommitActions(
        bool commitAttempted, bool commitSucceeded, Exception exception)
        => commitSucceeded
            || (commitAttempted
                && exception is TimeoutException timeout
                && timeout.Data.Contains("PalORM.InfrastructureTimeout"));

    /// <summary>整事务重放（API-003，2026-09-23）：把 <paramref name="action"/> 包在自开事务里执行，
    /// 遇到可重放的失败（PG 序列化失败 40001 / 死锁 40P01、MySQL 1213·1205、SQLITE_BUSY·LOCKED）时
    /// <b>整事务</b>重放——回滚后从头再来，等价于调用方自写 while 循环。
    /// <para><b>与 WithRetry 的区别</b>：弹性执行器与 WithRetry 重试的是<b>语句</b>，且事务内默认关闭
    /// 重试（PG aborted transaction 会以次生异常掩盖根因）；本方法重试的是<b>整个事务</b>。</para>
    /// <para><b>重放语义 = at-least-once</b>：action 必须可重复执行（含其中全部写入；唯一键 upsert 或
    /// 条件更新是安全形态）。提交结果未知（如 COMMIT 超时）同样会触发重放——非幂等副作用
    /// （发消息、调外部 API）请放在事务外。重放判据用 Provider 的瞬时判定
    /// （<c>TProvider.IsTransient</c>，上述错误码均已覆盖），因此连接级瞬时故障也触发重放。</para>
    /// <para>退避复用弹性执行器的默认策略（含抖动）；调用方取消原样传播，不重放。</para></summary>
    public async ValueTask WithTransactionRetry(Func<CancellationToken, Task> action,
        int maxRetries = 3, IsolationLevel? level = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (maxRetries > 10)
            throw new ArgumentOutOfRangeException(
                nameof(maxRetries), maxRetries, "maxRetries cannot exceed 10.");
        int attempt = 0;
        Func<int, TimeSpan>? customBackoff = _options.RetryBackoff;
        while (true)
        {
            try
            {
                await WithTransaction(action, level, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (attempt < maxRetries
                && exception is not OperationCanceledException
                && TProvider.IsTransient(exception))
            {
                TimeSpan delay = customBackoff is not null
                    ? customBackoff(attempt)
                    : ResilienceExecutor.GetDefaultBackoff(attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    /// <summary>整事务重放（带返回值）——语义见
    /// <see cref="WithTransactionRetry(Func{CancellationToken, Task}, int, IsolationLevel?, CancellationToken)"/>。</summary>
    public async ValueTask<T> WithTransactionRetry<T>(Func<CancellationToken, Task<T>> action,
        int maxRetries = 3, IsolationLevel? level = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (maxRetries > 10)
            throw new ArgumentOutOfRangeException(
                nameof(maxRetries), maxRetries, "maxRetries cannot exceed 10.");
        int attempt = 0;
        Func<int, TimeSpan>? customBackoff = _options.RetryBackoff;
        while (true)
        {
            try
            {
                return await WithTransaction(action, level, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (attempt < maxRetries
                && exception is not OperationCanceledException
                && TProvider.IsTransient(exception))
            {
                TimeSpan delay = customBackoff is not null
                    ? customBackoff(attempt)
                    : ResilienceExecutor.GetDefaultBackoff(attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    private async ValueTask RollbackTransactionPreservingAsync(
        DbTransaction transaction,
        Exception primaryException)
    {
        SessionOperationState.SessionOperationLease operation;
        try
        {
            operation = _operationState.EnterTransactionOperation();
        }
        catch (Exception gateException)
        {
            // r19/ITM-693：被弃的 QueryAsyncEnumerable 枚举器让 WaitForActiveOperationPreservingAsync
            // 超时后 _isActive 仍为 true——门禁拒绝回滚租约。此前直接放弃回滚（只靠 finally
            // Dispose 的驱动隐式回滚，无任何留痕）。此处绕过门禁直接尝试回滚：连接上有活跃
            // reader 时驱动可能再次拒绝，成败都以结构化 Data 记录，不静默跳过。
            try
            {
                await TransactionCleanup.RollbackPreservingAsync(
                    transaction, primaryException, RollbackTimeoutSeconds,
                    preferSynchronousIo: TProvider.PreferSynchronousIo).ConfigureAwait(false);
            }
            catch (Exception directRollbackException)
            {
                directRollbackException.Data["PalORM.RollbackGateException"] = gateException;
                primaryException.Data["PalORM.RollbackException"] = directRollbackException;
                return;
            }
            primaryException.Data["PalORM.RollbackGateException"] = gateException;
            return;
        }

        using (operation)
        {
            await TransactionCleanup.RollbackPreservingAsync(
                transaction, primaryException, RollbackTimeoutSeconds,
                preferSynchronousIo: TProvider.PreferSynchronousIo).ConfigureAwait(false);
        }
    }

    /// <summary>R3：回滚的有界上限——沿用会话 CommandTimeout 口径；Zero（无限）透传为 0
    /// 表示调用方显式要求无界等待。</summary>
    private int RollbackTimeoutSeconds => _commandTimeoutSeconds;

    /// <summary>事务作用域内核（Bulk 家族共享，v5.4 精炼 L1）——复用会话活动事务或自开事务，
    /// 统一承载"commit / rollback-preserving / RestoreTransaction / 释放"四段骨架。
    /// 此前该骨架在 BulkDelete/BulkUpdateRowByRow/BulkUpdateBatch/BulkMerge 四处逐字复制，
    /// 是清理链修一处漏一处的温床。
    /// <para><b>语义契约</b>: work 仅在成功路径返回；自开事务由本内核提交，异常路径回滚并
    /// 重抛主异常，finally 先还原登记再释放事务（与 WithTransaction 同序，ITM-704 嵌套保证）。
    /// 提交后的收尾动作（如 ITM-556 的 version 批量回填）应在内核返回后执行——仅成功路径可达。</para>
    /// <para><c>QueryBuilderExtensions.ToPageAsync</c> 有意不走本内核：其自开事务需
    /// honoring 会话隔离级别并经 PublishTransaction 登记（r9-S2/ITM-649），机制不同，
    /// 强行统一需策略参数化反而劣化可读性。</para>
    /// <para><b>ITM-905 登记（r24）</b>：本内核成功与异常路径均不调 DisposeTransactionResourcesAsync
    /// （WithTransaction 双路径都调）——RegisterTransactionResource 的生产调用方唯一：
    /// <c>QueryBuilderExtensions.QueryMultipleCoreAsync</c> 的 GridReader 分支（公开入口
    /// <c>QueryMultipleAsync</c>），该路径有意不走本内核；测试夹具另有直接调用。
    /// 故本内核无触发路径，未来若把登记接入经过本内核的路径，必须同步两路径释放，否则资源泄漏只等
    /// ExitTransactionFlow 置 null 丢弃或会话 Dispose 兜底。</para>
    /// <para><b>唯一约束翻译</b>（2026-11-24）：默认把驱动唯一冲突翻译为
    /// <see cref="UniqueConstraintViolationException"/>，与单行 Insert/Save 同口径。迁移 DDL 是
    /// 唯一例外（<paramref name="translateUniqueViolation"/> 置 false）：并发建表的确认冲突由
    /// <c>IsDuplicateSchemaObject</c> 幂等兜底消费，翻译成 PalORM 异常会让该兜底失配。</para></summary>
    private async ValueTask<T> RunInTransactionScopeAsync<T>(
        object? operationOwner,
        Func<DbTransaction, CancellationToken, Task<T>> work,
        CancellationToken ct,
        bool translateUniqueViolation = true,
        IsolationLevel? level = null)
    {
        DbTransaction? previousTransaction = GetActiveTransaction();
        DbTransaction transaction = previousTransaction
            ?? await BeginTransactionCoreAsync(
                level, operationOwner, ct).ConfigureAwait(false);
        bool ownsTransaction = previousTransaction is null;
        Exception? primaryException = null;
        // T1（v5.6.0）：同 WithTransaction——提交尝试标志区分提交失败与 work 失败
        bool commitAttempted = false;
        // ITM-810①（r23）：同 WithTransaction——回放异常不触发对已提交事务的回滚
        bool commitSucceeded = false;
        // TX-004（2026-09-23）：自开事务时持有提交权——生成 ID 等回填延迟到提交成功后回放。
        if (ownsTransaction)
            _operationState.DefersPostCommitActions = true;
        try
        {
            T result = await work(transaction, ct).ConfigureAwait(false);
            if (ownsTransaction)
            {
                commitAttempted = true;
                await TransactionCleanup.CommitWithTimeoutAsync(
                    transaction, _commandTimeoutSeconds, TProvider.PreferSynchronousIo, ct).ConfigureAwait(false);
                commitSucceeded = true;
                ReplayPostCommitActions();
            }
            return result;
        }
        catch (Exception exception)
        {
            primaryException = exception;
            // H1（2026-12-03）：回滚统一传 CancellationToken.None（仅受 RollbackTimeoutSeconds 约束），
            // 与 WithTransaction 保持一致，防止调用方 ct 已取消时跳过回滚导致服务端事务长期占锁。
            // H2：COMMIT 超时先尝试回滚，回滚成功则丢弃回填。
            bool rollbackAttempted = false;
            if (ownsTransaction
                && (!commitAttempted
                    || (!commitSucceeded
                        && !TransactionCleanup.TrySkipRollbackAfterCommitFailure(
                            TProvider.Dialect, exception))))
            {
                rollbackAttempted = true;
                await TransactionCleanup.RollbackPreservingAsync(
                    transaction, exception, RollbackTimeoutSeconds, TProvider.PreferSynchronousIo,
                    CancellationToken.None)
                    .ConfigureAwait(false);
            }
            if (ownsTransaction)
                FinalizeOwnedPostCommitActions(commitAttempted, commitSucceeded, rollbackAttempted, exception);
            ThrowIfUniqueViolation(exception, translateUniqueViolation);
            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                _operationState.DefersPostCommitActions = false;
                // F22（2026-12-04，P2-14）：排空事务资源——与 WithTransaction 同口径；
                // 原实现只在提交/回滚后释放事务句柄，注册到事务作用域的资源（命令句柄等）
                // 会存活到会话释放。
                await _operationState.DrainTransactionResourcesAsync(primaryException)
                    .ConfigureAwait(false);
                try
                {
                    _operationState.RestoreTransaction(transaction, previousTransaction);
                }
                finally
                {
                    await TransactionCleanup.DisposeTransactionPreservingAsync(transaction, primaryException).ConfigureAwait(false);
                }
            }
        }
    }

    private static bool DidRollbackSucceed(bool rollbackAttempted, Exception exception)
        => rollbackAttempted
            && !exception.Data.Contains("PalORM.RollbackException")
            && !exception.Data.Contains("PalORM.RollbackCancelledException")
            && !exception.Data.Contains("PalORM.RollbackTimeoutException");

    private void FinalizeOwnedPostCommitActions(
        bool commitAttempted, bool commitSucceeded, bool rollbackAttempted, Exception exception)
    {
        if (!DidRollbackSucceed(rollbackAttempted, exception)
            && ShouldReplayPostCommitActions(commitAttempted, commitSucceeded, exception))
        {
            ReplayPostCommitActions();
        }
        else
        {
            _operationState.DiscardPostCommitBackfills();
        }
    }

    /// <summary>唯一冲突翻译（2026-11-24）：批量骨架的异常出口与单行 Insert/Save 同口径。
    /// 抽成独立方法是为了让 <see cref="RunInTransactionScopeAsync{T}"/> 的认知复杂度留在 S3776 线内。</summary>
    private static void ThrowIfUniqueViolation(Exception exception, bool translate)
    {
        if (translate && TProvider.IsUniqueViolation(exception))
            throw new UniqueConstraintViolationException(exception);
    }
}
