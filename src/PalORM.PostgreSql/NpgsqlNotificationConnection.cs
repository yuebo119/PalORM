using Npgsql;
using NpgsqlTypes;

namespace PalORM.PostgreSql;

/// <summary>Npgsql 连接适配器——抽象 PG NOTIFY/LISTEN 的连接契约，
/// 便于 PgNotificationListener 测试（注入 mock 连接验证重连/事件分发）。</summary>
internal interface IPgNotificationConnection : IAsyncDisposable
{
    event Action<string, string>? Notification;
    Task OpenAsync(CancellationToken cancellationToken);
    /// <summary>ITM-843（r23 登记）：B7 重构后生产侧零调用（仅 <see cref="ListenAllAsync"/>）。
    /// 保留为单通道便捷形态；若 6.x 周期仍无调用方，随破坏性窗口移除。</summary>
    [System.Obsolete("Use ListenAllAsync (single round-trip for N channels); this member has no production callers since B7.")]
    Task ListenAsync(string quotedChannel, CancellationToken cancellationToken);

    /// <summary>B7：一次往返执行多条 LISTEN——N 个 channel 的启动/重连延迟从 N × RTT
    /// 降为 1 × RTT。</summary>
    Task ListenAllAsync(IReadOnlyList<string> quotedChannels, CancellationToken cancellationToken);

    /// <summary>A2：保活探测——LISTEN 连接绝大部分时间静默，是 dead-peer 检测的最典型受害者。</summary>
    Task ProbeAsync(CancellationToken cancellationToken);
    Task WaitAsync(CancellationToken cancellationToken);

    /// <summary>C8（2026-12-03）：带原生读超时的等待——超时返回 false 且不破坏底层连接。</summary>
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Npgsql 的 IPgNotificationConnection 实现——Open/Listen/Wait 统一包装 NpgsqlException
/// 为带 PalORM.IsTransient 标记的 InvalidOperationException（与 DataSession 重试链路对齐）。</summary>
internal sealed class NpgsqlNotificationConnection : IPgNotificationConnection
{
    private readonly NpgsqlConnection _connection;

    internal NpgsqlNotificationConnection(string connectionString)
    {
        // H22（2026-12-03）：LISTEN 专属连接强制禁用连接池，防止归还池时在 NoResetOnClose=true 下泄漏幽灵通知
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        _connection = new NpgsqlConnection(builder.ConnectionString);
    }

    public event Action<string, string>? Notification;

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            _connection.Notification += OnNotification;
        }
        catch (NpgsqlException exception)
        {
            // ITM-638：Open 失败（含订阅事件前的半开形态）自清理——不依赖调用方
            // 记得 Dispose 一个从未 Open 成功的连接（调用方重连循环每次 factory 新建）。
            // A4：清理失败必须被吞掉——dispose 在半开连接上抛异常时会 (a) 顶掉原始
            // NpgsqlException 使根因湮灭，(b) 更严重的是它不带 PalORM.IsTransient 标记，
            // 会被 PgNotificationListener.IsTransient 判为非瞬时，把本可重连的瞬时开锁
            // 失败升级为监听器永久死亡。同文件 PgNotificationListener:211-217 对同样场景
            // 已有「吞掉 + Debug 留痕」契约，此处补齐同口径。
            await DisposeSwallowingAsync().ConfigureAwait(false);
            throw WrapConnectionException(exception);
        }
        catch (System.IO.IOException exception)
        {
            // 2026-10-22 审计 N1：ITM-840 的 IO 族 transient 包装同样适用于重连 Open。
            await DisposeSwallowingAsync().ConfigureAwait(false);
            throw WrapTransientIoException(exception);
        }
        catch (ObjectDisposedException exception)
        {
            await DisposeSwallowingAsync().ConfigureAwait(false);
            throw WrapTransientIoException(exception);
        }
        catch
        {
            // 非 NpgsqlException/IO/ODE 路径同 ITM-638：Open 失败自清理后重抛（保留原始异常，
            // 不吞不换型——与上方 catch 分支同一清理契约，仅异常类型过滤不同）。
            await DisposeSwallowingAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A4：清理失败静默——保证原始异常按原路径传播，不被 dispose 异常顶掉。</summary>
    private async ValueTask DisposeSwallowingAsync()
    {
        try { await _connection.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(
                $"PalORM: notification connection dispose failed during Open cleanup: {exception}");
        }
    }

    /// <summary>执行 LISTEN。channel <b>必须已经 QuoteIdentifier 引用</b>（本适配器不再
    /// 二次引用，双重引用会改变通道名）——当前唯一调用方 PgNotificationListener 已保证，
    /// 新调用方必须遵守（ITM-638 契约显式化）。
    /// <para><b>B7：多 channel 合并为单次往返</b>——原实现每 channel 一次
    /// <c>ExecuteNonQueryAsync</c>（各建一个 NpgsqlCommand），N 个 channel 的启动/重连
    /// 延迟 = N × RTT。PG 的 LISTEN 是工具语句，可在一条命令里用 <c>;</c> 拼接多条，
    /// N 个 RTT 压成 1 个（跨地域部署 RTT 50ms+ 时，8 channel 省 350ms）。</para></summary>
    [System.Obsolete("Use ListenAllAsync; see interface declaration.")]
    public async Task ListenAsync(string quotedChannel, CancellationToken cancellationToken)
        => await ListenAllAsync([quotedChannel], cancellationToken).ConfigureAwait(false);

    /// <summary>B7：一次往返执行多条 LISTEN（分号拼接的多语句命令）。</summary>
    public async Task ListenAllAsync(IReadOnlyList<string> quotedChannels, CancellationToken cancellationToken)
    {
        if (quotedChannels.Count == 0) return;
        try
        {
            await using var command = new NpgsqlCommand(
                string.Join("; ", quotedChannels.Select(static c => $"LISTEN {c}")), _connection);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            throw WrapConnectionException(exception);
        }
        catch (System.IO.IOException exception)
        {
            // 2026-10-22 审计 N1：LISTEN 在重连路径上失败时，IO/ODE 也要带 transient 标记，
            // 否则监听器的重连判定会把裸异常当终态（ITM-840 同族）。
            throw WrapTransientIoException(exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw WrapTransientIoException(exception);
        }
    }

    /// <summary>A2：保活探测——<c>SELECT 1</c> 验证连接仍活着。LISTEN 连接绝大部分时间静默，
    /// 是 dead-peer 检测的最典型受害者（NAT/LB 静默掐断不产生 FIN/RST）。</summary>
    public async Task ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT 1", _connection)
            {
                CommandTimeout = 10,
            };
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            throw WrapConnectionException(exception);
        }
        catch (System.IO.IOException exception)
        {
            // ProbeAsync 的调用方目前有 catch-all 兜底（P11），但连接层的异常面契约
            // 与 WaitAsync 保持一致：IO/ODE 一律带 transient 标记。
            throw WrapTransientIoException(exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw WrapTransientIoException(exception);
        }
    }

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _connection.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            throw WrapConnectionException(exception);
        }
        catch (System.IO.IOException exception)
        {
            throw WrapTransientIoException(exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw WrapTransientIoException(exception);
        }
    }

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await _connection.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            throw WrapConnectionException(exception);
        }
        catch (System.IO.IOException exception)
        {
            throw WrapTransientIoException(exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw WrapTransientIoException(exception);
        }
    }

    private static InvalidOperationException WrapTransientIoException(Exception exception)
    {
        var wrapped = new InvalidOperationException(
            "PostgreSQL notification connection was severed by the peer or an intermediary.", exception);
        wrapped.Data["PalORM.IsTransient"] = true;
        return wrapped;
    }

    /// <summary>S-06（2026-12-04）：瞬态判定改走 <see cref="PostgreSqlProvider.IsConnectionFailure"/>——
    /// <c>NpgsqlException.IsTransient</c> 只覆盖驱动标记的少数瞬态（如连接超时），服务端
    /// 57P01/57P02/57P03（管理关闭/崩溃/启动中）与 08003/08006 断连都由 SQLSTATE 表达，
    /// 驱动不置 IsTransient；旧判定会把可重连的断线当永久失败，使监听器直接判死。
    /// internal 供 Core.Tests 直接构造 PostgresException 验证标记（PG 项目 IVT）。</summary>
    internal static InvalidOperationException WrapConnectionException(NpgsqlException exception)
    {
        var wrapped = new InvalidOperationException("PostgreSQL notification connection failed.", exception);
        wrapped.Data["PalORM.IsTransient"] = PostgreSqlProvider.IsConnectionFailure(exception);
        return wrapped;
    }

    private void OnNotification(object sender, NpgsqlNotificationEventArgs args)
        => Notification?.Invoke(args.Channel, args.Payload);

    public async ValueTask DisposeAsync()
    {
        _connection.Notification -= OnNotification;
        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
