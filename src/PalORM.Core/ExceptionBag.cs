namespace PalORM;

/// <summary>Internal contract: not a public API. 异常保留的统一助手（S06，2026-12-10）——
/// 「首异常为主、后续清理异常挂 <see cref="Exception.Data"/>」的唯一实现点。
/// <para><b>为什么需要单点</b>：清理路径（Dispose/回滚/连接归还）在异常处理通路上执行，
/// 其自身异常不得替换原始失败原因。此前四处各自实现（DataSession.RecordCleanupException、
/// SessionOperationState.AttachCleanupException、GridReader.DisposeStepAsync、SessionBatch 的
/// finally 释放），前两处是"首异常 + 后缀去重"，后两处是"覆盖"——同族两套语义。</para>
/// <para><b>契约</b>：主异常为 null 时清理异常成为主异常（调用方抛它）；否则挂 Data
///（首次精确键、后续 <c>{key}{n}</c>，不覆盖既有键）。</para></summary>
internal static class ExceptionBag
{
    /// <summary>把清理异常并入主异常（或提升为主异常）。返回合并后的主异常。
    /// <para>键名规则：首次用 <paramref name="dataKey"/> 精确键（兼容既有诊断键断言，如
    /// <c>PalORM.CommandCleanupException</c>），后续用 <c>{dataKey}{n}</c>（n 从 1 起）——
    /// 多次清理异常各自可追溯、互不覆盖。</para></summary>
    internal static Exception Attach(
        Exception? primary, Exception cleanup, string dataKey = "PalORM.CleanupException")
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (primary is null || ReferenceEquals(primary, cleanup))
            return primary ?? cleanup;
        if (!primary.Data.Contains(dataKey))
        {
            primary.Data[dataKey] = cleanup;
            return primary;
        }
        int suffix = 1;
        while (primary.Data.Contains($"{dataKey}{suffix}"))
            suffix++;
        primary.Data[$"{dataKey}{suffix}"] = cleanup;
        return primary;
    }
}
