using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PalORM;

/// <summary>PalORM 查询 Activity 与 Meter。标签仅包含有界的 Provider、操作和结果。</summary>
public static class PalORMMetrics
{
    /// <summary>ActivitySource 名称。</summary>
    public const string ActivitySourceName = "PalORM";

    /// <summary>Meter 名称。</summary>
    public const string MeterName = "PalORM";

    /// <summary>ITM-773(r21)：instrumentation version 与包版本对齐（OTel 语义约定建议
    /// instrumentation_scope.version = 库版本）——此前硬编码 "1.0.0" 与 5.5.1 漂移，
    /// 观测端按版本过滤/关联失配。由 D11 同口径守护（生成物侧为 GeneratedCodeMetadata）。
    /// ITM-861（r23）：v6.0 漏改残留已对齐；D11 校验面同步扩至本常量。</summary>
    internal const string InstrumentationVersion = PalORMVersionInfo.Version;

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, InstrumentationVersion);

    /// <summary>共享 Meter——供其他模块（如 <see cref="BoundedQueryCache"/>）注册指标。
    /// 通过 <c>PalORM</c> 名称统一导出到 OpenTelemetry。</summary>
    internal static Meter Meter { get; } = new(MeterName, InstrumentationVersion);

    private static readonly Counter<long> _queryCounter = Meter.CreateCounter<long>(
        "palorm.query.executions", description: "Number of database commands executed");
    private static readonly Histogram<double> _queryDuration = Meter.CreateHistogram<double>(
        "palorm.query.duration", "s", "Database command duration in seconds");

    private static long _interceptorOnErrorFailures;

    /// <summary>OnError 通知中拦截器自身抛异常的累计次数（审计 ERR-010 观测挂点）。
    /// OnError 处于异常处理通路，拦截器异常被吞以保护原始异常与资源清理（契约见
    /// <see cref="IQueryInterceptor.OnError"/>）——本计数让"吞"可观测：正常运行应恒为 0，
    /// 增长即审计拦截器自身有 bug。纯进程内计数，不依赖 WithMetrics 启用。</summary>
    internal static long InterceptorOnErrorFailures => Volatile.Read(ref _interceptorOnErrorFailures);

    internal static void RecordInterceptorOnErrorFailure()
        => Interlocked.Increment(ref _interceptorOnErrorFailures);

    private static readonly Counter<long> _compiledQueryPrepareFailures = Meter.CreateCounter<long>(
        "palorm.compiledquery.prepare.failures",
        description: "Number of compiled-query Prepare attempts that failed (plan enters a 30s retry window)");

    /// <summary>F08（2026-12-09，P1-06）：编译计划 Prepare 失败计数——Release 下的可观测信号
    /// （原实现只写 Debug.WriteLine，Release 静默）。增长即有计划处于退避重试窗口。</summary>
    internal static void RecordCompiledQueryPrepareFailure()
        => _compiledQueryPrepareFailures.Add(1);

    internal static Activity? StartActivity(string operation, string provider)
    {
        Activity? activity = ActivitySource.StartActivity("PalORM.Query", ActivityKind.Client);
        if (activity is null)
            return null;

        activity.SetTag("db.system.name", provider);
        activity.SetTag("db.operation.name", operation);
        return activity;
    }

    internal static void CompleteActivity(Activity? activity, string outcome)
    {
        if (activity is null)
            return;

        activity.SetTag("palorm.outcome", outcome);
        activity.SetStatus(outcome == "success" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        activity.Dispose();
    }

    internal static void Record(string operation, string provider, string outcome, TimeSpan duration,
        string? metricName = null)
    {
        // OPT-13（2026-12-03）：无任何 MeterListener 监听时短路跳过 TagList 构造与指标上报
        if (!_queryCounter.Enabled && !_queryDuration.Enabled)
            return;
        TagList tags = CreateTags(operation, provider, outcome, metricName);
        if (_queryCounter.Enabled)
            _queryCounter.Add(1, tags);
        if (_queryDuration.Enabled)
            _queryDuration.Record(duration.TotalSeconds, tags);
    }

    /// <summary>metrics tag 构造。R5（v6.0）：metricName 非空时追加 <c>palorm.query.name</c>
    /// 业务维度——null 不加（tag 集与历史行为逐位一致，时间序列基数不变）。</summary>
    private static TagList CreateTags(string operation, string provider, string outcome, string? metricName)
    {
        TagList tags = default;
        tags.Add("db.system.name", provider);
        tags.Add("db.operation.name", operation);
        tags.Add("palorm.outcome", outcome);
        if (metricName is not null)
            tags.Add("palorm.query.name", metricName);
        return tags;
    }
}

internal sealed class QueryObservation
{
    private readonly Activity? _activity;
    private readonly bool _metricsEnabled;
    private readonly string _operation;
    private readonly string _provider;
    private readonly string? _metricName;
    // A7（2026-10-01 全 API 逐项轮）：时间戳替代 Stopwatch 对象——每观测对象省 1 个
    // Stopwatch 堆分配；Elapsed 在 Complete 处经 GetElapsedTime 现算（与 Stop 后读
    // Elapsed 等价的单调差值，.NET 7+ API）。
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private int _completed;

    internal QueryObservation(bool tracingEnabled, bool metricsEnabled, string operation, string provider,
        string? metricName = null)
    {
        _activity = tracingEnabled ? PalORMMetrics.StartActivity(operation, provider) : null;
        _metricsEnabled = metricsEnabled;
        _operation = operation;
        _provider = provider;
        _metricName = metricName;
    }

    internal void Complete(string outcome)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        PalORMMetrics.CompleteActivity(_activity, outcome);
        if (_metricsEnabled)
            PalORMMetrics.Record(_operation, _provider, outcome, Stopwatch.GetElapsedTime(_startTimestamp), _metricName);
    }
}
