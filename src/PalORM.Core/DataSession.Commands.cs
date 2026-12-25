using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace PalORM;

/// <summary>统一执行内核与命令拦截器（S2a/S2b，2026-12-05）。
/// <para><b>为什么集中在一个 partial</b>：参数归一、命令拦截、判死置位、同步/异步分流、观测五个
/// 关注点此前分散在 50+ 调用点，按路径逐个补（历史连续五次漏路径：DEC-4/FLT4-3/FLT4-4/R1/C4）。
/// 五个内核是这些关注点的唯一实现点；调用点只负责构造 <see cref="CommandContext"/> 与物化回填。</para>
/// <para><b>豁免通道</b>：迁移 DDL、会话 setup、连接验证、健康检查探针以
/// <see cref="CommandKind.Ddl"/> / <see cref="CommandKind.Setup"/> / <see cref="CommandKind.HealthCheck"/>
/// 构造 context，<see cref="DbOptions.InterceptInternalCommands"/> 为 false（默认）时不触发用户拦截器。</para></summary>
public sealed partial class DataSession<TProvider>
{
    /// <summary>命令级拦截器（按 Priority 升序；与 <c>_interceptors</c> 是两套独立列表）。</summary>
    private readonly List<ICommandInterceptor> _commandInterceptors;
    /// <summary>池基准命令拦截器——MarkPooled 时快照，归还复位用。</summary>
    private ICommandInterceptor[]? _poolBaseCommandInterceptors;
    /// <summary>租期加项脏位（续 OPT-8 掩码，位 5）。</summary>
    private const uint DirtyCommandInterceptors = 1u << 5;

    private readonly bool _interceptInternalCommands;
    private readonly bool _commandTracing;
    private readonly bool _commandMetrics;

    /// <summary>动态添加命令拦截器——语义与 <see cref="AddInterceptor"/> 对齐：受配置门禁保护
    /// （有操作在飞时明确失败）；池化会话归还时释放本次租期加项，池基准项由调用方持有。</summary>
    public DataSession<TProvider> AddCommandInterceptor(ICommandInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        using SessionOperationState.SessionOperationLease operation = _operationState.EnterConfigGate();
        int index = _commandInterceptors.FindIndex(existing => existing.Priority > interceptor.Priority);
        if (index < 0)
            _commandInterceptors.Add(interceptor);
        else
            _commandInterceptors.Insert(index, interceptor);
        _rentDirtyMask |= DirtyCommandInterceptors;
        return this;
    }

    /// <summary>内核是否需要对当前命令触发用户拦截器（空列表短路；内部命令按开关）。</summary>
    private bool ShouldInterceptCommands(in CommandContext context)
        => _commandInterceptors.Count > 0 && (!context.IsInternal || _interceptInternalCommands);

    /// <summary>构造一次命令观测（未开启观测时返回 null，零分配）。
    /// <para>P1-6（2026-12-06）：会话开关与 builder 逐查询开关在此合并——同一命令只创建一份
    /// 观测（此前 builder 手写 Activity/Meter 与内核各发一次，双开关同开时指标翻倍）。</para>
    /// <para>T22：provider 名统一走 <see cref="SqlDialectExtensions.GetName"/> 小写，与 builder
    /// 既有取值一致（内核原用 <c>TProvider.Name</c> PascalCase，按 provider 分组的看板会出现
    /// 两条序列）。</para></summary>
    private QueryObservation? BeginCommandObservation(in CommandContext context)
    {
        bool tracing = _commandTracing || context.Tracing;
        bool metrics = _commandMetrics || context.Metrics;
        return tracing || metrics
            ? new QueryObservation(tracing, metrics,
                context.Operation ?? CommandOperationName(context.Kind),
                TProvider.Dialect.GetName(), context.MetricName)
            : null;
    }

    /// <summary>命令种类 → 指标/Activity 操作名（单一映射点）。覆盖全部枚举值——
    /// 新增枚举成员而未补映射时抛 <see cref="ArgumentOutOfRangeException"/>（不再有
    /// <c>_ =&gt; "other"</c> 兜底把漏映射静默归入 other，P1-5/T20）。</summary>
    internal static string CommandOperationName(CommandKind kind) => kind switch
    {
        CommandKind.Select => "select",
        CommandKind.Insert => "insert",
        CommandKind.Update => "update",
        CommandKind.Delete => "delete",
        CommandKind.Upsert => "upsert",
        CommandKind.Aggregate => "aggregate",
        CommandKind.BulkInsert => "bulk_insert",
        CommandKind.BulkUpdate => "bulk_update",
        CommandKind.BulkDelete => "bulk_delete",
        CommandKind.BulkMerge => "bulk_merge",
        CommandKind.Ddl => "ddl",
        CommandKind.Setup => "setup",
        CommandKind.StoredProcedure => "stored_procedure",
        CommandKind.HealthCheck => "health_check",
        CommandKind.Raw => "raw",
        _ => throw new ArgumentOutOfRangeException(
            nameof(kind), kind,
            "CommandKind has no operation-name mapping; add one in DataSession.CommandOperationName."),
    };

    // IQuerySessionResilience 的命令级执行入口——builder 路径经此走统一内核。
    ValueTask<int> IQuerySessionResilience.ExecuteRowsCommandAsync(
        DbCommand command, CommandKind kind, CancellationToken ct, QueryExecutionOptions options)
        => ExecuteRowsWithPoisonAsync(command, kind, ct, options);

    ValueTask<CommandReader> IQuerySessionResilience.ExecuteReaderCommandAsync(
        DbCommand command, CommandKind kind, CancellationToken ct, QueryExecutionOptions options)
        => ExecuteReaderWithPoisonAsync(command, kind, ct, options);

    ValueTask<TResult> IQuerySessionResilience.ExecuteReaderMaterializeCommandAsync<
        TMaterializer, TState, TResult>(
        DbCommand command, CommandKind kind, TState state, CancellationToken ct,
        QueryExecutionOptions options)
        => ExecuteReaderMaterializeAsync<TMaterializer, TState, TResult>(
            command, CreateCommandContext(command, kind, options), state, ct);

    /// <summary>P0-2（2026-12-14）：builder 终结符前置检查读取的会话当前过滤开关。</summary>
    bool IQuerySessionResilience.SessionIgnoreFilters => _ignoreFilters;

    ValueTask<object?> IQuerySessionResilience.ExecuteScalarCommandAsync(
        DbCommand command, CommandKind kind, CancellationToken ct, QueryExecutionOptions options)
        => ExecuteScalarWithPoisonAsync(command, kind, ct, options);

    ValueTask<int> IQuerySessionResilience.ExecuteBatchRowsCommandAsync(
        DbBatch batch, CommandKind kind, CancellationToken ct, QueryExecutionOptions options)
        => ExecuteBatchWithPoisonAsync(batch, kind, ct, options);

    ValueTask<CommandReader> IQuerySessionResilience.ExecuteBatchReaderCommandAsync(
        DbBatch batch, CommandKind kind, CancellationToken ct, QueryExecutionOptions options)
        => ExecuteBatchReaderWithPoisonAsync(batch, kind, ct, options);

    ValueTask<TResult> IQuerySessionResilience.ExecuteBatchReaderMaterializeCommandAsync<
        TMaterializer, TState, TResult>(
        DbBatch batch, CommandKind kind, TState state, CancellationToken ct,
        QueryExecutionOptions options)
        => ExecuteBatchReaderMaterializeAsync<TMaterializer, TState, TResult>(
            batch, CreateBatchCommandContext(batch, kind, options), state, ct);

    /// <summary>探针观测点（测试用）：当前注册的命令拦截器数。</summary>
    internal int CommandInterceptorCountForTests => _commandInterceptors.Count;

    /// <summary>池化归还与非池化释放共用：释放本次租期 <see cref="AddCommandInterceptor"/> 加项
    /// （<see cref="DbOptions.CommandInterceptors"/> 提供的池基准项由调用方持有，从不释放）。
    /// <para>P1-7（2026-12-06）：原实现在 <c>_pool is null</c> 时直接返回——非池化会话的加项
    /// 永不释放，形成泄漏；命令拦截器与查询拦截器统一为同一条所有权规则。</para></summary>
    private async ValueTask DisposeSessionAddedCommandInterceptorsAsync()
    {
        for (int i = 0; i < _commandInterceptors.Count; i++)
        {
            ICommandInterceptor interceptor = _commandInterceptors[i];
            if (IsPoolBaseCommandInterceptor(interceptor)) continue;
            if (await DisposeCommandInterceptorCoreAsync(interceptor).ConfigureAwait(false) is { } exception)
                _logger?.LogWarning(exception, "Command interceptor Dispose failed during session release.");
        }
    }

    private static async ValueTask<Exception?> DisposeCommandInterceptorCoreAsync(ICommandInterceptor interceptor)
    {
        try
        {
            if (interceptor is IDisposable disposable)
            {
                disposable.Dispose();
                return null;
            }
            if (interceptor is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private bool IsPoolBaseCommandInterceptor(ICommandInterceptor interceptor)
    {
        ICommandInterceptor[]? baseInterceptors = _poolBaseCommandInterceptors;
        if (baseInterceptors is null) return false;
        for (int i = 0; i < baseInterceptors.Length; i++)
        {
            if (ReferenceEquals(baseInterceptors[i], interceptor)) return true;
        }
        return false;
    }

    /// <summary>命令拦截器表复位为池基准清单（内容级；表实例保留）。</summary>
    private void ResetCommandInterceptorsToPoolBase()
    {
        _commandInterceptors.Clear();
        if (_poolBaseCommandInterceptors is { Length: > 0 } sorted)
        {
            for (int i = 0; i < sorted.Length; i++)
                _commandInterceptors.Add(sorted[i]);
        }
    }

    // ── 五个内核：所有 SQL 执行的唯一实现点 ─────────────────────────────

    /// <summary>F08（2026-12-25）：执行内核异常的统一归一与判死——D4 解包 / D7 越线归一，
    /// 用原异常判毒（判死看驱动异常形态），返回调用方应抛出的最终异常（同一引用 = 保留原栈重抛）。
    /// 各内核 catch 以此收口，外层不再重复包装。</summary>
    private Exception NormalizeKernelFailure(Exception exception, long timeoutStart, int timeoutSeconds)
    {
        Exception finalException = CommandTimeoutNormalizer.NormalizeOnce(
            exception, timeoutStart, timeoutSeconds) ?? exception;
        MarkConnectionPoisoned(exception);
        return finalException;
    }

    /// <summary>F08（2026-12-25）：失败收尾——OnFailed 与观测收到与调用方一致的归一异常，
    /// 再以 ExceptionDispatchInfo 保留原栈抛出最终异常。标注 <c>[DoesNotReturn]</c>。</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowKernelFailure(
        Exception finalException, List<ICommandInterceptor>? interceptors,
        in CommandContext context, QueryObservation? observation, CancellationToken ct)
    {
        FailCommand(interceptors, in context, finalException);
        observation?.Complete(CommandOutcome(finalException, ct));
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(finalException).Throw();
    }

    /// <summary>F08：以 ExceptionDispatchInfo 保留原栈抛出（用于内核 catch 的归一后重抛）。</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void RethrowPreservingStack(Exception exception)
        => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();

    /// <summary>写命令内核（INSERT/UPDATE/DELETE/UPSERT 与批量单语句）：归一 → 拦截 OnExecuting →
    /// 执行（同步/异步分流）→ 判死 → OnExecuted/OnFailed。返回受影响行数。
    /// F08（2026-12-25）：超时归一（D4 解包 / MySQL D7 耗时判定）在本次尝试内核内单点完成。</summary>
    internal async ValueTask<int> ExecuteRowsCoreAsync(
        DbCommand command, CommandContext context, CancellationToken ct)
    {
        TProvider.NormalizeCommandParameters(command);
        bool intercept = ShouldInterceptCommands(in context);
        List<ICommandInterceptor>? interceptors = intercept ? _commandInterceptors : null;
        QueryObservation? observation = BeginCommandObservation(in context);
        long startTimestamp = interceptors is not null || observation is not null
            ? Stopwatch.GetTimestamp()
            : 0;
        // 超时窗口取命令自身的 CommandTimeout（builder WithCommandTimeout 会覆盖会话默认值；
        // D7 判定须与驱动实际超时门槛同源）。
        int timeoutSeconds = command.CommandTimeout;
        long timeoutStart = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, timeoutSeconds));
        int rows;
        try
        {
            // F04：OnExecuting 进 try——其异常使命令失败（契约），观测收尾与 OnFailed 配对
            if (interceptors is not null)
            {
                for (int i = 0; i < interceptors.Count; i++)
                    interceptors[i].OnExecuting(in context);
            }
            rows = TProvider.PreferSynchronousIo
                ? ExecuteNonQuerySync(command, ct)
                : await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // F08：MySQL 成功路径的耗时越线判定（驱动超时后可能返回部分结果而非抛异常）
            rows = CommandTimeoutNormalizer.Complete(rows, timeoutStart, timeoutSeconds);
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(exception, timeoutStart, timeoutSeconds);
            ThrowKernelFailure(finalException, interceptors, in context, observation, ct);
            return 0;
        }
        // F04：成功通知在 catch 之外——OnExecuted 抛异常不触发 OnFailed、观测不悬挂
        CompleteCommandSuccess(interceptors, in context, observation, startTimestamp, rows);
        return rows;
    }

    /// <summary>读命令内核：归一 → 拦截 OnExecuting → 执行（同步/异步分流）→ 判死。
    /// 成功时返回 reader 与完成句柄——调用方物化完成后调 <c>Completion.Complete(行数)</c>，
    /// 物化异常时调 <c>Completion.Fail(ex)</c>；流式入口在枚举释放时回填已读行数。
    /// F08：打开 reader 阶段同样在本次尝试内核内做超时归一。</summary>
    internal async ValueTask<CommandReader> ExecuteReaderCoreAsync(
        DbCommand command, CommandContext context, CancellationToken ct)
    {
        TProvider.NormalizeCommandParameters(command);
        bool intercept = ShouldInterceptCommands(in context);
        List<ICommandInterceptor>? interceptors = intercept ? _commandInterceptors : null;
        QueryObservation? observation = BeginCommandObservation(in context);
        long startTimestamp = interceptors is not null || observation is not null
            ? Stopwatch.GetTimestamp()
            : 0;
        int timeoutSeconds = command.CommandTimeout;
        long timeoutStart = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, timeoutSeconds));
        CommandCompletion completion = new(interceptors, in context, observation, startTimestamp);
        try
        {
            // F04：OnExecuting 进 try——其异常使命令失败（契约），观测收尾与 OnFailed 配对
            if (interceptors is not null)
            {
                for (int i = 0; i < interceptors.Count; i++)
                    interceptors[i].OnExecuting(in context);
            }
            DbDataReader reader = TProvider.PreferSynchronousIo
                ? ExecuteReaderSync(command, ct)
                : await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            // F08：MySQL 成功路径的耗时越线判定；越线时释放 reader 后抛超时（失败收尾走 catch）
            try
            {
                _ = CommandTimeoutNormalizer.Complete(0, timeoutStart, timeoutSeconds);
            }
            catch
            {
                try { await reader.DisposeAsync().ConfigureAwait(false); }
                catch { /* 释放失败保留超时异常为主异常 */ }
                throw;
            }
            return new CommandReader
            {
                Reader = reader,
                Completion = completion,
                TimeoutStartTimestamp = timeoutStart,
                TimeoutSeconds = timeoutSeconds,
            };
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(exception, timeoutStart, timeoutSeconds);
            completion.Fail(finalException, cancelled: CommandOutcome(finalException, ct) == "cancelled");
            RethrowPreservingStack(finalException);
            throw; // 不可达
        }
    }

    /// <summary>标量内核：归一 → 拦截 OnExecuting → 执行（同步/异步分流）→ 判死 → 完成通知。
    /// 标量可视为"无行物化"的读——完成在返回前触发（Rows = null）。
    /// F08：超时归一（D4 解包 / MySQL D7 耗时判定）在本次尝试内核内单点完成。</summary>
    internal async ValueTask<object?> ExecuteScalarCoreAsync(
        DbCommand command, CommandContext context, CancellationToken ct)
    {
        TProvider.NormalizeCommandParameters(command);
        bool intercept = ShouldInterceptCommands(in context);
        List<ICommandInterceptor>? interceptors = intercept ? _commandInterceptors : null;
        QueryObservation? observation = BeginCommandObservation(in context);
        long startTimestamp = interceptors is not null || observation is not null
            ? Stopwatch.GetTimestamp()
            : 0;
        int timeoutSeconds = command.CommandTimeout;
        long timeoutStart = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, timeoutSeconds));
        try
        {
            if (interceptors is not null)
            {
                for (int i = 0; i < interceptors.Count; i++)
                    interceptors[i].OnExecuting(in context);
            }
            object? value = TProvider.PreferSynchronousIo
                ? ExecuteScalarSync(command, ct)
                : await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            // F08：MySQL 成功路径的耗时越线判定（部分结果不得当成功返回）
            _ = CommandTimeoutNormalizer.Complete(0, timeoutStart, timeoutSeconds);
            // F04：成功通知在 catch 之外（OnExecuted 异常不触发 OnFailed、观测不悬挂）
            CompleteCommandSuccess(interceptors, in context, observation, startTimestamp, null);
            return value;
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(exception, timeoutStart, timeoutSeconds);
            ThrowKernelFailure(finalException, interceptors, in context, observation, ct);
            return null;
        }
    }

    /// <summary>读内核（物化）：打开 reader → 物化 → 成功回填行数 / 异常回填失败并判死。
    /// <para><b>Q01a（2026-12-12 全量重读审计缺陷 Q1 / L4）</b>：此前全仓只有存储过程一处调用
    /// <see cref="CommandCompletion.Fail"/>，列表、首行与流式入口在物化阶段抛异常时 OnFailed
    /// 不触发、观测 Activity 不收尾、连接判死也不置位（同族漏修的历史反复出现）。本方法是
    /// 「打开 reader、物化、Complete 或 Fail」的唯一实现点——入口只提供物化策略。</para>
    /// <para><b>与 OnExecuted 的异常契约</b>：<c>Complete</c> 在 catch 之外——OnExecuted 抛出的
    /// 异常按契约传播给调用方，不进本方法的失败路径（不触发 OnFailed、不判死；F04 同口径）。</para>
    /// <para><b>F08（2026-12-25）</b>：读阶段异常与打开阶段同口径归一——计时起点沿用读内核
    /// 本次尝试的 <see cref="CommandReader.TimeoutStartTimestamp"/>，OnFailed 收到归一异常。</para></summary>
    internal async ValueTask<TResult> ExecuteReaderMaterializeAsync<TMaterializer, TState, TResult>(
        DbCommand command, CommandContext context, TState state, CancellationToken ct)
        where TMaterializer : IReaderMaterializer<TState, TResult>
    {
        CommandReader execution = await ExecuteReaderCoreAsync(command, context, ct).ConfigureAwait(false);
        TResult result;
        try
        {
            await using DbDataReader reader = execution.Reader;
            result = await TMaterializer.MaterializeAsync(reader, state, ct).ConfigureAwait(false);
            // F08：读阶段完成后的 MySQL 耗时越线判定（越线按失败走 Fail 后抛出）
            _ = CommandTimeoutNormalizer.Complete(0, execution.TimeoutStartTimestamp, execution.TimeoutSeconds);
        }
        catch (Exception exception)
        {
            // 读阶段失败与打开失败同口径：连接类故障判死（MarkConnectionPoisoned 内置过滤），
            // OnFailed 与观测收尾由 Fail 承担（用户取消记 cancelled）；先做超时归一。
            Exception finalException = NormalizeKernelFailure(
                exception, execution.TimeoutStartTimestamp, execution.TimeoutSeconds);
            execution.Completion.Fail(finalException, cancelled: CommandOutcome(finalException, ct) == "cancelled");
            RethrowPreservingStack(finalException);
            throw; // 不可达
        }
        execution.Completion.Complete(TMaterializer.RowCount(result));
        return result;
    }

    /// <summary>F04（2026-12-09，P1-02）：单命令成功收尾——观测先记 success（Activity/指标
    /// 不悬挂），再通知 OnExecuted。<see cref="ICommandInterceptor.OnExecuted"/> 抛出的异常
    /// 按契约传播给调用方，但不进入执行的异常 catch（命令已成功，不得误报 OnFailed、不得把
    /// 已成功命令误判为连接故障）。</summary>
    private static void CompleteCommandSuccess(
        List<ICommandInterceptor>? interceptors, in CommandContext context,
        QueryObservation? observation, long startTimestamp, int? rows)
    {
        observation?.Complete("success");
        if (interceptors is null) return;
        var result = new CommandResult
        {
            Elapsed = Stopwatch.GetElapsedTime(startTimestamp),
            Rows = rows,
        };
        for (int i = 0; i < interceptors.Count; i++)
            interceptors[i].OnExecuted(in context, in result);
    }

    /// <summary>F04：批写成功收尾——每子命令上下文各通知一次 OnExecuted（Rows = 整批行数）。</summary>
    private static void CompleteBatchCommandSuccess(
        List<ICommandInterceptor>? interceptors, in CommandContext context,
        DbBatchCommandCollection commands, QueryObservation? observation, long startTimestamp, int rows)
    {
        observation?.Complete("success");
        if (interceptors is null) return;
        var result = new CommandResult
        {
            Elapsed = Stopwatch.GetElapsedTime(startTimestamp),
            Rows = rows,
        };
        for (int i = 0; i < commands.Count; i++)
        {
            CommandContext itemContext = ForBatchCommand(in context, commands[i]);
            for (int j = 0; j < interceptors.Count; j++)
                interceptors[j].OnExecuted(in itemContext, in result);
        }
    }

    /// <summary>批写内核（DbBatch）：逐 BatchCommand 归一并逐命令触发 OnExecuting；执行后逐命令
    /// OnExecuted（Rows = 整批受影响行数）。批量语义按数据库命令计数，不逐行。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "批内核的拦截三段（OnExecuting 逐命令 / 执行 / 成功或失败逐命令通知）"
            + "是批量语义的固有结构；拆分只会把同一组循环移到辅助方法，不降低认知负担。")]
    internal async ValueTask<int> ExecuteBatchRowsCoreAsync(
        DbBatch batch, CommandContext context, CancellationToken ct)
    {
        NormalizeBatchCommands(batch);
        bool intercept = ShouldInterceptCommands(in context);
        List<ICommandInterceptor>? interceptors = intercept ? _commandInterceptors : null;
        QueryObservation? observation = BeginCommandObservation(in context);
        long startTimestamp = interceptors is not null || observation is not null
            ? Stopwatch.GetTimestamp()
            : 0;
        DbBatchCommandCollection commands = batch.BatchCommands;
        // 超时窗口取批自身的 Timeout（DbBatch 默认 30s；builder/会话会显式赋值）。
        int timeoutSeconds = batch.Timeout;
        long timeoutStart = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, timeoutSeconds));
        int rows;
        try
        {
            // F04：OnExecuting 进 try——其异常使命令失败（契约），观测收尾与 OnFailed 配对
            if (interceptors is not null)
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    CommandContext itemContext = ForBatchCommand(in context, commands[i]);
                    for (int j = 0; j < interceptors.Count; j++)
                        interceptors[j].OnExecuting(in itemContext);
                }
            }
            rows = TProvider.PreferSynchronousIo
                ? ExecuteBatchSync(batch, ct)
                : await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // F08：MySQL 成功路径的耗时越线判定
            rows = CommandTimeoutNormalizer.Complete(rows, timeoutStart, timeoutSeconds);
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(exception, timeoutStart, timeoutSeconds);
            if (interceptors is not null)
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    CommandContext itemContext = ForBatchCommand(in context, commands[i]);
                    FailCommand(interceptors, in itemContext, finalException);
                }
            }
            observation?.Complete(CommandOutcome(finalException, ct));
            RethrowPreservingStack(finalException);
            throw; // 不可达
        }
        // F04：成功通知在 catch 之外（OnExecuted 异常不触发 OnFailed、观测不悬挂）
        CompleteBatchCommandSuccess(interceptors, in context, commands, observation, startTimestamp, rows);
        return rows;
    }

    /// <summary>批读内核（DbBatch + reader）：逐 BatchCommand 触发 OnExecuting；成功时返回
    /// reader 与完成句柄（物化完成后回填整批行数）。</summary>
    internal async ValueTask<CommandReader> ExecuteBatchReaderCoreAsync(
        DbBatch batch, CommandContext context, CancellationToken ct)
    {
        NormalizeBatchCommands(batch);
        bool intercept = ShouldInterceptCommands(in context);
        List<ICommandInterceptor>? interceptors = intercept ? _commandInterceptors : null;
        QueryObservation? observation = BeginCommandObservation(in context);
        long startTimestamp = interceptors is not null || observation is not null
            ? Stopwatch.GetTimestamp()
            : 0;
        DbBatchCommandCollection commands = batch.BatchCommands;
        CommandCompletion completion = new(interceptors, in context, observation, startTimestamp);
        int timeoutSeconds = batch.Timeout;
        long timeoutStart = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, timeoutSeconds));
        try
        {
            // F04：OnExecuting 进 try——其异常使命令失败（契约），观测收尾与 OnFailed 配对
            if (interceptors is not null)
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    CommandContext itemContext = ForBatchCommand(in context, commands[i]);
                    for (int j = 0; j < interceptors.Count; j++)
                        interceptors[j].OnExecuting(in itemContext);
                }
            }
            DbDataReader reader = TProvider.PreferSynchronousIo
                ? ExecuteBatchReaderSync(batch, ct)
                : await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            // F08：MySQL 成功路径的耗时越线判定；越线时释放 reader 后抛超时
            try
            {
                _ = CommandTimeoutNormalizer.Complete(0, timeoutStart, timeoutSeconds);
            }
            catch
            {
                try { await reader.DisposeAsync().ConfigureAwait(false); }
                catch { /* 释放失败保留超时异常为主异常 */ }
                throw;
            }
            return new CommandReader
            {
                Reader = reader,
                Completion = completion,
                TimeoutStartTimestamp = timeoutStart,
                TimeoutSeconds = timeoutSeconds,
            };
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(exception, timeoutStart, timeoutSeconds);
            completion.Fail(finalException, cancelled: CommandOutcome(finalException, ct) == "cancelled");
            RethrowPreservingStack(finalException);
            throw; // 不可达
        }
    }

    /// <summary>批读内核（物化，Q01b）：批 reader 打开 → 物化 → 成功回填行数 / 异常 Fail + 判死。
    /// 多结果集的逐结果集编排由物化策略承担（<see cref="QueryPipeline{TProvider}"/>），内核只
    /// 负责收尾配对——与单命令 <see cref="ExecuteReaderMaterializeAsync{TMaterializer,TState,TResult}"/>
    /// 同口径。</summary>
    internal async ValueTask<TResult> ExecuteBatchReaderMaterializeAsync<TMaterializer, TState, TResult>(
        DbBatch batch, CommandContext context, TState state, CancellationToken ct)
        where TMaterializer : IReaderMaterializer<TState, TResult>
    {
        CommandReader execution = await ExecuteBatchReaderCoreAsync(batch, context, ct).ConfigureAwait(false);
        TResult result;
        try
        {
            await using DbDataReader reader = execution.Reader;
            result = await TMaterializer.MaterializeAsync(reader, state, ct).ConfigureAwait(false);
            // F08：读阶段完成后的 MySQL 耗时越线判定（越线按失败走 Fail 后抛出）
            _ = CommandTimeoutNormalizer.Complete(0, execution.TimeoutStartTimestamp, execution.TimeoutSeconds);
        }
        catch (Exception exception)
        {
            Exception finalException = NormalizeKernelFailure(
                exception, execution.TimeoutStartTimestamp, execution.TimeoutSeconds);
            execution.Completion.Fail(finalException, cancelled: CommandOutcome(finalException, ct) == "cancelled");
            RethrowPreservingStack(finalException);
            throw; // 不可达
        }
        execution.Completion.Complete(TMaterializer.RowCount(result));
        return result;
    }

    /// <summary>批内单命令的 context 视图：Sql/Parameters 换成该 BatchCommand 的，其余维度沿用外层。</summary>
    private static CommandContext ForBatchCommand(in CommandContext context, DbBatchCommand command)        => new()
        {
            Sql = command.CommandText,
            Parameters = command.Parameters,
            Kind = context.Kind,
            Dialect = context.Dialect,
            InTransaction = context.InTransaction,
            IsReadRoute = context.IsReadRoute,
            IsInternal = context.IsInternal,
            SensitiveParameterMasks = context.SensitiveParameterMasks,
            Tracing = context.Tracing,
            Metrics = context.Metrics,
            MetricName = context.MetricName,
            Operation = context.Operation,
        };

    /// <summary>观测结果分类（P1-6）：用户取消（token 已置位）记 cancelled，其余失败记 error——
    /// 与 builder 既有口径一致（WithMetrics 的取消维度在观测归内核后必须保留）。</summary>
    private static string CommandOutcome(Exception exception, CancellationToken ct)
        => exception is OperationCanceledException && ct.IsCancellationRequested ? "cancelled" : "error";

    private static void FailCommand(
        List<ICommandInterceptor>? interceptors, in CommandContext context, Exception exception)
    {
        if (interceptors is null) return;
        for (int i = 0; i < interceptors.Count; i++)
        {
            try { interceptors[i].OnFailed(in context, exception); }
            catch { PalORMMetrics.RecordInterceptorOnErrorFailure(); }
        }
    }

    // 同步执行原语（内核专用）——独立非 async 方法承载，避免 CA1849/S6966；
    // PreferSynchronousIo 方言（SQLite）走这些路径。
    private static int ExecuteNonQuerySync(DbCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return command.ExecuteNonQuery();
    }

    private static DbDataReader ExecuteReaderSync(DbCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return command.ExecuteReader();
    }

    private static object? ExecuteScalarSync(DbCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return command.ExecuteScalar();
    }

    private static int ExecuteBatchSync(DbBatch batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return batch.ExecuteNonQuery();
    }

    // 同步 reader 打开叶子（独立非 async 方法承载，避免 CA1849/S6966——同
    // StoredProcBuilder 的 M4.2 口径）：PreferSynchronousIo 方言（SQLite）走此路。
    private static DbDataReader ExecuteBatchReaderSync(DbBatch batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return batch.ExecuteReader();
    }
}

/// <summary>读内核物化策略点（Q01a）：static abstract 泛型静态分派，JIT 按策略类型特化，
/// 无委托与闭包分配。实现类型为各读入口的私有 struct——新增读入口只需实现本接口并把
/// 物化逻辑放进 <see cref="MaterializeAsync"/>，收尾与判死不再由入口各自实现。</summary>
internal interface IReaderMaterializer<TState, TResult>
{
    /// <summary>物化（逐行读取并构造返回值）。抛出的异常按读阶段失败处理（OnFailed + 判死）。</summary>
    static abstract ValueTask<TResult> MaterializeAsync(
        DbDataReader reader, TState state, CancellationToken ct);

    /// <summary>成功通知的行数（列表 = Count、首行 = 已读行数、流式 = 已交付行数）。</summary>
    static abstract int RowCount(TResult result);
}
