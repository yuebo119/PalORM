using System.Data.Common;
using System.Runtime.ExceptionServices;

namespace PalORM;

/// <summary>多结果集读取器——QueryMultipleAsync 返回。
/// <para><b>为什么自己管理生命周期</b>: DbDataReader 在使用期间必须保持连接打开。
/// GridReader 同时拥有 DbCommand 和 DbDataReader——DisposeAsync 时先关 reader 再关 command。</para>
/// <para>同一实例仅允许一个活动读取；释放会等待活动读取完成，并拒绝后续读取。</para></summary>
public sealed class GridReader : IAsyncDisposable
{
    private readonly DbDataReader _reader;
    private readonly DbCommand _command;
    private readonly DbConnection? _connection;
    private readonly Func<DbConnection, bool, ValueTask>? _readConnReturner;
    private readonly IQuerySessionResilience? _session;
    private readonly SessionOperationState.SessionOperationLease _operation;
    private readonly SessionOperationState? _operationState;
    private readonly QueryObservation? _observation;
    // Q12（2026-12-12 全量重读审计缺陷 L1/L2）：会话内核的收尾对象——流式多结果集的
    // 命令级事件与观测收尾由它承担（Dispose 时 Complete/Fail）。无会话（builder 直连）时
    // 为 default（空操作），观测由 _observation 完成。
    private readonly CommandCompletion _completion;
    private int _totalRows;
    private readonly Lock _sync = new();
    private bool _readActive;
    private TaskCompletionSource? _readDrained;
    private Task? _disposeTask;
    private int _state;
    private bool _healthy = true;
    private readonly bool _validateColumnOrder;
    private readonly bool _mapQueryColumnsByName;
    private readonly bool _syncRowRead;
    private bool _hasResultSet = true;
    /// <summary>R2（2026-12-15）：命令终态——0=未定、1=已 Complete、2=已 Fail。首次失败后的
    /// Dispose 只收资源，不得再发 Complete（原实现先 Fail 再 Complete 双重通知）。</summary>
    private int _terminalState;

    internal readonly record struct GridReaderContext(
        CommandCompletion Completion = default,
        QueryObservation? Observation = null,
        SessionOperationState.SessionOperationLease Operation = default,
        bool ValidateColumnOrder = false,
        SessionOperationState? OperationState = null,
        bool SyncRowRead = false,
        DbConnection? Connection = null,
        Func<DbConnection, bool, ValueTask>? ReadConnReturner = null,
        IQuerySessionResilience? Session = null,
        bool MapQueryColumnsByName = false);

    internal GridReader(DbDataReader reader, DbCommand command,
        CommandCompletion completion,
        QueryObservation? observation = null,
        SessionOperationState.SessionOperationLease operation = default,
        bool validateColumnOrder = false,
        SessionOperationState? operationState = null,
        bool syncRowRead = false)
        : this(reader, command, new GridReaderContext(
            completion, observation, operation, validateColumnOrder, operationState, syncRowRead))
    {
    }

    internal GridReader(DbDataReader reader, DbCommand command, in GridReaderContext context)
    {
        _reader = reader;
        _command = command;
        _completion = context.Completion;
        _observation = context.Observation;
        _operation = context.Operation;
        _validateColumnOrder = context.ValidateColumnOrder;
        _mapQueryColumnsByName = context.MapQueryColumnsByName;
        _operationState = context.OperationState;
        _syncRowRead = context.SyncRowRead;
        _connection = context.Connection;
        _readConnReturner = context.ReadConnReturner;
        _session = context.Session;
    }

    /// <summary>读取当前结果集。</summary>
    public async ValueTask<List<T>> ReadAsync<T>(CancellationToken ct = default) where T : class
    {
        // ITM-813（r23 实修）+ ITM-882（r24 补全）：EnterRead 移入 try——_state!=0 时它抛
        // ObjectDisposedException，原形态该路径不过 catch → _observation.Complete 永不执行 →
        // 已 StartActivity 的 Activity 不 Dispose、Activity.Current 不还原（后续无关操作挂错父级）。
        // ITM-882 第二面：EnterRead 被拒（并发读/已释放）时本次未登记 _activeRead，
        // finally 的 ExitRead 若无条件执行会误清他人的活动读标记并提前 TrySetResult——
        // 打开"第三个调用趁窗口并发进 _reader"的数据竞争。entered 标记保证只在
        // 成功登记后配对退出（两个读取入口同款形态）。
        bool entered = false;
        try
        {
            EnterRead();
            entered = true;
            // L2（2026-12-06）：优先复用 EntityInfoCache 统一强类型槽（命中零字典查找、零
            // castclass）；无会话预热路径（直接构造的 GridReader）回退注册表字典，行为不变。
            Func<DbDataReader, T> factory = EntityInfoCache.GetTyped<T>()?.RowFactory
                ?? (PalORM_Runtime.RowFactories.TryGetValue(typeof(T), out object? rawFactory)
                    ? (Func<DbDataReader, T>)rawFactory
                    : throw new InvalidOperationException($"Type '{typeof(T).Name}' not registered."));
            if (_mapQueryColumnsByName)
                factory = NameBoundRowReader<T>.Wrap(factory);
            // ITM-748：越界读取明确失败，避免调用方把"无更多结果集"当成"该集合为空"
            if (!_hasResultSet)
                throw new InvalidOperationException(
                    "No more result sets are available on this GridReader; the query returned fewer result " +
                    "sets than read. Check the number and order of ReadAsync calls against the SQL.");

            ColumnOrderValidator.Validate<T>(_reader, _validateColumnOrder && !_mapQueryColumnsByName);
            List<T> list = await ResultListReader.ReadAllAsync(
                _reader, factory, 16, ct, syncRead: _syncRowRead).ConfigureAwait(false);
            _totalRows += list.Count;   // Q12：收尾回填的行数（多结果集累计）

            _hasResultSet = await _reader.NextResultAsync(ct).ConfigureAwait(false);
            return list;
        }
        catch (Exception exception)
        {
            RecordReadFailure(exception, ct);
            throw;
        }
        finally
        {
            if (entered) ExitRead();
        }
    }

    /// <summary>读取当前结果集第一行（不物化全量）。</summary>
    public async ValueTask<T?> ReadFirstAsync<T>(CancellationToken ct = default) where T : class
    {
        // ITM-882（r24）：ITM-813 在 ReadAsync 修掉的形态在此原样残留——EnterRead 在 try 外，
        // 被拒路径绕过 catch（观测不 Complete）。与 ReadAsync 同款 entered 两面形态。
        bool entered = false;
        try
        {
            EnterRead();
            entered = true;
            // L2（2026-12-06）：优先复用 EntityInfoCache 统一强类型槽（命中零字典查找、零
            // castclass）；无会话预热路径（直接构造的 GridReader）回退注册表字典，行为不变。
            Func<DbDataReader, T> factory = EntityInfoCache.GetTyped<T>()?.RowFactory
                ?? (PalORM_Runtime.RowFactories.TryGetValue(typeof(T), out object? rawFactory)
                    ? (Func<DbDataReader, T>)rawFactory
                    : throw new InvalidOperationException($"Type '{typeof(T).Name}' not registered."));
            if (_mapQueryColumnsByName)
                factory = NameBoundRowReader<T>.Wrap(factory);
            // ITM-748：越界读取明确失败（同 ReadAsync）
            if (!_hasResultSet)
                throw new InvalidOperationException(
                    "No more result sets are available on this GridReader; the query returned fewer result " +
                    "sets than read. Check the number and order of ReadFirstAsync calls against the SQL.");

            ColumnOrderValidator.Validate<T>(_reader, _validateColumnOrder && !_mapQueryColumnsByName);
            Func<DbDataReader, T> typedFactory = factory;
            // DIG-E6（2026-11-24）：与 ReadAsync 的 syncRead 分流对齐——进程内引擎首行读
            // 同样免除驱动异步外壳开销。
            bool hasRow;
            if (_syncRowRead)
                hasRow = ReadRowSynchronously(_reader, ct);
            else
                hasRow = await _reader.ReadAsync(ct).ConfigureAwait(false);
            if (hasRow)
            {
                T result = typedFactory(_reader);
                _totalRows += 1;   // Q12：首行读取计入行数
                _hasResultSet = await _reader.NextResultAsync(ct).ConfigureAwait(false);
                return result;
            }
            _hasResultSet = await _reader.NextResultAsync(ct).ConfigureAwait(false);
            return default;
        }
        catch (Exception exception)
        {
            RecordReadFailure(exception, ct);
            throw;
        }
        finally
        {
            if (entered) ExitRead();
        }
    }

    /// <summary>F09（2026-12-09，P1-07）：读失败归类——调用方取消与调用方错误（越界读）
    /// <b>不损坏连接</b>：<c>_healthy</c> 保持 true，池化读连接归还空闲栈；连接故障
    /// （驱动判定，经 <see cref="IQuerySessionResilience.MarkConnectionPoisoned"/> 内置
    /// IsConnectionFailure 过滤）才丢弃。原实现无条件置不健康，一次取消即让池化读连接被丢弃。
    /// <para>Q12：命令级失败收尾（OnFailed + 内核观测）由 <see cref="CommandCompletion.Fail"/>
    /// 承担；无会话路径的 <see cref="QueryObservation"/> 本地收尾保留（default 收尾为空操作）。</para></summary>
    private void RecordReadFailure(Exception exception, CancellationToken ct)
    {
        bool callerFault = exception is OperationCanceledException
            || (exception is InvalidOperationException invalid
                && invalid.Message.Contains("No more result sets", StringComparison.Ordinal));
        if (!callerFault)
            _healthy = false;
        _session?.MarkConnectionPoisoned(exception);
        if (Interlocked.CompareExchange(ref _terminalState, 2, 0) != 0)
            return;
        _completion.Fail(
            exception,
            cancelled: exception is OperationCanceledException && ct.IsCancellationRequested);
        _observation?.Complete(exception is OperationCanceledException && ct.IsCancellationRequested
            ? "cancelled"
            : "error");
    }

    /// <summary>等待活动读取完成后逐级释放 reader/command/connection/session 租约。
    /// <para><b>调用方契约</b>: 必须释放（推荐 await using）。非事务流中忘记释放时，
    /// 操作租约永不退出——会话后续操作明确失败，读路由自有连接依赖 GC 终结器兜底回收。</para>
    /// <para>等待活动读取时不传递取消：活动 ReadAsync 因网络阻塞时以其自身 ct 为准（文档化设计取舍）。</para></summary>
    public ValueTask DisposeAsync()
    {
        Task activeRead;
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _state = 1;
            // R3（2026-10-12）：等待 TCS 惰性创建（SessionOperationState v4.5 同型）——原每次
            // EnterRead 都 new 一个 TCS，顺序消费（无人等待）纯属白付（约 80B/结果集）。
            activeRead = _readActive
                ? (_readDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                : Task.CompletedTask;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
        }

        _ = DisposeAndCompleteAsync(activeRead, completion);
        return new ValueTask(completion.Task);
    }

    private void EnterRead()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_state != 0, this);
            if (_readActive)
                throw new InvalidOperationException("GridReader already has an active read operation.");
            _readActive = true;
        }
    }

    private void ExitRead()
    {
        TaskCompletionSource? drained;
        lock (_sync)
        {
            _readActive = false;
            drained = _readDrained;
            if (drained is not null) _readDrained = null;
        }
        drained?.TrySetResult();
    }

    private async Task DisposeAndCompleteAsync(
        Task activeRead,
        TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync(activeRead).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeCoreAsync(Task activeRead)
    {
        // R2 修复：对齐 SessionOperationState 的超时保护——活动 ReadAsync 网络阻塞时
        // 无超时的 await 会导致 DisposeAsync 永久挂起，await using 卡死。
        // 使用会话实例的 DisposeWaitTimeout（默认 5 分钟）+ 超时诊断异常。
        // ITM-629：单读入局部。ITM-647(r4)：超时不再前置 throw——原路径 reader/command/
        // lease/operation 四级均未释放且观测挂起。改为记录挂起异常，先走完统一清理链再抛。
        // ITM-793(r21)：防御包裹——WaitForActiveReadAsync 正常只返回 TimeoutException 包装；
        // 若 activeRead TCS 异常传播（当前无写入点，结构性防御），原样抛出会跳过下方四级
        // 清理链。捕获后与挂起异常同路径处理（先清理再抛）。
        Exception? hangException;
        try
        {
            hangException = await WaitForActiveReadAsync(activeRead).ConfigureAwait(false);
        }
        catch (Exception waitFailure)
        {
            hangException = waitFailure;
        }
        Exception? cleanupException = null;
        cleanupException = await DisposeStepAsync(static r => r._reader.DisposeAsync(), this, cleanupException, null)
            .ConfigureAwait(false);
        cleanupException = await DisposeStepAsync(
            static r => r._command.DisposeAsync(), this, cleanupException, "PalORM.CommandCleanupException")
            .ConfigureAwait(false);
        if (_connection is not null && _readConnReturner is not null)
        {
            bool connectionHealthy = _healthy && hangException is null && cleanupException is null;
            cleanupException = await DisposeStepAsync(
                r => r._readConnReturner!(r._connection!, connectionHealthy),
                this, cleanupException, "PalORM.ConnectionReturnCleanupException").ConfigureAwait(false);
        }
        cleanupException = await DisposeStepAsync(
            static r => r._operation.DisposeAsync(), this, cleanupException, "PalORM.OperationCleanupException")
            .ConfigureAwait(false);

        lock (_sync) _state = 2;
        // ITM-647(r4)：挂起（等待超时）优先于清理异常抛出——它是根因
        Exception? fatal = hangException ?? cleanupException;
        if (fatal is not null)
        {
            // Q12：失败收尾（OnFailed + 内核观测）优先于本地观测（两条路径各完成一份，
            // default 收尾为空操作不会重复触发拦截器）。R2：已失败过不重复通知。
            if (Interlocked.CompareExchange(ref _terminalState, 2, 0) == 0)
            {
                _completion.Fail(fatal, cancelled: false);
                _observation?.Complete("error");
            }
            ExceptionDispatchInfo.Capture(fatal).Throw();
        }

        // Q12：成功收尾——行数为多结果集累计（无会话路径 default 收尾为空操作，
        // 观测仍由 _observation 完成）。R2：读失败已发 Fail 时这里只收资源、不再发 Complete。
        if (Interlocked.CompareExchange(ref _terminalState, 1, 0) == 0)
        {
            _completion.Complete(_totalRows);
            _observation?.Complete("success");
        }
    }

    private static async ValueTask<Exception?> DisposeStepAsync(
        Func<GridReader, ValueTask> step, GridReader self, Exception? existing, string? dataKey)
    {
        try
        {
            await step(self).ConfigureAwait(false);
            return existing;
        }
        catch (Exception exception)
        {
            // S06（2026-12-10）：统一异常保留语义（首次精确键、后续 {key}{n} 不覆盖）——
            // 原实现同键直接覆盖，多次清理失败只留最后一条。
            return ExceptionBag.Attach(existing, exception, dataKey ?? "PalORM.GridCleanupException");
        }
    }

    /// <summary>有界等待活动 ReadAsync（ITM-629 单读 + ITM-647 超时转挂起异常不前置抛）。
    /// 评审 2026-09-02：超时上限改读会话实例状态（原静态可变已结构化，见
    /// SessionOperationState.DisposeWaitTimeout）；无状态引用的兼容构造回退默认值。
    /// r5-A1：单读局部保留为防御习惯。</summary>
    private async Task<Exception?> WaitForActiveReadAsync(Task activeRead)
    {
        TimeSpan waitTimeout = _operationState?.DisposeWaitTimeout
            ?? SessionOperationState.DefaultDisposeWaitTimeout;
        try
        {
            await activeRead.WaitAsync(waitTimeout).ConfigureAwait(false);
            return null;
        }
        catch (TimeoutException)
        {
            return new InvalidOperationException(
                $"GridReader Dispose timed out after {waitTimeout} "
                + "waiting for an active ReadAsync to complete. "
                + "Ensure all ReadAsync calls complete before disposing the GridReader.");
        }
    }

    // DIG-E6：首行读的同步叶子——与 ResultListReader.ReadSync 同构。
    private static bool ReadRowSynchronously(System.Data.Common.DbDataReader reader, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reader.Read();
    }
}
