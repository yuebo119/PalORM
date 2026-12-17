namespace PalORM;

/// <summary>事务执行结果分类（M2，7.8.0）——让调用点用类型区分业务回调失败与事务提交失败。
/// <para>与 <see cref="TransactionResult{T}"/> 配套，由
/// <see cref="DataSession{TProvider}.WithTransactionResult{T}"/> 返回。</para></summary>
public enum TransactionOutcome
{
    /// <summary>提交成功：<see cref="TransactionResult{T}.Value"/> 非空，
    /// <see cref="TransactionResult{T}.Error"/> 为 null。</summary>
    Committed,

    /// <summary>回调抛出（业务错误）：事务已回滚，<see cref="TransactionResult{T}.Value"/> 为 default，
    /// <see cref="TransactionResult{T}.Error"/> 为回调异常。库内无本回调的写入痕迹。</summary>
    CallbackFailed,

    /// <summary>提交阶段失败（超时或服务端拒绝）：回滚裁决成功或已终结（服务端已终止事务而跳过回滚）。
    /// <see cref="TransactionResult{T}.Value"/> 为 default，<see cref="TransactionResult{T}.Error"/>
    /// 为提交异常（超时形态保留 <c>Data["PalORM.InfrastructureTimeout"]</c> 标记）。
    /// <para><b>服务端事实</b>：事务未提交（回滚成功）或服务端已终止；数据不应存在。
    /// 调用方处置：可按业务需要重试整笔事务，或把 <see cref="TransactionResult{T}.Error"/>
    /// 视为基础设施失败上报。</para></summary>
    CommitFailed,

    /// <summary>提交失败后回滚也失败：服务端事务最终状态未知，需人工核对。
    /// <see cref="TransactionResult{T}.Value"/> 为 default；<see cref="TransactionResult{T}.Error"/>
    /// 是表示回滚失败的 <see cref="PalORMException"/>（原提交异常在
    /// <see cref="Exception.InnerException"/>，回滚异常本体在
    /// <c>Error.Data["PalORM.RollbackException"]</c>）。
    /// <para><b>与 <see cref="CommitFailed"/> 的区别</b>：<see cref="CommitFailed"/> 下事务已确认
    /// 未提交或服务端已终结；<see cref="RolledBack"/> 下客户端无法确认服务端事务是否已回滚，
    /// 调用方不得静默重试同一笔写入，应核对服务端状态。</para></summary>
    RolledBack,
}

/// <summary>事务执行结果（M2，7.8.0）：<see cref="Value"/> / <see cref="Outcome"/> / <see cref="Error"/>
/// 三元组。由 <see cref="DataSession{TProvider}.WithTransactionResult{T}"/> 返回。</summary>
/// <typeparam name="T">回调成功返回值类型。</typeparam>
/// <param name="Value">仅 <see cref="TransactionOutcome.Committed"/> 时为回调返回值；其余为 default。</param>
/// <param name="Outcome">结果分类。</param>
/// <param name="Error">仅 <see cref="TransactionOutcome.Committed"/> 时为 null；其余为对应异常。</param>
public readonly record struct TransactionResult<T>(T? Value, TransactionOutcome Outcome, Exception? Error);
