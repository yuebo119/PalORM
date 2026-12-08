#pragma warning disable CS0618 // 复用 AuditInterceptor.GetLoggableValue 的脱敏策略（v9 随旧拦截器删除时一并迁移）
using System.Data.Common;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PalORM;

/// <summary>命令级审计拦截器（S2c，2026-12-05）——记录<b>全部</b>执行路径的开始/结束/耗时/错误。
/// <para><b>与 <see cref="AuditInterceptor"/> 的分工</b>：本类实现 <see cref="ICommandInterceptor"/>，
/// 覆盖读、写、批量、存储过程、原始 SQL、聚合（经统一执行内核）；<see cref="AuditInterceptor"/>
/// 保留为查询级审计（builder 读/写等既有面），两者同时注册会产生两份事件——新项目只用本类。</para>
/// <para><b>脱敏</b>（P1-2，2026-12-06）：命令上下文携带 <see cref="CommandContext.SensitiveParameterMasks"/>
/// （builder 写路径 <c>Set(member, value)</c> 的 <c>[SensitiveData]</c> 列掩码，批量写经同一通道传递）；
/// <c>logParameters: true</c> 时命中掩码的参数以掩码替代原值，复用
/// <see cref="AuditInterceptor.GetLoggableValue"/> 的既有策略。手写 SQL 片段的洞值与列无映射关系，
/// 不在掩码表内——这类值由调用方自行负责。</para>
/// <para><b>设计</b>：默认 Priority=200（与 <see cref="AuditInterceptor"/> 同），让业务拦截器先执行。
/// 无日志订阅者时（<c>IsEnabled=false</c>）每次事件仅一次布尔判断。</para></summary>
public sealed class AuditCommandInterceptor : ICommandInterceptor
{
    private readonly ILogger _logger;
    private readonly bool _logParameters;

    /// <summary>构造命令级审计拦截器。</summary>
    /// <param name="logger">日志接收方（必填）。审计事件以 LogLevel.Information 写入。</param>
    /// <param name="logParameters">是否记录参数值（默认 false）。开启后命中
    /// <see cref="CommandContext.SensitiveParameterMasks"/> 的参数以掩码输出，未登记的照常输出。</param>
    public AuditCommandInterceptor(ILogger logger, bool logParameters = false)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _logParameters = logParameters;
    }

    /// <summary>优先级 200——让用户业务拦截器（默认 Priority=100）先执行。</summary>
    public int Priority => 200;

    /// <summary>命令开始：记录种类、SQL 与事务/读路由状态（可选参数，命中掩码时脱敏）。</summary>
    public void OnExecuting(in CommandContext context)
    {
        if (!_logger.IsEnabled(LogLevel.Information)) return;
        if (_logParameters)
            _logger.LogInformation(
                "PalORM Command [Executing]: kind={Kind} tx={InTransaction} readRoute={IsReadRoute} | {Sql} | Params: {Params}",
                context.Kind, context.InTransaction, context.IsReadRoute, context.Sql,
                FormatParameters(context.Parameters, context.SensitiveParameterMasks));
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

    private static string FormatParameters(
        DbParameterCollection parameters,
        IReadOnlyDictionary<string, string>? sensitiveMasks)
    {
        if (parameters.Count == 0) return "(none)";
        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < parameters.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(parameters[i].ParameterName).Append('=')
                .Append(AuditInterceptor.GetLoggableValue(parameters[i], sensitiveMasks));
        }
        sb.Append(']');
        return sb.ToString();
    }
}
