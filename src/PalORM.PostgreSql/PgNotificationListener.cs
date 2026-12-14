using Npgsql;
using NpgsqlTypes;

namespace PalORM.PostgreSql;

/// <summary>PostgreSQL NOTIFY/LISTEN 异步通知监听器。
/// 每次断线后创建新连接并重新执行全部 LISTEN；不复用已损坏的会话。
/// <para>注意: <see cref="OnNotification"/> 事件在监听后台任务上触发。
/// 订阅者异常会被隔离，不会终止后续订阅者或重连循环。</para></summary>
public sealed partial class PgNotificationListener : IAsyncDisposable
{
    private const int _maxReconnectAttempts = 5;

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "PgNotificationListener background loop terminated; notifications will no longer be delivered.")]
    private static partial void LogListenerTerminated(
        Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Debug,
        Message = "PgNotificationListener: failed disposing damaged connection (swallowed).")]
    private static partial void LogDisposeFailed(
        Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Debug,
        Message = "PgNotificationListener: OnError subscriber threw an exception (swallowed).")]
    private static partial void LogOnErrorSubscriberThrew(
        Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Debug,
        Message = "PgNotificationListener: OnNotification subscriber threw an exception (swallowed).")]
    private static partial void LogOnNotificationSubscriberThrew(
        Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "PgNotificationListener: Reconnected subscriber threw an exception (swallowed; the listener keeps running).")]
    private static partial void LogReconnectedSubscriberThrew(
        Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Debug,
        Message = "PgNotificationListener: run task was canceled while stopping.")]
    private static partial void LogRunTaskCanceled(
        Microsoft.Extensions.Logging.ILogger logger);

    private readonly Func<IPgNotificationConnection> _connectionFactory;
    private readonly Func<int, TimeSpan> _reconnectDelay;
    private readonly string[] _channels;
    /// <summary>B7：channel 的引用形态在构造期预计算——原每次重连都对全部 channel 重跑
    /// <see cref="PostgreSqlProvider.QuoteIdentifier"/>（含 IdentifierSafety 校验 + 字符串拼接），
    /// 而 channel 集合构造后不变。</summary>
    private readonly IReadOnlyList<string> _quotedChannels;
    private readonly Lock _lock = new();
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213",
        Justification = "RunAsync finally owns and disposes the active CancellationTokenSource after the run task exits.")]
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private bool _disposed;

    /// <summary>首次启动成功后，后台监听因非取消异常终止时触发。</summary>
    public event EventHandler<PgNotificationErrorEventArgs>? OnError;

    /// <summary>D08（2026-12-09，P2）：断线重连成功后触发——重连窗口内到达的 NOTIFY 会丢失，
    /// 业务应据此对账补偿（连接代际变化）。首次连接成功不触发。回调异常被吞掉（不终止监听）。</summary>
    public event EventHandler? Reconnected;

    /// <summary>可选兜底日志。未订阅 <see cref="OnError"/> 时，后台监听终止原因
    /// 经此记录，避免监听器静默死亡后 NOTIFY 丢失无痕。
    /// ITM-880（r23）：Volatile 发布——后台线程读、外部线程写，与同文件 <see cref="_lastError"/>
    /// 的 ITM-761 论证同口径（自动属性无法表达屏障语义；读到旧值有 NullLogger 兜底，
    /// 收紧为可见性确定性）。</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger
    {
        get => Volatile.Read(ref _logger);
        set => Volatile.Write(ref _logger, value);
    }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDE", "IDE0032:Use auto property",
        Justification = "Volatile 发布需要显式支撑字段——外部线程写、后台线程读，"
            + "自动属性无法表达 Volatile.Read/Write 语义（ITM-761/880）。")]
    private Microsoft.Extensions.Logging.ILogger? _logger;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDE", "IDE0032:Use auto property",
        Justification = "Volatile 发布需要显式支撑字段——后台线程写、外部线程读，"
            + "自动属性无法表达 Volatile.Read/Write 语义（ITM-761）。")]
    private Exception? _lastError;

    /// <summary>ITM-724(r20)：最近一次后台终止且无 <see cref="OnError"/> 订阅者时的异常。
    /// 未配置 <see cref="Logger"/>（默认构造）时，这是监听器静默死亡后唯一可观察的信号。
    /// <para><b>ITM-761(r21) 生命周期</b>：①<see cref="StartAsync"/> 成功时清零（上一次
    /// 运行期的失败不得污染新会话的判断）；②后台线程写、外部线程读——经 Volatile 发布
    /// （引用写原子，但可见性需屏障）；③查询时机：监听循环结束后（StopAsync 返回），
    /// <b>不含</b>首次启动失败——该异常由 StartAsync 直接抛出，不经本属性。</para></summary>
    public Exception? LastError
    {
        get => Volatile.Read(ref _lastError);
        private set => Volatile.Write(ref _lastError, value);
    }

    /// <summary>创建监听器,重连退避为线性递增 + 全量抖动(第 n 次重连等待 n 秒 ± 抖动,上限 5 次)。
    /// 构造不建立连接;调用 <see cref="StartAsync"/> 后才连接并 LISTEN。
    /// <para><b>A5 为什么加抖动</b>：无抖动的线性退避在 PG 重启/网络恢复瞬间会让同进程或同机的
    /// 大量监听器以完全同步的 1s/2s/3s 节奏重连，对刚恢复的服务端形成二次冲击，可能把瞬时
    /// 故障放大成持续故障。抖动把重连时刻打散。</para></summary>
    public PgNotificationListener(string connectionString, params string[] channels)
        : this(() => new NpgsqlNotificationConnection(connectionString),
            channels,
            DefaultReconnectDelay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    }

    /// <summary>A5 + F18（2026-12-04，P1-14）：默认重连退避——线性递增（第 n 次 n 秒）+ 50%~100%
    /// 抖动，上限 30 秒。
    /// <para><b>为什么抖动下限是基值的一半</b>：原实现用 0~100% 全量乘子（下限硬编码 0.05s），
    /// 第 n 次重连的最短延迟可能比第 1 次还短——退避的递增语义被抖动抹掉，服务端刚恢复时
    /// 反而遭遇更高频的重连。下限 50% 保留打散效果（同批监听器仍分布在 [n/2, n] 区间），
    /// 同时保证退避随尝试次数单调递增。</para></summary>
    // CA5394：此处要的是抖动（打散重连时刻），不是密码学随机——用 RandomNumberGenerator
    // 反而给热路径增加不必要的开销。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5394",
        Justification = "Jitter for reconnect backoff, not a security-sensitive random value.")]
    private static readonly Func<int, TimeSpan> DefaultReconnectDelay = attempt =>
    {
        double baseSeconds = Math.Min(Math.Max(attempt, 1), MaxReconnectDelaySeconds);
        double jittered = baseSeconds * (0.5 + (Random.Shared.NextDouble() * 0.5));
        return TimeSpan.FromSeconds(jittered);
    };

    /// <summary>重连退避的上限（秒）——与 <see cref="DefaultReconnectDelay"/> 共用。</summary>
    private const double MaxReconnectDelaySeconds = 30;

    /// <summary>A2：心跳间隔默认值——LISTEN 连接的静默断线检测周期。30 秒远小于常见
    /// NAT/LB 空闲超时（通常 60~350s），又不足以对服务端造成可感知负担
    /// （每 30 秒一次 SELECT 1）。</summary>
    internal static readonly TimeSpan DefaultKeepaliveInterval = TimeSpan.FromSeconds(30);

    /// <summary>A2：本实例的心跳间隔——可注入以便测试与按部署调整（见内部构造的
    /// <c>keepaliveInterval</c> 参数）。</summary>
    private readonly TimeSpan _keepaliveInterval;

    internal PgNotificationListener(
        Func<IPgNotificationConnection> connectionFactory,
        string[] channels,
        Func<int, TimeSpan>? reconnectDelay = null,
        TimeSpan? keepaliveInterval = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Length == 0) throw new ArgumentException("At least one channel must be specified.", nameof(channels));
        foreach (string channel in channels)
            ArgumentException.ThrowIfNullOrWhiteSpace(channel);

        _connectionFactory = connectionFactory;
        _channels = (string[])channels.Clone();
        // B7：引用形态预计算一次，重连直接用
        _quotedChannels = [.. _channels.Select(PostgreSqlProvider.QuoteIdentifier)];
        _reconnectDelay = reconnectDelay ?? DefaultReconnectDelay;
        _keepaliveInterval = keepaliveInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultKeepaliveInterval;
    }

    /// <summary>启动后台监听:首次连接成功并对全部 channel 执行 LISTEN 后返回;
    /// 首次连接失败时异常直接抛出(不进入重连)。非幂等——已启动时再次调用抛
    /// <see cref="InvalidOperationException"/>;<see cref="StopAsync"/> 之后可再次启动。</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        CancellationTokenSource cts;
        Task runTask;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is not null) throw new InvalidOperationException("Listener is already started.");
            // A6：入口即清零——原实现只在 started.Task 成功后清零，首次启动就失败的路径
            // 会把上一次会话的 LastError 留给调用方（与本次失败无关的陈旧故障态）。
            // 语义变为「本次启动尝试前的清零」，与 ITM-761 的成功路径清零不冲突
            // （成功后此处已清零，运行期故障仍会写入新值）。
            LastError = null;
            // D08（2026-12-09，P2）：生命周期令牌独立于请求级 ct——原实现
            // CreateLinkedTokenSource(ct) 把调用方请求令牌链接到整个监听生命周期，
            // 请求结束取消即永久终止监听（典型形态：HTTP 请求内启动监听）。
            // ct 现在只约束 StartAsync 的等待阶段（见下方 WaitAsync）；监听由 StopAsync/Dispose 控制。
            cts = new CancellationTokenSource();
            _cts = cts;
            runTask = RunAsync(cts, started);
            _runTask = runTask;
        }

        try
        {
            // D08：请求级 ct 只覆盖"等待启动完成"，到期不终止已运行的监听
            await started.Task.WaitAsync(ct).ConfigureAwait(false);
            // H22：入口锁内已清零 LastError，此处不再重复清零（避免擦除启动后瞬间发生的运行期异常）
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 调用方取消等待——监听生命周期不受影响（错误经 RaiseError/LastError 上报）
            throw;
        }
        catch
        {
            // 启动失败路径：等待 RunAsync 内部收尾（其自管 CTS/连接清理与错误上报），
            // 再重抛原始异常——此处不吞不改型，仅保证 started 未触发时后台任务不悬空。
            await runTask.ConfigureAwait(false);
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "RunAsync 是后台监听主循环：双层 while + 多层 try/catch 是异步生命周期管理的必然形态。"
            + "finally 块的 CTS 所有权判定与 StopCoreAsync 存在显式并发契约（见注释 line 195-205），"
            + "严禁拆分——拆分会破坏 dispose 权移交语义。")]
    private async Task RunAsync(CancellationTokenSource owner, TaskCompletionSource started)
    {
        // 先完成 _runTask 发布，避免同步 Open 失败的 finally 被随后赋值覆盖。
        await Task.Yield();
        int reconnectAttempt = 0;
        bool initialConnection = true;
        // ITM-620：startupPhase = started.Task 尚未完成（StartAsync 仍在 await started）。
        // initialConnection 在 Open 成功后即置 false（R9），而 LISTEN 阶段耗尽重连的 throw
        // 需要区分"启动失败"（TrySetException 让 StartAsync 抛真实异常）与"运行期失败"
        // （RaiseError）——用 initialConnection 判定会把启动失败误报为 TaskCanceled。
        bool startupPhase = true;
        try
        {
            while (!owner.IsCancellationRequested)
            {
                // ITM-583：连接释放显式管理——断线后 NpgsqlConnection.DisposeAsync 若抛出，
                // `await using` 的隐式 Dispose 会绕过 transient 重连逻辑直达外层终止监听。
                // 已损坏连接的清理失败无诊断价值，吞掉后按原路径继续重连。
                IPgNotificationConnection connection = _connectionFactory();
                connection.Notification += OnConnectionNotification;
                try
                {
                    await connection.OpenAsync(owner.Token).ConfigureAwait(false);
                    // R9 修复：Open 成功即标记 initialConnection=false——LISTEN 阶段 transient 失败
                    // 也应走重连逻辑而非直接终止监听（review R9：首次 LISTEN 失败永久退出）。
                    initialConnection = false;  // r5-S1 后 wasInitial 无消费者——S1481 移除
                    // B7：全部 channel 一次往返（原逐 channel 各一次 RTT + 各建一个命令）；
                    // 引用名在构造期预计算（重连不重跑 IdentifierSafety 校验与拼接）。
                    await connection.ListenAllAsync(_quotedChannels, owner.Token).ConfigureAwait(false);

                    // r5-S1：完成信号锚定 startupPhase（与异常路径判定一致）——原 wasInitial 在
                    // R9 提前置 false 后，"首连 LISTEN 瞬态失败→重连成功"路径永不 TrySetResult，
                    // StartAsync 永久挂起而监听器实际正常（最隐蔽形态）。
                    bool wasReconnect = reconnectAttempt > 0;
                    if (startupPhase)
                    {
                        started.TrySetResult();
                        startupPhase = false;
                    }
                    else if (wasReconnect)
                    {
                        // D08（2026-12-09，P2）：重连成功信号——断线窗口内 NOTIFY 可能丢失，
                        // 业务据此做补偿对账（重连期间无其他可观察信号）。
                        // C12（2026-12-12 缺陷 21）：回调异常不得终止监听，但也不得静默——
                        // 与 OnError/OnNotification 同族，配置 Logger 时记录。
                        try { Reconnected?.Invoke(this, EventArgs.Empty); }
                        catch (Exception callbackException)
                        {
                            if (Logger is { } callbackLogger)
                            {
                                LogReconnectedSubscriberThrew(callbackLogger, callbackException);
                            }
                        }
                    }
                    // ITM-567：重连成功（Open+LISTEN 全通过）即清零——此前仅收到 NOTIFY 才清零，
                    // 静默通道 + 周期性断连（LB 空闲切断）下每次成功重连仍累加计数，
                    // 第 N+1 次断开监听器永久死亡。上限语义 = 连续失败次数，与文档直觉一致。
                    reconnectAttempt = 0;

                    // A2：心跳保活——原实现单次无限期 WaitAsync，连接被中间设备静默掐断
                    // （NAT 超时、LB 空闲切断、无 FIN/RST）时不返回也不抛错，重连逻辑
                    // 完全不触发；该线程同时承担断线感知，低频通道上 NOTIFY 丢失可持續
                    // 数小时无痕。改为周期性向服务端发 SELECT 1，
                    // 失败即退出内层循环走既有 transient 重连路径。
                    // NOTIF-001（2026-09-22）：原实现复用一个 CTS 并在循环内 CancelAfter 重臂，
                    // 但 CTS 一经取消即不可复用（重臂是 no-op），且 waitTask 因它取消产生的 OCE
                    // 没有任何 catch filter 接住（owner 未取消 + 无 PalORM.IsTransient 标记）——
                    // 空闲通道（监听器常态）在 1~2 个心跳周期内静默死亡；每轮还遗留一个不可取消的
                    // 心跳 Task.Delay 定时器。改用 WaitAsync(TimeSpan) 表达超时：
                    //   ① 无 delayTask，超时不再依赖第二个定时器，也不存在取消语义复用；
                    //   ② 超时分支先 Cancel 取消悬挂的 wait——不留同一连接上的并发等待；
                    //   ③ 通知到达走原路径，连接故障仍按 transient 走既有重连。
                    // D23 关账登记（R3 三轮审读，2026-10-12）：本循环每等待周期一份 linked CTS +
                    // WaitAsync(TimeSpan) 定时器——这是 NOTIF-001 正确性修复的**有意代价**（前形态
                    // 复用单 CTS + CancelAfter 重臂，CTS 一经取消不可复用，空闲通道静默死亡——
                    // 与 DbBatch 探针实锤的驱动绑定清理同族）。周期 = 通知到达或心跳间隔（默认
                    // 30s），按事件率计费；无高频 LISTEN 负载证据，EPSL 触发条件不满足，不做。
                    // C8（2026-12-03）：使用原生 WaitAsync(timeout, ct)——socket 读超时安全返回 false，
                    // 不再取消 WaitAsync 打断健康连接，且零每轮 linked CTS 分配。
                    while (!owner.IsCancellationRequested)
                    {
                        bool received = await connection.WaitAsync(_keepaliveInterval, owner.Token)
                            .ConfigureAwait(false);
                        if (received)
                            continue;

                        // 心跳超时无通知：探测连接是否仍活着（静默断线的唯一可靠信号）
                        if (!await ProbeConnectionAsync(connection, owner.Token).ConfigureAwait(false))
                            throw CreateKeepaliveFailure();
                    }
                }
                catch (OperationCanceledException) when (owner.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (IsTransient(exception) && !initialConnection)
                {
                    if (++reconnectAttempt > _maxReconnectAttempts)
                        throw;
                    await Task.Delay(_reconnectDelay(reconnectAttempt), owner.Token).ConfigureAwait(false);
                    continue;
                }
                finally
                {
                    connection.Notification -= OnConnectionNotification;
                    try { await connection.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception disposeException) when (disposeException is not OperationCanceledException)
                    {
                        // 损坏连接的 Dispose 失败不改变控制流（重连/终止由上方 catch 决定）
                        if (Logger is { } logger1)
                            LogDisposeFailed(logger1, disposeException);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
            if (startupPhase)
                started.TrySetCanceled(owner.Token);
        }
        catch (Exception exception)
        {
            if (startupPhase)
                started.TrySetException(exception);
            else
                RaiseError(exception);
        }
        finally
        {
            started.TrySetCanceled(owner.Token);
            bool ownsDispose;
            lock (_lock)
            {
                // 引用仍指向 owner = 自然退出（无 Stop 在飞），本方法负责释放；
                // 引用已被 StopCoreAsync 清空 = Stop 已接管释放权——其 CancelAsync 可能未完成，
                // 此处 Dispose 会与之并发（CTS 不支持），改由 Stop 在 runTask 结束后释放。
                ownsDispose = ReferenceEquals(_cts, owner);
                if (ownsDispose)
                {
                    _cts = null;
                    _runTask = null;
                }
            }
            if (ownsDispose)
                owner.Dispose();
        }
    }

    private static bool IsTransient(Exception exception)
        => exception.Data["PalORM.IsTransient"] is true;

    /// <summary>A2：心跳探测——向服务端发 <c>SELECT 1</c> 验证连接仍活着。
    /// 静默断线（无 FIN/RST）时 WaitAsync 不返回也不抛错，只有主动探测能发现。</summary>
    private static async Task<bool> ProbeConnectionAsync(
        IPgNotificationConnection connection, CancellationToken ct)
    {
        try
        {
            await connection.ProbeAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>A2：心跳失败构造的异常——带 <c>PalORM.IsTransient</c> 标记，使既有
    /// transient 重连路径接管（与 <c>NpgsqlNotificationConnection.WrapConnectionException</c> 同口径）。</summary>
    private static InvalidOperationException CreateKeepaliveFailure()
    {
        var exception = new InvalidOperationException(
            "PostgreSQL notification connection failed keepalive probe; the connection is assumed dead.");
        exception.Data["PalORM.IsTransient"] = true;
        return exception;
    }

    private void RaiseError(Exception exception)
    {
        EventHandler<PgNotificationErrorEventArgs>? handlers = OnError;
        if (handlers is null)
        {
            // 无订阅者时后台监听终止必须留痕——否则 NOTIFY 静默丢失（审计 ERR-02）。
            // ITM-724(r20)：Logger 为 null（默认构造）时写入 NullLogger（IsEnabled 恒 false）
            // 等于不留痕，监听器静默死亡且调用方无从察觉。此时记录到 LastError 供
            // StopAsync/DisposeAsync 之后查询——默认会话下唯一的可观察信号。
            LastError = exception;
            LogListenerTerminated(
                Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                exception);
            return;
        }

        var args = new PgNotificationErrorEventArgs(exception);
        bool subscriberThrew = false;
        foreach (Delegate candidate in handlers.GetInvocationList())
        {
            var handler = (EventHandler<PgNotificationErrorEventArgs>)candidate;
            try { handler(this, args); }
            catch (Exception ex)
            {
                subscriberThrew = true;
                // 记录但不传播订阅者异常，确保其他订阅者和监听循环不受影响
                if (Logger is { } logger1)
                    LogOnErrorSubscriberThrew(logger1, ex);
            }
        }
        // r19/ITM-702：订阅者全部抛异常时，订阅者异常只有 Debug 级——监听终止根因
        // 必须 Error 级留痕（与无订阅者路径同口径），否则生产排障丢根因。
        if (subscriberThrew && Logger is { } logger2)
            LogListenerTerminated(logger2, exception);
    }

    private void OnConnectionNotification(string channel, string payload)
    {
        // B6：缓存调用列表快照——原实现每次通知都调 handlers.GetInvocationList()，
        // 每收到一条 NOTIFY 即一次 Delegate[] 分配（订阅者越多数组越大；10k 通知/秒
        // = 10k 数组/秒纯 GC 垃圾）。自定义 add/remove 在变更时换新数组（Interlocked
        // 保证原子发布——ITM-825 后为单条目 CAS，两值同拍一致），分发路径直接 foreach
        // 缓存数组：零分配且天然是安全快照。
        // 注意：分发仍在泵任务线程上同步执行（既有契约）——订阅者慢会阻塞后续通知，
        // 那是 A3 的改造面，涉及回调线程语义变更，未在本次落地。
        // ITM-825：分发读单条目（委托与快照原子一致）。快照在 add/remove 的 CAS 发布后
        // 不可变且从不原地修改，foreach 消费不需要所有权——直接遍历，零分配
        // （B6 承诺的形态；此前此处的集合表达式 spread 会每通知复制一份新数组，
        // 与注释矛盾，2026-10-04 全量复读发现后修正）。
        Delegate[]? handlers = Volatile.Read(ref _notificationState)?.Snapshot;
        if (handlers is not { Length: > 0 })
            return;

        var args = new PgNotificationEventArgs(channel, payload);
        foreach (Delegate candidate in handlers)
        {
            var handler = (EventHandler<PgNotificationEventArgs>)candidate;
            try { handler(this, args); }
            catch (Exception ex)
            {
                // 记录但不传播订阅者异常，确保其他订阅者和监听循环不受影响
                if (Logger is { } logger1)
                    LogOnNotificationSubscriberThrew(logger1, ex);
            }
        }
    }

    /// <summary>B6：<see cref="OnNotification"/> 的调用列表缓存——add/remove 时经
    /// Interlocked.CompareExchange 换新数组（交换失败重试），分发路径只读。
    /// 支撑字段 <c>_notification</c>（委托本体）与 <c>_notificationHandlers</c>（分发快照）
    /// 成对维护：访问器内只能操作字段，不能对事件自身 +=（会递归）。</summary>
    // ITM-825（r23 实修）：委托与快照合并为单一条目 CAS——原两字段（委托 CAS + 快照
    // Volatile.Write）的发布非原子：CAS 成功与快照写之间被并发订阅插队时，快照被较旧
    // 值覆盖（新订阅者收不到通知/已退订者仍被回调，直至下次订阅变更才自愈）。
    private NotificationSubscriptionState? _notificationState;

    /// <summary>订阅状态不可变条目——单字段 CAS 保证委托与快照原子发布。</summary>
    private sealed class NotificationSubscriptionState(
        EventHandler<PgNotificationEventArgs>? handler)
    {
        public EventHandler<PgNotificationEventArgs>? Handler { get; } = handler;
        public Delegate[] Snapshot { get; } = [.. handler?.GetInvocationList() ?? []];
    }

    /// <summary>收到 NOTIFY 时触发。回调在后台监听任务线程上执行——耗时处理请自行转移到其他线程。
    /// 单个订阅者抛出的异常被吞掉,不会阻断其他订阅者,也不会终止监听循环。
    /// <para><b>B6</b>：自定义 add/remove 缓存调用列表快照——分发路径零分配
    /// （原每次通知都 <c>GetInvocationList()</c> 分配一个 <see cref="Delegate"/> 数组）。</para></summary>
    // CA1030：访问器名 add_/remove_ 被建议改为事件——这是 C# 事件的标准命名形态，
    // 规则在此为误报（本意是防「看起来像事件的普通方法」）。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1030",
        Justification = "Standard C# event accessor naming (add_/remove_); the rule targets methods that merely look like events.")]
    public event EventHandler<PgNotificationEventArgs>? OnNotification
    {
        add
        {
            while (true)
            {
                NotificationSubscriptionState? current = Volatile.Read(ref _notificationState);
                var updated = new NotificationSubscriptionState(current?.Handler + value);
                if (Interlocked.CompareExchange(
                        ref _notificationState, updated, current) == current)
                    return;
            }
        }
        remove
        {
            while (true)
            {
                NotificationSubscriptionState? current = Volatile.Read(ref _notificationState);
                var updated = new NotificationSubscriptionState(current?.Handler - value);
                if (Interlocked.CompareExchange(
                        ref _notificationState, updated, current) == current)
                    return;
            }
        }
    }

    /// <summary>停止后台监听并等待监听任务结束(取消异常被吞)。幂等——未启动或已停止时直接返回;
    /// 并发调用由释放权移交保证只有一方执行清理。</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        lock (_lock) { cts = _cts; }
        if (cts is not null)
            await StopCoreAsync(cts).ConfigureAwait(false);
    }

    private async Task StopCoreAsync(CancellationTokenSource owner)
    {
        Task? runTask;
        Task cancellation;
        lock (_lock)
        {
            if (!ReferenceEquals(_cts, owner))
                return;
            // 先清引用声明释放权：RunAsync 的 finally 看到引用非 owner 即不再 Dispose，
            // 消除 Dispose 与未完成 CancelAsync 的并发（CTS 不支持该并发）。
            _cts = null;
            runTask = _runTask;
            _runTask = null;
            cancellation = owner.CancelAsync();
        }

        try
        {
            await cancellation.ConfigureAwait(false);
            if (runTask is not null)
            {
                try { await runTask.ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    // 正常的取消路径，记录以便诊断但不抛出
                    if (Logger is { } logger1)
                        LogRunTaskCanceled(logger1);
                }
            }
        }
        finally
        {
            // P3-11：CancelAsync/runTask 非 OCE 异常时也必须释放 CTS。
            owner.Dispose();
        }
    }

    /// <summary>发送 NOTIFY（参数化 pg_notify()，零 SQL 注入风险）。</summary>
    public static Task NotifyAsync(
        string connectionString, string channel, string? payload = null, CancellationToken ct = default)
        => NotifyAsync(connectionString, channel, payload, commandTimeout: null, ct);

    /// <summary>B12（2026-12-04，P2-25）：带命令超时的重载——原实现固定取
    /// <see cref="DbOptions.DefaultCommandTimeout"/>（30 秒），调用方无法按部署调整；
    /// NOTIFY 是单发轻量语句，但黑洞链路上仍需可收紧或放宽。既有签名保留为转发重载
    /// （二进制兼容；<c>ct</c> 在各重载中均为最后一个参数）。
    /// <c>commandTimeout</c> 为 null 时沿用默认值。</summary>
    public static async Task NotifyAsync(
        string connectionString, string channel, string? payload, TimeSpan? commandTimeout, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", conn);
        // A6：显式设 CommandTimeout——原实现走驱动默认 30s，与 DataSession.CreateCommand
        // 声明的「超时权威源」（DataSession.cs:596-600）脱钩，用户调大/调小
        // CommandTimeoutSeconds 在此处静默失效。
        cmd.CommandTimeout = DbOptions.ToCommandTimeoutSeconds(
            commandTimeout ?? DbOptions.DefaultCommandTimeout);
        ConfigureNotifyParameters(cmd, channel, payload);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static void ConfigureNotifyParameters(NpgsqlCommand command, string channel, string? payload)
    {
        command.Parameters.AddWithValue("@channel", NpgsqlDbType.Text, channel);
        command.Parameters.AddWithValue("@payload", NpgsqlDbType.Text, (object?)payload ?? DBNull.Value);
    }

    /// <summary>停止监听并标记已释放。幂等;释放后 <see cref="StartAsync"/> 抛 <see cref="ObjectDisposedException"/>。</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
    }
}
