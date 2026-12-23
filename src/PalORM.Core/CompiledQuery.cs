using System.Data.Common;

namespace PalORM;

/// <summary>Internal contract: not a public API. 会话计划清册的注销/兜底释放面——
/// <see cref="CompiledQuery{T, TProvider}"/> 实现，会话在真实释放时经此清理调用方遗忘 Dispose 的计划。</summary>
internal interface ISessionCompiledQuery
{
    /// <summary>会话释放兜底路径：无条件释放命令（不走配置门禁——会话已处于释放生命周期）。</summary>
    void DisposeFromSession();
}

/// <summary>会话级预编译查询计划（API-27：名字里的 Compiled 指运行期预编译，不是编译期生成）——
/// 把 SQL 文本与参数模板固定为会话级对象，
/// 执行时只写参数值、复用命令、物化结果。适用于同形状、稳定参数类型的重复查询。
/// <para><b>与 Fluent API 的分工</b>：Fluent 路径每次调用重建子句链、形状哈希与参数对象；
/// 编译计划把这三步从每调用一次降为每计划一次。计划是<b>会话级</b>的（命令绑定连接），
/// 租约内串行执行；池化用法下每次租入会话后重新编译（首次创建命令与参数，后续租期复用
/// 同一计划对象时可继续命中）。</para>
/// <para><b>契约</b>：① SQL 逐字执行，默认过滤（软删/租户）不适用（与 QueryAsync 同口径）；
/// ② 参数按位置绑定，名称必须与 SQL 中的占位符一致；③ 参数运行时类型必须稳定——类型变化
/// 会明确失败而非静默换绑（PG auto-prepare 下更安全）；④ 计划不被会话自动释放，
/// 调用方须在会话释放前 Dispose（或随会话作用域结束一并释放）；⑤ 不支持并行读作用域
/// 与读路由，计划始终使用主连接。</para></summary>
/// <typeparam name="T">实体或投影类型（需经源生成器注册行工厂）。</typeparam>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public sealed class CompiledQuery<T, TProvider> : IDisposable, ISessionCompiledQuery
    where T : class
    where TProvider : IDbProvider
{
    private readonly DataSession<TProvider> _session;
    private readonly string _sql;
    private readonly string[] _parameterNames;
    /// <summary>S04：该计划是否可能改写连接级会话状态（构造期按语句首关键字分类一次）。</summary>
    private readonly bool _mutatesConnectionState;
    // OPT-9（2026-12-03）：构造期缓存行工厂，ExecuteAsync 零重复查找
    private readonly Func<DbDataReader, T> _rowFactory;
    private DbCommand? _command;
    private DbParameter[]? _parameters;
    private Type?[]? _parameterTypes;
    private DbTransaction? _appliedTransaction;
    private int _appliedTimeoutSeconds = int.MinValue;
    private bool _needsPrepare;
    // P2 修订（2026-12-04）：预编译失败后按时间窗重试，替代原永久布尔降级
    // （一次瞬时故障即让该计划永久失去预编译，且无任何可观测信号）。
    private long _prepareRetryAfterMilliseconds;
    /// <summary>预编译失败后的重试间隔（毫秒，单调时钟）。30 秒覆盖典型瞬时抖动，
    /// 又不至于让长期故障持续在每条语句上付 Prepare 往返。</summary>
    private const long PrepareRetryDelayMilliseconds = 30_000;
    private bool _disposed;

    internal CompiledQuery(DataSession<TProvider> session, string sql, string[] parameterNames)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameterNames);

        for (int i = 0; i < parameterNames.Length; i++)
        {
            string name = parameterNames[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name[0] != '@')
                throw new ArgumentException(
                    $"Compiled query parameter name '{name}' must start with '@'.", nameof(parameterNames));
            for (int j = 0; j < i; j++)
            {
                if (string.Equals(parameterNames[j], name, StringComparison.Ordinal))
                    throw new ArgumentException(
                        $"Compiled query parameter name '{name}' is declared more than once.", nameof(parameterNames));
            }
        }

        _session = session;
        _sql = sql;
        _mutatesConnectionState = RawSqlClassifier.MayMutateConnectionState(sql);
        _parameterNames = (string[])parameterNames.Clone();
        _rowFactory = DataSession<TProvider>.GetRowFactory<T>();
    }

    /// <summary>计划执行的 SQL 文本（逐字）。</summary>
    public string Sql => _sql;

    /// <summary>OPT-9：0 参强类型执行重载（零 <c>object?[]</c> 分配）。</summary>
    public ValueTask<List<T>> ExecuteAsync(CancellationToken ct = default)
        => ExecuteTypedCoreAsync(0, static (_, _) => { }, static (_, _) => { }, ct);

    /// <summary>OPT-9：1 参强类型执行重载（零 <c>object?[]</c> 分配，PG 零值类型装箱）。</summary>
    public ValueTask<List<T>> ExecuteAsync<T1>(T1 p1, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateParameterCount(1);
        EnsureNotParallelReads();
        return ExecuteTyped1Async(p1, ct);
    }

    /// <summary>OPT-9：2 参强类型执行重载（零 <c>object?[]</c> 分配，PG 零值类型装箱）。</summary>
    public ValueTask<List<T>> ExecuteAsync<T1, T2>(T1 p1, T2 p2, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateParameterCount(2);
        EnsureNotParallelReads();
        return ExecuteTyped2Async(p1, p2, ct);
    }

    /// <summary>OPT-9：3 参强类型执行重载（零 <c>object?[]</c> 分配，PG 零值类型装箱）。</summary>
    public ValueTask<List<T>> ExecuteAsync<T1, T2, T3>(T1 p1, T2 p2, T3 p3, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateParameterCount(3);
        EnsureNotParallelReads();
        return ExecuteTyped3Async(p1, p2, p3, ct);
    }

    /// <summary>OPT-9：4 参强类型执行重载（零 <c>object?[]</c> 分配，PG 零值类型装箱）。</summary>
    public ValueTask<List<T>> ExecuteAsync<T1, T2, T3, T4>(T1 p1, T2 p2, T3 p3, T4 p4, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateParameterCount(4);
        EnsureNotParallelReads();
        return ExecuteTyped4Async(p1, p2, p3, p4, ct);
    }

    /// <summary>按位置绑定参数并执行，返回物化列表。参数个数必须等于声明个数；
    /// 同一参数位在多次执行间的运行时类型必须一致（首次执行建立参数对象，之后只写 Value）。</summary>
    /// <param name="values">参数值（按声明顺序；null 映射为 DBNull）。</param>
    /// <param name="ct">取消令牌。</param>
    public async ValueTask<List<T>> ExecuteAsync(object?[] values, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(values);
        ValidateParameterCount(values.Length);
        EnsureNotParallelReads();

        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        bool freshlyCreated = EnsureCommand(values, out DbCommand command);
        ApplyCommandState(command);
        if (!freshlyCreated)
            BindValuesInPlace(values);
        return await ExecuteAndReadAsync(command, ct).ConfigureAwait(false);
    }

    private void ValidateParameterCount(int count)
    {
        if (count != _parameterNames.Length)
            throw new ArgumentException(
                $"Compiled query expects {_parameterNames.Length} parameter value(s) but received {count}.");
    }

    private void EnsureNotParallelReads()
    {
        if (_session.CompiledParallelReadsActive)
            throw new InvalidOperationException(
                "Compiled queries share the session's primary connection and command; " +
                "they cannot execute inside a parallel-read scope. Exit the scope first.");
    }

    private async ValueTask<List<T>> ExecuteTypedCoreAsync(
        int count, Action<DbCommand, DbParameter[]> createParams, Action<DbParameter[], Type?[]> bindParams, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateParameterCount(count);
        EnsureNotParallelReads();
        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        DbCommand command = EnsureCommandWithBuilder(createParams, out bool freshlyCreated);
        ApplyCommandState(command);
        if (!freshlyCreated)
            bindParams(_parameters!, _parameterTypes!);
        return await ExecuteAndReadAsync(command, ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> ExecuteTyped1Async<T1>(T1 p1, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        bool freshlyCreated = TryReuseExistingCommand(out DbCommand? command);
        if (!freshlyCreated)
        {
            command = CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types);
            AddTypedParameter(command, parameters, types, 0, p1);
            CommitFreshCommand(command, parameters, types);
        }
        else
        {
            UpdateTypedParameter(0, p1);
        }
        ApplyCommandState(command!);
        return await ExecuteAndReadAsync(command!, ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> ExecuteTyped2Async<T1, T2>(T1 p1, T2 p2, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        bool freshlyCreated = TryReuseExistingCommand(out DbCommand? command);
        if (!freshlyCreated)
        {
            command = CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types);
            AddTypedParameter(command, parameters, types, 0, p1);
            AddTypedParameter(command, parameters, types, 1, p2);
            CommitFreshCommand(command, parameters, types);
        }
        else
        {
            UpdateTypedParameter(0, p1);
            UpdateTypedParameter(1, p2);
        }
        ApplyCommandState(command!);
        return await ExecuteAndReadAsync(command!, ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> ExecuteTyped3Async<T1, T2, T3>(T1 p1, T2 p2, T3 p3, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        bool freshlyCreated = TryReuseExistingCommand(out DbCommand? command);
        if (!freshlyCreated)
        {
            command = CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types);
            AddTypedParameter(command, parameters, types, 0, p1);
            AddTypedParameter(command, parameters, types, 1, p2);
            AddTypedParameter(command, parameters, types, 2, p3);
            CommitFreshCommand(command, parameters, types);
        }
        else
        {
            UpdateTypedParameter(0, p1);
            UpdateTypedParameter(1, p2);
            UpdateTypedParameter(2, p3);
        }
        ApplyCommandState(command!);
        return await ExecuteAndReadAsync(command!, ct).ConfigureAwait(false);
    }

    private async ValueTask<List<T>> ExecuteTyped4Async<T1, T2, T3, T4>(T1 p1, T2 p2, T3 p3, T4 p4, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = _session.EnterReadOnly();
        bool freshlyCreated = TryReuseExistingCommand(out DbCommand? command);
        if (!freshlyCreated)
        {
            command = CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types);
            AddTypedParameter(command, parameters, types, 0, p1);
            AddTypedParameter(command, parameters, types, 1, p2);
            AddTypedParameter(command, parameters, types, 2, p3);
            AddTypedParameter(command, parameters, types, 3, p4);
            CommitFreshCommand(command, parameters, types);
        }
        else
        {
            UpdateTypedParameter(0, p1);
            UpdateTypedParameter(1, p2);
            UpdateTypedParameter(2, p3);
            UpdateTypedParameter(3, p4);
        }
        ApplyCommandState(command!);
        return await ExecuteAndReadAsync(command!, ct).ConfigureAwait(false);
    }

    private bool TryReuseExistingCommand(out DbCommand? existing)
    {
        if (_command is not null)
        {
            if (ReferenceEquals(_command.Connection, _session.BatchConnection))
            {
                existing = _command;
                return true;
            }
            _command.Dispose();
            _command = null;
            _parameters = null;
            _parameterTypes = null;
        }
        existing = null;
        return false;
    }

    private DbCommand CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types)
    {
        DbCommand command = _session.CreateCompiledCommand();
        command.CommandText = _sql;
        parameters = new DbParameter[_parameterNames.Length];
        types = new Type?[_parameterNames.Length];
        return command;
    }

    private void CommitFreshCommand(DbCommand command, DbParameter[] parameters, Type?[] types)
    {
        _command = command;
        _parameters = parameters;
        _parameterTypes = types;
        _needsPrepare = TProvider.PrepareReusedCommands;
        _prepareRetryAfterMilliseconds = 0;
        _appliedTransaction = null;
        _appliedTimeoutSeconds = int.MinValue;
    }

    private DbCommand EnsureCommandWithBuilder(
        Action<DbCommand, DbParameter[]> createParams, out bool freshlyCreated)
    {
        if (TryReuseExistingCommand(out DbCommand? existing))
        {
            freshlyCreated = false;
            return existing!;
        }
        DbCommand command = CreateFreshCommandShell(out DbParameter[] parameters, out Type?[] types);
        createParams(command, parameters);
        CommitFreshCommand(command, parameters, types);
        freshlyCreated = true;
        return command;
    }

    private void AddTypedParameter<TParam>(
        DbCommand command, DbParameter[] parameters, Type?[] types, int index, TParam value)
    {
        if (value is not null)
            types[index] = value.GetType();
        DbParameter parameter = TProvider.CreateTypedParameter(_parameterNames[index], value)
            ?? TProvider.CreateParameter(_parameterNames[index], value);
        command.Parameters.Add(parameter);
        parameters[index] = parameter;
    }

    private void UpdateTypedParameter<TParam>(int index, TParam value)
    {
        DbParameter parameter = _parameters![index];
        Type?[] parameterTypes = _parameterTypes!;
        if (value is not null)
        {
            // 运行时类型而非泛型实参：object 实参不得掩盖实际值类型差异，
            // Nullable<T> 装箱后自动归一为 T
            Type valueType = value.GetType();
            if (parameterTypes[index] is { } expected)
            {
                if (expected != valueType)
                {
                    throw new InvalidOperationException(
                        $"Compiled query parameter '{_parameterNames[index]}' was first bound as " +
                        $"'{expected.Name}' and cannot be rebound as '{valueType.Name}'. " +
                        "Compile a separate plan for each runtime parameter type.");
                }
            }
            else
            {
                parameter.ResetDbType();
                parameterTypes[index] = valueType;
            }
        }
        TProvider.SetParameterValue(parameter, value);
    }

    private void ApplyCommandState(DbCommand command)
    {
        DbTransaction? transaction = _session.CompiledTransaction;
        if (!ReferenceEquals(_appliedTransaction, transaction))
        {
            command.Transaction = transaction;
            _appliedTransaction = transaction;
        }
        int timeoutSeconds = _session.CompiledTimeoutSeconds;
        if (_appliedTimeoutSeconds != timeoutSeconds)
        {
            command.CommandTimeout = timeoutSeconds;
            _appliedTimeoutSeconds = timeoutSeconds;
        }
    }

    private async ValueTask<List<T>> ExecuteAndReadAsync(DbCommand command, CancellationToken ct)
    {
        // P2 修订（2026-12-04）：失败后按 30 秒窗口重试，窗口内跳过 Prepare 直接执行。
        // 原实现置 _prepareFailed=true 后永不复位：一次连接抖动即让该计划永久失去预编译，
        // 且静默无日志。时间窗用 PalORMClock（单调毫秒，测试可注入）。
        if (_needsPrepare && PalORMClock.Now >= _prepareRetryAfterMilliseconds)
        {
            try
            {
                await command.PrepareAsync(ct).ConfigureAwait(false);
                _needsPrepare = false;
                _prepareRetryAfterMilliseconds = 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _prepareRetryAfterMilliseconds = PalORMClock.Now + PrepareRetryDelayMilliseconds;
                // F08（2026-12-09）：Release 可观测信号——Meter 计数（原实现只写 Debug.WriteLine，
                // Release 下静默）。指标名 palorm.compiledquery.prepare.failures，增长即有计划
                // 在退避重试（30 秒窗口）。
                PalORMMetrics.RecordCompiledQueryPrepareFailure();
                System.Diagnostics.Debug.WriteLine(
                    $"[PalORM] CompiledQuery prepare failed; retry in {PrepareRetryDelayMilliseconds}ms: "
                    + $"{ex.GetType().Name}: {ex.Message}");
            }
        }
        // L-4（2026-12-05）：编译计划可执行任意 SQL（入口不限定 SELECT）——执行前标脏
        // 连接态，池化租出路径据此复位（与原始 SQL 入口同口径）。
        // S04（2026-12-12）：按语句首关键字分类（构造期算一次）——只读计划不置脏。
        if (_mutatesConnectionState)
            _session.MarkConnectionStateUnknownForRawSql(command.Connection);
        // Q01b：读物化走内核——物化异常时 OnFailed/观测收尾/判死由内核统一承担
        //（原实现只把异常抛给调用方，收尾全部落空）。
        List<T> list = await _session.ExecuteReaderMaterializeWithPoisonAsync<
            CompiledListMaterializer, CompiledMaterializeState, List<T>>(
            command, CommandKind.Select,
            new CompiledMaterializeState(
                _rowFactory, _session.CompiledCapacity<T>(), _session.CompiledSyncRowRead,
                _session.CompiledValidateColumnOrder && !_session.CompiledMapQueryColumnsByName,
                _session.CompiledMapQueryColumnsByName),
            ct).ConfigureAwait(false);
        _session.CompiledRecordCount<T>(list.Count);
        return list;
    }

    /// <summary>Q01b：编译计划的列表物化状态（行工厂 + 预分配容量 + 同步逐行开关 + R1 列序校验）。</summary>
    private readonly record struct CompiledMaterializeState(
        Func<DbDataReader, T> Factory, int Capacity, bool SyncRead, bool ValidateColumnOrder, bool MapQueryColumnsByName);

    /// <summary>Q01b：编译计划的列表物化策略——读取全部行；收尾由执行内核承担。
    /// R1（2026-12-15）：与直查族共用首行列序校验（用户提供的 SQL 不能以"成功生成行工厂"证明列序）。</summary>
    private readonly struct CompiledListMaterializer :
        IReaderMaterializer<CompiledMaterializeState, List<T>>
    {
        public static ValueTask<List<T>> MaterializeAsync(
            DbDataReader reader, CompiledMaterializeState state, CancellationToken ct)
        {
            Func<DbDataReader, T> factory = DataSession<TProvider>.PrepareRowFactory(
                state.Factory, state.MapQueryColumnsByName);
            return ResultListReader.ReadAllAsync(
                reader, factory, state.Capacity, ct,
                state.ValidateColumnOrder
                    ? static r => ColumnOrderValidator.Validate<T>(r, true)
                    : null,
                syncRead: state.SyncRead);
        }

        public static int RowCount(List<T> result) => result.Count;
    }

    private void BindValuesInPlace(object?[] values)
    {
        DbParameter[] parameters = _parameters!;
        Type?[] parameterTypes = _parameterTypes!;
        for (int i = 0; i < values.Length; i++)
        {
            object value = values[i] ?? DBNull.Value;
            if (value is not DBNull)
            {
                Type valueType = value.GetType();
                if (parameterTypes[i] is { } expected)
                {
                    if (expected != valueType)
                    {
                        throw new InvalidOperationException(
                            $"Compiled query parameter '{_parameterNames[i]}' was first bound as " +
                            $"'{expected.Name}' and cannot be rebound as '{valueType.Name}'. " +
                            "Compile a separate plan for each runtime parameter type.");
                    }
                }
                else
                {
                    parameters[i].ResetDbType();
                    parameterTypes[i] = valueType;
                }
            }
            parameters[i].Value = value;
        }
    }

    private bool EnsureCommand(object?[] initialValues, out DbCommand result)
    {
        if (_command is not null)
        {
            // C1：连接重建后旧命令绑定在已释放的连接上，必须失效重建
            if (ReferenceEquals(_command.Connection, _session.BatchConnection))
            {
                result = _command;
                return false;
            }
            _command.Dispose();
            _command = null;
            _parameters = null;
            _parameterTypes = null;
        }

        DbCommand command = _session.CreateCompiledCommand();
        command.CommandText = _sql;
        var parameters = new DbParameter[_parameterNames.Length];
        var parameterTypes = new Type?[_parameterNames.Length];
        for (int i = 0; i < _parameterNames.Length; i++)
        {
            object? initialValue = initialValues[i];
            if (initialValue is not null and not DBNull)
                parameterTypes[i] = initialValue.GetType();
            DbParameter parameter = TProvider.CreateParameter(_parameterNames[i], initialValue);
            command.Parameters.Add(parameter);
            parameters[i] = parameter;
        }
        _command = command;
        _parameters = parameters;
        _parameterTypes = parameterTypes;
        _needsPrepare = TProvider.PrepareReusedCommands;
        _prepareRetryAfterMilliseconds = 0;
        _appliedTransaction = null;
        _appliedTimeoutSeconds = int.MinValue;
        result = command;
        return true;
    }

    /// <summary>释放计划持有的命令。计划不被会话自动释放，须在会话释放前调用。
    /// <para><b>F08（2026-12-09，P1-06）</b>：走会话配置门禁——并发 ExecuteAsync 持操作租约时
    /// 拒绝释放（原实现无条件 Dispose，飞行中的命令被释放后 reader 读到已释放对象）。
    /// 门禁拒绝抛 <see cref="InvalidOperationException"/>（"active database operation"），
    /// 把"边执行边释放"的误用变成明确失败而非未定义行为。</para></summary>
    public void Dispose()
    {
        // F08：幂等——会话释放兜底清理已置 _disposed 时直接返回（此时会话门禁已不可用）
        if (_disposed) return;
        using SessionOperationState.SessionOperationLease gate = _session.EnterConfigGate();
        DisposeCore();
        _session.UnregisterCompiledQuery(this);
        GC.SuppressFinalize(this);
    }

    /// <summary>F08：会话释放兜底路径（不经门禁——会话已处于释放生命周期，门禁必拒）。</summary>
    void ISessionCompiledQuery.DisposeFromSession() => DisposeCore();

    private void DisposeCore()
    {
        _disposed = true;
        _command?.Dispose();
        _command = null;
        _parameters = null;
        _parameterTypes = null;
    }
}
