namespace PalORM.Core.Tests;

/// <summary>R2-#9(2026-10-13 微项):owner 重入快路径(Enter 免锁只读判定)的并发守卫锁定。
/// <para>快路径安全性依赖三条 volatile 只读判定:_isActive + owner 匹配 + 事务流不冲突
/// (异流事务显式挡下落锁路径)。SessionOperationState 是 internal 且测试程序集可见,
/// 直接驱动状态机锁定三面:① 异流事务下 owner 重入仍响亮拒绝(快路径不得绕过锁路径);
/// ② 同流 owner 重入返回 default 租约(快/锁路径行为逐位一致);③ 非 owner 进入仍拒绝
/// (快路径不削弱门禁基础语义)。</para></summary>
public sealed class OwnerReentryFastPathTests
{
    [Test]
    public async Task OwnerReentry_UnderForeignTransactionFlow_StillThrows()
    {
        SessionOperationState state = new();
        // 合法前置（C6 修复后普通活动操作期间不允许异流开启事务流）：
        // 异流先开启事务流并在该流内进入操作，本流尝试以该 owner 重入必须被异流事务守卫拒绝。
        var flowReady = new TaskCompletionSource<(object FlowOwner, object OpOwner)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlow = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task foreignFlow = Task.Run(async () =>
        {
            object flowOwner = state.EnterTransactionFlow();
            try
            {
                using SessionOperationState.SessionOperationLease lease = state.EnterTransactionOperation();
                flowReady.TrySetResult((flowOwner, lease.Owner!));
                await releaseFlow.Task;
            }
            finally
            {
                state.ExitTransactionFlow(flowOwner);
            }
        });

        (_, object opOwner) = await flowReady.Task;
        InvalidOperationException? thrown = null;
        try
        {
            _ = state.Enter(opOwner);
        }
        catch (InvalidOperationException exception)
        {
            thrown = exception;
        }
        finally
        {
            releaseFlow.TrySetResult();
            await foreignFlow;
        }

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.Message.Contains(
            "belongs to another asynchronous flow", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task EnterTransactionFlow_WhileExclusiveOperationActive_Throws()
    {
        // C6（2026-12-03）：普通独占操作在飞时，不得开启事务流
        SessionOperationState state = new();
        using SessionOperationState.SessionOperationLease lease = state.Enter();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            _ = state.EnterTransactionFlow();
            await Task.CompletedTask;
        });
    }

    [Test]
    public async Task PackedState_HighConcurrencyStress_EnterExitParkDispose_NoRaces()
    {
        // C6 / OPT-2 并发压力测试：多线程交替 Enter/Exit + Park/Unpark + DisposeAsync
        for (int round = 0; round < 50; round++)
        {
            var state = new SessionOperationState();
            int activeCount = 0;
            int maxObservedActive = 0;

            Task[] workers = new Task[4];
            for (int w = 0; w < workers.Length; w++)
                workers[w] = Task.Run(() => RunEnterExitWorker(state, ref activeCount, ref maxObservedActive));

            Task parker = Task.Run(() => RunParkUnparkWorker(state));

            await Task.Delay(1);
            ValueTask disposeTask = state.DisposeAsync(() => Task.CompletedTask, allowFastPath: true);
            await Task.WhenAll(workers);
            await parker;
            await disposeTask;

            await Assert.That(maxObservedActive).IsLessThanOrEqualTo(1);
            await Assert.That(activeCount).IsEqualTo(0);
        }
    }

    private static void RunEnterExitWorker(
        SessionOperationState state, ref int activeCount, ref int maxObservedActive)
    {
        for (int i = 0; i < 200; i++)
        {
            try
            {
                using SessionOperationState.SessionOperationLease lease = state.Enter();
                int current = Interlocked.Increment(ref activeCount);
                RecordMax(ref maxObservedActive, current);
                Thread.SpinWait(10);
                Interlocked.Decrement(ref activeCount);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // 预期并发互斥拒绝
            }
        }
    }

    private static void RecordMax(ref int target, int candidate)
    {
        int prev;
        do
        {
            prev = Volatile.Read(ref target);
            if (candidate <= prev) return;
        }
        while (Interlocked.CompareExchange(ref target, candidate, prev) != prev);
    }

    private static void RunParkUnparkWorker(SessionOperationState state)
    {
        for (int i = 0; i < 50; i++)
        {
            try
            {
                if (state.Park() == SessionOperationState.ParkResult.Parked)
                {
                    Thread.SpinWait(20);
                    state.Unpark();
                }
            }
            catch (InvalidOperationException)
            {
                // 操作在飞时 Park 合法拒绝
            }
        }
    }

    [Test]
    public async Task OwnerReentry_SameFlow_ReturnsDefaultLease()
    {
        SessionOperationState state = new();
        using SessionOperationState.SessionOperationLease leaseA = state.Enter(state);
        // 同流重入(事务编排循环形态):default 租约 = Dispose 无操作,不与外层租约冲突
        using SessionOperationState.SessionOperationLease reentered = state.Enter(state);
        await Assert.That(reentered.Owner).IsNull();
        // 外层仍持租约:门禁保持
        InvalidOperationException? thrown = null;
        try
        {
            _ = state.Enter(new object());
        }
        catch (InvalidOperationException exception)
        {
            thrown = exception;
        }
        await Assert.That(thrown).IsNotNull();
    }

    [Test]
    public async Task NonOwnerEntry_WhileOwnerActive_StillThrows()
    {
        SessionOperationState state = new();
        using SessionOperationState.SessionOperationLease leaseA = state.Enter(new object());
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            _ = state.Enter(new object());
            await Task.CompletedTask;
        });
    }
}
