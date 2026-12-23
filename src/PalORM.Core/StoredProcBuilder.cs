using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace PalORM;

/// <summary>存储过程构建器——链式绑定参数+执行。
/// <para><b>参数工厂</b>: 构造时注入 TProvider.CreateParameter——不再为每个参数创建临时 DbCommand。</para>
/// <para>WithOutputParam: 输出参数在 ExecuteAsync 后通过 GetOutputValue&lt;T&gt;() 读取。</para>
/// <para>ITM-582: 存储过程执行<b>不经过</b> IQueryInterceptor 与 WithTracing/WithMetrics
/// （与 QueryMultipleAsync 的 ITM-548 同类边界）——完整审计请用数据库层审计。</para>
/// <para><b>线程安全</b>（ITM-610）：<c>StoredProcBuilder</c> 实例<b>非线程安全</b>——
/// <c>_executed</c> 标志是裸 bool 无锁保护，同实例并发调用 <c>QueryAsync</c> 有竞态。
/// 使用契约是"一个 builder 一次异步链"：构造→绑定→执行→读取→丢弃。跨异步流复用请构造新实例。</para></summary>
public sealed class StoredProcBuilder
{
    private readonly DbConnection _conn;
    private readonly string _name;
    private readonly TimeSpan _timeout;
    private readonly SessionOperationState _operationState;
    private readonly List<DbParameter> _parameters = [];
    private readonly List<DbParameter> _outputParams = [];
    /// <summary>D（7.9.0）：输出参数完成回调表（参数引用 + 回调委托）。仅在显式使用
    /// <c>WithOutputParam(name, onCompleted)</c> 重载时分配；无回调时零开销。</summary>
    private List<(DbParameter Parameter, Action<object?> Callback)>? _outputCallbacks;
    private bool _executed;
    private readonly bool _validateColumnOrder;
    private readonly bool _mapQueryColumnsByName;
    /// <summary>M4.2（2026-10-31）：reader 打开与逐行读的同步叶子门——进程内引擎每查询/每行
    /// 免驱动异步外壳（网络 Provider 保持真异步）。</summary>
    private readonly bool _syncIo;
    private readonly bool _syncRowRead;

    private readonly Func<string, object?, DbParameter> _paramFactory;
    /// <summary>FLT4-4（2026-11-09）：连接判死回调——由 DataSession 注入
    /// <see cref="DataSession{TProvider}.MarkConnectionPoisoned"/>，执行失败时通知会话置位。</summary>
    private readonly Action<Exception>? _connectionFailureHandler;
    /// <summary>E9-01（2026-11-24）：会话现值连接提供器。builder 在 StoredProc() 时构造、执行可能跨多个
    /// 操作；其间会话若因判死重建整体替换了连接（FLT-5），构造期快照 _conn 已释放。执行前取现值，
    /// 与 LINQ 栈经 IQuerySessionResilience.GetPrimaryConnectionForExecution 同源。未提供时回退快照
    /// （保持旧形态兼容）。</summary>
    private readonly Func<DbConnection>? _connectionProvider;
    /// <summary>S2b：命令执行委托（会话内核）。null = 无会话直执行（测试/裸构造形态）。</summary>
    private readonly Func<DbCommand, CancellationToken, ValueTask<int>>? _rowsExecutor;
    private readonly Func<DbCommand, CancellationToken, ValueTask<CommandReader>>? _readerExecutor;
    private readonly long _sessionRentEpoch;
    private readonly Func<long>? _rentEpochProvider;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:Constructor should not have more than 7 parameters",
        Justification = "能力位与执行委托均由 DataSession 注入（单一构造点）；拆聚合会把参数列表问题转移回调用方。")]
    internal StoredProcBuilder(DbConnection conn, string name, TimeSpan timeout,
        Func<string, object?, DbParameter> paramFactory,
        SessionOperationState operationState,
        bool validateColumnOrder = false,
        bool syncIo = false,
        bool syncRowRead = false,
        Action<Exception>? connectionFailureHandler = null,
        Func<DbConnection>? connectionProvider = null,
        Func<DbCommand, CancellationToken, ValueTask<int>>? rowsExecutor = null,
        Func<DbCommand, CancellationToken, ValueTask<CommandReader>>? readerExecutor = null,
        bool mapQueryColumnsByName = false,
        long sessionRentEpoch = 0,
        Func<long>? rentEpochProvider = null)
    {
        _validateColumnOrder = validateColumnOrder;
        _sessionRentEpoch = sessionRentEpoch;
        _rentEpochProvider = rentEpochProvider;
        _mapQueryColumnsByName = mapQueryColumnsByName;
        _conn = conn;
        _name = ValidateProcedureName(name);
        _timeout = timeout;
        _paramFactory = paramFactory;
        _operationState = operationState;
        _syncIo = syncIo;
        _syncRowRead = syncRowRead;
        _connectionFailureHandler = connectionFailureHandler;
        _connectionProvider = connectionProvider;
        _rowsExecutor = rowsExecutor;
        _readerExecutor = readerExecutor;
    }

    /// <summary>执行时取会话现值连接——判死重建后不再指向已释放的构造期快照。</summary>
    private DbConnection CurrentConnection => _connectionProvider?.Invoke() ?? _conn;

    /// <summary>过程名白名单：字母/下划线开头，仅含字母数字、下划线和点分限定符。
    /// 过程名直接进入 CommandText（CommandType.StoredProcedure），纵深防御拒绝特殊字符。
    /// <para>D4（2026-10-01 全 API 逐项轮）：span 扫描替代 <c>Split('.')</c> + LINQ Any——
    /// 原实现每次 <c>StoredProc()</c> 构造 1 个分段数组 + 每段一个 LINQ 委托/迭代器。
    /// 分段与首字符/余下字符判定语义与原实现逐位一致（首字符已由前判定保证合法，
    /// 全段 Any 等价于索引 1 起扫描）。</para></summary>
    internal static string ValidateProcedureName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ReadOnlySpan<char> span = name.AsSpan();
        int segmentStart = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && span[i] != '.') continue;
            ReadOnlySpan<char> segment = span[segmentStart..i];
            if (segment.Length == 0 || (!char.IsLetter(segment[0]) && segment[0] != '_'))
                throw new ArgumentException($"Invalid stored procedure name '{name}'.", nameof(name));
            for (int c = 1; c < segment.Length; c++)
            {
                if (!char.IsLetterOrDigit(segment[c]) && segment[c] != '_')
                    throw new ArgumentException($"Invalid stored procedure name '{name}'.", nameof(name));
            }
            segmentStart = i + 1;
        }
        return name;
    }

    /// <summary>绑定输入参数。</summary>
    [MustUseReturnValue]
    public StoredProcBuilder WithParam(string name, object? value)
    {
        _parameters.Add(_paramFactory(name, value ?? DBNull.Value));
        return this;
    }

    /// <summary>声明输出参数。执行后通过 GetOutputValue&lt;T&gt;(name) 读取。</summary>
    [MustUseReturnValue]
    public StoredProcBuilder WithOutputParam<T>(string name)
    {
        AddOutputParameter<T>(name, out _);
        return this;
    }

    /// <summary>D（7.9.0）：声明输出参数并在命令成功完成、读取器释放后调用一次回调。
    /// <para><paramref name="onCompleted"/> 收到输出值（<see cref="DBNull"/> 转为 <c>default(T)</c>，
    /// 与 <see cref="GetOutputValue{T}"/> 同口径）；回调抛出的异常向上传播（数据库已提交事实不变）。
    /// <c>QueryAsync&lt;T&gt;</c> 在读取器释放、结果物化完成后触发，<c>ExecuteAsync</c> 在执行成功后触发；
    /// 命令失败时不触发。支持的 <typeparamref name="T"/>：ADO.NET 基础类型、可空变体、<see cref="Guid"/>、
    /// <see cref="DateTimeOffset"/>、<see cref="DateOnly"/>、<see cref="TimeOnly"/>、<c>byte[]</c> 与枚举。</para></summary>
    [MustUseReturnValue]
    public StoredProcBuilder WithOutputParam<T>(string name, Action<T?> onCompleted)
    {
        ArgumentNullException.ThrowIfNull(onCompleted);
        Type effectiveType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (!OutputDbTypes.ContainsKey(effectiveType) && !effectiveType.IsEnum)
        {
            throw new ArgumentException(
                $"Output callback parameter type '{typeof(T).Name}' is not supported. Supported types: " +
                "primitives, string, decimal, DateTime/DateTimeOffset, DateOnly/TimeOnly, Guid, byte[], and enums.",
                nameof(onCompleted));
        }
        AddOutputParameter<T>(name, out DbParameter parameter);
        (_outputCallbacks ??= []).Add((parameter, raw => onCompleted(ConvertOutputValueTo<T>(raw))));
        return this;
    }

    /// <summary>D（7.9.0）：声明输入输出参数（<see cref="ParameterDirection.InputOutput"/>）——
    /// 初始值为 <paramref name="value"/>，执行后可经 <see cref="GetOutputValue{T}"/> 读取回填值。
    /// 类型配置与 <see cref="WithOutputParam{T}(string)"/> 复用同一张 <c>DbType</c> 表。</summary>
    [MustUseReturnValue]
    public StoredProcBuilder WithInputOutputParam<T>(string name, T value)
    {
        object? boxed = value;
        DbParameter p = _paramFactory(name, boxed ?? DBNull.Value);
        p.Direction = ParameterDirection.InputOutput;
        Type effectiveType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        ConfigureOutputParamType(p, effectiveType);
        _outputParams.Add(p);
        _parameters.Add(p);
        return this;
    }

    /// <summary>声明输出参数的共同体：创建参数、设置 Output 方向与 DbType、登记到参数与输出表。</summary>
    private void AddOutputParameter<T>(string name, out DbParameter parameter)
    {
        DbParameter p = _paramFactory(name, DBNull.Value);
        p.Direction = ParameterDirection.Output;
        // 设置输出参数类型以帮助 ADO.NET provider 正确推断。
        // ITM-787(r21)：可空泛型解包（net10 分支用 Nullable.GetUnderlyingType 静态方法；
        // Type.GetNullableUnderlyingType 实例方法在 net10.0 不可用）——
        // GetOutputValue<T> 支持可空泛型，
        // 声明侧 typeof(T)== 链不识别 int?/long? 等会静默不设 DbType（两侧能力不对称）。
        Type effectiveType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        ConfigureOutputParamType(p, effectiveType);
        _outputParams.Add(p);
        _parameters.Add(p);
        parameter = p;
    }

    /// <summary>D（7.9.0）：执行成功后按登记序调用输出回调。回调异常直接向上传播；命令失败路径不调用。</summary>
    private void InvokeOutputCallbacks()
    {
        if (_outputCallbacks is null)
            return;
        for (int i = 0; i < _outputCallbacks.Count; i++)
        {
            (DbParameter parameter, Action<object?> callback) = _outputCallbacks[i];
            callback(parameter.Value);
        }
    }

    /// <summary>输出参数值到 <typeparamref name="T"/> 的宽容转换（<see cref="GetOutputValue{T}"/> 与
    /// 回调共用）：<see cref="DBNull"/> → <c>default(T)</c>，类型不匹配经 <see cref="ConvertOutputValue"/>。</summary>
    private static T? ConvertOutputValueTo<T>(object? value)
    {
        if (value is null or DBNull) return default;
        if (value is T t) return t;
        Type target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T?)ConvertOutputValue(value, target);
    }

    private static readonly Dictionary<Type, DbType> OutputDbTypes = new()
    {
        [typeof(int)] = DbType.Int32,
        [typeof(long)] = DbType.Int64,
        [typeof(short)] = DbType.Int16,
        [typeof(byte)] = DbType.Byte,
        [typeof(string)] = DbType.String,
        [typeof(decimal)] = DbType.Decimal,
        [typeof(double)] = DbType.Double,
        [typeof(float)] = DbType.Single,
        [typeof(bool)] = DbType.Boolean,
        [typeof(DateTime)] = DbType.DateTime,
        [typeof(DateTimeOffset)] = DbType.DateTimeOffset,
        [typeof(DateOnly)] = DbType.Date,
        [typeof(TimeOnly)] = DbType.Time,
        [typeof(Guid)] = DbType.Guid,
        [typeof(byte[])] = DbType.Binary,
    };

    private static void ConfigureOutputParamType(DbParameter p, Type effectiveType)
    {
        if (OutputDbTypes.TryGetValue(effectiveType, out DbType dbType))
        {
            p.DbType = dbType;
            if (dbType is DbType.String or DbType.Binary && p.Size == 0)
                p.Size = 4000;
        }
    }

    /// <summary>执行后读取输出参数值。
    /// <para>ITM-592: 必须在 <see cref="QueryAsync{T}"/> / <see cref="ExecuteAsync"/> 之后调用——
    /// 执行前调用会读到 <see cref="DBNull"/> 初始值并静默返回 default(T)，掩盖调用方 bug。</para></summary>
    public T? GetOutputValue<T>(string name)
    {
        // ITM-592: 未执行时 _outputParams 内 Value 恒为 DBNull.Value（WithOutputParam 初始化），
        // 走到下面 default 分支会返回 default(T) 无异常——调用方无法察觉。明确拒绝。
        if (!_executed)
            throw new InvalidOperationException(
                $"Cannot read output parameter '{name}' before executing the stored procedure. " +
                "Call QueryAsync<T>() or ExecuteAsync() first.");
        // D4（2026-10-01 全 API 逐项轮）：手写循环替代 List.Find——原每次读取分配 1 个闭包
        // （捕获 name 的显示类 + 委托）；输出参数数量级小、线性扫描等价。
        DbParameter? p = null;
        for (int i = 0; i < _outputParams.Count; i++)
        {
            if (_outputParams[i].ParameterName == name)
            {
                p = _outputParams[i];
                break;
            }
        }
        if (p is null)
            throw new InvalidOperationException($"Output parameter '{name}' not found.");
        // ITM-540: 宽容拆箱，参照 ScalarAsync——provider 返回的装箱类型可能与 T 不完全一致
        // （如 int 输出参数回填 long/decimal），直接 (T?) 强转会抛 InvalidCastException。
        return ConvertOutputValueTo<T>(p.Value);
    }

    private static object ConvertOutputValue(object value, Type target)
    {
        if (target == typeof(Guid))
            return value is Guid g ? g : Guid.Parse(value.ToString()!);
        if (target == typeof(DateTimeOffset))
            return value switch
            {
                DateTimeOffset v => v,
                DateTime dt => new DateTimeOffset(dt),
                _ => DateTimeOffset.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture)
            };
        if (target == typeof(DateOnly))
            return value switch
            {
                DateOnly v => v,
                DateTime dt => DateOnly.FromDateTime(dt),
                _ => DateOnly.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture)
            };
        if (target == typeof(TimeOnly))
            return value switch
            {
                TimeOnly v => v,
                TimeSpan ts => TimeOnly.FromTimeSpan(ts),
                DateTime dt => TimeOnly.FromDateTime(dt),
                _ => TimeOnly.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture)
            };
        if (target.IsEnum)
            return value is string s
                ? Enum.Parse(target, s, ignoreCase: true)
                : Enum.ToObject(target, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void ThrowIfStaleRental()
    {
        if (_rentEpochProvider is { } provider && provider() != _sessionRentEpoch)
        {
            throw new InvalidOperationException(
                "This StoredProcBuilder was created during a previous rental of this pooled DataSession; "
                + "create a new builder for the current rental.");
        }
    }

    /// <summary>执行并返回结果集。</summary>
    public async ValueTask<List<T>> QueryAsync<T>(CancellationToken ct = default) where T : class
    {
        // 先取门禁租约再校验租期、元数据，最后置"已执行"标志（ITM-424/692）：
        // 门禁/租期/未注册类型失败都不得永久消耗 single-use builder。
        using SessionOperationState.SessionOperationLease operation =
            _operationState.Enter();
        ThrowIfStaleRental();
        // L2（2026-12-06）：优先复用 EntityInfoCache 统一强类型槽（命中零字典查找、零 castclass）；
        // 无会话入口首次调用（缓存未预热）回退注册表字典，行为不变。
        Func<DbDataReader, T> factory = EntityInfoCache.GetTyped<T>()?.RowFactory
            ?? (PalORM_Runtime.RowFactories.TryGetValue(typeof(T), out object? rawFactory)
                ? (Func<DbDataReader, T>)rawFactory
                : throw new InvalidOperationException($"Type '{typeof(T).Name}' not registered."));
        MarkExecuted();

        await using DbCommand cmd = CurrentConnection.CreateCommand();
        cmd.CommandText = _name;
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(_timeout);
        cmd.Transaction = _operationState.GetActiveTransaction();
        foreach (var p in _parameters) cmd.Parameters.Add(p);

        CommandReader execution;
        if (_readerExecutor is { } readerExecutor)
        {
            execution = await readerExecutor(cmd, ct).ConfigureAwait(false);
        }
        else if (_syncIo)
        {
            try { execution = new CommandReader { Reader = OpenReaderSynchronously(cmd, ct) }; }
            catch (Exception ex) { _connectionFailureHandler?.Invoke(ex); throw; }
        }
        else
        {
            try { execution = new CommandReader { Reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false) }; }
            catch (Exception ex) { _connectionFailureHandler?.Invoke(ex); throw; }
        }
        List<T> rows;
        await using (execution.Reader)
        {
            try
            {
                ColumnOrderValidator.Validate<T>(execution.Reader, _validateColumnOrder && !_mapQueryColumnsByName);
                Func<DbDataReader, T> resolvedFactory = _mapQueryColumnsByName
                    ? NameBoundRowReader<T>.Wrap(factory)
                    : factory;
                rows = await ResultListReader.ReadAllAsync(
                    execution.Reader, resolvedFactory, 16, ct, syncRead: _syncRowRead).ConfigureAwait(false);
                execution.Completion.Complete(rows.Count);
            }
            catch (Exception ex)
            {
                // M12（2026-12-03）：补齐读阶段断连判死
                execution.Completion.Fail(ex);
                _connectionFailureHandler?.Invoke(ex);
                throw;
            }
        }
        // D（7.9.0）：输出回调在读取器释放、结果物化完成后触发一次。
        InvokeOutputCallbacks();
        return rows;
    }

    /// <summary>执行不返回结果集。</summary>
    public async ValueTask<int> ExecuteAsync(CancellationToken ct = default)
    {
        using SessionOperationState.SessionOperationLease operation =
            _operationState.Enter();
        ThrowIfStaleRental();
        MarkExecuted();
        await using DbCommand cmd = CurrentConnection.CreateCommand();
        cmd.CommandText = _name;
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(_timeout);
        cmd.Transaction = _operationState.GetActiveTransaction();
        foreach (var p in _parameters) cmd.Parameters.Add(p);
        int result;
        try
        {
            result = _rowsExecutor is { } rowsExecutor
                ? await rowsExecutor(cmd, ct).ConfigureAwait(false)
                : await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) { _connectionFailureHandler?.Invoke(ex); throw; }
        // D（7.9.0）：ExecuteAsync 路径同样在命令完成后触发输出回调。
        InvokeOutputCallbacks();
        return result;
    }

    /// <summary>同步 reader 打开叶子（M4.2）——独立非 async 方法承载，避免 CA1849/S6966；
    /// 仅 Provider 声明 PreferSynchronousIo（进程内引擎）时进入。</summary>
    private static DbDataReader OpenReaderSynchronously(DbCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return command.ExecuteReader();
    }

    /// <summary>builder 一次性契约：DbParameter 实例归属首个执行命令（provider 跟踪归属），
    /// 二次执行会以 provider 特定异常失败——这里改为提前明确失败。</summary>
    private void MarkExecuted()
    {
        if (_executed)
        {
            throw new InvalidOperationException(
                "StoredProcBuilder is single-use: its parameters belong to the first executed command. " +
                "Create a new builder via StoredProc(name) for another execution.");
        }
        _executed = true;
    }
}
