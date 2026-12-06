namespace PalORM.Core.Tests;

/// <summary>P2 锁定测试（2026-12-04）：操作在飞时并发 DisposeAsync 的收口语义。
/// <para><b>契约</b>：DisposeAsync 在存在活动操作时进入 Disposing 态并等待该操作排空；
/// 操作释放后 Dispose 必须完成（不超时、不悬挂），终态为 Disposed；之后 Enter 抛
/// <see cref="ObjectDisposedException"/>。</para>
/// <para><b>为什么补</b>：<c>Exit</c> 先清 owner 再判快/慢路径，<c>ArmActiveOperationWaiterLocked</c>
/// 置位后二次确认 ActiveBit 并回退。两侧配合保证「ARM 与 Exit 交错」不丢位，但此前没有
/// 确定性用例覆盖该窗口（代理审计曾据此误报 P1 丢位缺陷）。</para></summary>
public sealed class SessionOperationStateDisposeTests
{
    [Test]
    public async Task Disposing_WhileOperationInFlight_WaitsThenCompletes()
    {
        SessionOperationState state = new();
        SessionOperationState.SessionOperationLease lease = state.Enter();
        Task disposeTask = state.DisposeAsync(static () => Task.CompletedTask).AsTask();

        // 确定性等待 Dispose 已 ARM（Lifecycle=1 Disposing 且 HasWaiter 已置位）
        await WaitForLifecycleAsync(state, expected: 1).ConfigureAwait(false);

        await lease.DisposeAsync().ConfigureAwait(false);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await Assert.That(state.LifecycleStateForTests).IsEqualTo(2); // Disposed
    }

    [Test]
    public async Task Enter_AfterDisposed_ThrowsObjectDisposed()
    {
        SessionOperationState state = new();
        await state.DisposeAsync(static () => Task.CompletedTask).ConfigureAwait(false);
        await Assert.That(state.LifecycleStateForTests).IsEqualTo(2); // Disposed

        ObjectDisposedException? thrown = null;
        try
        {
            _ = state.Enter();
        }
        catch (ObjectDisposedException ex)
        {
            thrown = ex;
        }
        await Assert.That(thrown).IsNotNull();
    }

    [Test]
    public async Task Disposing_AfterAllOperationsReleased_CompletesWithoutWaiters()
    {
        // 无在飞操作：快速路径收口，不得因残留 waiter 位而挂起
        SessionOperationState state = new();
        SessionOperationState.SessionOperationLease lease = state.Enter();
        await lease.DisposeAsync().ConfigureAwait(false);

        await state.DisposeAsync(static () => Task.CompletedTask)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(state.LifecycleStateForTests).IsEqualTo(2);
    }

    private static async Task WaitForLifecycleAsync(SessionOperationState state, int expected)
    {
        for (int i = 0; i < 2000; i++)
        {
            if (state.LifecycleStateForTests == expected)
                return;
            await Task.Delay(1).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"SessionOperationState did not reach lifecycle {expected} within 2s; "
            + $"current={state.LifecycleStateForTests}.");
    }
}
