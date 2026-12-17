using System.Data.Common;

namespace PalORM;

/// <summary>事务清理助手——主异常保留模式的唯一 Core 内实现（A2 去重：此前
/// DataSession/QueryBuilderExtensions/MultiValueBulkInsert 各持一份逐字复制）。
/// PG Provider 的同名助手是跨程序集刻意独立（Provider 不依赖 Core 内部），不合并。</summary>
internal static class TransactionCleanup
{
    /// <summary>失败提交后跳过回滚时写主异常 Data 的键（T1，v5.6.0）。</summary>
    internal const string RollbackSkippedDataKey = "PalORM.RollbackSkipped";

    /// <summary>T4（2026-12-15）：事务已确认提交后本地收尾（回填）失败时写异常 Data 的键——
    /// 外层 WithTransactionRetry 见到此标记不得整笔重放数据库动作。</summary>
    internal const string CommittedDataKey = "PalORM.CommittedWithPostCommitFailure";

    /// <summary>失败提交后的回滚裁决（T1，v5.6.0）。
    /// <para><b>裁决依据</b>：PG/MySQL 的失败 COMMIT 在<b>服务端返回错误</b>时已由服务端
    /// 终止事务（PG 文档：COMMIT 出错即回滚；MySQL 错误处理同义）——后续 RollbackAsync
    /// 只会得到 "transaction already completed" 类驱动噪音并多一次徒劳往返。SQLite 相反：
    /// 失败的 COMMIT（如 SQLITE_BUSY）保留活动事务，必须回滚释放写锁。</para>
    /// <para><b>v5.6.0 收窄（R1）</b>：原实现对 PG/MySQL 一律跳过回滚，只覆盖"服务端返回错误"。
    /// 若 COMMIT 因<b>连接断开/取消/超时</b>失败，事务在服务端的最终状态未知，此时跳过回滚
    /// 会让服务端事务悬置到连接归还或回收，继续占用锁与 undo 日志。裁决条件从
    /// "方言非 SQLite" 收紧为 "方言非 SQLite 且失败看起来是服务端错误"——
    /// 连接类失败（OperationCanceledException / IOException 及其内层链）照常尝试回滚，
    /// 回滚失败仍按既有模式挂主异常 Data，不覆盖原始失败。</para>
    /// <para>返回 true = 已在主异常 Data 标记跳过（调用方不再回滚）；false = 照常回滚。</para></summary>
    internal static bool TrySkipRollbackAfterCommitFailure(
        SqlDialect dialect, Exception primaryException)
    {
        if (dialect == SqlDialect.Sqlite) return false;
        if (!LooksLikeServerSideCommitError(primaryException)) return false;
        primaryException.Data[RollbackSkippedDataKey] =
            "Rollback skipped: CommitAsync failed; the server already terminated the transaction.";
        return true;
    }

    /// <summary>判定 COMMIT 失败是否"服务端已收到并处理了提交请求"——只有这种形态才敢跳过回滚。
    /// 连接断裂与取消（含超时）下服务端状态未知，必须尝试回滚。判定保守偏向回滚：
    /// 多回滚一次的代价是一次失败往返挂 Data，少回滚的代价是服务端事务悬置。</summary>
    private static bool LooksLikeServerSideCommitError(Exception exception)
    {
        // 取消/超时：COMMIT 可能根本没到服务端，也可能已执行——状态未知
        if (exception is OperationCanceledException or TimeoutException) return false;
        // 传输层失败：请求可能未送达
        if (exception is System.IO.IOException or System.Net.Sockets.SocketException) return false;
        // 驱动异常（NpgsqlException/MySqlException/SqliteException）本身是服务端错误，
        // 但其内层若是传输层/取消，同样说明请求未完成
        return !HasConnectionFailureInChain(exception);
    }

    /// <summary>沿 InnerException 链查找传输层或取消类失败——驱动常把底层 IO 错误包在
    /// 数据库异常里（如 NpgsqlException { Inner = IOException }）。</summary>
    private static bool HasConnectionFailureInChain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or TimeoutException
                or System.IO.IOException or System.Net.Sockets.SocketException)
                return true;
        }
        return false;
    }

    /// <summary>回滚——cleanup 失败的异常挂到主异常 Data，不替换原始失败。
    /// <para><b>R3：有界回滚</b>（2026-09-20）——原实现用 <see cref="CancellationToken.None"/>
    /// 无界等待。ITM-747 的论证（"释放必须尽力完成"）对本地句柄 Dispose 成立，但
    /// Rollback 是<b>网络往返</b>，且发生在异常传播路径的 finally 里：网络黑洞下会把
    /// 一次快速失败拖成永久卡死。改为按 <paramref name="rollbackTimeoutSeconds"/> 设有界
    /// 取消；超时后把 TimeoutException 挂主异常 Data（与"清理异常不覆盖主异常"同模式）。
    /// ≤0 表示调用方显式要求无限等待（与 CommandTimeout Zero 契约一致）。</para>
    /// <para><b>G25/2026-09-27 补 CancellationToken</b>：调用方取消与秒数超时为双重约束
    /// （任一首发即中断），与 <see cref="CommitWithTimeoutAsync"/> 同族——回滚发生在异常
    /// 传播路径，调用方已取消时继续等待回滚完成没有意义。默认参数保持既有调用点编译不变。</para></summary>
    internal static async ValueTask RollbackPreservingAsync(
        DbTransaction transaction, Exception primaryException,
        int rollbackTimeoutSeconds = DefaultRollbackTimeoutSeconds,
        bool preferSynchronousIo = false,
        CancellationToken ct = default)
    {
        // S09（2026-12-12 全量重读审计缺陷 6）：回滚超时与命令超时解耦——命令超时 0（无限等待）
        // 时回滚仍用独立上界（默认 30 秒），避免网络黑洞下异常传播路径的 finally 永久挂起。
        // 负值同样归一。原文档"≤0 = 调用方显式要求无限等待（与 CommandTimeout Zero 契约一致）"
        // 的契约就此推翻：回滚不是业务命令，没有「无限等待」的合理语义。
        rollbackTimeoutSeconds = ResolveRollbackTimeoutSeconds(rollbackTimeoutSeconds);
        // M4.5（2026-10-31 极致性能轮）：进程内引擎（SQLite）的回滚是同步执行，CTS 定时器
        // 无法中断阻塞中的调用，属纯固定成本——同步分支只保留调用方取消检查，异常分类
        // 与异步分支逐位一致。网络 Provider 保持异步 + 有界超时。
        if (preferSynchronousIo)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                RollbackSynchronously(transaction);
            }
            catch (OperationCanceledException cancelledException) when (ct.IsCancellationRequested)
            {
                primaryException.Data["PalORM.RollbackCancelledException"] = new OperationCanceledException(
                    "Rollback was interrupted by the caller's cancellation token; " +
                    "the server-side transaction may still be open.",
                    cancelledException, ct);
            }
            catch (Exception rollbackException)
            {
                primaryException.Data["PalORM.RollbackException"] = rollbackException;
            }
            return;
        }

        CancellationTokenSource? timeoutCts = null;
        bool linked = false;
        CancellationToken effectiveCt = ct;
        if (rollbackTimeoutSeconds > 0)
        {
            // D6（2026-10-01 全 API 逐项轮）：ct 不可取消时单构 CTS（与 CommitWithTimeoutAsync 同款）。
            // S1：非链接形态改经 PooledCts 租借，消除每事务一个 CTS 与定时器分配。
            linked = ct.CanBeCanceled;
            timeoutCts = linked
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : PooledCts.Rent();
            effectiveCt = timeoutCts.Token;
        }
        try
        {
            // L-10（2026-12-05）：CancelAfter 移入 try——它在 try 外抛异常时 finally 不执行，
            // CTS 既不归还也不释放（每事务一个泄漏）。
            timeoutCts?.CancelAfter(TimeSpan.FromSeconds(rollbackTimeoutSeconds));
            await transaction.RollbackAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException cancelledException) when (ct.IsCancellationRequested)
        {
            // ITM-862（r23）：调用方取消与秒数超时在 Data 痕迹上可区分——原实现把两种 OCE
            // 都记成 "Rollback timed out"，取消首发时生成假超时记录（诊断失真）。
            // 双 catch 形态与同文件 CommitWithTimeoutAsync 对齐（片 1/片 3 交叉印证）。
            primaryException.Data["PalORM.RollbackCancelledException"] = new OperationCanceledException(
                "Rollback was interrupted by the caller's cancellation token; " +
                "the server-side transaction may still be open.",
                cancelledException, ct);
        }
        catch (OperationCanceledException timeoutException) when (effectiveCt.IsCancellationRequested)
        {
            primaryException.Data["PalORM.RollbackTimeoutException"] = new TimeoutException(
                $"Rollback timed out after {rollbackTimeoutSeconds}s; the server-side transaction may still be open.",
                timeoutException);
        }
        catch (Exception rollbackException)
        {
            primaryException.Data["PalORM.RollbackException"] = rollbackException;
        }
        finally
        {
            if (timeoutCts is not null)
            {
                if (linked) timeoutCts.Dispose();
                else PooledCts.Return(timeoutCts);
            }
        }
    }

    /// <summary>回滚的有界上限默认值（秒）——正常回滚是毫秒级本地往返；触发即异常路径。</summary>
    internal const int DefaultRollbackTimeoutSeconds = 30;

    /// <summary>S09（2026-12-12 全量重读审计缺陷 6）：回滚超时的独立上界——命令超时 0/负值
    /// 归一为默认上界（回滚与业务命令解耦：命令可以无限等待，回滚不能）。</summary>
    internal static int ResolveRollbackTimeoutSeconds(int commandTimeoutSeconds)
        => commandTimeoutSeconds > 0 ? commandTimeoutSeconds : DefaultRollbackTimeoutSeconds;

    /// <summary>B02a（2026-12-12 缺陷 S2）：自开事务的提交/回滚收尾状态机——五处骨架
    /// （<c>WithTransaction</c>、<c>RunInTransactionScopeAsync</c>、<c>RunInOwnedTransactionAsync</c>、
    /// PG/MySQL 批量插入）原各持一份 <c>commitAttempted</c> / <c>commitSucceeded</c> /
    /// <c>rollbackAttempted</c> 判定与「COMMIT 失败是否跳过回滚」表达式。本类型把三者收敛为
    /// 单点：调用方只负责提交前的资源排空与提交后的回填重放，事务状态不再各自推断。
    /// <para>语义与五份原实现逐位一致：提交失败进 <see cref="ShouldRollback"/> 时，仅「服务端
    /// 返回错误的 COMMIT」跳过回滚（见 <see cref="TrySkipRollbackAfterCommitFailure"/>）。</para>
    /// <para><b>必须是引用类型</b>（2026-12-14 实测修正）：<see cref="CommitAsync"/> 与
    /// <see cref="RollbackAsync"/> 是 async 实例方法，对 struct 而言 <c>this</c> 会被复制进
    /// 状态机——<c>CommitAttempted = true</c> / <c>RollbackAttempted = true</c> 写在副本上，
    /// 调用方的变量永远是 default：<see cref="ShouldRollback"/> 恒为 true（本应跳过的回滚
    /// 被发起并挂 <c>PalORM.RollbackException</c>），<see cref="RollbackSucceeded"/> 恒为 false
    /// （COMMIT 超时后的回填重放也被丢弃）。PG 提交失败用例
    /// <c>CommitFailureDialectTests.PostgreSql_CommitFailure_SkipsRollback_AndKeepsPrimaryException</c>
    /// 是唯一能暴露该形态的载体（SQLite 的跳过判定恒为 false，掩盖了差异）。</para></summary>
    internal sealed class TransactionCompletionState
    {
        public bool CommitAttempted { get; private set; }
        public bool CommitSucceeded { get; private set; }
        public bool RollbackAttempted { get; private set; }

        /// <summary>提交并记录「已尝试/已成功」。异常原样抛出，调用方在 catch 中走
        /// <see cref="ShouldRollback"/> 与 <see cref="RollbackAsync"/>。</summary>
        public async ValueTask CommitAsync(
            DbTransaction transaction, int commandTimeoutSeconds, bool preferSynchronousIo, CancellationToken ct)
        {
            CommitAttempted = true;
            await CommitWithTimeoutAsync(transaction, commandTimeoutSeconds, preferSynchronousIo, ct)
                .ConfigureAwait(false);
            CommitSucceeded = true;
        }

        /// <summary>失败后是否执行回滚：未尝试提交 → 必回滚；提交失败且服务端已终止事务 → 跳过；
        /// 其余（连接类失败/超时/业务异常）→ 回滚。</summary>
        public bool ShouldRollback(SqlDialect dialect, Exception exception)
            => !CommitAttempted
                || (!CommitSucceeded && !TrySkipRollbackAfterCommitFailure(dialect, exception));

        /// <summary>回滚并记录「已尝试」——<paramref name="ct"/> 仅为公共 async 签名门禁（G25）
        /// 保留：H1 纪律要求回滚固定传 <see cref="CancellationToken.None"/>（调用方取消不得让回滚
        /// 自身被取消），故该参数有意不参与实现；超时由 <paramref name="rollbackTimeoutSeconds"/>
        /// 独立约束。</summary>
        public async ValueTask RollbackAsync(
            DbTransaction transaction, Exception exception, int rollbackTimeoutSeconds, bool preferSynchronousIo,
            CancellationToken ct = default)
        {
            // H1：取消令牌固定 None（参数 ct 有意不使用，见方法文档）。
            _ = ct;
            RollbackAttempted = true;
            await RollbackPreservingAsync(
                transaction, exception, rollbackTimeoutSeconds, preferSynchronousIo, CancellationToken.None)
                .ConfigureAwait(false);
        }

        /// <summary>记录「已尝试回滚」但不执行——调用方需在回滚前过会话操作门禁
        /// （<c>RollbackTransactionPreservingAsync</c> 的 EnterTransactionOperation）时使用。</summary>
        public void MarkRollbackAttempted() => RollbackAttempted = true;

        /// <summary>回滚是否成功（未尝试 = false；三类回滚失败标记挂在主异常 Data）。</summary>
        public bool RollbackSucceeded(Exception exception)
            => RollbackAttempted
                && !exception.Data.Contains("PalORM.RollbackException")
                && !exception.Data.Contains("PalORM.RollbackCancelledException")
                && !exception.Data.Contains("PalORM.RollbackTimeoutException");
    }

    /// <summary>S05（2026-12-10）：批量路径「自开事务 + 提交 + 跳过回滚裁决 + 保留清理」骨架的
    /// 单一实现。<c>MultiValueBulkInsert</c> 与 <c>RowPreparedBulkInsert</c> 原各有一份逐行同构的
    /// 复制（唯一差异是 <see cref="TrySkipRollbackAfterCommitFailure"/> 的方言参数），方言差异
    /// 收敛为入参。执行体经委托传入（批量入口每调用一次、非每行，一次委托分配可忽略）。
    /// <para>语义与两份原骨架逐位一致：提交尝试标志区分提交失败与执行失败；回滚传
    /// <see cref="CancellationToken.None"/>（D3：调用方取消不得让回滚自身被取消）；仅自开事务
    /// 才提交/回滚/处置，外部事务的提交权归调用方；处置异常挂 Data 不覆盖主异常。</para></summary>
    internal static async ValueTask<long> RunInOwnedTransactionAsync(
        DbConnection connection,
        DbTransaction? transaction,
        System.Data.IsolationLevel isolationLevel,
        SqlDialect dialect,
        int commandTimeoutSeconds,
        Func<DbTransaction, Task<long>> body,
        CancellationToken ct)
    {
        DbTransaction activeTransaction = transaction
            ?? await connection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false);
        bool ownsTransaction = transaction is null;
        Exception? primaryException = null;
        TransactionCompletionState completion = new();
        try
        {
            long total = await body(activeTransaction).ConfigureAwait(false);
            if (ownsTransaction)
            {
                await completion.CommitAsync(
                    activeTransaction, commandTimeoutSeconds, preferSynchronousIo: false, ct)
                    .ConfigureAwait(false);
            }
            return total;
        }
        catch (Exception exception)
        {
            primaryException = exception;
            if (ownsTransaction && completion.ShouldRollback(dialect, exception))
            {
                await completion.RollbackAsync(
                    activeTransaction, exception, commandTimeoutSeconds, preferSynchronousIo: false,
                    CancellationToken.None)
                    .ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                await DisposeTransactionPreservingAsync(
                    activeTransaction, primaryException, "PalORM.TransactionCleanupException")
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>提交的超时包装（T1/TX-003，2026-09-22）：事务提交不受 CommandTimeout 治理，
    /// 调用方 ct 为 default 时网络黑洞会让提交永久挂起。Provider 批量路径早已为同一问题实现
    /// 同款包装（PostgreSqlProvider / MySqlProvider 的 CommitWithTimeoutAsync），事务主 API
    /// 此前未对齐——本方法把它收敛为全库单一实现。
    /// <para>口径：<paramref name="commandTimeoutSeconds"/> ≤ 0（Zero 契约）不设超时；调用方取消
    /// 原样上抛（OCE）；仅本方法引入的超时包装为带 <c>PalORM.InfrastructureTimeout</c> 标记的
    /// <see cref="TimeoutException"/>——调用方据此判定"服务端状态未知"并照常尝试回滚。</para></summary>
    internal static async ValueTask CommitWithTimeoutAsync(
        DbTransaction transaction, int commandTimeoutSeconds,
        bool preferSynchronousIo = false, CancellationToken ct = default)
    {
        // M4.5（2026-10-31 极致性能轮）：进程内引擎（SQLite）的提交是同步执行，CTS 定时器
        // 无法中断，属纯固定成本——同步分支只保留调用方取消检查；网络 Provider 保持异步 +
        // 有界超时（PalORM.InfrastructureTimeout 标记语义不变）。
        if (preferSynchronousIo)
        {
            ct.ThrowIfCancellationRequested();
            CommitSynchronously(transaction);            return;
        }
        if (commandTimeoutSeconds <= 0)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        // S1：非链接形态走 PooledCts 租借（未取消时 TryReset 复用，约省一次 CTS+CancelAfter
        // 定时器的每事务分配）；链接形态源 token 注册不可跨次复用，恒新建并 Dispose。
        bool linked = ct.CanBeCanceled;
        CancellationTokenSource timeoutCts = linked
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : PooledCts.Rent();
        try
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(commandTimeoutSeconds));
            try
            {
                await transaction.CommitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException timeoutException) when (timeoutCts.IsCancellationRequested)
            {
                var wrappedTimeout = new TimeoutException(
                    $"Commit timed out after {commandTimeoutSeconds}s; the server-side transaction state is unknown.",
                    timeoutException);
                wrappedTimeout.Data["PalORM.InfrastructureTimeout"] = true;
                throw wrappedTimeout;
            }
        }
        finally
        {
            if (linked) timeoutCts.Dispose();
            else PooledCts.Return(timeoutCts);
        }
    }

    /// <summary>同步提交叶子（M4.5）——独立非 async 方法承载，避免 CA1849/S6966 对
    /// async 方法内同步驱动调用的告警；调用方仅在 Provider 声明 PreferSynchronousIo 时进入。</summary>
    private static void CommitSynchronously(DbTransaction transaction)
        => transaction.Commit();

    /// <summary>同步回滚叶子（M4.5）——口径同 <see cref="CommitSynchronously"/>。</summary>
    private static void RollbackSynchronously(DbTransaction transaction)
        => transaction.Rollback();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031",
        Justification = "释放是清理路径；异常附加到主异常，不能替换原始执行失败。")]
    internal static async ValueTask DisposeTransactionPreservingAsync(
        DbTransaction transaction,
        Exception? primaryException,
        string exceptionDataKey = "PalORM.TransactionCleanupException")
    {
        // ITM-595/660 原裁决：成功路径下清理异常向外传播（防静默错误优先）。
        // F22（2026-12-04，P1-18）收窄：**提交成功后的释放失败不得外抛**——调用方看到异常
        // 会判定事务失败并重试（事务已提交，重试即重复写入，静默数据错误比可见的清理失败
        // 严重得多）。成功路径的清理异常降级为结构化标记（静态最近记录 + 会话 Dispose
        // 的同一 Data 键约定可查），失败路径仍挂主异常 Data 不替换原始失败。
        try { await transaction.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanupException)
        {
            if (primaryException is not null)
                primaryException.Data[exceptionDataKey] = cleanupException;
            else
                RecordSuccessfulPathCleanupFailure(cleanupException);
        }
    }

    /// <summary>F22：成功路径（提交已成功）的清理失败最近记录——结构化降级而非外抛；
    /// 诊断/测试经本属性读取，生产可挂日志（有 Logger 的部署由调用方自行读取）。</summary>
    private static Exception? _lastSuccessfulPathCleanupFailure;

    internal static Exception? LastSuccessfulPathCleanupFailure
        => Volatile.Read(ref _lastSuccessfulPathCleanupFailure);

    private static void RecordSuccessfulPathCleanupFailure(Exception exception)
        => Volatile.Write(ref _lastSuccessfulPathCleanupFailure, exception);
}
