using System.Data.Common;

namespace PalORM;

/// <summary>查询拦截器接口——在查询执行前后注入自定义行为（<b>查询语义钩子</b>）。
/// <para><b>全路径命令审计请用 <see cref="ICommandInterceptor"/></b>（S2，2026-12-05）：
/// 它覆盖读、写、批量、存储过程、原始 SQL 与聚合；本接口保留既有覆盖面（下表）以兼容
/// 已实现者，两者同时注册会产生两份事件，不要叠加。</para>
/// <para><b>覆盖矩阵（ITM-513/547；R3/v5.6.0 扩展）</b>：</para>
/// <list type="bullet">
/// <item><b>覆盖</b>：实体 SELECT 执行管线（ToListAsync/First/Single 族）、QueryBuilder UPDATE
/// （ExecuteUpdateAsync，旧名 ExecuteNonQueryAsync）、<see cref="DataSession{TProvider}.ExecuteAsync"/>（原始 DDL/DML）与
/// 查询管道（QueryPipeline）。</item>
/// <item><b>不覆盖</b>：实体 Insert/Update/Delete/Save、Bulk 家族、StoredProc、
/// QueryMultiple 流式多结果集。</item>
/// </list>
/// <para><b>定位</b>：本接口不是全量 SQL 审计机制。写入审计、存储过程审计与多结果集审计请使用
/// 数据库层审计（如 PG log_statement / MySQL general_log）或 OpenTelemetry（WithTracing）。
/// 各方法的异常契约见下方。</para>
/// <para><b>7.2.0 起标 <c>[Obsolete]</c></b>（ADR-M v9 删除）：替代入口
/// <see cref="ICommandInterceptor"/> 已覆盖读、写、批量、存储过程、原始 SQL 与聚合；
/// 本接口仅保留既有覆盖面以兼容已实现者。**迁移动作**：实现类改实现
/// <see cref="ICommandInterceptor"/>，注册改 <c>DbOptions.CommandInterceptors</c> /
/// <c>DataSession.AddCommandInterceptor</c>；v9 删除本接口与 <see cref="AuditInterceptor"/>。</para></summary>
[Obsolete("IQueryInterceptor covers builder paths only; use ICommandInterceptor (full execution paths) "
    + "with DbOptions.CommandInterceptors / DataSession.AddCommandInterceptor. Removed in v9.")]
public interface IQueryInterceptor
{
    /// <summary>拦截器优先级——数值越小越先执行（默认 100）。</summary>
    int Priority => 100;

    /// <summary>查询执行前调用。<paramref name="context"/> 携带即将执行的 SQL 与参数，可用于日志/审计。
    /// <para><b>异常契约</b>：本方法抛出的异常会传播并使该查询失败（审计 ERR-010 文档化）。</para></summary>
    void OnBefore(QueryContext context);

    /// <summary>查询成功完成后调用。<paramref name="elapsed"/> 为执行耗时，<paramref name="rowCount"/> 为返回行数。
    /// <para><b>异常契约</b>：同 <see cref="OnBefore"/>——抛出的异常传播并使查询调用方失败。</para></summary>
    void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount);

    /// <summary>查询抛出异常时调用（此时不调用 OnAfter）。<paramref name="exception"/> 为原始执行异常，方法返回后照常向调用方抛出。
    /// <para><b>异常契约（与 OnBefore/OnAfter 不对称）</b>：本方法处于异常处理通路上，实现抛出的异常
    /// 会被<b>吞掉</b>——以保护原始执行异常不被覆盖、后续拦截器与资源清理不被阻断；吞掉的同时
    /// 计入 <see cref="PalORMMetrics.InterceptorOnErrorFailures"/> 诊断计数（审计 ERR-010）。
    /// 实现方应自行 try-catch 并记录自身失败，不要依赖本契约静默。</para></summary>
    void OnError(QueryContext context, Exception exception);
}

/// <summary>查询上下文——传递给拦截器的只读信息。</summary>
/// <param name="Sql">完整 SQL 文本。</param>
/// <param name="Parameters">参数快照（副本，P2-9/T30 订正）。
/// <para><b>与实际执行集合的区别</b>：builder 路径在校验/物化完成后按当前绑定物化一份
/// <see cref="DbParameter"/> 副本传入（<c>QueryBuilderShared.Materialize</c>）——修改副本
/// <b>不会</b>改变随后执行的 SQL 语义（原文档称"即将执行的实际参数的引用"与实现不符）。
/// 需要读取真实执行集合（零复制引用）请用命令级 <see cref="CommandContext.Parameters"/>。
/// <b>ITM-535 历史约束</b>：无论副本还是引用，拦截器都不应因写入而改变执行语义。</para></param>
/// <param name="SensitiveParameterMasks">ITM-763(r21)：参数名 → 脱敏掩码。[SensitiveData] 列经
/// <c>Set(member, value)</c> 写入的参数在此登记——记录参数值时以掩码替代真实值（可经
/// <see cref="AuditInterceptor.GetLoggableValue"/> 统一处理）。<b>边界</b>：<c>Where(FormattableString)</c>
/// 等用户手写 SQL 片段的洞值与列无映射关系，不在本表内（文档化为脱敏边界）；null = 无已知敏感参数。</param>
public readonly record struct QueryContext(
    string Sql,
    IReadOnlyList<DbParameter> Parameters,
    IReadOnlyDictionary<string, string>? SensitiveParameterMasks = null);

/// <summary>健康检查结果。</summary>
/// <param name="IsHealthy">DB 连接是否正常。</param>
/// <param name="Latency">SELECT 1 延迟。</param>
/// <param name="Error">错误信息（正常时为 null）。</param>
public readonly record struct HealthResult(bool IsHealthy, TimeSpan Latency, string? Error);

/// <summary>DryRun 预览结果——调试辅助，不执行数据库查询。</summary>
/// <param name="Sql">生成的 SQL 文本。</param>
/// <param name="Parameters">绑定参数列表。</param>
public readonly record struct DryRunResult(string Sql, IReadOnlyList<DbParameter> Parameters);
