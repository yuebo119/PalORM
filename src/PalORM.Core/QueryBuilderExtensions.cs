#pragma warning disable CS0618 // IQueryInterceptor/DbOptions.Interceptors 自 7.2.0 标 Obsolete（v9 删除）；框架内部保留既有覆盖面
using System.Data.Common;
using System.Diagnostics;
using System.Linq.Expressions;

namespace PalORM;

/// <summary>QueryBuilder 执行扩展方法——从 struct 分离避免装箱。</summary>
public static class QueryBuilderExtensions
{
    /// <summary>结果列表的预分配容量上限（ITM-712）。Take/分页大小是查询结果上界而非预期行数，
    /// 无上限的预分配可被单个超大值放大为进程级 OOM；超出部分由 <see cref="ResultListReader"/> 池化收集。</summary>
    private const int MaxPreallocatedCapacity = SqlLimits.MaxMaterializedCapacityHint;

    /// <summary>实际缓存 key 组装（ADR-L 结构性隔离 + F01 形状隔离 + F02 连接隔离）：
    /// <c>#c{scopeKey:x8}s{shapeHash:x8}:{租户作用域}:{userKey}</c>。
    /// <para><b>F01（2026-12-04，P0-01）</b>：原 key 只有"租户作用域 + 用户 key"，同 key 用于
    /// 不同查询串时直接命中另一查询的结果集（静默串数据）。形状哈希（<see cref="QueryBuilder{T}.ComputeShapeHash()"/>）
    /// 并入后，同 key 不同形状结构性不命中；同形状同 key 仍命中。</para>
    /// <para><b>F02（2026-12-04，P0-02）</b>：连接作用域键（<see cref="QueryBuilder{T}"/> 的
    /// <c>_cacheScopeKey</c>，连接串指纹异或方言）并入——多库部署同类查询跨库不命中。
    /// 默认缓存实例另按同一 scope 分桶（<see cref="ScopedQueryCache"/>），key 前缀与桶
    /// 双保险：用户注入的第三方 IQueryCache 也拿到含 scope 的 key（接口保持 string 不变）。</para>
    /// <para>两个前缀均为定长十六进制，key 长度不随查询复杂度增长。租户作用域语义（ADR-L）：
    /// 非空时 <c>__t:{len}:{id}</c>（租户过滤查询）或 <c>__all__</c>（IgnoreFilters 无论是否有租户 /
    /// 租户会话的非 TenantAware 实体），全量数据独立命名空间；null 时不加作用域段（单租户会话）。</para>
    /// <para>调用方仍按自己的 userKey 推理缓存，前缀是框架内部命名空间。</para></summary>
    private static string EffectiveCacheKey<T>(in QueryBuilder<T> builder) where T : class, new()
    {
        int shapeHash = builder.ComputeShapeHash();
        // F17（2026-12-09，P2）：结果缓存键并入 Take/Skip 实际值——参数化分页的 SQL 文本相同
        //（形状哈希只标"有分页"），同 key 不同分页会互相命中（文档已声明 key 须含参数值，
        //属边界误用）。SQL 形状缓存不受影响（其键仍需参数化形状忽略值）。
        shapeHash = System.HashCode.Combine(shapeHash, builder._take ?? 0, builder._skip ?? 0);
        return builder._cacheTenantScope is { } scope
            ? $"#c{builder._cacheScopeKey:x8}s{shapeHash:x8}:{scope}:{builder._cacheKey}"
            : $"#c{builder._cacheScopeKey:x8}s{shapeHash:x8}:{builder._cacheKey}";
    }

    /// <summary>builder → 内核执行选项（P1-2/P1-6）：掩码与逐查询观测开关随命令进入统一内核，
    /// 由内核合并会话开关后一次性发射事件与指标（builder 侧不再自建 Activity/Meter）。
    /// <paramref name="operation"/> 是观测名覆盖——聚合/分页等入口沿用既有名称（T21：PerfHub
    /// 指标项名不变），不随 <see cref="CommandKind"/> 分类改变。</summary>
    private static QueryExecutionOptions BuildExecutionOptions<T>(in QueryBuilder<T> builder, string? operation = null)
        where T : class, new()
        => new()
        {
            SensitiveMasks = builder._sensitiveMasks,
            Tracing = builder._tracing,
            Metrics = builder._metrics,
            MetricName = builder._metricsName,
            Operation = operation,
        };

    /// <summary>T30（2026-12-06）：<see cref="CommandContext.IsReadRoute"/> 的真实来源——
    /// 执行内核拿到的连接不是主连接即走了读路由（<c>ForRead</c> 且配置了副本连接串）。
    /// 原实现恒 false（无生产者），审计按该字段判断读/写连接会全部落空。</summary>
    private static QueryExecutionOptions BuildReadRouteOptions<T>(
        in QueryExecutionState<T> state, DbConnection connection)
        where T : class, new()
        => ReferenceEquals(connection, state.PrimaryConnection)
            ? state.Options
            : state.Options with { IsReadRoute = true };

    /// <summary>S4：查询管线的显式执行状态——只携带真正需要的字段，避免整只 QueryBuilder
    /// 被本地函数闭包与异步状态机捕获。连接归还在每次尝试的 finally 内完成（重试中间连接
    /// 立即归还，不再等到操作结束）。</summary>
    internal readonly record struct QueryExecutionState<T>(
        DbConnection PrimaryConnection,
        bool UseReadRoute,
        SessionOperationState OperationState,
        Func<CancellationToken, ValueTask<DbConnection>>? ReadConnProvider,
        ReusableQuerySlot? QuerySlot,
        Func<DbDataReader, T> Factory,
        int? Take,
        bool Prepared,
        int CommandTimeoutSeconds,
        SqlDialect Dialect,
        IQueryCache QueryCache,
        string? CacheKey,
        TimeSpan? CacheTtl,
        string Sql,
        IReadOnlyList<ParameterBinding> Parameters,
        Func<string, object?, DbParameter> ParamFactory,
        QueryContext Context,
        List<IQueryInterceptor> Interceptors,
        long? SwStart,
        DbTransaction? BoundTransaction,
        Func<DbConnection, bool, ValueTask>? ReadConnReturner,
        bool SyncRowRead,
        bool SyncIo,
        IQuerySessionResilience? Session,
        QueryExecutionOptions Options = default) where T : class, new();

    /// <summary>S4：弹性编排的只读上下文（从 builder 一次投影，helper 状态机不再持有 builder）。</summary>
    internal readonly record struct ResilienceContext(
        bool Configured,
        bool DirectFirst,
        ResilienceExecutor? Existing,
        IQuerySessionResilience? Session,
        int Generation,
        DbOptions? OptionsSnapshot,
        Func<Exception, bool>? IsTransient,
        Type? ProviderType)
    {
        internal ResilienceExecutor Resolve()
        {
            if (Existing is not null) return Existing;
            if (Session is { } session && session.ResilienceGeneration == Generation)
                return session.GetResilienceExecutor();
            if (OptionsSnapshot is not null && IsTransient is not null)
                return new ResilienceExecutor(OptionsSnapshot, IsTransient, ProviderType);
            return Session!.GetResilienceExecutor();
        }

        internal bool IsTransientException(Exception exception)
            => IsTransient?.Invoke(exception) ?? Existing?.IsTransient(exception) ?? false;
    }

    /// <summary>S4：弹性编排（首发直路 + 失败后续跑）。core 是 static 方法组，状态按值传入，
    /// 调用点不产生闭包；builder 不进入本方法的状态机。</summary>
    private static ValueTask<TResult> ExecuteWithResilienceAsync<TState, TResult>(
        ResilienceContext context, Func<TState, CancellationToken, Task<TResult>> core,
        TState state, DbTransaction? boundTransaction, CancellationToken ct)
    {
        // 健康直路零状态机（2026-10-31 极致性能轮）：事务内或未配置弹性直接包 Task 返回，
        // 不进 async 方法——同步完成路径少一层状态机往返；需 try/catch 与重试编排才进内核。
        if (boundTransaction is not null || !context.Configured)
            return new ValueTask<TResult>(core(state, ct));
        return ExecuteWithResilienceCoreAsync(context, core, state, ct);
    }

    private static async ValueTask<TResult> ExecuteWithResilienceCoreAsync<TState, TResult>(
        ResilienceContext context, Func<TState, CancellationToken, Task<TResult>> core,
        TState state, CancellationToken ct)
    {
        ResilienceExecutor? executor = context.Existing;
        if (executor is null && context.DirectFirst)
        {
            try
            {
                return await core(state, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && context.IsTransientException(ex))
            {
                executor = context.Resolve();
                if (executor.CanRetry)
                {
                    return await executor.ExecuteAfterFirstFailureAsync(core, state, ct)
                        .ConfigureAwait(false);
                }
                executor.RecordDirectFailure(ex);
                throw;
            }
        }
        executor ??= context.Resolve();
        if (executor.IsPassThrough)
            return await core(state, ct).ConfigureAwait(false);
        return await executor.ExecuteAsync(core, state, ct).ConfigureAwait(false);
    }

    /// <summary>S4：连接获取（与 QueryBuilder.AcquireExecutionConnectionAsync 同语义，
    /// 但只依赖状态字段，不捕获 builder）。M1（2026-12-10）：判定与 Builder 版共用
    /// <see cref="ConnectionRouting.ShouldUsePrimaryConnection"/>（本路径恒只读）。
    /// <para><b>FLT-5（2026-11-23）</b>：主连接经会话取现值而非用构造期快照——判死重建会替换
    /// 会话的 <c>_conn</c>，快照随之失效；会话缺失（理论上的非 From&lt;T&gt;() 构造）退回快照。</para></summary>
    private static ValueTask<DbConnection> AcquireExecutionConnectionAsync<T>(
        in QueryExecutionState<T> state, CancellationToken token) where T : class, new()
        => ConnectionRouting.ShouldUsePrimaryConnection(
            state.BoundTransaction is not null,
            writeOperation: false,
            state.UseReadRoute,
            state.OperationState.ParallelReadsEnabled)
            ? AcquirePrimaryConnectionAsync(state, token)
            : state.ReadConnProvider!(token);

    private static ValueTask<DbConnection> AcquirePrimaryConnectionAsync<T>(
        in QueryExecutionState<T> state, CancellationToken token)
        where T : class, new()
        => state.Session is { } session
            ? session.GetPrimaryConnectionForExecutionAsync(token)
            : ValueTask.FromResult(state.PrimaryConnection);

    /// <summary>D7：单次尝试的 MySQL 命令超时判定（与 <see cref="CommandTimeoutNormalizer"/> 同口径）。
    /// <para><b>为什么挂在每次尝试内而不是整条管线外</b>：重试后成功的操作不应因累计耗时被判超时——
    /// 判定窗口只覆盖本尝试。窗口含连接获取，与 DataSession 三个入口（GetAsync/GetAllAsync/
    /// ScalarAsync）的计时宽度一致。</para>
    /// <para><b>计时起点由调用方在启动尝试之前取</b>（2026-11-01 修 D7 边界漏判）：实参从左到右
    /// 求值，若在本方法内取，进入方法的同步段（含连接获取）会被排除在窗口外，判定宽度短于真实
    /// 耗时，边界上漏判（实测 MySQL SELECT SLEEP(5)/1s 在 1004~1021 ms 返回）。startTimestamp
    /// 为 0 表示未启用判定（非 MySQL 或未设超时），原样返回同一 Task：无状态机、无分配。</para></summary>
    private static Task<TResult> WithCommandTimeoutCheck<TResult>(
        Task<TResult> attempt, long startTimestamp, int timeoutSeconds, bool unwrapOnly = false)
    {
        if (startTimestamp != 0L)
            return CommandTimeoutNormalizer.RunAsync(attempt, startTimestamp, timeoutSeconds);
        // Q04：只做 D4 解包（startTimestamp = 0 时 NormalizeOnce 的 D7 分支恒不触发）。
        return unwrapOnly
            ? CommandTimeoutNormalizer.RunAsync(attempt, 0L, timeoutSeconds)
            : attempt;
    }

    /// <summary>S4：ToList 单次尝试内核——复用命令、物化、缓存写入、连接归还。
    /// <para>S01：内核与策略类型分离（S3398 豁免）——内核保留在类上便于与迁移前实现逐行对照，
    /// 策略 struct 只做 static abstract 分派薄壳。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3398:MembersShouldNotBeStatic",
        Justification = "S01 两段式：策略 struct 只做 static abstract 分派薄壳；ToList 内核保留在类上，"
            + "与迁移前实现逐行对照（方案 §1.9 的回退形态依赖该对照）。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "单次尝试内核的复用/新建命令分支、参数绑定、物化、缓存与连接归还为顺序语义；"
            + "拆分需跨方法传递命令所有权与连接健康标记，状态面更大。")]
    private static async Task<List<T>> ExecuteListCoreAsync<T>(
        QueryExecutionState<T> state, CancellationToken token)
        where T : class, new()
    {
        DbConnection connection = await AcquireExecutionConnectionAsync(state, token).ConfigureAwait(false);
        bool healthy = false;
        DbCommand? ownedCommand = null;
        try
        {
            DbCommand? reusable = state.QuerySlot is not null && !state.OperationState.ParallelReadsEnabled
                ? state.QuerySlot.TryAcquire(connection, state.Sql)
                : null;
            DbCommand cmd;
            bool parametersBound;
            bool usingReusable;
            if (reusable is null
                || (reusable.Parameters.Count > 0 && !TryCopyParameterValues(state.QuerySlot, reusable, state.Parameters)))
            {
                cmd = connection.CreateCommand();
                ownedCommand = cmd;
                parametersBound = false;
                usingReusable = false;
            }
            else
            {
                cmd = reusable;
                parametersBound = reusable.Parameters.Count > 0;
                usingReusable = true;
            }

            if (!ReferenceEquals(cmd.CommandText, state.Sql)
                && !string.Equals(cmd.CommandText, state.Sql, StringComparison.Ordinal))
                cmd.CommandText = state.Sql;
            cmd.CommandTimeout = state.CommandTimeoutSeconds;
            cmd.Transaction = state.BoundTransaction;
            if (!parametersBound)
                BindInitialParameters(cmd, state.Parameters, state.ParamFactory, state.QuerySlot, usingReusable);
            state.Session?.NormalizeCommandParameters(cmd);
            await EnsureReusablePreparedAsync(state.QuerySlot, usingReusable, token).ConfigureAwait(false);
            await PrepareCommandAsync(cmd, state.Prepared, token).ConfigureAwait(false);
            int capacity = state.OperationState.ResolveMaterializedCapacity<T>(state.Take);
            List<T> list = await ExecuteReadMaterializationAsync<
                T, ListMaterializer<T>, ListMaterializeState<T>, List<T>>(
                state, cmd, connection,
                new ListMaterializeState<T>(state.Factory, capacity, state.SyncRowRead),
                token).ConfigureAwait(false);
            // P1：有明确 Take 上界的结果集不反馈进无界容量提示——否则一页结果会改写全表查询的
            // 历史容量（4096→16 之类的反复波动）。
            if (!state.Take.HasValue)
                state.OperationState.RecordMaterializedCount<T>(list.Count);
            healthy = true;
            return list;
        }
        finally
        {
            if (ownedCommand is not null)
                await ownedCommand.DisposeAsync().ConfigureAwait(false);
            if (state.ReadConnReturner is not null)
                await state.ReadConnReturner(connection, healthy).ConfigureAwait(false);
        }
    }

    /// <summary>S4：ForEach 单次尝试内核——不物化列表，逐行回调。
    /// <para>S01：内核与策略类型分离（S3398 豁免）——内核保留在类上便于与迁移前实现逐行对照。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3398:MembersShouldNotBeStatic",
        Justification = "S01 两段式：策略 struct 只做 static abstract 分派薄壳；ForEach 内核保留在类上，"
            + "与迁移前实现逐行对照（方案 §1.9 的回退形态依赖该对照）。")]
    private static async Task<long> ExecuteForEachCoreAsync<T>(
        QueryExecutionState<T> state,
        Func<T, CancellationToken, ValueTask> action,
        CallbackFailureHolder callbackFailure,
        CancellationToken token)
        where T : class, new()
    {
        DbConnection connection = await AcquireExecutionConnectionAsync(state, token).ConfigureAwait(false);
        bool healthy = false;
        DbCommand? ownedCommand = null;
        try
        {
            // B06（2026-12-04，P2-10）：流式入口接命令复用槽与预编译——原实现无条件新建命令，
            // 连续 ForEachAsync 同 SQL 时每次重建命令与参数（同 ExecuteListCoreAsync 的反向缺口）。
            // reader 生命周期内命令不被替换（槽在 ParallelReadsEnabled 下不参与）。
            DbCommand? reusable = state.QuerySlot is not null && !state.OperationState.ParallelReadsEnabled
                ? state.QuerySlot.TryAcquire(connection, state.Sql)
                : null;
            DbCommand cmd;
            bool parametersBound;
            bool usingReusable;
            if (reusable is null
                || (reusable.Parameters.Count > 0 && !TryCopyParameterValues(state.QuerySlot, reusable, state.Parameters)))
            {
                cmd = connection.CreateCommand();
                ownedCommand = cmd;
                parametersBound = false;
                usingReusable = false;
            }
            else
            {
                cmd = reusable;
                parametersBound = reusable.Parameters.Count > 0;
                usingReusable = true;
            }
            if (!ReferenceEquals(cmd.CommandText, state.Sql)
                && !string.Equals(cmd.CommandText, state.Sql, StringComparison.Ordinal))
                cmd.CommandText = state.Sql;
            cmd.CommandTimeout = state.CommandTimeoutSeconds;
            cmd.Transaction = state.BoundTransaction;
            if (!parametersBound)
                BindInitialParameters(cmd, state.Parameters, state.ParamFactory, state.QuerySlot, usingReusable);
            state.Session?.NormalizeCommandParameters(cmd);
            await EnsureReusablePreparedAsync(state.QuerySlot, usingReusable, token).ConfigureAwait(false);
            await PrepareCommandAsync(cmd, state.Prepared, token).ConfigureAwait(false);
            long rowCount = await ExecuteReadMaterializationAsync<
                T, ForEachMaterializer<T>, ForEachMaterializeState<T>, long>(
                state, cmd, connection,
                new ForEachMaterializeState<T>(state.Factory, action, callbackFailure, state.SyncRowRead),
                token).ConfigureAwait(false);
            // H16 原语义：回调异常路径按不健康归还读连接（迁移前该路径在 healthy = true 之前
            // return）；其余成功置健康。物化异常由内核判死并抛出，finally 中 healthy 仍为 false。
            healthy = callbackFailure.Failure is null;
            return rowCount;
        }
        finally
        {
            if (ownedCommand is not null)
                await ownedCommand.DisposeAsync().ConfigureAwait(false);
            if (state.ReadConnReturner is not null)
                await state.ReadConnReturner(connection, healthy).ConfigureAwait(false);
        }
    }

    /// <summary>S4：First/Single 单次尝试内核——最多 maxRows 行直读，不建 List。
    /// <para>S01：内核与策略类型分离（S3398 豁免）——内核保留在类上便于与迁移前实现逐行对照。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3398:MembersShouldNotBeStatic",
        Justification = "S01 两段式：策略 struct 只做 static abstract 分派薄壳；Rows 内核保留在类上，"
            + "与迁移前实现逐行对照（方案 §1.9 的回退形态依赖该对照）。")]
    private static async Task<(T? Row, int Rows)> ExecuteRowsCoreAsync<T>(
        QueryExecutionState<T> state, int maxRows, CancellationToken token)
        where T : class, new()
    {
        DbConnection connection = await AcquireExecutionConnectionAsync(state, token).ConfigureAwait(false);
        bool healthy = false;
        DbCommand? ownedCommand = null;
        try
        {
            DbCommand? reusable = state.QuerySlot is not null && !state.OperationState.ParallelReadsEnabled
                ? state.QuerySlot.TryAcquire(connection, state.Sql)
                : null;
            DbCommand cmd;
            bool parametersBound;
            bool usingReusable;
            if (reusable is null
                || (reusable.Parameters.Count > 0 && !TryCopyParameterValues(state.QuerySlot, reusable, state.Parameters)))
            {
                cmd = connection.CreateCommand();
                ownedCommand = cmd;
                parametersBound = false;
                usingReusable = false;
            }
            else
            {
                cmd = reusable;
                parametersBound = reusable.Parameters.Count > 0;
                usingReusable = true;
            }

            if (!ReferenceEquals(cmd.CommandText, state.Sql)
                && !string.Equals(cmd.CommandText, state.Sql, StringComparison.Ordinal))
                cmd.CommandText = state.Sql;
            cmd.CommandTimeout = state.CommandTimeoutSeconds;
            cmd.Transaction = state.BoundTransaction;
            if (!parametersBound)
                BindInitialParameters(cmd, state.Parameters, state.ParamFactory, state.QuerySlot, usingReusable);
            state.Session?.NormalizeCommandParameters(cmd);
            await EnsureReusablePreparedAsync(state.QuerySlot, usingReusable, token).ConfigureAwait(false);
            await PrepareCommandAsync(cmd, state.Prepared, token).ConfigureAwait(false);
            (T? Row, int Rows) result = await ExecuteReadMaterializationAsync<
                T, RowsMaterializer<T>, RowsMaterializeState<T>, (T? Row, int Rows)>(
                state, cmd, connection,
                new RowsMaterializeState<T>(state.Factory, maxRows, state.SyncRowRead),
                token).ConfigureAwait(false);
            healthy = true;
            return result;
        }
        finally
        {
            if (ownedCommand is not null)
                await ownedCommand.DisposeAsync().ConfigureAwait(false);
            if (state.ReadConnReturner is not null)
                await state.ReadConnReturner(connection, healthy).ConfigureAwait(false);
        }
    }

    /// <summary>复用命令晋升后的首次执行前预编译（条件内聚到本助手，调用点不新增分支）。</summary>
    private static ValueTask EnsureReusablePreparedAsync(
        ReusableQuerySlot? slot, bool usingReusable, CancellationToken token)
        => usingReusable && slot is not null ? slot.EnsurePreparedAsync(token) : default;

    /// <summary>Q01a：读物化的单一分派点——有会话走执行内核（Complete/Fail、观测与判死由内核
    /// 承担），无会话（builder 直连形态）只开 reader 并物化。三个读入口（列表/首行/流式）
    /// 共用本方法与内核的 <c>ExecuteReaderMaterializeAsync</c>，不再各自手写 Completion 调用。</summary>
    private static ValueTask<TResult> ExecuteReadMaterializationAsync<
        T, TMaterializer, TMaterializeState, TResult>(
        QueryExecutionState<T> state, DbCommand cmd, DbConnection connection,
        TMaterializeState materializeState, CancellationToken token)
        where T : class, new()
        where TMaterializer : IReaderMaterializer<TMaterializeState, TResult>
        => state.Session is { } session
            ? session.ExecuteReaderMaterializeCommandAsync<TMaterializer, TMaterializeState, TResult>(
                cmd, CommandKind.Select, materializeState, token, BuildReadRouteOptions(state, connection))
            : MaterializeWithoutSessionAsync<TMaterializer, TMaterializeState, TResult>(
                cmd, state.SyncIo, materializeState, token);

    private static async ValueTask<TResult> MaterializeWithoutSessionAsync<
        TMaterializer, TMaterializeState, TResult>(
        DbCommand cmd, bool syncIo, TMaterializeState materializeState, CancellationToken token)
        where TMaterializer : IReaderMaterializer<TMaterializeState, TResult>
    {
        await using DbDataReader reader = syncIo
            ? OpenReaderSync(cmd, token)
            : await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await TMaterializer.MaterializeAsync(reader, materializeState, token).ConfigureAwait(false);
    }

    private static DbDataReader OpenReaderSync(DbCommand cmd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return cmd.ExecuteReader();
    }

    /// <summary>首行族逐行读叶子——<paramref name="syncRead"/> 时走同步 <c>Read</c>
    /// （MySQL/SQLite 全量物化快路径），否则异步。</summary>
    private static ValueTask<bool> ReadRow(DbDataReader reader, bool syncRead, CancellationToken token)
        => syncRead
            ? new ValueTask<bool>(ReadRowSync(reader, token))
            : new ValueTask<bool>(reader.ReadAsync(token));

    private static bool ReadRowSync(DbDataReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return reader.Read();
    }

    /// <summary>执行查询并返回全部实体列表。
    /// <para>配置 <c>WithCache</c> 时先查缓存：命中返回新 List，但元素是共享实体实例（浅拷贝契约，见 WithCache 文档）；
    /// 未命中则执行查询并将副本写入缓存。</para></summary>
    public static ValueTask<List<T>> ToListAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // R4（2026-10-12）：读预热（写路径 step16-P1 同型）——Enter 的 AsyncLocal 写落在
        // 调用方持久 EC，体内守卫命中免写（每读省一次 EC 拷贝，探针 readprewarm A/B -72B/op）
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        return ToListEntryAsync(builder, ct);
    }

    private static async ValueTask<List<T>> ToListEntryAsync<T>(QueryBuilder<T> builder, CancellationToken ct) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        using SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        // E8-01（2026-11-24）：投影守卫必须在缓存命中之前——原守卫只在 ExecuteListCoreAsync
        // 内，缓存命中路径直接 return 绕过它，同一 key 先被全实体查询填充后，带 Select 的查询
        // 会静默返回全列实体（key 不含 SQL 形状）。把守卫视点前移到入口，缓存命中不能短路契约。
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.");
        // 缓存命中返回列表副本——List 本身隔离，但元素是共享实体实例（浅拷贝，ITM-308）：
        // 调用方修改命中实体会污染缓存与其他调用方。契约声明见 WithCache 文档。
        // ADR-L：实际 key 经租户作用域前缀组装（跨租户命中结构性不可能）。
        // A8（2026-10-01 全 API 逐项轮）：key 单次组装贯穿 TryGet 与 Set——原实现未命中
        // 路径（TryGet 一次 + Set 一次）在租户会话下每次查询拼两次前缀串。
        string? effectiveCacheKey = builder._cacheKey is not null ? EffectiveCacheKey(builder) : null;
        // F10（2026-12-09，P1-08）：事务内与读路由查询不读共享结果缓存——缓存键不含事务身份/
        // 隔离级别，事务内读到的未提交/回滚前状态会被事务外同 key 命中（读路由则可能拿到副本库
        // 写入的条目污染主库缓存）。命中路径与写入路径同一守卫。
        if (effectiveCacheKey is not null
            && builder.GetActiveTransaction() is null
            && !builder._useReadRoute
            && builder._queryCache.TryGet(effectiveCacheKey, out List<T>? cached) && cached is not null)
            return new List<T>(cached);

        return await ExecuteQueryAsync(
            builder, ct, operationLease.Owner, effectiveCacheKey).ConfigureAwait(false);
    }

    /// <summary>流式消费查询结果——每行经回调处理，<b>不物化列表</b>。
    /// <para><b>与 ToListAsync 的取舍</b>：大结果集（10 万行级）下省去整表 List 分配与
    /// 实体存活内存（实测 100K 行：分配 15.5MB/存活 10.8MB → 回调形态仅剩每行实体本身）；
    /// 小结果集二者等价。回调逐行同步执行——回调里的 DB 调用会触发 PALORM005（那是正确的）。</para>
    /// <para><b>语义契约</b>：① 不写 <c>WithCache</c> 缓存（流式结果没有可缓存的列表，
    /// 与 First 族的截断防护同理）；② 拦截器语义与 ToListAsync 一致——OnBefore 每次<b>调用</b>
    /// 触发一次、OnAfter 携带实际行数、OnError 每次调用至多一次（H16，2026-12-03：OnBefore
    /// 已移出单次重试核，瞬时故障重试不会重复触发；回调抛异常直接上抛且不重放已交付行）；
    /// ③ 弹性管线覆盖与 ToListAsync 同口径（无事务、非直通）；④ 回调抛出的异常原样上抛并终止
    /// 枚举（reader/连接经 using 释放）。</para></summary>
    public static async ValueTask<long> ForEachAsync<T>(
        this QueryBuilder<T> builder,
        Func<T, CancellationToken, ValueTask> action,
        CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(action);
        using SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        return await ExecuteForEachAsync(builder, action, ct, operationLease.Owner).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "与 ExecuteQueryAsync 同构的管线形态（执行/拦截器/观测性三段式）——"
            + "流式变体必须保持同一语义结构，抽公共化会为两处调用各引入一层间接。")]
    private static async ValueTask<long> ExecuteForEachAsync<T>(
        QueryBuilder<T> builder,
        Func<T, CancellationToken, ValueTask> action,
        CancellationToken ct,
        object? operationOwner = null) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // F06：Raw 子句的连接态标脏在执行期（构建期 ToSql/快照不再误标）
        builder.MarkRawSqlStateUnknownIfNeeded();
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.");
        string sql = builder.BuildSql();
        IReadOnlyList<ParameterBinding> parameters = builder.GetQueryParameterBindings();
        List<IQueryInterceptor> interceptors = builder._interceptors;
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(sql, QueryBuilderShared.Materialize(parameters, builder._paramFactory), builder._sensitiveMasks)
            : default;
        const string operation = "select";
        bool observed = builder._tracing || builder._metrics;
        // P1-6（2026-12-06）：观测归内核单点——有会话时由内核按「会话开关 ∪ builder 开关」发射
        // （同一命令只有一份 Activity/指标样本；builder 不再手写，双开关同开不翻倍）。
        // 无会话（测试手工构造的 builder 直连形态）时本地发射，保持可观测。
        QueryObservation? localObservation = builder._session is null && observed
            ? StartObservation(builder, operation)
            : null;
        bool needStopwatch = observed || interceptors.Count > 0;
        long? swStart = needStopwatch ? Stopwatch.GetTimestamp() : null;
        SessionOperationState operationState = builder._operationState;
        DbTransaction? boundTransaction = builder.GetActiveTransaction();
        ResilienceContext resilience = builder.CreateResilienceContext();
        var state = new QueryExecutionState<T>(
            builder._conn, builder._useReadRoute, operationState,
            builder._readConnProvider, builder._querySlot, builder._factory,
            builder._take, builder._prepared, DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout), builder._dialect, builder._queryCache,
            builder._cacheKey, builder._cacheTtl,
            sql, parameters, builder._paramFactory, context, interceptors, swStart, boundTransaction,
            builder._readConnReturner, builder._syncRowRead, builder._syncIo, builder._session,
            BuildExecutionOptions(builder, operation));
        var hooks = new ExecutionTemplate.FailureHooks(builder._session, builder._readConnInvalidator, resilience);
        var callbackFailure = new CallbackFailureHolder();
        // S01（2026-12-10）：统一编排模板——租约/拦截器三段式/观测收尾/判死与读连接失效；
        // 回调异常经 PostCheck 后置检查按原栈重抛（H16：不触发弹性重放已交付行）。
        // S01：租约在入口的 async 方法体内取得（Enter 族必须处于 async 方法体外层调用链的
        // async 边界内，EC 包含绊线见 ArchitectureInvariantTests），释放移交模板（时机同原骨架）。
        SessionOperationState.SessionOperationLease operationLease =
            operationState.EnterReadOnly(operationOwner);
        return await ExecutionTemplate.ExecuteEntryAsync<
            ForEachEntryCore<T>, ForEachEntryState<T>, long>(
            operationLease,
            new ForEachEntryState<T>(state, action, callbackFailure, resilience),
            interceptors, context, localObservation, swStart, hooks, ct).ConfigureAwait(false);
    }

    /// <summary>S01：ForEach 策略点的状态包（执行状态 + 回调 + 回调异常 holder + 弹性上下文）。</summary>
    private readonly record struct ForEachEntryState<T>(
        QueryExecutionState<T> State,
        Func<T, CancellationToken, ValueTask> Action,
        CallbackFailureHolder CallbackFailure,
        ResilienceContext Resilience) where T : class, new();

    /// <summary>S01：ForEach 策略点——弹性编排与超时归一（core lambda 与原实现同形，
    /// 分配面不变；模板内零新增分配）。</summary>
    private readonly struct ForEachEntryCore<T> :
        IEntryCore<ForEachEntryState<T>, long>
        where T : class, new()
    {
        public static ValueTask<long> ExecuteAsync(ForEachEntryState<T> s, CancellationToken ct)
            => ExecuteWithResilienceAsync(
                s.Resilience,
                static (inner, token) =>
                {
                    long startTimestamp = CommandTimeoutNormalizer.Begin(
                        CommandTimeoutNormalizer.RequiresElapsedCheck(inner.State.Dialect, inner.State.CommandTimeoutSeconds));
                    return WithCommandTimeoutCheck(
                        ExecuteForEachCoreAsync(inner.State, inner.Action, inner.CallbackFailure, token),
                        startTimestamp, inner.State.CommandTimeoutSeconds,
                        CommandTimeoutNormalizer.RequiresReadUnwrapCheck(
                            inner.State.Dialect, inner.State.CommandTimeoutSeconds));
                },
                s,
                s.State.BoundTransaction,
                ct);

        public static int RowCount(long result) => (int)result;

        public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(
            ForEachEntryState<T> state, long result) => state.CallbackFailure.Failure;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "查询执行管线的 try/catch/finally 三段式（执行/拦截器错误通知/观测性收尾）"
            + "是异步 IO 资源管理的必然形态。已抽出 NotifyInterceptorsOnError，余下分支是观测性收尾本身。")]
    private static async ValueTask<List<T>> ExecuteQueryAsync<T>(
        QueryBuilder<T> builder,
        CancellationToken ct,
        object? operationOwner = null,
        string? effectiveCacheKey = null) where T : class, new()
    {
        // F06：Raw 子句的连接态标脏在执行期
        builder.MarkRawSqlStateUnknownIfNeeded();
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.");
        string sql = builder.BuildSql();
        IReadOnlyList<ParameterBinding> parameters = builder.GetQueryParameterBindings();
        List<IQueryInterceptor> interceptors = builder._interceptors;
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(sql, QueryBuilderShared.Materialize(parameters, builder._paramFactory), builder._sensitiveMasks)
            : default;
        const string operation = "select";
        bool observed = builder._tracing || builder._metrics;
        // P1-6（2026-12-06）：观测归内核单点——有会话时由内核按「会话开关 ∪ builder 开关」发射
        // （同一命令只有一份 Activity/指标样本；builder 不再手写，双开关同开不翻倍）。
        // 无会话（测试手工构造的 builder 直连形态）时本地发射，保持可观测。
        QueryObservation? localObservation = builder._session is null && observed
            ? StartObservation(builder, operation)
            : null;
        bool needStopwatch = observed || interceptors.Count > 0;
        long? swStart = needStopwatch ? Stopwatch.GetTimestamp() : null;
        SessionOperationState operationState = builder._operationState;
        DbTransaction? boundTransaction = builder.GetActiveTransaction();
        ResilienceContext resilience = builder.CreateResilienceContext();
        var state = new QueryExecutionState<T>(
            builder._conn, builder._useReadRoute, operationState,
            builder._readConnProvider, builder._querySlot, builder._factory,
            builder._take, builder._prepared, DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout), builder._dialect, builder._queryCache,
            builder._cacheKey, builder._cacheTtl,
            sql, parameters, builder._paramFactory, context, interceptors, swStart, boundTransaction,
            builder._readConnReturner, builder._syncRowRead, builder._syncIo, builder._session,
            BuildExecutionOptions(builder, operation));
        var hooks = new ExecutionTemplate.FailureHooks(builder._session, builder._readConnInvalidator, resilience);
        // S01（2026-12-10）：统一编排模板——租约/拦截器三段式/观测收尾/判死与读连接失效
        // 与其余骨架共用一份实现（模板内零分配：策略点为 static abstract 泛型静态分派）。
        // S01：租约在入口的 async 方法体内取得、移交模板释放（时机同原骨架）。
        SessionOperationState.SessionOperationLease operationLease =
            operationState.EnterReadOnly(operationOwner);
        List<T> list = await ExecutionTemplate.ExecuteEntryAsync<
            ListEntryCore<T>, ListEntryState<T>, List<T>>(
            operationLease, new ListEntryState<T>(state, resilience), interceptors, context,
            localObservation, swStart, hooks, ct).ConfigureAwait(false);
        // 成功附加动作留在入口（模板返回之后）：OnAfter 之后的缓存写入异常原语义即不触发
        // OnError 与判死，与迁移前逐位等价。
        string? key = effectiveCacheKey;
        if (key is null && state.CacheKey is not null)
        {
            // F01：键组装单一真源——分页续页等不预计算的入口也并入形状哈希，
            // 原实现按"租户作用域 + 用户 key"直接拼装，缺形状维度。
            key = EffectiveCacheKey(builder);
        }
        if (key is not null && boundTransaction is null && !state.UseReadRoute)
        {
            // Q09（2026-12-12 缺陷 Q10）：缓存的浅拷贝语义第二处声明（第一处是
            // QueryBuilder.WithCache 的 XML doc）：这里存的是**新 List 实例**，元素仍是
            // 本次调用方拿到的同一批实体对象——命中缓存的后续调用方与首次调用方共享实体。
            // 读取方应视为只读；需要修改时自行深拷贝（或关闭缓存）。
            state.QueryCache.Set(key, new List<T>(list), state.CacheTtl);
        }
        return list;
    }

    /// <summary>S01：ToList 策略点的状态包（执行状态 + 弹性上下文，值类型零分配）。
    /// 用具名 struct 而非元组：元组类型实参的内层括号会干扰门禁 G25 的签名解析。</summary>
    private readonly record struct ListEntryState<T>(
        QueryExecutionState<T> State, ResilienceContext Resilience) where T : class, new();

    /// <summary>S01：ToList 策略点——弹性编排与每次尝试的超时归一（原 ExecuteQueryAsync
    /// 的 core lambda 原样迁入；lambda 分配面与迁移前一致，模板内零新增分配）。</summary>
    private readonly struct ListEntryCore<T> :
        IEntryCore<ListEntryState<T>, List<T>>
        where T : class, new()
    {
        public static ValueTask<List<T>> ExecuteAsync(
            ListEntryState<T> s, CancellationToken ct)
            => ExecuteWithResilienceAsync(
                s.Resilience,
                static (inner, token) =>
                {
                    long startTimestamp = CommandTimeoutNormalizer.Begin(
                        CommandTimeoutNormalizer.RequiresElapsedCheck(inner.Dialect, inner.CommandTimeoutSeconds));
                    return WithCommandTimeoutCheck(
                        ExecuteListCoreAsync(inner, token),
                        startTimestamp, inner.CommandTimeoutSeconds,
                        CommandTimeoutNormalizer.RequiresReadUnwrapCheck(
                            inner.Dialect, inner.CommandTimeoutSeconds));
                },
                s.State,
                s.State.BoundTransaction,
                ct);

        public static int RowCount(List<T> result) => result.Count;

        public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(
            ListEntryState<T> state, List<T> result) => null;
    }

    /// <summary>通知所有拦截器 OnError——单个拦截器抛出的异常被吞掉，
    /// 不覆盖原始执行异常、不阻断其他拦截器或后续资源清理；
    /// 吞掉的同时计入 <see cref="PalORMMetrics.InterceptorOnErrorFailures"/>（审计 ERR-010：
    /// 原"零痕迹吞"使审计拦截器自身 bug 永不可见）。internal 供契约测试直调。</summary>
    internal static void NotifyInterceptorsOnError(
        List<IQueryInterceptor> interceptors, QueryContext context, Exception exception)
    {
        // v3.1：默认会话无拦截器——空列表直接返回，避免 foreach 迭代与方法调用开销。
        if (interceptors.Count == 0) return;
        foreach (IQueryInterceptor interceptor in interceptors)
        {
            try { interceptor.OnError(context, exception); }
            catch { PalORMMetrics.RecordInterceptorOnErrorFailure(); }
        }
    }

    /// <summary>触发所有拦截器的 OnBefore——v3.1 抽出辅助，让 SELECT/UPDATE 管线共用并保留"空列表跳过"优化。
    /// R3（v5.6.0）改 internal：DataSession.ExecuteAsync（原始 DDL/DML）接入同一三段式。</summary>
    internal static void NotifyInterceptorsOnBefore(
        List<IQueryInterceptor> interceptors, QueryContext context)
    {
        if (interceptors.Count == 0) return;
        foreach (IQueryInterceptor interceptor in interceptors) interceptor.OnBefore(context);
    }

    /// <summary>触发所有拦截器的 OnAfter——v3.1 抽出辅助，让 SELECT/UPDATE 管线共用并保留"空列表跳过"优化。
    /// 起始时间戳由调用方传入，仅当拦截器非空时才会经 GetElapsedTime 现算 Elapsed
    /// （调用方需保证拦截器非空时 swStart 也非 null）。
    /// R3（v5.6.0）改 internal：DataSession.ExecuteAsync（原始 DDL/DML）接入。
    /// A7（2026-10-01 全 API 逐项轮）：参数由 <c>Stopwatch?</c> 改 <c>long?</c> 起始时间戳——
    /// 消每查询的 Stopwatch 对象分配；Elapsed 语义（单调差值）逐位等价。</summary>
    internal static void NotifyInterceptorsOnAfter(
        List<IQueryInterceptor> interceptors, QueryContext context, long? swStart, int count)
    {
        if (interceptors.Count == 0) return;
        // 调用方契约：interceptors.Count > 0 时 swStart 必非 null（needStopwatch = observed || interceptors.Count > 0）。
        TimeSpan elapsed = Stopwatch.GetElapsedTime(swStart!.Value);
        foreach (IQueryInterceptor interceptor in interceptors)
            interceptor.OnAfter(context, elapsed, count);
    }

    /// <summary>返回第一行实体；无结果抛 <see cref="InvalidOperationException"/>。
    /// <para>内部限制 Take(1) 并跳过缓存写入——截断结果写入用户缓存键会导致同键 ToListAsync 静默丢行。</para>
    /// <para>G1（2026-10-13 五轮全量重读微项包）：截断族改走 <see cref="ExecuteQueryRowsAsync{T}"/>
    /// 单行物化内核——不再为最多 2 行的结果建 List（约 −56B/次），管线语义（拦截器时序/
    /// 观测性/弹性覆盖/A9 复用槽/截断防护）与 ToListAsync 逐位一致。</para></summary>
    public static async ValueTask<T> FirstAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
    {
        T? result = await FirstOrDefaultAsync(builder, ct).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Sequence contains no elements.");
    }

    /// <summary>返回第一行实体，无结果返回 null。
    /// <para>内部限制 Take(1) 并跳过缓存写入——截断结果写入用户缓存键会导致同键 ToListAsync 静默丢行。</para></summary>
    public static ValueTask<T?> FirstOrDefaultAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        return FirstOrDefaultEntryAsync(builder, ct);
    }

    private static async ValueTask<T?> FirstOrDefaultEntryAsync<T>(QueryBuilder<T> builder, CancellationToken ct) where T : class, new()
    {
        var limited = builder;
        // Q3（2026-12-15）：单行断言按「原结果上界与检测上限的较小值」读取。
        // First 只需要 1 行且 Take 合法值 ≥1，故上界恒 1（用户 Take 已保留）。
        int limit = 1;
        limited._take = limit;
        limited._takeLiteral = true;   // SQLite 上内联成 LIMIT 1（理由与实测见 QueryBuilder.LiteralTakeValue）
        // First/Single 族的 _take 截断列表不得写入用户缓存键——后续同键 ToListAsync
        // 会命中截断数据静默丢行（ITM-406）
        limited._cacheKey = null;
        (T? row, _) = await ExecuteQueryRowsAsync(limited, maxRows: limit, ct).ConfigureAwait(false);
        return row;
    }

    /// <summary>Q3：单行断言的有效上界 = min(用户已有 Take, 检测上限 2)。
    /// Take(1).SingleAsync() 读 1 行即成功（旧实现覆写为 2 把合法的 1 行结果误判为多行）。</summary>
    private static int SingleRowLimit<T>(QueryBuilder<T> builder) where T : class, new()
        => builder._take is { } userTake ? Math.Min(userTake, 2) : 2;

    /// <summary>返回恰好一行实体；无结果或多于一行均抛 <see cref="InvalidOperationException"/>。
    /// <para>内部限制 min(已有 Take, 2) 检测多行并跳过缓存写入（同 FirstOrDefaultAsync 的截断防护）。</para></summary>
    public static async ValueTask<T> SingleAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        var limited = builder;
        int limit = SingleRowLimit(builder);
        limited._take = limit;
        limited._takeLiteral = true;   // SQLite 上内联成 LIMIT 1/2（同 FirstOrDefaultAsync）
        limited._cacheKey = null;
        (T? row, int count) = await ExecuteQueryRowsAsync(limited, maxRows: limit, ct).ConfigureAwait(false);
        if (count == 1) return row!;
        throw new InvalidOperationException(count == 0 ? "Empty." : "More than one.");
    }

    /// <summary>返回至多一行实体：无结果返回 null，多于一行抛 <see cref="InvalidOperationException"/>。
    /// <para>内部限制 min(已有 Take, 2) 检测多行并跳过缓存写入（同 FirstOrDefaultAsync 的截断防护）。</para></summary>
    public static async ValueTask<T?> SingleOrDefaultAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        var limited = builder;
        int limit = SingleRowLimit(builder);
        limited._take = limit;
        limited._takeLiteral = true;   // SQLite 上内联成 LIMIT 1/2（同 FirstOrDefaultAsync）
        limited._cacheKey = null;
        (T? row, int count) = await ExecuteQueryRowsAsync(limited, maxRows: limit, ct).ConfigureAwait(false);
        return count <= 1 ? row : throw new InvalidOperationException("More than one.");
    }

    /// <summary>G1（2026-10-13 五轮全量重读微项包）：First/Single 截断族的单行物化执行内核——
    /// 与 <see cref="ExecuteQueryAsync{T}"/>（ToList 管线）<b>语义逐位一致</b>（拦截器
    /// OnBefore → OnAfter(实际行数) → OnError、观测性、弹性覆盖、A9 复用槽、A1 并行池归还、
    /// READ-001 读连接失效），差异仅在物化：最多 maxRows 行直读进返回元组，不建 List
    ///（截断族原先为 1~2 行结果付 List + 元素数组约 56B，且 OnAfter 行数口径不变）。
    /// <para><b>缓存写入结构性跳过</b>：三个调用方入口在进入前清空 _cacheKey（ITM-406 截断防护），
    /// 本内核无缓存写入面。maxRows 恒等于已设的 Take 值（1 或 2）——SQL 的 LIMIT 已在服务端
    /// 截断，循环上限是双保险而非额外扫描。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "与 ExecuteQueryAsync/ExecuteForEachAsync 同构的管线形态（执行/拦截器/观测性三段式）——"
            + "单行变体必须保持同一语义结构，抽公共化会为各处引入一层间接（PipelineParityContractTests 的既有取舍）。")]
    private static async ValueTask<(T? Row, int Rows)> ExecuteQueryRowsAsync<T>(
        QueryBuilder<T> builder, int maxRows, CancellationToken ct, object? operationOwner = null)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // F06：Raw 子句的连接态标脏在执行期
        builder.MarkRawSqlStateUnknownIfNeeded();
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.");
        string sql = builder.BuildSql();
        IReadOnlyList<ParameterBinding> parameters = builder.GetQueryParameterBindings();
        List<IQueryInterceptor> interceptors = builder._interceptors;
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(sql, QueryBuilderShared.Materialize(parameters, builder._paramFactory), builder._sensitiveMasks)
            : default;
        const string operation = "select";
        bool observed = builder._tracing || builder._metrics;
        // P1-6（2026-12-06）：观测归内核单点——有会话时由内核按「会话开关 ∪ builder 开关」发射
        // （同一命令只有一份 Activity/指标样本；builder 不再手写，双开关同开不翻倍）。
        // 无会话（测试手工构造的 builder 直连形态）时本地发射，保持可观测。
        QueryObservation? localObservation = builder._session is null && observed
            ? StartObservation(builder, operation)
            : null;
        bool needStopwatch = observed || interceptors.Count > 0;
        long? swStart = needStopwatch ? Stopwatch.GetTimestamp() : null;
        SessionOperationState operationState = builder._operationState;
        DbTransaction? boundTransaction = builder.GetActiveTransaction();
        ResilienceContext resilience = builder.CreateResilienceContext();
        var state = new QueryExecutionState<T>(
            builder._conn, builder._useReadRoute, operationState,
            builder._readConnProvider, builder._querySlot, builder._factory,
            builder._take, builder._prepared, DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout), builder._dialect, builder._queryCache,
            builder._cacheKey, builder._cacheTtl,
            sql, parameters, builder._paramFactory, context, interceptors, swStart, boundTransaction,
            builder._readConnReturner, builder._syncRowRead, builder._syncIo, builder._session,
            BuildExecutionOptions(builder, operation));
        var hooks = new ExecutionTemplate.FailureHooks(builder._session, builder._readConnInvalidator, resilience);
        // S01（2026-12-10）：统一编排模板（Rows 第三批）——租约/拦截器三段式/观测收尾/
        // 判死与读连接失效与其余入口共用一份实现。
        // S01：租约在入口的 async 方法体内取得、移交模板释放（时机同原骨架）。
        SessionOperationState.SessionOperationLease operationLease =
            operationState.EnterReadOnly(operationOwner);
        return await ExecutionTemplate.ExecuteEntryAsync<
            RowsEntryCore<T>, RowsEntryState<T>, (T? Row, int Rows)>(
            operationLease,
            new RowsEntryState<T>(state, maxRows, resilience),
            interceptors, context, localObservation, swStart, hooks, ct).ConfigureAwait(false);
    }

    /// <summary>S01：Rows（First/Single）策略点状态包（执行状态 + maxRows + 弹性上下文）。</summary>
    private readonly record struct RowsEntryState<T>(
        QueryExecutionState<T> State, int MaxRows, ResilienceContext Resilience) where T : class, new();

    /// <summary>S01：Rows 策略点——弹性编排与超时归一（core lambda 与原实现同形）。</summary>
    private readonly struct RowsEntryCore<T> :
        IEntryCore<RowsEntryState<T>, (T? Row, int Rows)>
        where T : class, new()
    {
        public static ValueTask<(T? Row, int Rows)> ExecuteAsync(
            RowsEntryState<T> s, CancellationToken ct)
            => ExecuteWithResilienceAsync(
                s.Resilience,
                static (inner, token) =>
                {
                    long startTimestamp = CommandTimeoutNormalizer.Begin(
                        CommandTimeoutNormalizer.RequiresElapsedCheck(inner.State.Dialect, inner.State.CommandTimeoutSeconds));
                    return WithCommandTimeoutCheck(
                        ExecuteRowsCoreAsync(inner.State, inner.MaxRows, token),
                        startTimestamp, inner.State.CommandTimeoutSeconds,
                        CommandTimeoutNormalizer.RequiresReadUnwrapCheck(
                            inner.State.Dialect, inner.State.CommandTimeoutSeconds));
                },
                s,
                s.State.BoundTransaction,
                ct);

        public static int RowCount((T? Row, int Rows) result) => result.Rows;

        public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(
            RowsEntryState<T> state, (T? Row, int Rows) result) => null;
    }

    /// <summary>键集（keyset）分页：返回一页数据与总行数。
    /// <para><b>P0-1（2026-10-12）PG 单往返默认路径</b>：PG 方言 + 默认 READ COMMITTED +
    /// 无外部事务 + 无拦截器/观测性时，COUNT 与页查询打包为一个 <c>DbBatch</c> 单次协议往返
    ///（原形态 BEGIN+COUNT+SELECT+COMMIT 四次往返）。该形态下快照语义与原先逐位一致——
    /// READ COMMITTED 的事务内两条语句本就<b>各取快照</b>（Total 与页行可能不一致），
    /// 需要强一致快照请 <see cref="DataSession{TProvider}.WithIsolationLevel"/>(Snapshot/Serializable)
    /// 或外部事务（两者都走经典事务路径）。MySQL（RR 快照有真实一致性）与 SQLite 保持
    /// 经典事务路径。</para></summary>
    /// <para><b>各方言经典路径的快照语义</b>（决策 MySQL 不入批路径的依据，2026-10-12 复核）：
    /// MySQL InnoDB 默认 REPEATABLE READ 下，事务内 COUNT 与页查询<b>共享同一快照</b>
    ///（快照在事务首次读取时建立）——Total 与页行保证一致；SQLite 延迟读事务下两语句
    /// 看到同一一致性读视图；PG 默认 READ COMMITTED 下两语句各取快照（Total 与页行可能
    /// 不一致，需强一致用 Snapshot/Serializable 隔离）。批路径（仅 PG 默认形态）以
    /// "两快照"为契约，与 PG 经典路径逐位等价。</para>
    /// <para>lastValue 为上一页末行的 orderBy 键值：非默认值时生成 <c>orderBy &lt; lastValue</c>（降序）
    /// 或 <c>&gt;</c>（升序）续页条件；首页传 default。键值为 default 的行无法作为续页锚点。
    /// <b>值类型键</b>：本重载把 <c>default</c> 视为首页，键值 0 须改用可空重载并显式传
    /// <c>(TKey?)0</c>，否则会被当作无游标重复返回首页。</para>
    /// <para><b>Q1 前提（2026-12-15）</b>：单列游标重载要求 orderBy 列<b>唯一且非空</b>——
    /// 非唯一列在同一值组中间切开时必然漏行，请改用携带完整排序键的
    /// <see cref="ToPageAsync{T, TKey, TSecondaryKey}"/>(orderBy, tieBreaker, cursor)。</para>
    /// <para>ITM-582: ① COUNT 查询走 Tracing/Metrics 但<b>不经过</b> IQueryInterceptor（页查询经过）——
    /// 审计型拦截器不会看到 COUNT SQL；② builder 上已设的 <c>Skip()</c> 抛
    /// <see cref="InvalidOperationException"/>（键集分页以 lastValue 锚点续页，OFFSET 语义不适用；
    /// 静默丢弃用户显式设置的子句属危险行为，2026-10-29 由「忽略」改为「拒绝」）；③ 用户先行的
    /// <c>Take()</c> 仍被 pageSize 覆写（r9-S-B/r10-N2 补交付）。</para>
    public static ValueTask<(List<T> Rows, long Total)> ToPageAsync<T, TKey>(this QueryBuilder<T> builder,
        int pageSize, Expression<Func<T, TKey>> orderBy, TKey? lastValue = default, bool descending = true, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        if (builder.HasClause(QueryClauseKind.OrderBy))
            throw new InvalidOperationException(
                "ToPageAsync performs keyset pagination on the orderBy argument and cannot be combined with a pre-configured OrderBy; remove the existing OrderBy call.");
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        bool hasCursor = lastValue is not null && !EqualityComparer<TKey>.Default.Equals(lastValue, default);
        string orderColumn = MemberResolver.GetColumnName<T, TKey>(orderBy);
        return ToPageEntryAsync(builder, pageSize,
            new PageOrderSpec(orderColumn, null, lastValue, null, hasCursor, descending), ct);
    }

    /// <summary>H17（2026-12-03）：键集分页的可空值类型游标重载——支持 <c>lastValue = 0</c> 等
    /// 合法默认值键，消除 <c>EqualityComparer&lt;TKey&gt;.Default.Equals(lastValue, default)</c>
    /// 将 0 误判为空游标导致的分页死循环。</summary>
    public static ValueTask<(List<T> Rows, long Total)> ToPageAsync<T, TKey>(
        this QueryBuilder<T> builder,
        int pageSize,
        Expression<Func<T, TKey>> orderBy,
        TKey? lastValue,
        bool descending = true,
        CancellationToken ct = default)
        where T : class, new()
        where TKey : struct
    {
        if (builder.HasClause(QueryClauseKind.OrderBy))
            throw new InvalidOperationException(
                "ToPageAsync performs keyset pagination on the orderBy argument and cannot be combined with a pre-configured OrderBy; remove the existing OrderBy call.");
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        string orderColumn = MemberResolver.GetColumnName<T, TKey>(orderBy);
        return ToPageEntryAsync(builder, pageSize,
            new PageOrderSpec(orderColumn, null, lastValue.GetValueOrDefault(), null, lastValue.HasValue, descending), ct);
    }

    /// <summary>Q1（2026-12-15）：携带完整排序键的键集分页——<paramref name="orderBy"/> 可非唯一，
    /// <paramref name="tieBreaker"/> 必须是实体单主键，二者构成稳定全序（ORDER BY order, pk）。
    /// <para><b>为什么需要</b>：单列游标越页在同值组中间切开时必然漏行；双键游标把
    /// <c>(grp &gt; @g OR (grp = @g AND id &gt; @id))</c> 作为整体谓词与既有条件取交。
    /// 降序同步翻转两列方向。游标以非空元组显式表达（null = 首页），合法的 0 值键不再被误判为首页；
    /// 可空排序列/非主键 tieBreaker 在执行前明确拒绝（须先定义稳定全序）。</para></summary>
    public static ValueTask<(List<T> Rows, long Total)> ToPageAsync<T, TKey, TSecondaryKey>(
        this QueryBuilder<T> builder,
        int pageSize,
        Expression<Func<T, TKey>> orderBy,
        Expression<Func<T, TSecondaryKey>> tieBreaker,
        (TKey Order, TSecondaryKey Tie)? cursor = null,
        bool descending = true,
        CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(orderBy);
        ArgumentNullException.ThrowIfNull(tieBreaker);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (builder.HasClause(QueryClauseKind.OrderBy))
            throw new InvalidOperationException(
                "ToPageAsync performs keyset pagination on the orderBy argument and cannot be combined with a pre-configured OrderBy; remove the existing OrderBy call.");
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        string orderColumn = MemberResolver.GetColumnName<T, TKey>(orderBy);
        string tieColumn = MemberResolver.GetColumnName<T, TSecondaryKey>(tieBreaker);
        if (!PalORM_Runtime.PkColumns.TryGetValue(typeof(T), out string? pkColumn)
            || !string.Equals(pkColumn, tieColumn, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                "ToPageAsync with a full sort key requires the tie-breaker to be the entity's single primary key; "
                + $"column '{tieColumn}' is not the primary key. Supply the primary key as the tie-breaker.");
        }
        if (PalORM_Runtime.IsColumnNullable(typeof(T), orderColumn))
        {
            throw new NotSupportedException(
                $"ToPageAsync requires a non-nullable ordering column; column '{orderColumn}' is nullable. "
                + "Use a non-nullable leading sort column (or define a null-ordering policy) before keyset paging.");
        }
        bool hasCursor = cursor.HasValue;
        object? orderCursor = hasCursor ? cursor!.Value.Order : null;
        object? tieCursor = hasCursor ? cursor!.Value.Tie : null;
        return ToPageEntryAsync(builder, pageSize,
            new PageOrderSpec(orderColumn, tieColumn, orderCursor, tieCursor, hasCursor, descending), ct);
    }

    /// <summary>P2（2026-12-15）：仅续页的无总数键集分页（完整排序键：排序列 + 主键 tie-breaker）。
    /// 取 <c>pageSize + 1</c> 行判断是否还有下一页（额外一行只用于 HasMore，不交付），
    /// 下一游标取最后一条交付记录。校验正数、加一溢出、空页与末页。与 <see cref="ToPageAsync{T, TKey, TSecondaryKey}"/>
    /// 共用完整排序键与续页谓词；需要精确总数时继续用 ToPageAsync（对未加续页条件的基查询计数，
    /// 外部事务照常绑定）。</summary>
    public static ValueTask<(List<T> Rows, bool HasMore)> ToKeysetPageAsync<T, TKey, TSecondaryKey>(
        this QueryBuilder<T> builder,
        int pageSize,
        Expression<Func<T, TKey>> orderBy,
        Expression<Func<T, TSecondaryKey>> tieBreaker,
        (TKey Order, TSecondaryKey Tie)? cursor = null,
        bool descending = true,
        CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(orderBy);
        ArgumentNullException.ThrowIfNull(tieBreaker);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (pageSize == int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageSize), pageSize, "pageSize + 1 overflows Int32; use a smaller page size.");
        }
        if (builder.HasClause(QueryClauseKind.OrderBy))
        {
            throw new InvalidOperationException(
                "ToKeysetPageAsync performs keyset pagination on the orderBy argument and cannot be combined with a pre-configured OrderBy; remove the existing OrderBy call.");
        }
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        string orderColumn = MemberResolver.GetColumnName<T, TKey>(orderBy);
        string tieColumn = MemberResolver.GetColumnName<T, TSecondaryKey>(tieBreaker);
        if (!PalORM_Runtime.PkColumns.TryGetValue(typeof(T), out string? pkColumn)
            || !string.Equals(pkColumn, tieColumn, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                "ToKeysetPageAsync with a full sort key requires the tie-breaker to be the entity's single primary key; "
                + $"column '{tieColumn}' is not the primary key. Supply the primary key as the tie-breaker.");
        }
        if (PalORM_Runtime.IsColumnNullable(typeof(T), orderColumn))
        {
            throw new NotSupportedException(
                $"ToKeysetPageAsync requires a non-nullable ordering column; column '{orderColumn}' is nullable. "
                + "Use a non-nullable leading sort column (or define a null-ordering policy) before keyset paging.");
        }
        bool hasCursor = cursor.HasValue;
        object? orderCursor = hasCursor ? cursor!.Value.Order : null;
        object? tieCursor = hasCursor ? cursor!.Value.Tie : null;
        return ToKeysetPageEntryAsync(builder, pageSize,
            new PageOrderSpec(orderColumn, tieColumn, orderCursor, tieCursor, hasCursor, descending), ct);
    }

    /// <summary>P2：仅续页的无总数键集分页（单排序键重载——要求排序列唯一、非空，与
    /// <c>ToPageAsync</c> 单键重载同一前提；非唯一排序列请使用带 tieBreaker 的重载）。</summary>
    public static ValueTask<(List<T> Rows, bool HasMore)> ToKeysetPageAsync<T, TKey>(
        this QueryBuilder<T> builder,
        int pageSize,
        Expression<Func<T, TKey>> orderBy,
        TKey? lastValue = default,
        bool descending = true,
        CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(orderBy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (pageSize == int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageSize), pageSize, "pageSize + 1 overflows Int32; use a smaller page size.");
        }
        if (builder.HasClause(QueryClauseKind.OrderBy))
        {
            throw new InvalidOperationException(
                "ToKeysetPageAsync performs keyset pagination on the orderBy argument and cannot be combined with a pre-configured OrderBy; remove the existing OrderBy call.");
        }
        if (builder._operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            builder._operationState.PrewarmCurrentOperationOwner();
        bool hasCursor = lastValue is not null && !EqualityComparer<TKey>.Default.Equals(lastValue, default);
        string orderColumn = MemberResolver.GetColumnName<T, TKey>(orderBy);
        return ToKeysetPageEntryAsync(builder, pageSize,
            new PageOrderSpec(orderColumn, null, lastValue, null, hasCursor, descending), ct);
    }

    private static async ValueTask<(List<T> Rows, bool HasMore)> ToKeysetPageEntryAsync<T>(
        QueryBuilder<T> builder, int pageSize, PageOrderSpec order, CancellationToken ct)
        where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        builder.MarkRawSqlStateUnknownIfNeeded();
        var paged = builder.CloneForExecution();
        paged._useReadRoute = false;
        if (paged._session is { } pagedSession)
            paged._conn = pagedSession.GetPrimaryConnectionForExecution();
        if (paged._skip.HasValue)
        {
            throw new InvalidOperationException(
                "ToKeysetPageAsync uses keyset pagination with the cursor as the continuation anchor, so a Skip() on the builder "
                + "would be silently ignored. Remove Skip(), or use ToListAsync with Skip/Take for OFFSET pagination.");
        }
        int fetchLimit = pageSize + 1;
        paged._take = fetchLimit;
        paged._takeLiteral = false;
        paged._cacheKey = null;
        string operation = order.Descending ? "<" : ">";
        string orderByColumn = paged.ResolveQualifiedColumn(order.OrderColumn);
        string? tieColumn = order.TieColumn is null ? null : paged.ResolveQualifiedColumn(order.TieColumn);
        if (order.HasCursor)
        {
            paged.AddKeysetComparison(
                orderByColumn, operation, order.OrderCursor,
                tieColumn, order.TieCursor, order.OrderColumn, order.TieColumn);
        }
        paged.AddOrderBy(orderByColumn, order.Descending);
        if (tieColumn is not null)
            paged.AddOrderBy(tieColumn, order.Descending);
        List<T> rows = await ExecuteQueryAsync(paged, ct, operationLease.Owner).ConfigureAwait(false);
        bool hasMore = rows.Count > pageSize;
        if (hasMore)
            rows.RemoveRange(pageSize, rows.Count - pageSize);
        return (rows, hasMore);
    }

    /// <summary>键集分页的排序与游标规格（Q1：单键与双键共用同一执行内核）。</summary>
    private readonly record struct PageOrderSpec(
        string OrderColumn,
        string? TieColumn,
        object? OrderCursor,
        object? TieCursor,
        bool HasCursor,
        bool Descending);

    /// <summary>H16：承载 ForEachAsync 用户回调抛出的异常，阻止外层瞬时重试重复交付前 N 行。</summary>
    private sealed class CallbackFailureHolder
    {
        public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure;
    }

    // ── Q01a：读入口物化策略（static abstract 分派，零委托/闭包分配）──
    // 三个策略只负责逐行读取与构造返回值；Complete/Fail 的配对、观测收尾与判死由
    // DataSession.ExecuteReaderMaterializeAsync 统一承担。

    /// <summary>Q01a：列表物化策略状态（工厂 + 预分配容量 + 同步逐行开关）。</summary>
    private readonly record struct ListMaterializeState<T>(
        Func<DbDataReader, T> Factory, int Capacity, bool SyncRead) where T : class, new();

    /// <summary>Q01a：列表物化策略——读取全部行并构造 List（迁移前 ExecuteListCoreAsync 物化段）。</summary>
    private readonly struct ListMaterializer<T> : IReaderMaterializer<ListMaterializeState<T>, List<T>>
        where T : class, new()
    {
        public static ValueTask<List<T>> MaterializeAsync(
            DbDataReader reader, ListMaterializeState<T> state, CancellationToken ct)
            => ResultListReader.ReadAllAsync(
                reader, state.Factory, state.Capacity, ct, syncRead: state.SyncRead);

        public static int RowCount(List<T> result) => result.Count;
    }

    /// <summary>Q01a：首行物化策略状态（工厂 + 最多读取行数 + 同步逐行开关）。</summary>
    private readonly record struct RowsMaterializeState<T>(
        Func<DbDataReader, T> Factory, int MaxRows, bool SyncRead) where T : class, new();

    /// <summary>Q01a：首行物化策略——最多读取 maxRows 行、仅第一行物化（迁移前
    /// ExecuteRowsCoreAsync 的 First/Single 物化段）。</summary>
    private readonly struct RowsMaterializer<T> :
        IReaderMaterializer<RowsMaterializeState<T>, (T? Row, int Rows)>
        where T : class, new()
    {
        public static async ValueTask<(T? Row, int Rows)> MaterializeAsync(
            DbDataReader reader, RowsMaterializeState<T> state, CancellationToken ct)
        {
            T? first = null;
            int rows = 0;
            while (rows < state.MaxRows && await ReadRow(reader, state.SyncRead, ct).ConfigureAwait(false))
            {
                if (rows == 0)
                    first = state.Factory(reader);
                rows++;
            }
            return (first, rows);
        }

        public static int RowCount((T? Row, int Rows) result) => result.Rows;
    }

    /// <summary>Q01a：流式物化策略状态（工厂 + 行回调 + H16 异常容器 + 同步逐行开关）。
    /// <see cref="CallbackFailureHolder"/> 是引用类型，跨 struct 传递仍指向同一实例。</summary>
    private readonly record struct ForEachMaterializeState<T>(
        Func<DbDataReader, T> Factory,
        Func<T, CancellationToken, ValueTask> Action,
        CallbackFailureHolder CallbackFailure,
        bool SyncRead) where T : class, new();

    /// <summary>Q01a：流式物化策略——逐行读并回调（迁移前 ExecuteForEachCoreAsync 的读循环）。
    /// 回调异常按 H16 存入 holder 并正常返回，由外层 PostCheck 原栈重抛；不进入内核的
    /// 读阶段失败路径（该行已交付，连接本身无故障）。</summary>
    private readonly struct ForEachMaterializer<T> :
        IReaderMaterializer<ForEachMaterializeState<T>, long>
        where T : class, new()
    {
        public static async ValueTask<long> MaterializeAsync(
            DbDataReader reader, ForEachMaterializeState<T> state, CancellationToken ct)
        {
            long rowCount = 0;
            while (await ReadRow(reader, state.SyncRead, ct).ConfigureAwait(false))
            {
                T row = state.Factory(reader);
                try
                {
                    await state.Action(row, ct).ConfigureAwait(false);
                }
                catch (Exception callbackException)
                {
                    // H16（2026-12-03）：已开始向用户回调交付行后，回调抛出的异常不可触发外层重试
                    //（重放会重复消费前 N 行）。存入 holder 正常返回以绕过重试循环，外层原栈重抛。
                    state.CallbackFailure.Failure =
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callbackException);
                    return rowCount;
                }
                rowCount++;
            }
            return rowCount;
        }

        public static int RowCount(long result) => (int)result;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "分页事务骨架（自开/复用、提交/回滚/还原/释放）叠加 PG 无事务批路径与 "
            + "MySQL 事务内批路径分支；拆分需跨方法传递事务生命周期与提交标志，状态面更大。")]
    private static async ValueTask<(List<T> Rows, long Total)> ToPageEntryAsync<T>(QueryBuilder<T> builder,
        int pageSize, PageOrderSpec order, CancellationToken ct) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // Q02：keyset 续页比较的游标值按 orderBy 列的敏感掩码登记（未限定列名一次解析复用）。
        string sensitiveOrderColumn = order.OrderColumn;
        using SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        // F06：Raw 子句的连接态标脏在执行期
        builder.MarkRawSqlStateUnknownIfNeeded();
        // DIG-B2（2026-11-24）：ToPageAsync 是第五个执行入口，投影守卫必须与 ToList/
        // ForEach/ExecuteList/ExecuteQueryRows 四入口同口径。批分页内核直接用 _factory 物化
        // 全列实体而不过 ExecuteListAsync，且 PALORM033 对链式调用无能为力——缺此守卫时
        // Select(...).ToPageAsync() 静默返回全列，与「Select 投影必抛」契约分叉。
        if (builder._selectColumns is not null)
            throw new NotSupportedException(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.");
        var paged = builder.CloneForExecution();
        paged._useReadRoute = false;
        // FLT-5（2026-11-23）：分页路径全程直用 paged._conn（建事务/建批/建命令），不经
        // AcquireExecutionConnectionAsync——此处刷新为会话现值，否则判死重建后仍用旧快照。
        if (paged._session is { } pagedSession)
            paged._conn = pagedSession.GetPrimaryConnectionForExecution();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (paged._skip.HasValue)
            throw new InvalidOperationException(
                "ToPageAsync uses keyset pagination with lastValue as the continuation anchor, so a Skip() on the builder "
                + "would be silently ignored. Remove Skip(), or use ToListAsync with Skip/Take for OFFSET pagination.");
        paged._take = pageSize;
        paged._takeLiteral = false;   // pageSize 由调用方给、值域无界：必须参数化，保住 SHAPE-010 的有限形状集
        // r9-S-A(P1)：页截断结果不得写入用户缓存键——同键 ToListAsync 将静默命中单页子集
        // （ITM-406 同型面唯一漏口，First/Single/SingleOrDefault 三入口均已清）
        paged._cacheKey = null;
        DbTransaction? existingTransaction = paged.GetActiveTransaction();
        // P0-1（2026-10-12 全量重读）：PG 默认形态的单往返分页——COUNT 与页 SELECT 打进一个
        // DbBatch 单次协议往返。PG 默认 READ COMMITTED 下事务内两条语句<b>各取快照</b>
        //（ToPageAsync 注释既有登记：Total 与页行可能不一致），原路径 BEGIN+COUNT+SELECT+COMMIT
        // 四次往返中 BEGIN/COMMIT 两次买不到任何一致性，纯属开销；批内两条语句的快照语义
        // 与原形态逐位一致。其余形态（强隔离/外部事务/SQLite/MySQL——RR 快照有真实一致性
        // 价值）走下方经典事务路径；门禁细则见 CanUseBatchedPage。
        if (CanUseBatchedPage(paged, existingTransaction))
        {
            return await ExecuteBatchedPageAsync(paged, pageSize, order, ct)
                .ConfigureAwait(false);
        }
        // ITM-649：自有事务经 PublishTransaction 登记进 SessionOperationState——会话 Dispose
        // 与事务门禁可见该事务（此前直接 BeginTransactionAsync 自包含但登记缺席；若 Dispose/
        // 门禁依赖登记状态则为盲区）。外部事务已由其创建方登记，此处不重复发布。
        // r5-S2：自开事务 honoring 会话 WithIsolationLevel——原裸调 BeginTransactionAsync
        // 恒驱动默认，Serializable/Snapshot 会话的分页一致性快照被静默降级。
        // 隔离实口径（2026-10-12 注明）：事务使 COUNT 与页查询在 MySQL RR / SQLite 延迟读
        // 下看到同一快照；PG 默认 READ COMMITTED 下两条语句各取快照，Total 与页行可能
        // 不一致——需要强一致请 WithIsolationLevel(Snapshot/Serializable)。
        DbTransaction transaction = existingTransaction
            ?? (paged._isolationLevel is { } iso
                ? await paged._conn.BeginTransactionAsync(iso, ct).ConfigureAwait(false)
                : await paged._conn.BeginTransactionAsync(ct).ConfigureAwait(false));
        bool ownsTransaction = existingTransaction is null;
        Exception? primaryException = null;
        // T1（v5.6.0）：同 WithTransaction——提交尝试标志区分提交失败与查询失败
        bool commitAttempted = false;
        // ITM-793(r21)：登记两步移入 try——PublishTransaction 可抛（ObjectDisposed，窄窗口），
        // 原位置抛出会让刚开启的自有事务无 rollback 无 dispose（连接持开事务）。finally 已按
        // ownsTransaction 处置，登记失败同样走该路径。
        try
        {
            if (ownsTransaction)
                paged._operationState.PublishTransaction(transaction, operationLease.Owner);
            paged._transaction = transaction;
            string countSql = paged.BuildCountSql();
            long total;
            List<T> rows;
            if (CanUseBatchedPageInTransaction(paged))
            {
                // S6：COUNT 与页 SELECT 打包为一个 DbBatch，单次协议往返；事务与隔离级别
                // 沿用经典路径，MySQL 的快照一致性语义不变。
                IReadOnlyList<DbParameter> countParameters = paged.GetCountParameters();
                string pageOperation = order.Descending ? "<" : ">";
                string pageOrderByColumn = paged.ResolveQualifiedColumn(order.OrderColumn);
                string? pageTieColumn = order.TieColumn is null ? null : paged.ResolveQualifiedColumn(order.TieColumn);
                if (order.HasCursor)
                {
                    paged.AddKeysetComparison(
                        pageOrderByColumn, pageOperation, order.OrderCursor,
                        pageTieColumn, order.TieCursor, sensitiveOrderColumn, order.TieColumn);
                }
                paged.AddOrderBy(pageOrderByColumn, order.Descending);
                if (pageTieColumn is not null)
                    paged.AddOrderBy(pageTieColumn, order.Descending);
                int pageTimeoutSeconds = DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout);
                long pageStartTimestamp = CommandTimeoutNormalizer.Begin(
                    CommandTimeoutNormalizer.RequiresElapsedCheck(paged._dialect, pageTimeoutSeconds));
                (rows, total) = await WithCommandTimeoutCheck(
                    ExecuteBatchedPageCoreAsync(
                        paged, pageSize, countSql, countParameters,
                        paged.BuildSql(), paged.GetQueryParameters(), transaction, ct),
                    pageStartTimestamp, pageTimeoutSeconds,
                    CommandTimeoutNormalizer.RequiresReadUnwrapCheck(paged._dialect, pageTimeoutSeconds))
                    .ConfigureAwait(false);
            }
            else
            {
                await using var countCommand = paged._conn.CreateCommand();
                countCommand.Transaction = transaction;
                countCommand.CommandText = countSql;
                countCommand.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout);
                AddParameters(countCommand, paged.GetCountParameterBindings(), paged._paramFactory, paged._copyParameter);
                object? countResult = await ExecuteScalarObservedAsync(
                    countCommand, paged, "count", BuildExecutionOptions(paged, "count"), ct).ConfigureAwait(false);
                // ITM-637：COUNT 结果理论恒非 null——驱动异常形态下显式报错比 NRE 近根因
                if (countResult is null)
                    throw new InvalidOperationException(
                        "COUNT query returned null scalar — the ADO.NET driver behaved unexpectedly.");
                total = countResult is long count ? count : Convert.ToInt64(countResult);

                string operation = order.Descending ? "<" : ">";
                // C16：orderBy 列解析一次复用（原 AddWhereComparison + AddOrderBy 各解析一次）
                string orderByColumn = paged.ResolveQualifiedColumn(order.OrderColumn);
                string? tieColumn = order.TieColumn is null ? null : paged.ResolveQualifiedColumn(order.TieColumn);
                if (order.HasCursor)
                {
                    paged.AddKeysetComparison(
                        orderByColumn, operation, order.OrderCursor,
                        tieColumn, order.TieCursor, sensitiveOrderColumn, order.TieColumn);
                }
                // review R3：如果 builder 已有 OrderBy，AddOrderBy 追加为次级排序键。
                // keyset 续页条件始终锚定 orderBy 参数列——用户预设排序不影响续页正确性。
                paged.AddOrderBy(orderByColumn, order.Descending);
                if (tieColumn is not null)
                    paged.AddOrderBy(tieColumn, order.Descending);
                rows = await ExecuteQueryAsync(
                    paged, ct, operationLease.Owner).ConfigureAwait(false);
            }
            if (ownsTransaction)
            {
                // T1（v5.6.0）：提交尝试标志——裁决依据见 TransactionCleanup.TrySkipRollbackAfterCommitFailure
                commitAttempted = true;
                await TransactionCleanup.CommitWithTimeoutAsync(
                    transaction, DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout), paged._syncIo, ct)
                    .ConfigureAwait(false);
            }
            return (rows, total);
        }
        catch (Exception exception)
        {
            primaryException = exception;
            // FLT-5（2026-11-23）：分页路径全程直用 paged._conn（不经 CreateCommand），判死须在此置位。
            builder._session?.MarkConnectionPoisoned(exception);
            if (ownsTransaction
                && (!commitAttempted
                    || !TransactionCleanup.TrySkipRollbackAfterCommitFailure(
                        builder._dialect, exception)))
            {
                await TransactionCleanup.RollbackPreservingAsync(
                    transaction, exception,
                    DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout), paged._syncIo, ct)
                    .ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                // 与 WithTransaction 同序：先还原登记状态，再释放事务本体（ITM-649）。
                paged._operationState.RestoreTransaction(transaction, existingTransaction);
                await TransactionCleanup.DisposeTransactionPreservingAsync(transaction, primaryException).ConfigureAwait(false);
            }
        }
    }

    /// <summary>P0-1：PG 单往返分页的门禁判定（从 ToPageEntryAsync 抽出，降 S3776）——
    /// 无外部事务、PG 方言、默认隔离（RC，COUNT 与页 SELECT 的快照一致性条件）、连接具备
    /// DbBatch 能力（第三方 PG 方言 Provider 探测失败回退）。
    /// <para>Q06（2026-12-12 全量重读审计缺陷 Q7）：拦截器/观测/AsPrepared 不再阻断批路径——
    /// 三段式编排与命令观测已在 <see cref="ExecuteBatchedPageCoreAsync"/> 内补齐（原实现
    /// 有拦截器或观测即回退经典路径，一次分页两次往返）。</para></summary>
    private static bool CanUseBatchedPage<T>(QueryBuilder<T> paged, DbTransaction? existingTransaction)
        where T : class, new()
        => existingTransaction is null
            && paged._dialect == SqlDialect.PostgreSql
            && paged._isolationLevel is null or System.Data.IsolationLevel.ReadCommitted
            && BatchedPageConnectionCapable(paged._conn);

    /// <summary>S6：MySQL 事务内单往返分页——COUNT 与页 SELECT 在同一个 DbBatch 里执行。
    /// 事务与隔离级别沿用经典路径（RR/RC 快照语义不变），只把两次往返压成一次。
    /// <para>Q06：拦截器/观测/AsPrepared 不再阻断批路径（同 <see cref="CanUseBatchedPage"/>）。</para></summary>
    private static bool CanUseBatchedPageInTransaction<T>(QueryBuilder<T> paged)
        where T : class, new()
        => paged._dialect == SqlDialect.MySql
            && BatchedPageConnectionCapable(paged._conn);

    /// <summary>P0-1：连接类型 → DbBatch 能力缓存（第三方 PG 方言 Provider 的连接未覆写
    /// CreateBatch 时基类抛 NotSupportedException——探测一次按类型记忆，稳态一次字典查询）。
    /// 与 SessionBatch.TryCreateBatch 的方言静态判定 + try/catch 兜底同纪律；本处分页路径
    /// 按 PG 方言门控后仍需面对自定义连接，探测结果缓存避免每页一次异常抛出成本。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> BatchedPageCapability = new();

    private static bool BatchedPageConnectionCapable(DbConnection connection)
    {
        Type connectionType = connection.GetType();
        if (BatchedPageCapability.TryGetValue(connectionType, out bool capable))
            return capable;
        try
        {
            using DbBatch probe = connection.CreateBatch();
            capable = true;
        }
        catch (NotSupportedException)
        {
            capable = false;
        }
        BatchedPageCapability.TryAdd(connectionType, capable);
        return capable;
    }

    /// <summary>P0-1：PG 单往返分页——COUNT 与页查询的语句/参数在批执行内核外构建一次，
    /// 重试经会话弹性策略包裹（幂等读，每次尝试重建批与读取器；经典路径的页查询同受
    /// 弹性覆盖，COUNT 原直连——批形态两条语句同享覆盖是收窄而非放松）。</summary>
    private static async ValueTask<(List<T> Rows, long Total)> ExecuteBatchedPageAsync<T>(
        QueryBuilder<T> paged, int pageSize, PageOrderSpec order, CancellationToken ct)
        where T : class, new()
    {
        // COUNT 先行构建（键集续页条件尚未注入——与经典路径的构建次序逐位一致，
        // COUNT 不含续页条件是 keyset 语义本体）
        string countSql = paged.BuildCountSql();
        IReadOnlyList<DbParameter> countParameters = paged.GetCountParameters();
        string operation = order.Descending ? "<" : ">";
        // C16：orderBy 列解析一次复用
        string orderByColumn = paged.ResolveQualifiedColumn(order.OrderColumn);
        string? tieColumn = order.TieColumn is null ? null : paged.ResolveQualifiedColumn(order.TieColumn);
        // Q02：游标值的敏感列掩码按 orderBy 列登记（未限定列名）。
        string sensitiveOrderColumn = order.OrderColumn;
        if (order.HasCursor)
        {
            paged.AddKeysetComparison(
                orderByColumn, operation, order.OrderCursor,
                tieColumn, order.TieCursor, sensitiveOrderColumn, order.TieColumn);
        }
        paged.AddOrderBy(orderByColumn, order.Descending);
        if (tieColumn is not null)
            paged.AddOrderBy(tieColumn, order.Descending);
        string pageSql = paged.BuildSql();
        IReadOnlyList<DbParameter> pageParameters = paged.GetQueryParameters();

        ResilienceExecutor resilience = paged.GetResilience();
        int pagedTimeoutSeconds = DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout);
        long pagedStartTimestamp = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(paged._dialect, pagedTimeoutSeconds));
        if (resilience.IsPassThrough)
            return await WithCommandTimeoutCheck(
                ExecuteBatchedPageCoreAsync<T>(
                    paged, pageSize, countSql, countParameters, pageSql, pageParameters,
                    transaction: null, ct),
                pagedStartTimestamp, pagedTimeoutSeconds,
                CommandTimeoutNormalizer.RequiresReadUnwrapCheck(paged._dialect, pagedTimeoutSeconds))
                .ConfigureAwait(false);
        // F3（2026-10-13 全量重读微项包）：R4-λ 清扫的漏网点——原形态捕获 6 个局部变量的闭包
        // 在非直通（默认）配置下每分页查询分配一个 display class。static lambda 按调用点缓存，
        // 值元组状态按值传递，语义逐位一致。
        return await resilience.ExecuteAsync(
            static (state, token) =>
            {
                long startTimestamp = CommandTimeoutNormalizer.Begin(
                    CommandTimeoutNormalizer.RequiresElapsedCheck(state.Dialect, state.TimeoutSeconds));
                return WithCommandTimeoutCheck(
                    ExecuteBatchedPageCoreAsync<T>(
                        state.Paged, state.PageSize, state.CountSql, state.CountParameters,
                        state.PageSql, state.PageParameters, transaction: null, token),
                    startTimestamp, state.TimeoutSeconds,
                    CommandTimeoutNormalizer.RequiresReadUnwrapCheck(state.Dialect, state.TimeoutSeconds));
            },
            (Paged: paged, PageSize: pageSize, CountSql: countSql, CountParameters: countParameters,
             PageSql: pageSql, PageParameters: pageParameters,
             Dialect: paged._dialect, TimeoutSeconds: DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout)),
            ct).ConfigureAwait(false);
    }

    /// <summary>P0-1：批执行内核——COUNT 结果集 + 页结果集经一个 DbDataReader 顺序消费。
    /// <para><b>参数归属</b>：COUNT 与页查询的参数列表可能引用同一批子句参数对象
    ///（Where/DefaultFilter 的参数同时进两个语句），同一 DbParameter 实例不得挂进两个
    /// DbBatchCommand——COUNT 侧经 <see cref="AddBatchParameterCopies"/> 拷贝（参数数 ≤ 过滤
    /// 参数量，典型 0~2 个），页侧独占原始对象。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:MethodsShouldNotHaveTooManyParameters",
        Justification = "批分页内核的输入是两条语句的 SQL/参数 + 事务 + 页大小 + 取消令牌；"
            + "聚合对象会为每个调用点多一次分配，而本方法每次分页调用一次。")]
    private static async Task<(List<T> Rows, long Total)> ExecuteBatchedPageCoreAsync<T>(
        QueryBuilder<T> paged, int pageSize,
        string countSql, IReadOnlyList<DbParameter> countParameters,
        string pageSql, IReadOnlyList<DbParameter> pageParameters,
        DbTransaction? transaction, CancellationToken ct)
        where T : class, new()
    {
        // F-05：连接按会话现值取用（判死重建后重试不得复用旧连接快照）；
        // 事务存在时必须使用事务所属连接
        DbConnection connection;
        if (transaction is not null)
        {
            connection = transaction.Connection!;
        }
        else if (paged._session is { } pipelineSession)
        {
            connection = await pipelineSession.GetPrimaryConnectionForExecutionAsync(ct).ConfigureAwait(false);
        }
        else
        {
            connection = paged._conn;
        }
        await using DbBatch batch = connection.CreateBatch();
        batch.Transaction = transaction;
        // DbBatch.Timeout 是 int 秒（SessionBatch 的 BATCH-001 口径；不设则驱动默认 30s，
        // 会话 WithTimeout 在此静默失效）
        batch.Timeout = DbOptions.ToCommandTimeoutSeconds(paged._commandTimeout);

        DbBatchCommand countCommand = batch.CreateBatchCommand();
        // P0-1：MySQL 下批命令文本加尾随空格，保持单包拼接（见 BatchCommandText）。
        countCommand.CommandText = BatchCommandText.For(paged._dialect, countSql);
        AddBatchParameterCopies(countCommand, countParameters, paged._copyParameter);
        batch.BatchCommands.Add(countCommand);

        DbBatchCommand pageCommand = batch.CreateBatchCommand();
        pageCommand.CommandText = BatchCommandText.For(paged._dialect, pageSql);
        // F-05：每次尝试拷贝页参数，避免同一 DbParameter 实例跨批命令重复挂载
        AddBatchParameterCopies(pageCommand, pageParameters, paged._copyParameter);
        batch.BatchCommands.Add(pageCommand);

        // Q06：查询拦截器三段式（OnBefore 一次 / OnAfter 行数 = 页行数 / OnError 一次）——
        // 与经典路径（ExecuteQueryAsync）同语义；命令级拦截器由批内核逐 BatchCommand 触发。
        List<IQueryInterceptor> interceptors = paged._interceptors;
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(pageSql, pageParameters, paged._sensitiveMasks)
            : default;
        long? swStart = interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
        try
        {
            QueryBuilderExtensions.NotifyInterceptorsOnBefore(interceptors, context);
            var state = new BatchPageState<T>(paged._factory, pageSize, paged._syncRowRead);
            (List<T> rows, long total) = paged._session is { } batchSession
                ? await batchSession.ExecuteBatchReaderMaterializeCommandAsync<
                    BatchPageMaterializer<T>, BatchPageState<T>, (List<T>, long)>(
                    batch, CommandKind.Select, state, ct, BuildExecutionOptions(paged, "select"))
                    .ConfigureAwait(false)
                : await MaterializeBatchPageWithoutSessionAsync(batch, state, ct).ConfigureAwait(false);
            QueryBuilderExtensions.NotifyInterceptorsOnAfter(interceptors, context, swStart, rows.Count);
            return (rows, total);
        }
        catch (Exception exception)
        {
            QueryBuilderExtensions.NotifyInterceptorsOnError(interceptors, context, exception);
            // Q01c 同口径：批读阶段失败判死（MarkConnectionPoisoned 内置 IsConnectionFailure 过滤）；
            // 有会话时批物化内核已判死一次，此处覆盖批构建/OnBefore 阶段。
            paged._session?.MarkConnectionPoisoned(exception);
            throw;
        }
    }

    /// <summary>Q06：批分页的物化状态（行工厂 + 页大小 + 同步逐行开关）。</summary>
    private readonly record struct BatchPageState<T>(
        Func<DbDataReader, T> Factory, int PageSize, bool SyncRowRead) where T : class, new();

    /// <summary>Q06：批分页物化策略——第一结果集 COUNT 标量，第二结果集页行
    /// （迁移前 ExecuteBatchedPageCoreAsync 的读循环逐行搬移；Complete/Fail 与判死由内核承担）。</summary>
    private readonly struct BatchPageMaterializer<T> :
        IReaderMaterializer<BatchPageState<T>, (List<T> Rows, long Total)> where T : class, new()
    {
        public static async ValueTask<(List<T> Rows, long Total)> MaterializeAsync(
            DbDataReader reader, BatchPageState<T> state, CancellationToken ct)
        {
            // ITM-637 同型面：null/零行显式报错，不静默返回 0
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("COUNT query returned no row — the ADO.NET driver behaved unexpectedly.");
            object? countResult = reader.GetValue(0);
            if (countResult is null)
                throw new InvalidOperationException("COUNT query returned null scalar — the ADO.NET driver behaved unexpectedly.");
            long total = countResult is long count ? count : Convert.ToInt64(countResult);

            if (!await reader.NextResultAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Paged query result set is missing from the batch response.");
            List<T> rows = await ResultListReader.ReadAllAsync(
                reader, state.Factory, Math.Min(state.PageSize, MaxPreallocatedCapacity), ct,
                syncRead: state.SyncRowRead).ConfigureAwait(false);
            return (rows, total);
        }

        public static int RowCount((List<T> Rows, long Total) result) => result.Rows.Count;
    }

    /// <summary>Q06：无会话（builder 直连）形态的批分页物化——只开 reader 并物化，
    /// 无内核收尾（与 Q01a 的 <c>MaterializeWithoutSessionAsync</c> 同纪律）。</summary>
    private static async ValueTask<(List<T> Rows, long Total)> MaterializeBatchPageWithoutSessionAsync<T>(
        DbBatch batch, BatchPageState<T> state, CancellationToken ct) where T : class, new()
    {
        await using DbDataReader reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await BatchPageMaterializer<T>.MaterializeAsync(reader, state, ct).ConfigureAwait(false);
    }

    /// <summary>P0-1：把参数拷贝进 COUNT 批命令（源对象归页命令或子句所有，不得共享实例，
    /// DbBatchCommand.Parameters 是每命令独立集合）。
    /// <para><b>D1（2026-12-03）</b>：拷贝经 Provider 的 <see cref="IDbProvider.CopyParameterValue"/>
    /// （<paramref name="copyParameter"/> 非 null 时）——原手写 Name/DbType/Value 三件套会把 PG
    /// 数组参数的 <c>NpgsqlDbType.Array|X</c> 退化为 <c>Unknown</c>（探针实测），COUNT 语句的
    /// 数组参数因此无法绑定或按错误线类型发送，与页查询过滤结果不一致。委托为 null 的第三方
    /// Provider 回退三件套（接口默认实现即此形态）。</para></summary>
    private static void AddBatchParameterCopies(
        DbBatchCommand command, IReadOnlyList<DbParameter> source,
        Action<DbParameter, DbParameter>? copyParameter)
    {
        for (int i = 0; i < source.Count; i++)
        {
            DbParameter original = source[i];
            DbParameter copy = command.CreateParameter();
            if (copyParameter is not null)
            {
                copyParameter(original, copy);
            }
            else
            {
                copy.ParameterName = original.ParameterName;
                copy.DbType = original.DbType;
                copy.Value = original.Value;
            }
            command.Parameters.Add(copy);
        }
    }

    /// <summary>多结果集查询执行内核（API-10）：连接/方言/参数工厂取自 builder 快照，
    /// 已构建的 Where/OrderBy 等子句不参与执行；含子句时明确失败防误用（ITM-332）。
    /// <para><b>ITM-572 警告</b>: SQL 逐字执行，<b>默认过滤（[SoftDelete]/[TenantAware]）不适用</b>——
    /// 租户会话经此入口可读到全部租户与已软删数据。多租户场景必须在 SQL 中自行携带
    /// tenant_id/deleted_at 条件，或改用受过滤保护的常规查询入口。</para>
    /// <para>ITM-548: 流式多结果集<b>不经过</b> IQueryInterceptor——GridReader 无单一 rowCount，
    /// 异常发生在调用方逐集读取阶段（本方法已返回），单端 OnBefore 会让 begin/end 配对型
    /// 拦截器泄漏。可观测性用 WithTracing/WithMetrics（QueryObservation 随 GridReader.DisposeAsync 收尾）。</para></summary>
    internal static async ValueTask<GridReader> QueryMultipleCoreAsync<T>(
        this QueryBuilder<T> builder, FormattableString sql, CancellationToken ct = default) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(sql);
        // F06：Raw 子句的连接态标脏在执行期
        builder.MarkRawSqlStateUnknownIfNeeded();
        // ITM-523: 守卫只统计"用户实质子句"——Tag/TagWithCaller 产生的 Comment 类别与
        // From<T>() 注入的 DefaultFilter 均应豁免，否则加个 Tag 就误触误用异常。
        // ITM-715(r20)：Take/Skip/Select/AsSplitQuery/WithCache 是字段不是子句，
        // CountUserSubstantiveClauses 看不见——它们同样会被静默忽略，必须一并拒绝。
        if (builder.CountUserSubstantiveClauses() > 0 || builder.HasIgnoredExecutionModifiers)
            throw new InvalidOperationException(
                "QueryMultipleAsync executes the provided SQL verbatim and ignores builder clauses. " +
                "Call it on a bare From<T>() (no Where/OrderBy/etc.), or embed conditions in the SQL itself.");
        const string operation = "query_multiple";
        DbConnection? connection = null;
        DbCommand? command = null;
        GridReader? grid = null;
        SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        bool operationTransferred = false;
        QueryObservation? localObservation = null;   // 无会话（builder 直连）路径的本地观测
        try
        {
            connection = await builder.AcquireExecutionConnectionAsync(false, ct).ConfigureAwait(false);
            // 调用方提供的完整 SQL——可能含多语句/状态改写。走会话级标脏：PG/MySQL 的
            // Provider 钩子默认是空操作，只有会话标记能让池化租出路径复位连接态。
            // S04：按语句首关键字分类——只读多结果集查询不置脏。
            bool mutatesConnectionState = RawSqlClassifier.MayMutateConnectionState(sql.Format);
            if (mutatesConnectionState && builder._session is { } session)
                session.MarkRawSqlStateUnknown(connection);
            else if (mutatesConnectionState)
                builder._markStateUnknown?.Invoke(connection);
            command = connection.CreateCommand();
            command.Transaction = builder.GetActiveTransaction();
            command.CommandText = QueryBuilder<T>.FormatFormattableSql(sql, 0, builder._dialect);
            command.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout);
            for (int i = 0; i < sql.ArgumentCount; i++)
                command.Parameters.Add(builder._paramFactory(QueryBuilder<T>.GetParameterName(i), sql.GetArgument(i)));
            builder._session?.NormalizeCommandParameters(command);
            await PrepareCommandAsync(command, builder._prepared, ct).ConfigureAwait(false);

            // Q12（2026-12-12 全量重读审计缺陷 L1/L2）：流式多结果集接入执行内核——
            // 命令级 OnExecuting/观测/判死由内核承担；GridReader 持有收尾对象，
            // 释放时回填行数（Complete）或失败收尾（Fail）。观测在租约获取之后创建：
            // 有会话时由内核在打开 reader 时创建（租约之后），无会话时本地创建。
            CommandReader execution = builder._session is { } executeSession
                ? await executeSession.ExecuteReaderCommandAsync(
                    command, CommandKind.Select, ct, BuildExecutionOptions(builder, operation))
                    .ConfigureAwait(false)
                : await OpenQueryMultipleReaderWithoutSessionAsync(command, builder, operation, ct).ConfigureAwait(false);
            grid = new GridReader(
                execution.Reader, command, new GridReader.GridReaderContext(
                    execution.Completion, localObservation, operationLease,
                    builder._validateColumnOrder, builder._operationState, builder._syncRowRead,
                    connection, builder._readConnReturner, builder._session));
            operationTransferred = true;
            builder._operationState.RegisterTransactionResource(grid);
            return grid;
        }
        catch (Exception exception)
        {
            await HandleQueryMultipleFailureAsync(
                builder, localObservation, grid, command, operationTransferred ? null : connection, exception, ct)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!operationTransferred)
                await operationLease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Q12：无会话（builder 直连）路径的 reader 打开与本地观测/收尾构造——
    /// 与有会话的内核路径同语义（default 收尾 + 本地观测）。</summary>
    private static async ValueTask<CommandReader> OpenQueryMultipleReaderWithoutSessionAsync<T>(
        DbCommand command, QueryBuilder<T> builder, string operation, CancellationToken ct)
        where T : class, new()
    {
        QueryObservation? observation = StartObservation(builder, operation);
        DbDataReader reader = builder._syncIo
            ? OpenReaderSync(command, ct)
            : await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return new CommandReader
        {
            Reader = reader,
            Completion = new CommandCompletion(
                null, default(CommandContext), observation, 0),
        };
    }

    private static async ValueTask HandleQueryMultipleFailureAsync<T>(
        QueryBuilder<T> builder,
        QueryObservation? observation,
        GridReader? grid,
        DbCommand? command,
        DbConnection? unreturnedConnection,
        Exception exception,
        CancellationToken ct)
        where T : class, new()
    {
        observation?.Complete(exception is OperationCanceledException && ct.IsCancellationRequested
            ? "cancelled"
            : "error");
        builder._session?.MarkConnectionPoisoned(exception);
        if (builder.GetResilience().IsTransient(exception))
            await builder.InvalidateReadConnectionAsync().ConfigureAwait(false);
        await CleanupQueryResourcesAsync(grid, command, exception).ConfigureAwait(false);
        if (unreturnedConnection is not null && builder._readConnReturner is not null)
        {
            try { await builder._readConnReturner(unreturnedConnection, false).ConfigureAwait(false); }
            catch (Exception returnEx) { exception.Data["PalORM.ConnectionReturnCleanupException"] = returnEx; }
        }
    }

    /// <summary>构建可观测性追踪点——仅当 tracing 或 metrics 任一启用时创建。
    /// R5（v6.0）：WithMetrics(name) 的业务名贯通全部观测路径（含 ToPage/QueryMultiple/
    /// ExecuteScalar 等经 QueryObservation 的路径——非仅三个直接 Record 调用点）。</summary>
    private static QueryObservation? StartObservation<T>(QueryBuilder<T> builder, string operation) where T : class, new()
        => builder._tracing || builder._metrics
            ? new QueryObservation(builder._tracing, builder._metrics, operation, builder._dialect.GetName(),
                builder._metricsName)
            : null;

    /// <summary>查询失败时的资源清理——按"grid 已建/未建"两路径释放。
    /// 异常挂 Data 键不替换原始失败：GridCleanupException / CommandCleanupException。
    /// grid 已建时其 DisposeAsync 内部级联释放 command。连接为借用语义（M3-6：租约已退场，
    /// 主连接与会话级复用的读连接均由 DataSession 持有并释放），本清理不触连接。</summary>
    private static async ValueTask CleanupQueryResourcesAsync(
        GridReader? grid, DbCommand? command, Exception primaryException)
    {
        if (grid is not null)
        {
            try { await grid.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupException)
            {
                primaryException.Data["PalORM.GridCleanupException"] = cleanupException;
            }
            return;
        }
        if (command is not null)
        {
            try { await command.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupException) { primaryException.Data["PalORM.CommandCleanupException"] = cleanupException; }
        }
    }

    /// <summary>构建并执行 UPDATE 语句，返回受影响行数（API-12：与 ExecuteDeleteAsync 对称的更新终结符）。
    /// <para>要求至少一个 <c>Set</c> 子句；WHERE 段含默认过滤（软删/租户）。写操作恒走主连接，不受 ForRead 影响。</para></summary>
    public static ValueTask<int> ExecuteUpdateAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
        => ExecuteWriteCoreAsync(builder, "update", CommandKind.Update, builder.BuildUpdateSql(), builder.GetUpdateParameterBindings(), ct);

    /// <summary>构建并执行 DELETE 语句，返回受影响行数。
    /// <para>至少一个用户 <c>Where</c> 子句是硬要求：默认过滤不计入，表级清空必须显式表达
    /// （守卫见 <c>QueryBuilder{T}.BuildDeleteSql</c>）。WHERE 段自动含软删与租户过滤。
    /// 写操作恒走主连接，不受 ForRead 影响。</para></summary>
    public static ValueTask<int> ExecuteDeleteAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default) where T : class, new()
        => ExecuteWriteCoreAsync(builder, "delete", CommandKind.Delete, builder.BuildDeleteSql(), builder.GetDeleteParameterBindings(), ct);

    // ─── API-19：builder 聚合终结符（六件）──────────────────────────────
    // 与 session 聚合（DataSession.CountAsync/SumAsync/...）语义一致：默认过滤生效、单值标量。
    // 子句兼容检查在 BuildAggregateSql/BuildAnySql 的守卫（Join/GroupBy/Having/OrderBy/
    // Lock/Window/CTE 与 Take/Skip/Select/WithCache 显式拒绝）。

    /// <summary>COUNT 聚合（builder 形态）。WHERE 段自动含软删与租户过滤。</summary>
    public static async ValueTask<long> CountAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        builder.ThrowIfUninitialized();
        builder.ThrowIfUninitialized();
        // Count 走 BuildCountSql（ToPage 的通用内核支持 GroupBy），但聚合终结符与 session
        // Count 语义对齐——分组/排序等子句在此显式拒绝。
        builder.ThrowIfAggregateUnsupported();
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildCountSql(), "count", ct).ConfigureAwait(false);
        // ITM-637 同口径：COUNT 结果理论恒非 null——驱动异常形态下显式报错比 Convert 静默 0 近根因。
        if (value is null)
            throw new InvalidOperationException(
                "COUNT query returned null scalar — the ADO.NET driver behaved unexpectedly.");
        return value is long count ? count : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>ANY 聚合（builder 形态）：LIMIT 1 探测存在性，不物化行。</summary>
    public static async ValueTask<bool> AnyAsync<T>(this QueryBuilder<T> builder, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildAnySql(), "any", ct).ConfigureAwait(false);
        return value is not null;
    }

    /// <summary>SUM 聚合（builder 形态）。空集/全过滤返回 0（与 session 版 ITM-408 一致）。</summary>
    public static async ValueTask<decimal> SumAsync<T>(
        this QueryBuilder<T> builder, Expression<Func<T, object?>> member, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(member);
        string propertyName = MemberResolver.GetMemberName(member);
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildAggregateSql("SUM", propertyName), "sum", ct).ConfigureAwait(false);
        return value is null or DBNull
            ? 0m
            : Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>MAX 聚合（builder 形态）。<typeparamref name="TValue"/> 限 IConvertible 基元
    ///（与 session 版 MaxAsync 同口径；Guid/DateOnly/枚举经 ChangeType 抛 InvalidCastException）。
    /// M1（2026-12-15）：特殊列（枚举/转换器）经生成的双向转换；字符串存储枚举按存储文本排序，
    /// 无业务顺序保证时在执行前明确拒绝。</summary>
    public static async ValueTask<TValue?> MaxAsync<T, TValue>(
        this QueryBuilder<T> builder, Expression<Func<T, TValue>> member, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(member);
        string propertyName = MemberResolver.GetMemberName(member);
        string columnName = MemberResolver.GetColumnName<T, TValue>(member);
        ColumnValueConverter? converter = null;
        if (PalORM_Runtime.TryGetColumnConverter(typeof(T), columnName, out ColumnValueConverter found))
        {
            if (found.Kind == ColumnValueConversionKind.EnumString)
                throw new NotSupportedException(
                    $"MAX on '{typeof(T).Name}.{propertyName}' is not supported: the enum is stored as text "
                    + "and database ordering compares member names, not enum values. Cast/aggregate explicitly "
                    + "in SQL or store the enum as a number.");
            converter = found;
        }
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildAggregateSql("MAX", propertyName), "max", ct).ConfigureAwait(false);
        if (value is null or DBNull) return default;
        return converter is { } conv
            ? (TValue)conv.FromProvider(value)!
            : ConvertAggregateScalar<TValue>(value);
    }

    /// <summary>MIN 聚合（builder 形态）。<typeparamref name="TValue"/> 限制同 MaxAsync。</summary>
    public static async ValueTask<TValue?> MinAsync<T, TValue>(
        this QueryBuilder<T> builder, Expression<Func<T, TValue>> member, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(member);
        string propertyName = MemberResolver.GetMemberName(member);
        string columnName = MemberResolver.GetColumnName<T, TValue>(member);
        ColumnValueConverter? converter = null;
        if (PalORM_Runtime.TryGetColumnConverter(typeof(T), columnName, out ColumnValueConverter found))
        {
            if (found.Kind == ColumnValueConversionKind.EnumString)
                throw new NotSupportedException(
                    $"MIN on '{typeof(T).Name}.{propertyName}' is not supported: the enum is stored as text "
                    + "and database ordering compares member names, not enum values. Cast/aggregate explicitly "
                    + "in SQL or store the enum as a number.");
            converter = found;
        }
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildAggregateSql("MIN", propertyName), "min", ct).ConfigureAwait(false);
        if (value is null or DBNull) return default;
        return converter is { } conv
            ? (TValue)conv.FromProvider(value)!
            : ConvertAggregateScalar<TValue>(value);
    }

    /// <summary>AVG 聚合（builder 形态）。空集/全过滤返回 0（与 session 版 ITM-408 一致）。</summary>
    public static async ValueTask<double> AvgAsync<T>(
        this QueryBuilder<T> builder, Expression<Func<T, object?>> member, CancellationToken ct = default)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(member);
        string propertyName = MemberResolver.GetMemberName(member);
        object? value = await ExecuteAggregateScalarAsync(
            builder, builder.BuildAggregateSql("AVG", propertyName), "avg", ct).ConfigureAwait(false);
        return value is null or DBNull
            ? 0d
            : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>API-19 聚合标量执行内核（六终结符单一定义点）：操作租约 → 拦截器三段式 →
    /// 判死重建连接 → 参数绑定与方言归一 → 观测封装执行 → 读连接归还。
    /// <para><b>F03（2026-12-09，P1-01）</b>：原实现缺操作租约、读连接归还与查询拦截器——
    /// 并行读作用域内聚合泄漏池连接（不归还），并发聚合与 ToList 可撞 "already open DataReader"；
    /// 拦截器对聚合事件不可见。本方法现与 ToListAsync 同骨架（S01 统一模板落地后迁移）。</para></summary>
    private static async ValueTask<object?> ExecuteAggregateScalarAsync<T>(
        QueryBuilder<T> builder, string sql, string operation, CancellationToken ct)
        where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // F06：Raw 子句的连接态标脏在执行期
        builder.MarkRawSqlStateUnknownIfNeeded();
        List<IQueryInterceptor> interceptors = builder._interceptors;
        IReadOnlyList<ParameterBinding> parameters = builder.GetAggregateParameterBindings();
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(sql, QueryBuilderShared.Materialize(parameters, builder._paramFactory), builder._sensitiveMasks)
            : default;
        long? swStart = interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
        ResilienceContext resilience = builder.CreateResilienceContext();
        var hooks = new ExecutionTemplate.FailureHooks(builder._session, builder._readConnInvalidator, resilience);
        // Q08（2026-12-12 全量重读审计缺陷 Q8）：同步段先把 builder 投影为执行状态，async 段
        // 不再按值捕获整个 QueryBuilder 值（状态机体积与每调用拷贝同步下降）。
        var projected = new QueryExecutionState<T>(
            builder._conn, builder._useReadRoute, builder._operationState,
            builder._readConnProvider, builder._querySlot, builder._factory,
            builder._take, builder._prepared,
            DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout), builder._dialect,
            builder._queryCache, builder._cacheKey, builder._cacheTtl,
            sql, parameters, builder._paramFactory, context, interceptors, swStart,
            builder.GetActiveTransaction(), builder._readConnReturner,
            builder._syncRowRead, builder._syncIo, builder._session,
            BuildExecutionOptions(builder, operation));
        // S01（2026-12-10）：统一编排模板（Aggregate 第四批）——租约/拦截器三段式/判死与
        // 读连接失效由模板承担；连接获取与归还、命令构建、观测（标量执行内核单点）留在策略内核。
        // S01：租约在入口的 async 方法体内取得、移交模板释放（时机同原骨架）。
        SessionOperationState.SessionOperationLease operationLease =
            builder._operationState.EnterReadOnly();
        return await ExecutionTemplate.ExecuteEntryAsync<
            AggregateEntryCore<T>, AggregateEntryState<T>, object?>(
            operationLease,
            new AggregateEntryState<T>(projected, operation, resilience),
            interceptors, context, localObservation: null, swStart, hooks, ct).ConfigureAwait(false);
    }

    /// <summary>Q08：Aggregate 策略点状态包（投影执行状态 + 操作名 + 弹性上下文）——不再持有
    /// 整个 <see cref="QueryBuilder{T}"/> 值。</summary>
    private readonly record struct AggregateEntryState<T>(
        QueryExecutionState<T> State, string Operation,
        ResilienceContext Resilience) where T : class, new();

    /// <summary>S01：Aggregate 策略点——弹性编排（Q07）+ 连接获取/归还、命令构建与观测执行。
    /// <para>Q07（2026-12-12 全量重读审计缺陷 Q9）：原实现直接执行一次，未接重试编排——与列表
    /// 入口（<c>ExecuteWithResilienceAsync</c>）不一致，瞬时故障下聚合立即失败。现与列表入口
    /// 同构：直通/弹性由 <see cref="ExecuteWithResilienceAsync"/> 决定，事务内直通不重试。</para></summary>
    private readonly struct AggregateEntryCore<T> :
        IEntryCore<AggregateEntryState<T>, object?>
        where T : class, new()
    {
        public static ValueTask<object?> ExecuteAsync(
            AggregateEntryState<T> s, CancellationToken ct)
            => ExecuteWithResilienceAsync(
                s.Resilience,
                static (inner, token) => ExecuteOnceAsync(inner, token),
                s,
                s.State.BoundTransaction,
                ct);

        /// <summary>Q07/Q08：单次尝试内核（连接获取/归还、命令构建与观测执行）——每次重试独立
        /// 取连接、建命令（判死重建语义随连接获取生效）；执行状态为同步段投影，不持有 builder。</summary>
        private static async Task<object?> ExecuteOnceAsync(
            AggregateEntryState<T> s, CancellationToken ct)
        {
            QueryExecutionState<T> state = s.State;
            DbConnection? connection = null;
            bool healthy = false;
            try
            {
                connection = await AcquireExecutionConnectionAsync(state, ct).ConfigureAwait(false);
                await using DbCommand command = connection.CreateCommand();
                command.Transaction = state.BoundTransaction;
                command.CommandText = state.Sql;
                command.CommandTimeout = state.CommandTimeoutSeconds;
                // 聚合单命令无 Eager 参数（Eager 只随写路径的 Set 产生），无需克隆委托。
                AddParameters(command, state.Parameters, state.ParamFactory);
                QueryExecutionOptions options = ReferenceEquals(connection, state.PrimaryConnection)
                    ? state.Options
                    : state.Options with { IsReadRoute = true };
                object? result = await ExecuteScalarObservedProjectedAsync(
                    command, state, s.Operation, options, ct).ConfigureAwait(false);
                healthy = true;
                return result;
            }
            finally
            {
                if (connection is not null && state.ReadConnReturner is not null)
                    await state.ReadConnReturner(connection, healthy).ConfigureAwait(false);
            }
        }

        public static int RowCount(object? result) => 0;

        public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(
            AggregateEntryState<T> state, object? result) => null;
    }

    /// <summary>与 DataSession.ConvertScalar 同语义（ITM-711 可空解包 + InvariantCulture）。
    /// 复刻而非放宽可见性：会话助手是实例私有，扩展方法无继承关系。
    /// net10 分支：Type.GetNullableUnderlyingType 实例方法在 net10.0 不可用，用静态方法。</summary>
    private static T ConvertAggregateScalar<T>(object value)
        => (T)Convert.ChangeType(
            value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T),
            System.Globalization.CultureInfo.InvariantCulture);


    /// <summary>UPDATE 与 DELETE 共用的写执行内核（单一定义点：复用槽、参数就地写、tracing/metrics、
    /// 超时与命令所有权只在这里实现一次）。语句类型由调用方经 <paramref name="operation"/>、
    /// <paramref name="sql"/> 与 <paramref name="updateParameters"/> 决定。
    /// <para><b>S01 第五批（2026-12-10）</b>：编排（租约/拦截器三段式/观测收尾/判死/超时归一）
    /// 迁入 <see cref="ExecutionTemplate"/>，本方法退化为"快照 + 模板调用"。行为差异两处：
    /// ① OnBefore 由「复用槽准备之后」前移到「租约之后、core 之前」——拦截器入参（QueryContext）
    /// 不变，差异仅在 OnBefore 抛出时复用槽与命令尚未准备（资源语义更干净、OnError 配对更严格）；
    /// ② 超时归一位移进模板（顺序仍在 OnError 之后，异常类型与标记不变）。</para></summary>
    private static async ValueTask<int> ExecuteWriteCoreAsync<T>(
        QueryBuilder<T> builder, string operation, CommandKind kind, string sql,
        IReadOnlyList<ParameterBinding> updateParameters, CancellationToken ct) where T : class, new()
    {
        builder.ThrowIfUninitialized();
        // F06：Raw 子句的连接态标脏在执行期（UPDATE/DELETE 也可携带 Raw 片段）
        builder.MarkRawSqlStateUnknownIfNeeded();
        List<IQueryInterceptor> interceptors = builder._interceptors;
        bool observed = builder._tracing || builder._metrics;
        // P1-6（2026-12-06）：观测归内核单点（同 select 管线）——有会话时内核按合并开关发射，
        // 无会话时本地发射。ITM-625：SQL 先行（同 ExecuteQueryAsync 顺序）——构建设守卫抛异常时
        // 已创建的观测无人收尾，污染 Activity.Current 链。调用方已保证 SQL 先于本方法求值。
        QueryObservation? localObservation = builder._session is null && observed
            ? StartObservation(builder, operation)
            : null;
        // v3.1：Stopwatch 延迟创建——与 ExecuteQueryAsync 同构（拦截器 OnAfter 需要 Elapsed）。
        long? swStart = observed || interceptors.Count > 0 ? Stopwatch.GetTimestamp() : null;
        // ITM-513: 写执行管线补齐拦截器，与 SELECT 一致覆盖 OnBefore/OnAfter/OnError。
        // 参数路由由调用方决定：UPDATE 为 Set+Where+Raw，DELETE 为 Where+Raw。
        QueryContext context = interceptors.Count > 0
            ? new QueryContext(sql, QueryBuilderShared.Materialize(updateParameters, builder._paramFactory), builder._sensitiveMasks)
            : default;
        int timeoutSeconds = DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout);
        // L4：D7 耗时判定——超时后归一为 TimeoutException（MySQL ExecuteNonQuery 抛 MySqlException）。
        // 计时起点在模板调用前取（与本方法原实现同位置，不把同步前置段排除在窗口外）。
        long startTimestamp = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(builder._dialect, timeoutSeconds));
        var state = new WriteEntryState(
            builder._conn, builder._operationState, builder._querySlot, builder._paramFactory,
            builder._prepared, builder._session, BuildExecutionOptions(builder),
            builder.GetActiveTransaction(), kind, sql, updateParameters, timeoutSeconds);
        // 写路径原实现无读连接失效（Write 恒走主连接）：InvalidateReadConnection 显式 null。
        var hooks = new ExecutionTemplate.FailureHooks(
            builder._session, null, builder.CreateResilienceContext(),
            new ExecutionTemplate.TimeoutWindow(true, startTimestamp, timeoutSeconds));
        // S01：写租约（Enter()，独占）在入口的 async 方法体内取得、移交模板释放（时机同原骨架）。
        SessionOperationState.SessionOperationLease operationLease = builder._operationState.Enter();
        return await ExecutionTemplate.ExecuteEntryAsync<
            WriteEntryCore, WriteEntryState, int>(
            operationLease, state, interceptors, context,
            localObservation, swStart, hooks, ct).ConfigureAwait(false);
    }

    /// <summary>Q08（2026-12-12 全量重读审计缺陷 Q8）：Write 策略点状态包——入口在同步段
    /// 投影为执行所需字段，async 段不再按值持有整个 <see cref="QueryBuilder{T}"/>。
    /// 写路径恒走主连接（<c>AcquireWriteConnectionAsync</c>），读路由字段不投影；
    /// 状态本身与实体类型无关（泛型维度只在策略 struct 上）。</summary>
    private readonly record struct WriteEntryState(
        DbConnection PrimaryConnection,
        SessionOperationState OperationState,
        ReusableQuerySlot? QuerySlot,
        Func<string, object?, DbParameter> ParamFactory,
        bool Prepared,
        IQuerySessionResilience? Session,
        QueryExecutionOptions Options,
        DbTransaction? BoundTransaction,
        CommandKind Kind,
        string Sql,
        IReadOnlyList<ParameterBinding> UpdateParameters,
        int TimeoutSeconds);

    /// <summary>Q08：写路径连接获取（写恒走主连接）——原实例方法
    /// <c>QueryBuilder.AcquireExecutionConnectionAsync(writeOperation: true, ...)</c> 的投影形态：
    /// 有会话取主连接现值（判死重建生效），无会话回退快照。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3398:MembersShouldNotBeStatic",
        Justification = "S01 两段式：策略 struct 只做 static abstract 分派薄壳；连接获取内核保留在类上，"
            + "与迁移前 QueryBuilder.AcquireExecutionConnectionAsync 逐行对照（方案 §1.9 的回退形态依赖该对照）。")]
    private static ValueTask<DbConnection> AcquireWriteConnectionAsync(
        WriteEntryState s, CancellationToken ct)
        => s.Session is { } session
            ? session.GetPrimaryConnectionForExecutionAsync(ct)
            : ValueTask.FromResult(s.PrimaryConnection);

    /// <summary>S01 第五批：Write 策略点——连接获取、复用槽命令、参数就地写与执行
    /// （与迁移前方法体逐行对应；租约/拦截器/观测/判死/超时归一由模板承担）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "写管线的命令复用/新建分支与参数绑定是必然复杂度；"
            + "拆分需跨方法传递命令所有权与参数绑定状态。UPDATE 与 DELETE 共用本内核，避免两份热路径。")]
    private readonly struct WriteEntryCore :
        IEntryCore<WriteEntryState, int>
    {
        public static async ValueTask<int> ExecuteAsync(
            WriteEntryState s, CancellationToken ct)
        {
            DbConnection connection = await AcquireWriteConnectionAsync(s, ct).ConfigureAwait(false);
            // PT-1（2026-12-03）：移除执行前无条件标脏——UPDATE/DELETE 的 SQL 由构建器生成
            // （SET 值参数化、WHERE 参数化），不改变连接级会话状态；可能改写连接态的 Raw 片段
            // 已在 QueryBuilder.Raw 调用时标脏。原形态让池化会话每次写之后的下一次租出多付
            // 一次 RESET ALL / COM_RESET_CONNECTION 往返。
            DbTransaction? transaction = s.BoundTransaction;
            // S5：写形态接查询槽复用。槽晋升时命令参数集合为空，本次 AddParameters 后
            // 集合持久持有；后续同形状只就地写 Value（R-UNNESTB 同纪律）。
            DbCommand? reusable = s.QuerySlot is null || s.OperationState.ParallelReadsEnabled
                ? null
                : s.QuerySlot.TryAcquire(connection, s.Sql);
            DbCommand command;
            bool ownsCommand;
            bool parametersBound;
            if (reusable is not null
                && (reusable.Parameters.Count == 0 || TryCopyParameterValues(s.QuerySlot, reusable, s.UpdateParameters)))
            {
                command = reusable;
                ownsCommand = false;
                parametersBound = reusable.Parameters.Count > 0;
            }
            else
            {
                command = connection.CreateCommand();
                ownsCommand = true;
                parametersBound = false;
            }
            try
            {
                if (!ReferenceEquals(command.Transaction, transaction))
                    command.Transaction = transaction;
                if (command.CommandTimeout != s.TimeoutSeconds)
                    command.CommandTimeout = s.TimeoutSeconds;
                if (!string.Equals(command.CommandText, s.Sql, StringComparison.Ordinal))
                    command.CommandText = s.Sql;
                if (!parametersBound)
                {
                    AddParameters(command, s.UpdateParameters, s.ParamFactory);
                    if (!ownsCommand)
                        s.QuerySlot?.CaptureParameterTypes(command);
                }
                s.Session?.NormalizeCommandParameters(command);
                await EnsureReusablePreparedAsync(s.QuerySlot, !ownsCommand, ct)
                    .ConfigureAwait(false);
                await PrepareCommandAsync(command, s.Prepared, ct).ConfigureAwait(false);
                return s.Session is { } updateSession
                    ? await updateSession.ExecuteRowsCommandAsync(
                        command, s.Kind, ct, s.Options).ConfigureAwait(false)
                    : await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (ownsCommand) await command.DisposeAsync().ConfigureAwait(false);
            }
        }

        public static int RowCount(int result) => result;

        public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(
            WriteEntryState state, int result) => null;
    }

    /// <summary>标量执行：有会话走命令内核（S2b），无会话直执行（builder 直连形态）。</summary>
    private static ValueTask<object?> ExecuteScalarForBuilderAsync(
        IQuerySessionResilience? session, DbCommand command, CancellationToken ct,
        QueryExecutionOptions options = default)
        => session is not null
            ? session.ExecuteScalarCommandAsync(command, CommandKind.Select, ct, options)
            : new ValueTask<object?>(command.ExecuteScalarAsync(ct));

    private static async ValueTask<object?> ExecuteScalarObservedAsync<T>(
        DbCommand command,
        QueryBuilder<T> builder,
        string operation,
        QueryExecutionOptions executionOptions,
        CancellationToken cancellationToken)
        where T : class, new()
    {
        // P1-6（2026-12-06）：有会话时观测由内核发射（合并开关，一份样本）；无会话时本地发射。
        QueryObservation? observation = builder._session is null
            && (builder._tracing || builder._metrics)
                ? StartObservation(builder, operation)
                : null;
        try
        {
            builder._session?.NormalizeCommandParameters(command);
            await PrepareCommandAsync(command, builder._prepared, cancellationToken).ConfigureAwait(false);
            // D7：分页 COUNT 与页 SELECT 同属查询管线，超时判定同口径
            int timeoutSeconds = DbOptions.ToCommandTimeoutSeconds(builder._commandTimeout);
            long startTimestamp = CommandTimeoutNormalizer.Begin(
                CommandTimeoutNormalizer.RequiresElapsedCheck(builder._dialect, timeoutSeconds));
            object? result = await CommandTimeoutNormalizer.RunAsync(
                ExecuteScalarForBuilderAsync(builder._session, command, cancellationToken, executionOptions),
                startTimestamp, timeoutSeconds).ConfigureAwait(false);
            observation?.Complete("success");
            return result;
        }
        catch (Exception exception)
        {
            observation?.Complete(exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "cancelled"
                : "error");
            // FLT-5（2026-11-23）：分页标量（COUNT）判死置位——分页路径直用会话连接快照。
            builder._session?.MarkConnectionPoisoned(exception);
            throw;
        }
    }

    /// <summary>Q08：标量执行内核的投影形态——聚合入口经同步段投影的执行状态调用，
    /// 与 <see cref="ExecuteScalarObservedAsync"/> 同语义（观测单点、D4/D7 归一、判死），
    /// 但不再按值接收整个 builder。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3398:MembersShouldNotBeStatic",
        Justification = "S01 两段式：策略 struct 只做 static abstract 分派薄壳；可观测标量内核保留在类上，"
            + "与迁移前 ExecuteScalarObservedAsync 逐行对照（方案 §1.9 的回退形态依赖该对照）。")]
    private static async ValueTask<object?> ExecuteScalarObservedProjectedAsync<T>(
        DbCommand command,
        QueryExecutionState<T> state,
        string operation,
        QueryExecutionOptions executionOptions,
        CancellationToken cancellationToken)
        where T : class, new()
    {
        QueryObservation? observation = state.Session is null
            && (state.Options.Tracing || state.Options.Metrics)
                ? new QueryObservation(
                    state.Options.Tracing, state.Options.Metrics, operation,
                    state.Dialect.GetName(), state.Options.MetricName)
                : null;
        try
        {
            state.Session?.NormalizeCommandParameters(command);
            await PrepareCommandAsync(command, state.Prepared, cancellationToken).ConfigureAwait(false);
            int timeoutSeconds = state.CommandTimeoutSeconds;
            long startTimestamp = CommandTimeoutNormalizer.Begin(
                CommandTimeoutNormalizer.RequiresElapsedCheck(state.Dialect, timeoutSeconds));
            object? result = await CommandTimeoutNormalizer.RunAsync(
                ExecuteScalarForBuilderAsync(state.Session, command, cancellationToken, executionOptions),
                startTimestamp, timeoutSeconds).ConfigureAwait(false);
            observation?.Complete("success");
            return result;
        }
        catch (Exception exception)
        {
            observation?.Complete(exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "cancelled"
                : "error");
            state.Session?.MarkConnectionPoisoned(exception);
            throw;
        }
    }

    internal static Task PrepareCommandAsync(
        DbCommand command,
        bool prepared,
        CancellationToken cancellationToken)
        => prepared ? command.PrepareAsync(cancellationToken) : Task.CompletedTask;
    // 参数延迟物化（2026-10-22）：绑定只存（名, 值），新建命令时在此物化 DbParameter；
    // 命令复用命中时由 TryCopyParameterValues 就地写值，不再创建驱动参数对象。
    /// <summary>把参数绑定挂到命令上。
    /// <para><b>F11（2026-12-04，P1-07）</b>：<c>copyParameter</c> 非 null 时 Eager 参数克隆后
    /// 再挂——分页 COUNT 与页 SELECT 是两条命令，同一 Eager 实例不能同时属于两个参数集合。
    /// 单命令路径传 null 保持原实例复用（零额外分配）。</para></summary>
    private static void AddParameters(DbCommand command,
        IReadOnlyList<ParameterBinding> parameters,
        Func<string, object?, DbParameter> factory,
        Action<DbParameter, DbParameter>? copyParameter = null)
    {
        // R3（2026-10-12）：for + 索引替代 foreach——经 IReadOnlyList 接口枚举 List 会
        // 装箱枚举器（每查询约 32B）；数组/自建 List 的索引访问零分配且同为 O(1)。
        for (int i = 0; i < parameters.Count; i++)
        {
            ParameterBinding binding = parameters[i];
            DbParameter parameter;
            if (binding.Eager is not { } eager)
            {
                parameter = factory(binding.Name, binding.Value);
            }
            else if (copyParameter is null)
            {
                parameter = eager;
            }
            else
            {
                parameter = QueryBuilderShared.CloneEagerParameter(eager, factory, copyParameter);
            }
            command.Parameters.Add(parameter);
        }
    }

    private static void BindInitialParameters(
        DbCommand command,
        IReadOnlyList<ParameterBinding> parameters,
        Func<string, object?, DbParameter> factory,
        ReusableQuerySlot? slot,
        bool usingReusable)
    {
        AddParameters(command, parameters, factory);
        if (usingReusable)
            slot?.CaptureParameterTypes(command);
    }

    /// <summary>R-UNNESTB + C4（2026-12-03）：复用命令的就地参数赋值——比对槽内持久类型快照
    /// 封堵 <c>string -&gt; null -&gt; int</c> 穿透与 Eager 数组异类型碰撞（<c>int[]</c> vs <c>long[]</c>）。</summary>
    private static bool TryCopyParameterValues(
        ReusableQuerySlot? slot,
        DbCommand command,
        IReadOnlyList<ParameterBinding> parameters)
    {
        if (command.Parameters.Count != parameters.Count)
            return false;
        Type?[]? expectedTypes = slot?.EnsureParameterTypes(command);
        for (int i = 0; i < parameters.Count; i++)
        {
            ParameterBinding binding = parameters[i];
            DbParameter existing = command.Parameters[i];
            if (binding.Eager is { } eager && existing.DbType != eager.DbType)
                return false;
            object? value = binding.Eager?.Value ?? binding.Value;
            if (!ReusableQuerySlot.MatchesExpectedType(expectedTypes, existing, i, value))
                return false;
        }
        for (int i = 0; i < parameters.Count; i++)
        {
            ParameterBinding binding = parameters[i];
            command.Parameters[i].Value = (binding.Eager?.Value ?? binding.Value) ?? DBNull.Value;
        }
        return true;
    }
}
