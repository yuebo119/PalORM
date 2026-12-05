using System.Data.Common;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PalORM;

/// <summary>命令级审计拦截器（S2c，2026-12-05）——记录<b>全部</b>执行路径的开始/结束/耗时/错误。
/// <para><b>与 <see cref="AuditInterceptor"/> 的分工</b>：本类实现 <see cref="ICommandInterceptor"/>，
/// 覆盖读、写、批量、存储过程、原始 SQL、聚合（经统一执行内核）；<see cref="AuditInterceptor"/>
/// 保留为查询级审计（builder 读/写等既有面），两者同时注册会产生两份事件——新项目只用本类。</para>
/// <para><b>脱敏边界（重要）</b>：命令级上下文不携带列掩码表（<c>[SensitiveData]</c> 列映射是查询
/// 构建期信息）。<c>logParameters</c> 为 false（默认）时不记录任何参数值；开启后
/// 参数按原值输出——含敏感列 SET 值。确需记录参数时优先用查询级
/// <see cref="AuditInterceptor"/>（其 <see cref="AuditInterceptor.GetLoggableValue"/> 走列掩码），
/// 或自行在应用层脱敏。</para>
/// <para><b>设计</b>：默认 Priority=200（与 <see cref="AuditInterceptor"/> 同），让业务拦截器先执行。
/// 无日志订阅者时（<c>IsEnabled=false</c>）每次事件仅一次布尔判断。</para></summary>
public sealed class AuditCommandInterceptor : ICommandInterceptor
{
    private readonly ILogger _logger;
    private readonly bool _logParameters;

    /// <summary>构造命令级审计拦截器。</summary>
    /// <param name="logger">日志接收方（必填）。审计事件以 LogLevel.Information 写入。</param>
    /// <param name="logParameters">是否记录参数值（默认 false）。开启后参数按原值输出，
    /// 命令级没有列掩码表——敏感参数场景请勿开启（见类型文档的脱敏边界）。</param>
    public AuditCommandInterceptor(ILogger logger, bool logParameters = false)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _logParameters = logParameters;
    }

    /// <summary>优先级 200——让用户业务拦截器（默认 Priority=100）先执行。</summary>
    public int Priority => 200;

    /// <summary>命令开始：记录种类、SQL 与事务/读路由状态（可选参数）。</summary>
    public void OnExecuting(in CommandContext context)
    {
        if (!_logger.IsEnabled(LogLevel.Information)) return;
        if (_logParameters)
            _logger.LogInformation(
                "PalORM Command [Executing]: kind={Kind} tx={InTransaction} readRoute={IsReadRoute} | {Sql} | Params: {Params}",
                context.Kind, context.InTransaction, context.IsReadRoute, context.Sql,
                FormatParameters(context.Parameters));
        else
            _logger.LogInformation(
                "PalORM Command [Executing]: kind={Kind} tx={InTransaction} readRoute={IsReadRoute} | {Sql}",
                context.Kind, context.InTransaction, context.IsReadRoute, context.Sql);
    }

    /// <summary>命令成功完成：记录耗时与行数（写=受影响行数，读=物化行数）。</summary>
    public void OnExecuted(in CommandContext context, in CommandResult result)
    {
        if (!_logger.IsEnabled(LogLevel.Information)) return;
        _logger.LogInformation(
            "PalORM Command [Executed]: kind={Kind} rows={Rows} in {ElapsedMs:F2}ms | {Sql}",
            context.Kind, result.Rows?.ToString() ?? "?",
            result.Elapsed.TotalMilliseconds, context.Sql);
    }

    /// <summary>命令失败：记录异常类型（参数脱敏口径同 <see cref="OnExecuting"/>——默认不记录
    /// 异常 Message，避免 PG DETAIL 之类返回的参数值进入日志）。</summary>
    public void OnFailed(in CommandContext context, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!_logger.IsEnabled(LogLevel.Error)) return;
        if (_logParameters)
            _logger.LogError(exception, "PalORM Command [Failed]: kind={Kind}: {Message} | {Sql}",
                context.Kind, exception.Message, context.Sql);
        else
            _logger.LogError("PalORM Command [Failed]: kind={Kind}: {ExceptionType} | {Sql}",
                context.Kind, exception.GetType().Name, context.Sql);
    }

    private static string FormatParameters(DbParameterCollection parameters)
    {
        if (parameters.Count == 0) return "(none)";
        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < parameters.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(parameters[i].ParameterName).Append('=').Append(parameters[i].Value);
        }
        sb.Append(']');
        return sb.ToString();
    }
}
