using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace PalORM.Core.Tests.TestSupport.FaultInjection;

/// <summary>故障类型（FLT-1）。只覆盖三件事：抛异常、拖时间、取消——它们对应 ORM 里
/// 三类真实失效（驱动报错、超时、调用方取消），其余（OOM/磁盘满）属阶段 2 之后的资源类。</summary>
internal enum FaultKind
{
    Exception,
    Delay,
    Cancel,
    /// <summary>先真实执行命令、再抛异常——模拟「服务器已执行但客户端没等到响应」（超时/链路中断）。
    /// 用于锁定 ITM-310 的语义：超时不代表未执行，调用方重试可能重复写入。</summary>
    ExecuteThenThrow,
}

/// <summary>一条注入计划：作用于第 <paramref name="CommandOrdinal"/> 条命令（1 起）。
/// 序号是「命令被创建的顺序」而不是「执行成功的次数」——这样即使前一条命令失败，
/// 后续规则的序号也不会漂移（按执行次数计的话，一次失败会让后面所有规则错位一格）。</summary>
/// <param name="CommandOrdinal">作用的命令创建序号（1 起）。</param>
/// <param name="Kind">故障类型。</param>
/// <param name="Exception">Exception 类型要抛出的异常。</param>
/// <param name="Delay">Delay 类型要等待的时长。</param>
/// <param name="Once">仅在该命令的第一次执行注入。复用命令（PL-2 晋升槽）会被多次执行，
/// 按序号注入若每次都抛，会把「夹具重复注入」误判成「产品持续失败」。连接判死类故障
/// 必须模拟「那一次执行时连接真的死了、后续还原底层连接」，故需要一次性语义。</param>
internal sealed record FaultPlan(int CommandOrdinal, FaultKind Kind, Exception? Exception, TimeSpan Delay, bool Once = false);

/// <summary>按命令序号注入故障的 <see cref="DbConnection"/> 包装（FLT-1）。
/// <para>设计取舍：包装而不替换——被测代码拿到的是真实的驱动连接，故障只在我们选的
/// 那一层、那一序号上发生，其余行为逐位交给驱动。这样断言的是「产品在驱动异常时的行为」，
/// 不是「产品和假驱动配合得怎么样」。</para></summary>
internal sealed class FaultyConnection : DbConnection
{
    private readonly DbConnection _inner;
    // 并发化（高并发压测方案 M0）：注入计划按命令序号分区，允许多个 worker 并发登记计划。
    // 序号是命令创建序号，同一序号只会有一条计划；重复登记视为夹具错误，直接拒绝而不是静默覆盖。
    private readonly ConcurrentDictionary<int, FaultPlan> _plans = new();
    private readonly ConcurrentDictionary<int, (int CommandOrdinal, int Row, Exception Exception)> _readerFaults = new();
    private int _commandOrdinal;
    private Exception? _commitFailure;
    private Exception? _rollbackFailure;

    /// <summary>M2（7.8.0）：让本连接开启的事务在提交时抛指定异常（测试提交失败路径）。</summary>
    internal FaultyConnection FailCommit(Exception exception)
    {
        _commitFailure = exception;
        return this;
    }

    /// <summary>M2（7.8.0）：让本连接开启的事务在回滚时抛指定异常（测试回滚失败路径）。</summary>
    internal FaultyConnection FailRollback(Exception exception)
    {
        _rollbackFailure = exception;
        return this;
    }

    internal Exception? CommitFailure => _commitFailure;
    internal Exception? RollbackFailure => _rollbackFailure;

    internal FaultyConnection(DbConnection inner)
    {
        _inner = inner;
    }

    /// <summary>已创建的命令数（测试用来断言序号真的只作用于目标命令）。</summary>
    internal int CommandsCreated => Volatile.Read(ref _commandOrdinal);

    internal FaultyConnection FailOnCommand(int ordinal, Exception exception)
        => AddPlan(ordinal, new FaultPlan(ordinal, FaultKind.Exception, exception, default));

    /// <summary>仅在该命令第一次执行时抛异常（连接判死类故障专用，见 <see cref="FaultPlan.Once"/>）。</summary>
    internal FaultyConnection FailOnceOnCommand(int ordinal, Exception exception)
        => AddPlan(ordinal, new FaultPlan(ordinal, FaultKind.Exception, exception, default, Once: true));

    internal FaultyConnection DelayOnCommand(int ordinal, TimeSpan delay)
        => AddPlan(ordinal, new FaultPlan(ordinal, FaultKind.Delay, null, delay));

    /// <summary>先执行该命令、再抛异常（模拟「服务器已执行但响应丢失」）。
    /// 与 <see cref="FailOnceOnCommand"/> 的区别是注入点在执行之后：行已写入库中，
    /// 调用方却看到失败，于是重试就可能重复写入（ITM-310 的语义）。</summary>
    internal FaultyConnection FailAfterExecutionOnCommand(int ordinal, Exception exception, bool once = false)
        => AddPlan(ordinal, new FaultPlan(ordinal, FaultKind.ExecuteThenThrow, exception, default, once));

    internal FaultyConnection CancelOnCommand(int ordinal)
        => AddPlan(ordinal, new FaultPlan(ordinal, FaultKind.Cancel, null, default));

    private FaultyConnection AddPlan(int ordinal, FaultPlan plan)
    {
        if (!_plans.TryAdd(ordinal, plan))
            throw new InvalidOperationException($"命令序号 {ordinal} 已登记故障计划；同一序号只能有一条计划。");
        return this;
    }

    /// <summary>让该命令返回的 reader 在读到第 <paramref name="row"/> 行时报错
    /// （1 起：1 = 第一次 Read 就失败）。</summary>
    internal FaultyConnection FailReaderAtRow(int commandOrdinal, int row, Exception exception)
    {
        if (!_readerFaults.TryAdd(commandOrdinal, (commandOrdinal, row, exception)))
            throw new InvalidOperationException($"命令序号 {commandOrdinal} 已登记 reader 故障；同一序号只能有一条计划。");
        return this;
    }

    // ConcurrentDictionary.Values 是并发安全的实时视图（枚举为弱一致快照），无需复制（S2365）；
    // 既有 FLT 用例只读 Count 与 Select，命令侧走 TryGetValue 按序号查，不再线性扫描。
    internal ICollection<FaultPlan> Plans => _plans.Values;

    /// <summary>底层真实连接。命令包装把 <see cref="DbConnection"/> 属性回设时必须换成它——
    /// 驱动只认自己的连接实例，把包装层交给底层命令会让 Open/事务状态判定全部错位。</summary>
    internal DbConnection InnerConnection => _inner;

    internal (int CommandOrdinal, int Row, Exception Exception)? ReaderFaultFor(int ordinal)
        => _readerFaults.TryGetValue(ordinal, out var fault) ? fault : null;

    protected override DbCommand CreateDbCommand()
        => new FaultyCommand(
            this,
            _inner.CreateCommand(),
            Interlocked.Increment(ref _commandOrdinal),
            _plans);

    [AllowNull]
    public override string ConnectionString
    {
        get => _inner.ConnectionString;
        set => _inner.ConnectionString = value;
    }

    public override string Database => _inner.Database;

    public override string DataSource => _inner.DataSource;

    public override string ServerVersion => _inner.ServerVersion;

    public override ConnectionState State => _inner.State;

    public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);

    public override void Close() => _inner.Close();

    public override void Open() => _inner.Open();

    public override Task OpenAsync(CancellationToken cancellationToken) => _inner.OpenAsync(cancellationToken);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        DbTransaction inner = _inner.BeginTransaction(isolationLevel);
        return _commitFailure is null && _rollbackFailure is null
            ? inner
            : new FaultyTransaction(inner, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>事务层包装（M2，7.8.0）：透传真实驱动事务，可按 <see cref="FaultyConnection"/>
/// 的提交/回滚故障开关在对应阶段注入异常；命令侧赋值时经 <see cref="Inner"/> 解包回真实事务。</summary>
internal sealed class FaultyTransaction : DbTransaction
{
    private readonly DbTransaction _inner;
    private readonly FaultyConnection _owner;
    private bool _disposed;

    internal FaultyTransaction(DbTransaction inner, FaultyConnection owner)
    {
        _inner = inner;
        _owner = owner;
    }

    internal DbTransaction Inner => _inner;

    public override IsolationLevel IsolationLevel => _inner.IsolationLevel;

    protected override DbConnection? DbConnection => _disposed ? null : _owner;

    public override void Commit()
    {
        if (_owner.CommitFailure is { } failure) throw failure;
        _inner.Commit();
    }

    public override Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_owner.CommitFailure is { } failure) return Task.FromException(failure);
        return _inner.CommitAsync(cancellationToken);
    }

    public override void Rollback()
    {
        if (_owner.RollbackFailure is { } failure) throw failure;
        _inner.Rollback();
    }

    public override Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_owner.RollbackFailure is { } failure) return Task.FromException(failure);
        return _inner.RollbackAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>命令层包装：执行前按序号查计划，命中就注入。</summary>
internal sealed class FaultyCommand : DbCommand
{
    private readonly FaultyConnection _owner;
    private readonly DbCommand _inner;
    private readonly int _ordinal;
    private readonly IReadOnlyDictionary<int, FaultPlan> _plans;
    private int _execCount;

    internal FaultyCommand(
        FaultyConnection owner, DbCommand inner, int ordinal, IReadOnlyDictionary<int, FaultPlan> plans)
    {
        _owner = owner;
        _inner = inner;
        _ordinal = ordinal;
        _plans = plans;
    }

    internal int Ordinal => _ordinal;

    private FaultPlan? Plan => _plans.TryGetValue(_ordinal, out FaultPlan? plan) ? plan : null;

    /// <summary>解析本次执行的注入点。Plan=null 表示本次不注入；AfterExecution=true 表示
    /// 「先执行再抛」，调用方须在执行完成后调 <see cref="ThrowAfterExecution"/>。</summary>
    private (FaultPlan? Plan, bool AfterExecution) BeginExecution()
    {
        int execution = Interlocked.Increment(ref _execCount);
        FaultPlan? plan = Plan;
        if (plan is null) return (null, false);
        // Once：还原「只有那一次执行时连接死了」，后续执行照常透传底层连接。
        if (plan.Once && execution > 1) return (null, false);
        return plan.Kind == FaultKind.ExecuteThenThrow ? (plan, true) : (plan, false);
    }

    private static async ValueTask ApplyFaultAsync(FaultPlan plan, CancellationToken cancellationToken)
    {
        switch (plan.Kind)
        {
            case FaultKind.Exception:
                throw plan.Exception!;
            case FaultKind.Delay:
                await Task.Delay(plan.Delay, cancellationToken).ConfigureAwait(false);
                break;
            case FaultKind.Cancel:
                throw new OperationCanceledException("注入：命令被取消（FLT-1）");
            default:
                break;
        }
    }

    private static void ThrowAfterExecution(FaultPlan? plan, bool afterExecution)
    {
        if (afterExecution) throw plan!.Exception!;
    }

    /// <summary>执行前注入，并返回「执行后是否还要抛」。</summary>
    private async ValueTask<(FaultPlan? Plan, bool AfterExecution)> BeforeExecutionAsync(
        CancellationToken cancellationToken)
    {
        (FaultPlan? plan, bool afterExecution) = BeginExecution();
        if (plan is not null && !afterExecution)
            await ApplyFaultAsync(plan, cancellationToken).ConfigureAwait(false);
        return (plan, afterExecution);
    }

    [AllowNull]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "测试夹具：命令文本由被测代码原样透传，本类不构造 SQL")]
    public override string CommandText
    {
        get => _inner.CommandText;
        set => _inner.CommandText = value;
    }

    public override int CommandTimeout
    {
        get => _inner.CommandTimeout;
        set => _inner.CommandTimeout = value;
    }

    public override CommandType CommandType
    {
        get => _inner.CommandType;
        set => _inner.CommandType = value;
    }

    public override bool DesignTimeVisible
    {
        get => _inner.DesignTimeVisible;
        set => _inner.DesignTimeVisible = value;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => _inner.UpdatedRowSource;
        set => _inner.UpdatedRowSource = value;
    }

    protected override DbConnection? DbConnection
    {
        get => _inner.Connection;
        set => _inner.Connection = value is FaultyConnection faulty ? faulty.InnerConnection : value;
    }

    protected override DbParameterCollection DbParameterCollection => _inner.Parameters;

    [AllowNull]
    protected override DbTransaction? DbTransaction
    {
        get => _inner.Transaction;
        set => _inner.Transaction = value is FaultyTransaction faulty ? faulty.Inner : value;
    }

    public override void Cancel() => _inner.Cancel();

    public override void Prepare() => _inner.Prepare();

    protected override DbParameter CreateDbParameter() => _inner.CreateParameter();

    public override int ExecuteNonQuery()
    {
        (FaultPlan? plan, bool afterExecution) = BeforeExecutionAsync(CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        int result = _inner.ExecuteNonQuery();
        ThrowAfterExecution(plan, afterExecution);
        return result;
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        (FaultPlan? plan, bool afterExecution) = await BeforeExecutionAsync(cancellationToken)
            .ConfigureAwait(false);
        int result = await _inner.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        ThrowAfterExecution(plan, afterExecution);
        return result;
    }

    public override object? ExecuteScalar()
    {
        (FaultPlan? plan, bool afterExecution) = BeforeExecutionAsync(CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        object? result = _inner.ExecuteScalar();
        ThrowAfterExecution(plan, afterExecution);
        return result;
    }

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        (FaultPlan? plan, bool afterExecution) = await BeforeExecutionAsync(cancellationToken)
            .ConfigureAwait(false);
        object? result = await _inner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        ThrowAfterExecution(plan, afterExecution);
        return result;
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        (FaultPlan? plan, bool afterExecution) = BeforeExecutionAsync(CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        DbDataReader reader = Wrap(_inner.ExecuteReader(behavior));
        ThrowAfterExecution(plan, afterExecution);
        return reader;
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior, CancellationToken cancellationToken)
    {
        (FaultPlan? plan, bool afterExecution) = await BeforeExecutionAsync(cancellationToken)
            .ConfigureAwait(false);
        DbDataReader reader = await _inner.ExecuteReaderAsync(behavior, cancellationToken)
            .ConfigureAwait(false);
        DbDataReader wrapped = Wrap(reader);
        ThrowAfterExecution(plan, afterExecution);
        return wrapped;
    }

    private DbDataReader Wrap(DbDataReader reader)
    {
        var fault = _owner.ReaderFaultFor(_ordinal);
        return fault is { } f ? new FaultyReader(reader, f.Row, f.Exception) : reader;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
