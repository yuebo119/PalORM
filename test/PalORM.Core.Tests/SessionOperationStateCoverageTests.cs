using System.Runtime.CompilerServices;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：<see cref="SessionOperationState"/> 的<b>冲突守卫</b>与
/// <b>生命周期收尾</b>——嵌套/跨流事务、并发活动操作、池归还拦截、读租约排空、快路径释放、
/// 事务资源清理异常聚合。
/// <para><b>缺口来源</b>：既有并发测试只覆盖正常归还与一次事务流；这些分支的触发条件是
/// 「另一个异步流持有状态」或「释放时序交错」，正常单流用例永不执行。它们坏掉的后果是
/// 状态机永久卡死或跨流串扰，必须由直测锁定。</para>
/// <para><b>跨流手法</b>：<see cref="ExecutionContext.SuppressFlow"/> 后投递任务，
/// AsyncLocal 的流归属值在新任务内为默认值，正是「另一异步流」的生产形态。</para></summary>
internal sealed class SessionOperationStateCoverageTests
{
    /// <summary>无事务流时 EnterTransactionOperation 明确拒绝（不是静默放行）。</summary>
    [Test]
    public async Task EnterTransactionOperation_WithoutFlow_Throws()
    {
        var state = new SessionOperationState();

        await Assert.That(() => state.EnterTransactionOperation())
            .Throws<InvalidOperationException>();
    }

    /// <summary>同一异步流内重复开启事务流：抛 "nested transactions"。</summary>
    [Test]
    public async Task EnterTransactionFlow_Nested_Throws()
    {
        var state = new SessionOperationState();
        object owner = state.EnterTransactionFlow();
        try
        {
            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Task.FromResult<object?>(state.EnterTransactionFlow()));
            await Assert.That(ex!.Message).Contains("nested");
        }
        finally
        {
            state.ExitTransactionFlow(owner);
        }
    }

    /// <summary>另一个异步流持有事务：本流进入操作抛 "belongs to another asynchronous flow"。
    /// 事务流结束由持有流的任务自己完成（释放租约），本流只做断言。</summary>
    [Test]
    public async Task EnterTransactionOperation_CrossFlow_Throws()
    {
        var state = new SessionOperationState();
        var flowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flowFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task holding = Task.Run(async () =>
        {
            object owner = state.EnterTransactionFlow();
            flowStarted.SetResult();
            await flowFinished.Task.ConfigureAwait(false);
            state.ExitTransactionFlow(owner);
        });
        await flowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Task<Exception?> probe;
            using (ExecutionContext.SuppressFlow())
            {
                probe = Task.Run<Exception?>(() =>
                {
                    try
                    {
                        _ = state.EnterTransactionOperation();
                        return (Exception?)null;
                    }
                    catch (Exception exception)
                    {
                        return exception;
                    }
                });
            }
            Exception? ex = await probe.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(ex).IsNotNull();
            await Assert.That(ex!.Message).Contains("current asynchronous flow");
        }
        finally
        {
            flowFinished.SetResult();
            await holding.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>尚未释放的活动操作使后一次 Enter 明确冲突。</summary>
    [Test]
    public async Task Enter_Twice_ThrowsActiveOperation()
    {
        var state = new SessionOperationState();
        using SessionOperationState.SessionOperationLease first = state.Enter();

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult<object?>(state.Enter()));

        await Assert.That(ex!.Message).Contains("already has an active database operation");
    }

    /// <summary>池归还的三道拦截：活动操作、并行读作用域、事务流各自给出可定位错误。</summary>
    [Test]
    public async Task Park_ActiveOperationParallelScopeAndTransactionFlow_Throw()
    {
        // 活动操作
        var withOperation = new SessionOperationState();
        SessionOperationState.SessionOperationLease lease = withOperation.Enter();
        await Assert.That(() => withOperation.Park()).Throws<InvalidOperationException>();
        await lease.DisposeAsync();

        // 并行读作用域
        var withScope = new SessionOperationState();
        withScope.EnterParallelReadScope();
        Exception? scopeEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult<object?>(withScope.Park()));
        await Assert.That(scopeEx!.Message).Contains("parallel-read scope");
        withScope.ExitParallelReadScope();

        // 事务流
        var withFlow = new SessionOperationState();
        object owner = withFlow.EnterTransactionFlow();
        try
        {
            Exception? flowEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Task.FromResult<object?>(withFlow.Park()));
            await Assert.That(flowEx!.Message).Contains("transaction flow");
        }
        finally
        {
            withFlow.ExitTransactionFlow(owner);
        }
    }

    /// <summary>释放慢路径：读租约未归还时 Dispose 等待，租约释放后 core 执行且释放完成。</summary>
    [Test]
    public async Task Dispose_SlowPath_WaitsForReadLease()
    {
        var state = new SessionOperationState();
        SessionOperationState.SessionOperationLease readLease = state.EnterReadOnly();
        int coreRuns = 0;
        ValueTask dispose = state.DisposeAsync(() =>
        {
            coreRuns++;
            return Task.CompletedTask;
        });

        await Task.Delay(20);
        await Assert.That(coreRuns).IsEqualTo(0);
        await Assert.That(dispose.IsCompleted).IsFalse();

        await readLease.DisposeAsync();
        await dispose.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(coreRuns).IsEqualTo(1);
    }

    /// <summary>快路径释放：无活动资源时立即执行 core；core 未完成期间第二次 Dispose 等同一任务。</summary>
    [Test]
    public async Task Dispose_FastPath_RunsCoreAndSignalsSecondCaller()
    {
        var state = new SessionOperationState();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int coreRuns = 0;
        ValueTask first = state.DisposeAsync(() =>
        {
            coreRuns++;
            return gate.Task;
        }, allowFastPath: true);
        await Assert.That(coreRuns).IsEqualTo(1);

        ValueTask second = state.DisposeAsync(() => Task.CompletedTask, allowFastPath: true);
        await Assert.That(second.IsCompleted).IsFalse();

        gate.SetResult();
        await first.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await second.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(coreRuns).IsEqualTo(1);
    }

    /// <summary>事务资源清理异常：无主异常时抛出；有主异常时挂到 Data 不覆盖主异常。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "资源所有权已移交 SessionOperationState（RegisterTransactionResource），由 DisposeTransactionResourcesAsync 释放")]
    public async Task DisposeTransactionResources_CleanupException_Aggregates()
    {
        // 第一段：无主异常 → 清理异常原样抛出（收口标记会滞留，故用独立 state）
        var state = new SessionOperationState();
        object owner = state.EnterTransactionFlow();
        try
        {
            state.RegisterTransactionResource(new ThrowingAsyncDisposable(new InvalidOperationException("cleanup boom")));
            Exception? direct = await Assert.ThrowsAsync<InvalidOperationException>(
                () => state.DisposeTransactionResourcesAsync(null).AsTask());
            await Assert.That(direct!.Message).Contains("cleanup boom");
        }
        finally
        {
            state.ExitTransactionFlow(owner);
        }

        // 第二段：有主异常 → 清理异常挂到 Data，不覆盖主异常
        var second = new SessionOperationState();
        object secondOwner = second.EnterTransactionFlow();
        try
        {
            var primary = new InvalidOperationException("primary boom");
            second.RegisterTransactionResource(new ThrowingAsyncDisposable(new InvalidOperationException("second boom")));
            await second.DisposeTransactionResourcesAsync(primary);
            bool hasCleanupData = primary.Data.Contains("PalORM.TransactionResourceCleanupException");
            await Assert.That(hasCleanupData).IsTrue();
        }
        finally
        {
            second.ExitTransactionFlow(secondOwner);
        }
    }

    /// <summary>事务资源登记的两个拒绝出口：跨流登记与收口中登记都响亮失败（ITM-829）。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "登记被拒时资源由测试自己丢弃；成功登记的资源由 SessionOperationState 释放")]
    public async Task RegisterTransactionResource_CrossFlowAndCompleting_Throw()
    {
        var state = new SessionOperationState();
        var flowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flowFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task holding = Task.Run(async () =>
        {
            object owner = state.EnterTransactionFlow();
            flowStarted.SetResult();
            await flowFinished.Task.ConfigureAwait(false);
            state.ExitTransactionFlow(owner);
        });
        await flowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task<Exception?> probe;
        using (ExecutionContext.SuppressFlow())
        {
            probe = Task.Run<Exception?>(() =>
            {
                try
                {
                    state.RegisterTransactionResource(new ThrowingAsyncDisposable(new InvalidOperationException("x")));
                    return (Exception?)null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            });
        }
        Exception? ex = await probe.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Message).Contains("another asynchronous flow");

        // 收口中登记：本流调用 DisposeTransactionResourcesAsync 后，再登记必须抛
        flowFinished.SetResult();
        await holding.WaitAsync(TimeSpan.FromSeconds(10));

        var completing = new SessionOperationState();
        object completingOwner = completing.EnterTransactionFlow();
        try
        {
            await completing.DisposeTransactionResourcesAsync(null);
            Exception? completingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            {
                completing.RegisterTransactionResource(new ThrowingAsyncDisposable(new InvalidOperationException("y")));
                return Task.FromResult<object?>(null);
            });
            await Assert.That(completingEx!.Message).Contains("completing");
        }
        finally
        {
            completing.ExitTransactionFlow(completingOwner);
        }
    }

    /// <summary>并行读作用域与事务互斥；嵌套深度上限 255。</summary>
    [Test]
    public async Task EnterParallelReadScope_TransactionConflict_AndDepthLimit()
    {
        var withFlow = new SessionOperationState();
        object owner = withFlow.EnterTransactionFlow();
        try
        {
            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            {
                withFlow.EnterParallelReadScope();
                return Task.FromResult<object?>(null);
            });
            await Assert.That(ex!.Message).Contains("parallel read scope");
        }
        finally
        {
            withFlow.ExitTransactionFlow(owner);
        }

        var deep = new SessionOperationState();
        for (int i = 0; i < 255; i++) deep.EnterParallelReadScope();
        await Assert.That(() => deep.EnterParallelReadScope()).Throws<InvalidOperationException>();
        for (int i = 0; i < 255; i++) deep.ExitParallelReadScope();
    }

    /// <summary>已释放状态下的 Park 返回 TornDown（池归还路径不再复活会话）。</summary>
    [Test]
    public async Task Park_AfterDispose_ReturnsTornDown()
    {
        var state = new SessionOperationState();
        await state.DisposeAsync(() => Task.CompletedTask, allowFastPath: true);

        await Assert.That(state.Park()).IsEqualTo(SessionOperationState.ParkResult.TornDown);
    }

    private sealed class ThrowingAsyncDisposable(Exception exception) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(exception);
    }
}
