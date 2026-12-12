#pragma warning disable CS0618 // IQueryInterceptor 自 7.2.0 标 Obsolete（v9 删除）；模板保留既有覆盖面
namespace PalORM;

/// <summary>S01（2026-12-10，两段式）：执行入口的统一编排模板——把七份骨架里重复的
/// 「操作租约 + 拦截器三段式 + 观测收尾 + 失败判死/读连接失效上报」收敛为一份实现。
/// <para><b>为什么是两段式</b>：策略点（列表物化/流式回调/单行/多结果集/写/聚合/分页）
/// 的返回值形状与成功附加动作差异过大，强行统一会让模板参数膨胀且每入口多一层委托间接。
/// 首段只统一编排，策略点保留在各入口（方案 §1.9 的可回退形态）。</para>
/// <para><b>零分配</b>：策略点经 <see cref="IEntryCore{TState,TResult}"/> 的 static abstract
/// 方法传入（C# 11 泛型静态分派，JIT 按 TCore 特化，无委托分配）；状态为 struct 按值传递；
/// 失败钩子由既有字段（session 引用、已缓存的 readConnInvalidator 委托、ResilienceContext
/// 值类型）构成，模板内不 new。S01 的约束「策略点用泛型静态方法」的落地形态。</para>
/// <para><b>契约对齐</b>（与既有七份骨架逐位同语义）：
/// ① 租约：<c>EnterReadOnly(operationOwner)</c> 在 OnBefore 之前取得、finally 释放；
/// ② OnBefore 在 core 之前一次；OnAfter 仅在成功路径；OnError 仅在失败路径一次；
/// ③ 观测收尾在 finally（outcome: success/cancelled/error）；
/// ④ 失败时先 MarkConnectionPoisoned（内部按 IsConnectionFailure 过滤），再按瞬时性失效
/// 读连接，再通知 OnError；
/// ⑤ 成功附加动作（如缓存写入）留在各入口、模板返回之后（原语义：OnAfter 之后的缓存写入
/// 异常不触发 OnError 与判死，与移到模板之后逐位等价）。</para></summary>
internal static class ExecutionTemplate
{
    /// <summary>超时归一窗口（S01 第五批）。写路径的 catch 在 OnError 之后无条件调
    /// <see cref="CommandTimeoutNormalizer.NormalizeOnce"/>（含 D4 解包，与 timeoutSeconds 无关），
    /// 因此不能用 TimeoutSeconds==0 表达"不启用"——必须显式 Enabled，读入口传 default 保持原行为。</summary>
    internal readonly record struct TimeoutWindow(bool Enabled, long StartTimestamp, int TimeoutSeconds)
    {
        internal TimeoutException? TryNormalize(Exception exception)
            => Enabled ? CommandTimeoutNormalizer.NormalizeOnce(exception, StartTimestamp, TimeoutSeconds) : null;
    }

    /// <summary>失败路径钩子——数据与既有委托字段，无每调用分配。</summary>
    internal readonly record struct FailureHooks(
        IQuerySessionResilience? Session,
        Func<ValueTask>? InvalidateReadConnection,
        QueryBuilderExtensions.ResilienceContext Resilience,
        TimeoutWindow Timeout = default)
    {
        internal void MarkPoisoned(Exception exception) => Session?.MarkConnectionPoisoned(exception);

        internal bool IsTransient(Exception exception) => Resilience.IsTransientException(exception);
    }

    /// <summary>执行入口的统一编排。语义见类文档的五条契约。
    /// <para><b>租约由入口取得并移交本方法释放</b>（S01 第五批修正）：Enter 族的 AsyncLocal 写
    /// 必须在 async 方法体内（EC 包含绊线，G2 根因），而模板是 async、返回类型又要求零分配，
    /// 无法把"取租约"做成静态抽象（async 方法不能返回 disposable struct）。因此入口在自身
    /// async 方法体内取租约、把值传进来，模板在 try 内 using 释放——释放时机与原骨架一致
    /// （异常展开先释放、再进 catch 调 OnError）。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S107:MethodsAndPropertiesShouldNotBeTooComplex",
        Justification = "编排模板的 8 个参数是编排输入（租约/策略状态/拦截器/观测/失败钩子/取消），"
            + "参数打包 struct 只会把同一组值换一个载体并增加一层间接；模板本身是单一调用点集合。")]
    internal static async ValueTask<TResult> ExecuteEntryAsync<TCore, TState, TResult>(
        SessionOperationState.SessionOperationLease operationLease,
        TState state,
        List<IQueryInterceptor> interceptors,
        QueryContext context,
        QueryObservation? localObservation,
        long? swStart,
        FailureHooks failureHooks,
        CancellationToken ct)
        where TCore : IEntryCore<TState, TResult>
    {
        string outcome = "error";
        try
        {
            using SessionOperationState.SessionOperationLease lease = operationLease;
            // H16（2026-12-03）：OnBefore 移出单次重试核，保证 1 次 OnBefore 严格配对
            // 1 次 OnAfter 或 OnError
            QueryBuilderExtensions.NotifyInterceptorsOnBefore(interceptors, context);
            TResult result = await TCore.ExecuteAsync(state, ct).ConfigureAwait(false);
            // H16（2026-12-03）：后置检查（ForEach 的回调异常 holder）——core 以正常返回绕过
            // 弹性重试（避免重放已交付行），模板在此按原栈重抛，进入下方 catch 走 OnError 与
            // outcome=error（与迁移前"成功路径前置检查 + captured.Throw()"逐位等价）。
            if (TCore.PostCheck(state, result) is { } postFailure)
                postFailure.Throw();
            outcome = "success";
            try
            {
                QueryBuilderExtensions.NotifyInterceptorsOnAfter(
                    interceptors, context, swStart, TCore.RowCount(result));
            }
            catch (Exception afterException) when (afterException is not OutOfMemoryException)
            {
                // Q10（2026-12-12 全量重读审计缺陷 Q11）：后置拦截器失败单独归类——core 已产出
                // 结果（数据已返回），但观测不得记成功。原实现 outcome 已置 success，异常被
                // catch-when 过滤器放过（不匹配 outcome != "success"），观测误记 success 且
                // OnError 不触发；现在记 "interceptor_after_error" 并原样传播。
                outcome = "interceptor_after_error";
                throw;
            }
            return result;
        }
        catch (Exception exception)
            when (outcome is not ("success" or "interceptor_after_error"))
        {
            if (exception is OperationCanceledException && ct.IsCancellationRequested)
                outcome = "cancelled";
            failureHooks.MarkPoisoned(exception);
            if (failureHooks.InvalidateReadConnection is not null
                && failureHooks.IsTransient(exception))
            {
                await failureHooks.InvalidateReadConnection().ConfigureAwait(false);
            }
            QueryBuilderExtensions.NotifyInterceptorsOnError(interceptors, context, exception);
            // S01 第五批：超时归一是模板职责（方案 §11.1 的六项编排之一）——写路径原实现
            // 在 OnError 之后无条件归一（含 D4 解包），此处逐位承接；读入口 Enabled=false。
            if (failureHooks.Timeout.TryNormalize(exception) is { } mappedTimeout)
                throw mappedTimeout;
            throw;
        }
        finally
        {
            localObservation?.Complete(outcome);
        }
    }
}

/// <summary>S01：单个执行入口的策略点（static abstract 泛型静态分派，JIT 特化零分配）。
/// 实现类型为各入口的私有 struct——新增入口只需实现本接口并调用
/// <see cref="ExecutionTemplate.ExecuteEntryAsync{TCore,TState,TResult}"/>。</summary>
internal interface IEntryCore<TState, TResult>
{
    /// <summary>执行体（含各入口的弹性编排与超时归一；租约/拦截器/观测由模板负责）。</summary>
    static abstract ValueTask<TResult> ExecuteAsync(TState state, CancellationToken ct);

    /// <summary>OnAfter 的行数参数（列表=Count、流式=行数、标量=0）。</summary>
    static abstract int RowCount(TResult result);

    /// <summary>core 正常返回后的异常后置检查（ForEach 的回调异常 holder；其余入口返回 null）。
    /// 非 null 时模板按原栈重抛并走失败路径（OnError + 观测 error）。</summary>
    static abstract System.Runtime.ExceptionServices.ExceptionDispatchInfo? PostCheck(TState state, TResult result);
}
