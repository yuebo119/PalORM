using PalORM.PostgreSql;

namespace PalORM.Core.Tests;

/// <summary>ITM-840（v6.1）与 2026-10-22 审计 N1：通知连接 Wait/Open 的异常面——
/// 非 NpgsqlException 的断线形态（ObjectDisposedException / IOException）必须获得
/// PalORM.IsTransient 标记，否则监听器的重连判定（只认该标记）把裸异常当终态，永久终止
/// 不重连（与 A2 意图相反）。
/// 形态：DisposeAsync 后调用目标方法（对已释放连接的操作）产生真实 ODE，不依赖网络。
/// Listen/Probe 在弃置连接上由 Npgsql 抛普通 InvalidOperationException（非 IO/ODE），
/// 该形态不在本测试的 transient 包装面内；其 IO/ODE 包装保留为代码审查项。</summary>
internal sealed class NotificationConnectionExceptionSurfaceTests
{
    private const string ProbeConnectionString =
        "Host=127.0.0.1;Port=1;Username=probe;Database=probe;Timeout=1";

    [Test]
    public async Task WaitAsync_AfterDispose_WrappedWithTransientMarker()
    {
        var connection = new NpgsqlNotificationConnection(ProbeConnectionString);
        await connection.DisposeAsync();   // 内部 NpgsqlConnection 已释放 → WaitAsync 抛 ODE

        InvalidOperationException? thrown = await CaptureAsync(
            () => connection.WaitAsync(CancellationToken.None));
        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.Data["PalORM.IsTransient"] is true).IsTrue();
    }

    [Test]
    public async Task OpenAsync_AfterDispose_WrappedWithTransientMarker()
    {
        var connection = new NpgsqlNotificationConnection(ProbeConnectionString);
        await connection.DisposeAsync();

        InvalidOperationException? thrown = await CaptureAsync(
            () => connection.OpenAsync(CancellationToken.None));
        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.Data["PalORM.IsTransient"] is true).IsTrue();
    }

    private static async Task<InvalidOperationException?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    /// <summary>S-06（2026-12-04）：服务端管理关闭（57P01）必须获得 transient 标记。
    /// 判定统一走 <see cref="PalORM.PostgreSql.PostgreSqlProvider.IsConnectionFailure"/>，
    /// 不再单靠 <c>NpgsqlException.IsTransient</c>——后者在 Npgsql 10 恰好也标记 57P01，
    /// 但对 57P02/57P03/08003/08006 等 SQLSTATE 的覆盖随驱动版本漂移；本测试锁定库自身的
    /// 判定契约（不依赖驱动未来是否继续标记）。</summary>
    [Test]
    public async Task WrapConnectionException_AdminShutdown_IsTransient()
    {
        var postgres = new Npgsql.PostgresException(
            "terminating connection due to administrator command", "FATAL", "FATAL", "57P01");

        InvalidOperationException wrapped =
            NpgsqlNotificationConnection.WrapConnectionException(postgres);

        await Assert.That(wrapped.Data["PalORM.IsTransient"] is true).IsTrue();
    }

    /// <summary>S-06 反例：业务错误（唯一冲突 23505）不是连接失败，不得获得 transient 标记
    /// （否则监听器会对不可恢复的业务错误无限重连）。</summary>
    [Test]
    public async Task WrapConnectionException_BusinessError_IsNotTransient()
    {
        var postgres = new Npgsql.PostgresException(
            "duplicate key value violates unique constraint", "ERROR", "ERROR", "23505");

        InvalidOperationException wrapped =
            NpgsqlNotificationConnection.WrapConnectionException(postgres);

        await Assert.That(wrapped.Data["PalORM.IsTransient"] is false).IsTrue();
    }
}
