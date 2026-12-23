#pragma warning disable CS0618 // IQueryInterceptor/DbOptions.Interceptors 自 7.2.0 标 Obsolete（v9 删除）；框架内部保留既有覆盖面
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;

namespace PalORM;

/// <summary><b>读批</b>管道（QueryPipeline = 读批；写批见 <c>SessionBatch</c>）——
/// 请求级只读查询把多条彼此独立的查询合并为一次数据库往返。
/// <para><b>为什么需要</b>：远程数据库的请求延迟由往返次数主导。本机实测 PostgreSQL 4 条
/// 独立单键查询，顺序执行 232~340 µs/条，经 <c>NpgsqlBatch</c> 单次往返降到 73~118 µs/条
/// （约 3 倍）。批量写已有 <c>SessionBatch</c>，本类型补的是读侧且返回类型化结果。</para>
/// <para><b>语义契约</b>：① 只读（Query/QueryFirst/Count），写操作仍走 <c>ExecuteUpdateAsync</c>/
/// <c>SessionBatch</c>；② 结果按入队顺序存放，<c>ExecuteAsync</c> 完成后经各句柄的
/// <c>Value</c> 读取；③ 每个 builder 只允许入队一次，入队即视为被消费（参数对象会挂到批命令上，
/// 不得再执行同一 builder）；④ 活动事务绑定到整批；⑤ 默认过滤/租户条件随 builder 的
/// SQL 一起进入批命令；⑥ 拦截器按逻辑查询逐个通知（OnBefore 在执行前一次、OnAfter 携带该
/// 结果集行数、OnError 覆盖整批失败）。</para>
/// <para><b>能力门禁</b>：Provider 未声明 <see cref="IDbProvider.SupportsQueryPipeline"/> 时回退
/// 顺序执行（SQLite 当前即此路径，语义一致、无往返收益）。<c>AsPrepared</c>/
/// <c>ForRead</c>/builder 级 <c>WithTransaction</c> 在管道内不受支持——入队时明确拒绝，避免静默丢弃。
/// <c>WithTracing</c>/<c>WithMetrics</c> 受支持：各入队 builder 的开关合并为批级开关，由统一内核
/// 发射一份批级观测（P1-6，2026-12-06）。</para>
/// <para><b>线程安全</b>：实例非线程安全（入队/执行/释放应在单异步流上顺序进行）。</para></summary>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public sealed class QueryPipeline<TProvider> : IDisposable
    where TProvider : IDbProvider
{
    private readonly DataSession<TProvider> _session;
    private readonly long _sessionRentEpoch;
    private readonly List<PipelineItem> _items = [];
    private object?[] _results = [];
    private long[] _scalarResults = [];
    private bool _executed;
    private bool _executionSucceeded;
    private bool _disposed;
    /// <summary>管道级观测开关（P1-6，2026-12-06）：入队 builder 的 WithTracing/WithMetrics
    /// 合并为批级开关（任一项开启即开启），由内核统一发射一份批级观测——原实现直接拒绝，
    /// 与单查询入口对开关的响应相反。</summary>
    private bool _tracing;
    private bool _metrics;
    private string? _metricName;
    /// <summary>管道级掩码合并表（各入队 builder 的敏感列掩码取并集；批级命令上下文只有一份，
    /// 逐项掩码仍经 <see cref="QueryContext"/> 精确传递）。</summary>
    private Dictionary<string, string>? _sensitiveMasks;

    internal QueryPipeline(DataSession<TProvider> session)
    {
        _session = session;
        _sessionRentEpoch = session.RentEpoch;
    }

    /// <summary>入队一条返回实体列表的查询。</summary>
    /// <typeparam name="T">实体或投影类型。</typeparam>
    /// <param name="builder">由 <c>From&lt;T&gt;()</c> 创建的查询构建器（入队后不得再次执行）。</param>
    /// <returns>执行完成前为未就绪状态的类型化结果句柄。</returns>
    public PipelineQuery<T, TProvider> Query<T>(QueryBuilder<T> builder)
        where T : class, new()
    {
        int index = Add(builder, PipelineKind.List);
        return new PipelineQuery<T, TProvider>(this, index);
    }

    /// <summary>入队一条只取首行的查询（SQL 自动追加 <c>Take(1)</c>，避免服务端多传行）。</summary>
    /// <typeparam name="T">实体或投影类型。</typeparam>
    /// <param name="builder">由 <c>From&lt;T&gt;()</c> 创建的查询构建器（入队后不得再次执行）。</param>
    /// <returns>执行完成前为未就绪状态的类型化结果句柄；无行时 <c>Value</c> 为 null。</returns>
    public PipelineFirst<T, TProvider> QueryFirst<T>(QueryBuilder<T> builder)
        where T : class, new()
    {
        QueryBuilder<T> limited = builder.Take(1);
        int index = Add(limited, PipelineKind.First);
        return new PipelineFirst<T, TProvider>(this, index);
    }

    /// <summary>入队一条 COUNT 查询（复用 builder 的过滤/分组/Join 语义）。</summary>
    /// <typeparam name="T">实体或投影类型。</typeparam>
    /// <param name="builder">由 <c>From&lt;T&gt;()</c> 创建的查询构建器（入队后不得再次执行）。</param>
    /// <returns>执行完成前为未就绪状态的计数句柄。</returns>
    public PipelineScalar<TProvider> Count<T>(QueryBuilder<T> builder)
        where T : class, new()
    {
        int index = Add(builder, PipelineKind.Count);
        return new PipelineScalar<TProvider>(this, index);
    }

    /// <summary>入队一条原始 SQL 的结构体投影查询——结果行物化为连续结构体数组（每行零堆对象），
    /// 与实体查询共享同一条批处理管道（Provider 支持时一次往返）。
    /// <para><b>契约</b>：SQL 逐字执行，默认过滤（软删/租户）不适用（与 <c>QueryStructsAsync</c>
    /// 同口径）；结果按序号映射到结构体属性声明序。builder 级配置（缓存/追踪/事务）不参与本入口。</para></summary>
    /// <typeparam name="T">`[Projection]` 结构体类型。</typeparam>
    /// <param name="sql">原始查询 SQL（FormattableString 参数化）。</param>
    /// <returns>执行完成前为未就绪状态的类型化结果句柄。</returns>
    public PipelineStructQuery<T, TProvider> QueryStructs<T>(FormattableString sql)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(sql);
        ValidateAdd();
        // L-3（2026-12-05）：原始 SQL 可任意改写连接态（SET/PRAGMA）——入队即标脏，
        // 池化租出路径据此复位（与 QueryAsync/ExecuteAsync 的标脏口径一致）。
        // S04：按语句首关键字分类——只读查询入队不置脏。
        if (RawSqlClassifier.MayMutateConnectionState(sql.Format))
            _session.MarkConnectionStateUnknownForRawSql(null);
        FormattableCommandSql formattedPipelineSql = FormattableSqlFormatter.FormatCommandSql(sql, 0, TProvider.Dialect);
        string text = formattedPipelineSql.Sql;
        DbParameter[] parameters;
        if (formattedPipelineSql.Plan is { } bindPlan)
        {
            parameters = FormattableBinding.Materialize(bindPlan, new FormattableParameterFactory(
                TProvider.CreateParameter, TProvider.CreateTypedArrayParameter, TProvider.ApplyParameterTypeHint));
        }
        else
        {
            parameters = new DbParameter[sql.ArgumentCount];
            for (int i = 0; i < sql.ArgumentCount; i++)
                parameters[i] = TProvider.CreateParameter(
                    ParameterNameCache.GetName(i), sql.GetArgument(i));
        }
        List<IQueryInterceptor> interceptors = _session.PipelineInterceptors;
        Func<DbDataReader, T> structFactory = DataSession<TProvider>.GetRowFactory<T>();
        var item = new PipelineStructList<T>(
            structFactory, _session.PreferSynchronousRowRead,
            _session.PipelineValidateColumnOrder && !_session.PipelineMapQueryColumnsByName,
            _session.PipelineMapQueryColumnsByName)
        {
            Sql = text,
            Parameters = parameters,
            Context = interceptors.Count > 0 ? new QueryContext(text, parameters) : default,
            Interceptors = interceptors,
            Timeout = _session.PipelineCommandTimeout,
        };
        _items.Add(item);
        return new PipelineStructQuery<T, TProvider>(this, _items.Count - 1);
    }

    /// <summary>执行全部已入队的查询。只能调用一次；未入队任何查询时为空操作。</summary>
    /// <param name="ct">取消令牌（整批生效）。</param>
    /// <exception cref="InvalidOperationException">重复执行、与并行读作用域重叠或 Provider
    /// 批处理返回的结果集数量不足。</exception>
    /// <exception cref="ObjectDisposedException">管道已释放。</exception>
    public async ValueTask ExecuteAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_executed)
            throw new InvalidOperationException("This query pipeline has already been executed.");
        if (_items.Count == 0)
        {
            _executed = true;
            _executionSucceeded = true;
            return;
        }
        if (_session.PipelineParallelReadScopeActive)
            throw new InvalidOperationException(
                "A query pipeline cannot run inside a parallel-read scope; complete that scope first.");
        if (_session.RentEpoch != _sessionRentEpoch)
        {
            throw new InvalidOperationException(
                "The query pipeline was created during a previous rental of this pooled DataSession; "
                + "create a new pipeline for the current rental.");
        }

        // L-8（2026-12-05）：_executed 在租约获取之后置位——EnterPipelineRead 可能因
        // 并行读作用域/活动操作直接抛出（前置检查只覆盖作用域，门禁还有其它拒绝面），
        // 原顺序会让一次失败的启动消耗掉管道的一次性语义。
        using SessionOperationState.SessionOperationLease lease = _session.EnterPipelineRead();
        if (_session.RentEpoch != _sessionRentEpoch)
        {
            throw new InvalidOperationException(
                "The query pipeline was created during a previous rental of this pooled DataSession; "
                + "create a new pipeline for the current rental.");
        }
        _executed = true;
        await _session.RebuildConnectionIfNeededAsync(ct).ConfigureAwait(false);
        DbTransaction? transaction = _session.PipelineTransaction;
        _results = new object?[_items.Count];
        _scalarResults = new long[_items.Count];
        if (TProvider.SupportsQueryPipeline)
            await ExecuteBatchedAsync(_session.PipelineConnection, transaction, ct).ConfigureAwait(false);
        else
        {
            await ExecuteSequentialAsync(transaction, ct).ConfigureAwait(false);
        }
        _executionSucceeded = true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _items.Clear();
        _results = [];
        _scalarResults = [];
    }

    /// <summary>执行已完成的结果取用（句柄内部使用）。</summary>
    internal object? GetResult(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_executionSucceeded)
            throw new InvalidOperationException(
                _executed
                    ? "Query pipeline execution failed; results are unavailable."
                    : "ExecuteAsync must complete before reading pipeline results.");
        return _results[index];
    }

    /// <summary>OPT-15（2026-12-03）：零装箱标量结果取用。</summary>
    internal long GetScalarResult(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_executionSucceeded)
            throw new InvalidOperationException(
                _executed
                    ? "Query pipeline execution failed; results are unavailable."
                    : "ExecuteAsync must complete before reading pipeline results.");
        return _scalarResults[index];
    }

    private void ValidateAdd()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_executed)
            throw new InvalidOperationException(
                "Queries cannot be added after ExecuteAsync has been called.");
        if (TProvider.SupportsQueryPipeline && _items.Count >= TProvider.MaxPipelineCommands)
            throw new InvalidOperationException(
                $"A query pipeline supports at most {TProvider.MaxPipelineCommands} commands for this provider.");
    }

    /// <summary>Q4/Q3（2026-12-15）：入队前校验 builder 已初始化且属于当前会话当前租期；
    /// 管道 Count 明确拒绝 Take/Skip/Lock（BuildCountSql 会静默忽略它们）。</summary>
    private void ValidateBuilderForKind<T>(QueryBuilder<T> builder, PipelineKind kind)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        if (!ReferenceEquals(builder._session, _session) || builder._sessionRentEpoch != _session.RentEpoch)
        {
            throw new InvalidOperationException(
                "The query builder was created by a different DataSession (or by a previous rental of this pooled session). "
                + "A pipeline can only execute builders created from the same session and current rental; create a new builder with From<T>().");
        }
        if (kind != PipelineKind.Count) return;
        if (builder._take.HasValue || builder._skip.HasValue)
        {
            throw new NotSupportedException(
                "Count inside a query pipeline does not support Take/Skip modifiers; the count would silently ignore them. "
                + "Remove Take/Skip from the builder, or use Query(builder) and count the returned rows.");
        }
        if (builder.HasClause(QueryClauseKind.Lock))
            throw new NotSupportedException("Lock clauses are not supported for Count inside a query pipeline.");
    }

    private int Add<T>(QueryBuilder<T> builder, PipelineKind kind)
        where T : class, new()
    {
        ValidateAdd();
        if (builder._prepared)
            throw new NotSupportedException("AsPrepared is not supported inside a query pipeline.");
        // P1-6（2026-12-06）：WithTracing/WithMetrics 不再拒绝——合并为批级开关，执行时交给
        // 统一内核发射（与 ToListAsync 等单查询入口对开关的响应一致）。
        if (builder._useReadRoute)
            throw new NotSupportedException("ForRead is not supported inside a query pipeline.");
        if (builder._transaction is not null)
            throw new NotSupportedException(
                "Builder-level WithTransaction is not supported inside a query pipeline; use the session transaction.");
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Select projection is not supported inside a query pipeline; the pipeline materializes the full entity row factory.");
        ValidateBuilderForKind(builder, kind);

        string sql = kind == PipelineKind.Count ? builder.BuildCountSql() : builder.BuildSql();
        IReadOnlyList<DbParameter> parameters =
            kind == PipelineKind.Count ? builder.GetCountParameters() : builder.GetQueryParameters();
        var context = new QueryContext(sql, parameters, builder._sensitiveMasks);
        bool syncRead = _session.PreferSynchronousRowRead;
        bool validate = _session.PipelineValidateColumnOrder;
        PipelineItem item = kind switch
        {
            PipelineKind.List => new PipelineList<T>(builder._factory, syncRead, _session.PipelineListCapacity<T>(builder._take), validate),
            PipelineKind.First => new PipelineFirst<T>(builder._factory, syncRead, validate),
            _ => new PipelineCount(syncRead),
        };
        item.Sql = sql;
        item.Parameters = parameters;
        item.Context = context;
        item.Interceptors = builder._interceptors;
        item.Timeout = builder._commandTimeout;
        // P1-6：批级开关与掩码取并集（批只有一份命令上下文；逐项精度由 item.Context 承载）。
        if (builder._tracing) _tracing = true;
        if (builder._metrics) _metrics = true;
        _metricName ??= builder._metricsName;
        if (builder._sensitiveMasks is { Count: > 0 } masks)
        {
            _sensitiveMasks ??= [];
            foreach ((string name, string mask) in masks)
                _sensitiveMasks[name] = mask;
        }
        _items.Add(item);
        return _items.Count - 1;
    }

    private async ValueTask ExecuteBatchedAsync(
        DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        int beforeNotified = 0;
        var state = new PipelineBatchState(_items, _results, _scalarResults);
        try
        {
        await using DbBatch batch = connection.CreateBatch();
        batch.Transaction = transaction;
        batch.Timeout = DbOptions.ToCommandTimeoutSeconds(ResolveBatchTimeout());
        foreach (PipelineItem item in _items)
        {
            DbBatchCommand command = batch.CreateBatchCommand();
            // P0-1：MySQL 下批命令文本加尾随空格，避免驱动的"批内文本已全部预编译"判定
            // 把该批从单包拼接降级为逐条发送（见 BatchCommandText）。
            command.CommandText = BatchCommandText.For(TProvider.Dialect, item.Sql);
            AddParameters(command, item.Parameters);
            batch.BatchCommands.Add(command);
            QueryBuilderExtensions.NotifyInterceptorsOnBefore(item.Interceptors, item.Context);
            beforeNotified++;
        }

        // P3-6：逐项计时——DbBatch 无单语句计时面，这里把每项从"开始等待本项结果"
        // 到物化完成计为该项 Elapsed（首项含批派发，后续项含前一结果集读完后服务端
        // 执行本语句的时间）。旧实现整批共用一个起点，OnAfter 报的是批累计。
        state.FirstStart = _items[0].Interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
        // Q01b：批 reader + 多结果集编排走内核——物化/读取失败时命令级 OnFailed、观测收尾
        // 与判死由内核统一承担（原实现只判死，无 Completion.Fail）。
        _ = await _session.ExecuteBatchReaderMaterializeWithPoisonAsync<
            BatchPipelineMaterializer, PipelineBatchState, int>(
            batch, CommandKind.Select, state, ct, PipelineExecutionOptions()).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 批打开后的任一读取/物化失败统一置判死（MarkConnectionPoisoned 内部按
            // IsConnectionFailure 过滤，参数绑定类错误不会误判）；内核已判死一次，此处
            // 覆盖 OnBefore/绑定阶段的失败。
            _session.MarkConnectionPoisoned(exception);
            // 只通知已收到 OnBefore 且未收到 OnAfter 的项：已成功项不重复报错，
            // 尚未开始绑定参数的项也不误报
            for (int failed = state.Completed; failed < beforeNotified; failed++)
                QueryBuilderExtensions.NotifyInterceptorsOnError(
                    _items[failed].Interceptors, _items[failed].Context, exception);
            throw;
        }
    }

    /// <summary>Q01b：批路径的多结果集编排状态——<see cref="Completed"/> 供 catch 读取
    /// 已成功项数（逐项查询拦截器 OnError 只报未完成项）。class 引用跨异常路径回写。</summary>
    private sealed class PipelineBatchState(
        IReadOnlyList<PipelineItem> items, object?[] results, long[] scalarResults)
    {
        internal IReadOnlyList<PipelineItem> Items { get; } = items;
        internal object?[] Results { get; } = results;
        internal long[] ScalarResults { get; } = scalarResults;
        internal long? FirstStart { get; set; }
        internal int Completed { get; set; }
    }

    /// <summary>Q01b：批路径物化策略——逐结果集推进并物化，逐项通知查询拦截器 OnAfter；
    /// 结果集数量不足时抛 <see cref="InvalidOperationException"/>（同迁移前口径）。</summary>
    private readonly struct BatchPipelineMaterializer : IReaderMaterializer<PipelineBatchState, int>
    {
        public static async ValueTask<int> MaterializeAsync(
            DbDataReader reader, PipelineBatchState state, CancellationToken ct)
        {
            int pipelineRows = 0;
            for (int index = 0; index < state.Items.Count; index++)
            {
                PipelineItem item = state.Items[index];
                long? itemStart = state.FirstStart;
                if (index > 0)
                    itemStart = item.Interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
                if (index > 0 && !await reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        $"Query pipeline batch returned only {index} result set(s) for {state.Items.Count} command(s).");
                }
                PipelineMaterialization materialization =
                    await item.MaterializeAsync(reader, ct).ConfigureAwait(false);
                state.Results[index] = materialization.Payload;
                state.ScalarResults[index] = materialization.ScalarValue;
                QueryBuilderExtensions.NotifyInterceptorsOnAfter(
                    item.Interceptors, item.Context, itemStart, materialization.Rows);
                pipelineRows += materialization.Rows;
                state.Completed = index + 1;
            }
            return pipelineRows;
        }

        public static int RowCount(int rows) => rows;
    }

    private async ValueTask ExecuteSequentialAsync(
        DbTransaction? transaction, CancellationToken ct)
    {
        for (int index = 0; index < _items.Count; index++)
        {
            PipelineItem item = _items[index];
            long? itemStart = item.Interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
            await using DbCommand command = _session.CreatePipelineCommand();
            command.CommandText = item.Sql;
            command.Transaction = transaction;
            command.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(item.Timeout);
            foreach (DbParameter parameter in item.Parameters)
                command.Parameters.Add(parameter);
            try
            {
                QueryBuilderExtensions.NotifyInterceptorsOnBefore(item.Interceptors, item.Context);
                // Q01b：单命令读物化走内核（Complete/Fail/判死由内核承担）。
                PipelineMaterialization materialization = await _session.ExecuteReaderMaterializeWithPoisonAsync<
                    SequentialPipelineMaterializer, PipelineItem, PipelineMaterialization>(
                    command, CommandKind.Select, item, ct, PipelineExecutionOptions()).ConfigureAwait(false);
                _results[index] = materialization.Payload;
                _scalarResults[index] = materialization.ScalarValue;
                QueryBuilderExtensions.NotifyInterceptorsOnAfter(
                    item.Interceptors, item.Context, itemStart, materialization.Rows);
            }
            catch (Exception exception)
            {
                // M6（2026-12-03）：顺序回退仅通知当前失败项的拦截器 OnError，不误报已成功项或未执行项
                QueryBuilderExtensions.NotifyInterceptorsOnError(item.Interceptors, item.Context, exception);
                throw;
            }
        }
    }

    /// <summary>Q01b：顺序路径物化策略——单项物化（List/First/Count 由 PipelineItem 分派）。</summary>
    private readonly struct SequentialPipelineMaterializer :
        IReaderMaterializer<PipelineItem, PipelineMaterialization>
    {
        public static ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, PipelineItem state, CancellationToken ct)
            => state.MaterializeAsync(reader, ct);

        public static int RowCount(PipelineMaterialization result) => result.Rows;
    }

    /// <summary>整批超时取各逻辑查询请求值与会话默认值的最大者（批级只有一个超时面）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "批级超时聚合在每次管道执行上：LINQ Max 每次分配委托与迭代器，手写循环零分配。")]
    private TimeSpan ResolveBatchTimeout()
    {
        TimeSpan timeout = _session.PipelineCommandTimeout;
        foreach (PipelineItem item in _items)
        {
            if (item.Timeout > timeout)
                timeout = item.Timeout;
        }
        return timeout;
    }

    /// <summary>管道级执行选项（P1-6）：批级观测开关 + 掩码并集，交给统一内核一次性发射。</summary>
    private QueryExecutionOptions PipelineExecutionOptions()
        => new()
        {
            SensitiveMasks = _sensitiveMasks,
            Tracing = _tracing,
            Metrics = _metrics,
            MetricName = _metricName,
            // 管道操作名保持既有 "query_pipeline" 口径（T21：指标项名不变）。
            Operation = "query_pipeline",
        };

    /// <summary>批命令参数直接挂接原参数实例——builder 入队即视为被消费（见类型文档契约③）。
    /// 不克隆：Npgsql 的数组参数类型信息（<c>NpgsqlDbType.Array | …</c>）不在 <see cref="DbParameter"/>
    /// 公共面上，克隆/属性复制会丢失它。</summary>
    private static void AddParameters(DbBatchCommand command, IReadOnlyList<DbParameter> parameters)
    {
        for (int index = 0; index < parameters.Count; index++)
            command.Parameters.Add(parameters[index]);
    }

    private enum PipelineKind
    {
        List,
        First,
        Count,
    }

    private abstract class PipelineItem
    {
        internal string Sql = "";
        internal IReadOnlyList<DbParameter> Parameters = [];
        internal QueryContext Context;
        internal List<IQueryInterceptor> Interceptors = [];
        internal TimeSpan Timeout;
        internal abstract ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, CancellationToken ct);
    }

    private sealed class PipelineList<T>(Func<DbDataReader, T> factory, bool syncRead, int initialCapacity = 16, bool validate = false) : PipelineItem
        where T : class, new()
    {
        internal override async ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, CancellationToken ct)
        {
            List<T> list = await ResultListReader.ReadAllAsync(
                reader, factory, initialCapacity, ct,
                validate ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                syncRead: syncRead).ConfigureAwait(false);
            return new PipelineMaterialization(list, list.Count);
        }
    }

    private sealed class PipelineStructList<T>(
        Func<DbDataReader, T> factory, bool syncRead, bool validate = false, bool mapByName = false) : PipelineItem
        where T : struct
    {
        internal override async ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, CancellationToken ct)
        {
            Func<DbDataReader, T> resolvedFactory = mapByName
                ? NameBoundRowReader<T>.Wrap(factory)
                : factory;
            List<T> list = await ResultListReader.ReadAllAsync(
                reader, resolvedFactory, 16, ct,
                validate ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                syncRead: syncRead).ConfigureAwait(false);
            return new PipelineMaterialization(list, list.Count);
        }
    }

    private static bool ReadRowSync(DbDataReader reader, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reader.Read();
    }

    private sealed class PipelineFirst<T>(Func<DbDataReader, T> factory, bool syncRead = false, bool validate = false) : PipelineItem
        where T : class, new()
    {
        internal override async ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, CancellationToken ct)
        {
            bool hasRow = syncRead
                ? ReadRowSync(reader, ct)
                : await reader.ReadAsync(ct).ConfigureAwait(false);
            if (!hasRow)
                return new PipelineMaterialization(null, 0);
            if (validate)
                ColumnOrderValidator.Validate<T>(reader, true);
            return new PipelineMaterialization(factory(reader), 1);
        }
    }

    private sealed class PipelineCount(bool syncRead = false) : PipelineItem
    {
        internal override async ValueTask<PipelineMaterialization> MaterializeAsync(
            DbDataReader reader, CancellationToken ct)
        {
            bool hasRow = syncRead
                ? ReadRowSync(reader, ct)
                : await reader.ReadAsync(ct).ConfigureAwait(false);
            if (!hasRow)
                return new PipelineMaterialization(null, 0, 0L);
            // OPT-15（2026-12-03）：优先走定型 GetInt64(0) 并存入值类型 ScalarValue 字段，彻底零装箱
            long count = reader.GetFieldType(0) == typeof(long)
                ? reader.GetInt64(0)
                : Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            return new PipelineMaterialization(null, 1, count);
        }
    }

    private readonly record struct PipelineMaterialization(object? Payload, int Rows, long ScalarValue = 0L);
}

/// <summary>管道中"实体列表"查询的结果句柄——<c>ExecuteAsync</c> 完成后读 <see cref="Value"/>。</summary>
/// <typeparam name="T">实体或投影类型。</typeparam>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public readonly struct PipelineQuery<T, TProvider>
    where T : class, new()
    where TProvider : IDbProvider
{
    private readonly QueryPipeline<TProvider>? _pipeline;
    private readonly int _index;

    internal PipelineQuery(QueryPipeline<TProvider> pipeline, int index)
    {
        _pipeline = pipeline;
        _index = index;
    }

    /// <summary>查询结果列表（执行完成前访问会抛 <see cref="InvalidOperationException"/>）。</summary>
    public List<T> Value => _pipeline is null
        ? throw new InvalidOperationException("This pipeline result handle is uninitialized.")
        : (List<T>)_pipeline.GetResult(_index)!;
}

/// <summary>管道中结构体投影查询的结果句柄——<c>ExecuteAsync</c> 完成后读 <see cref="Value"/>。</summary>
/// <typeparam name="T">`[Projection]` 结构体类型。</typeparam>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public readonly struct PipelineStructQuery<T, TProvider>
    where T : struct
    where TProvider : IDbProvider
{
    private readonly QueryPipeline<TProvider>? _pipeline;
    private readonly int _index;

    internal PipelineStructQuery(QueryPipeline<TProvider> pipeline, int index)
    {
        _pipeline = pipeline;
        _index = index;
    }

    /// <summary>结构体结果列表（执行完成前访问会抛 <see cref="InvalidOperationException"/>）。</summary>
    public List<T> Value => _pipeline is null
        ? throw new InvalidOperationException("This pipeline result handle is uninitialized.")
        : (List<T>)_pipeline.GetResult(_index)!;
}

/// <summary>管道中"首行"查询的结果句柄——<c>ExecuteAsync</c> 完成后读 <see cref="Value"/>。</summary>
/// <typeparam name="T">实体或投影类型。</typeparam>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public readonly struct PipelineFirst<T, TProvider>
    where T : class, new()
    where TProvider : IDbProvider
{
    private readonly QueryPipeline<TProvider>? _pipeline;
    private readonly int _index;

    internal PipelineFirst(QueryPipeline<TProvider> pipeline, int index)
    {
        _pipeline = pipeline;
        _index = index;
    }

    /// <summary>首行实体；无行时为 null（执行完成前访问会抛 <see cref="InvalidOperationException"/>）。</summary>
    public T? Value => _pipeline is null
        ? throw new InvalidOperationException("This pipeline result handle is uninitialized.")
        : _pipeline.GetResult(_index) as T;
}

/// <summary>管道中 COUNT 查询的结果句柄——<c>ExecuteAsync</c> 完成后读 <see cref="Value"/>。</summary>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public readonly struct PipelineScalar<TProvider>
    where TProvider : IDbProvider
{
    private readonly QueryPipeline<TProvider>? _pipeline;
    private readonly int _index;

    internal PipelineScalar(QueryPipeline<TProvider> pipeline, int index)
    {
        _pipeline = pipeline;
        _index = index;
    }

    /// <summary>计数值（执行完成前访问会抛 <see cref="InvalidOperationException"/>）。</summary>
    public long Value => _pipeline is null
        ? throw new InvalidOperationException("This pipeline result handle is uninitialized.")
        : _pipeline.GetScalarResult(_index);
}
