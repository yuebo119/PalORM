using System.Data.Common;
using System.Diagnostics;

namespace PalORM;

/// <summary>数据库命令种类——<see cref="ICommandInterceptor"/> 事件的分类维度。
/// <para>按语句形态而非入口 API 区分：<c>UpdateAsync</c> 与 <c>BulkUpdateAsync</c> 分别报
/// <see cref="Update"/> 与 <see cref="BulkUpdate"/>；DDL、会话 setup、健康检查等框架内部命令
/// 报 <see cref="Ddl"/> / <see cref="Setup"/> / <see cref="HealthCheck"/>，默认不进用户拦截器
/// （见 <see cref="DbOptions.InterceptInternalCommands"/>）。</para></summary>
public enum CommandKind
{
    /// <summary>实体的 SELECT（GetAsync/GetAllAsync/基础查询）。</summary>
    Select,

    /// <summary>单行 INSERT。</summary>
    Insert,

    /// <summary>单行 UPDATE（含 UpdateColumns/Save）。</summary>
    Update,

    /// <summary>单行 DELETE（含软删与硬删）。</summary>
    Delete,

    /// <summary>单行 UPSERT / MERGE。</summary>
    Upsert,

    /// <summary>聚合查询（COUNT/SUM/MAX/MIN/AVG）。</summary>
    Aggregate,

    /// <summary>批量插入。</summary>
    BulkInsert,

    /// <summary>批量更新。</summary>
    BulkUpdate,

    /// <summary>批量删除。</summary>
    BulkDelete,

    /// <summary>批量 UPSERT / MERGE。</summary>
    BulkMerge,

    /// <summary>DDL（迁移建表/索引）。默认不触发用户拦截器。</summary>
    Ddl,

    /// <summary>会话 setup SQL（SessionSetupSql/ReadSessionSetupSql/PRAGMA 初始化）。默认不触发用户拦截器。</summary>
    Setup,

    /// <summary>存储过程调用。</summary>
    StoredProcedure,

    /// <summary>健康检查探针。默认不触发用户拦截器。</summary>
    HealthCheck,

    /// <summary>原始 SQL 或形态未知的用户语句批（<c>ExecuteAsync</c>/<c>SessionBatch</c>）——
    /// 框架不解析语句形态，不猜测 DML 种类，统一报此值。</summary>
    Raw,
}

/// <summary>命令上下文——传给 <see cref="ICommandInterceptor"/> 的只读信息。
/// <para><b>生命周期</b>：只在下一次 await 边界前有效；拦截器不得跨调用持有本值或其中的参数对象。</para>
/// <para><b>参数</b>：<see cref="Parameters"/> 是即将执行的实际参数集合引用，拦截器<b>不得</b>修改
/// <see cref="DbParameter.Value"/>——修改会直接改变随后执行的 SQL 语义。仅可读取用于日志/审计。
/// 类型为 <see cref="DbParameterCollection"/>（驱动原生集合，零复制）；<c>foreach</c> 请按
/// <see cref="DbParameter"/> 遍历。</para>
/// <para><b>脱敏</b>：<see cref="SensitiveParameterMasks"/> 携带构建期已知的列掩码
/// （<c>[SensitiveData]</c> 列经 <c>Set(member, value)</c> 写入的参数），审计实现应经
/// <see cref="AuditInterceptor.GetLoggableValue"/> 统一替换后再记录。</para></summary>
public readonly struct CommandContext
{
    /// <summary>完整 SQL 文本（DbBatch 场景为当前批内命令的文本）。</summary>
    public string Sql { get; init; }

    /// <summary>执行参数集合（驱动原生集合引用，非防御性副本）。</summary>
    public DbParameterCollection Parameters { get; init; }

    /// <summary>命令种类。</summary>
    public CommandKind Kind { get; init; }

    /// <summary>SQL 方言。</summary>
    public SqlDialect Dialect { get; init; }

    /// <summary>命令是否在事务内执行。</summary>
    public bool InTransaction { get; init; }

    /// <summary>是否走读路由连接（<c>ForRead</c> 且配置了副本连接串）。</summary>
    public bool IsReadRoute { get; init; }

    /// <summary>参数名 → 脱敏掩码（P1-2，2026-12-06）：构建期已知的 <c>[SensitiveData]</c> 列
    /// 掩码表——builder 写路径（<c>Set(member, value)</c>）与批量写登记，其余入口为 null。
    /// 记录参数值时以掩码替代真实值（<see cref="AuditInterceptor.GetLoggableValue"/> 是统一实现）。
    /// <b>边界</b>：手写 SQL 片段的洞值与列无映射关系，不在本表内。</summary>
    public IReadOnlyDictionary<string, string>? SensitiveParameterMasks { get; init; }

    /// <summary>框架内部命令（Ddl/Setup/HealthCheck）——<see cref="DbOptions.InterceptInternalCommands"/>
    /// 为 false 时跳过用户命令拦截器。</summary>
    internal bool IsInternal { get; init; }

    /// <summary>builder 的 <c>WithTracing</c> 开关（内核与会话开关合并后统一发射观测）。</summary>
    internal bool Tracing { get; init; }

    /// <summary>builder 的 <c>WithMetrics</c> 开关（同上）。</summary>
    internal bool Metrics { get; init; }

    /// <summary>builder 的业务名——作为 <c>palorm.query.name</c> 附加到指标与 Activity。</summary>
    internal string? MetricName { get; init; }

    /// <summary>观测操作名覆盖（聚合/分页 COUNT 等入口的既有名称）——null 时按 <see cref="Kind"/> 推导。</summary>
    internal string? Operation { get; init; }
}

/// <summary>命令执行结果——传给 <see cref="ICommandInterceptor.OnExecuted"/>。</summary>
public readonly struct CommandResult
{
    /// <summary>执行耗时（从命令开始执行到完成；读命令为到物化完成）。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>写命令为受影响行数；读命令为物化行数。无法确定时为 null。</summary>
    public int? Rows { get; init; }
}

/// <summary>命令级拦截器——覆盖<b>全部</b>执行路径（读、写、批量、存储过程、原始 SQL、聚合）。
/// <para><b>与 <see cref="IQueryInterceptor"/> 的分工</b>：本接口是命令审计入口（每进入一次数据
/// 访问即一次事件，携带命令种类与受影响/物化行数）；<see cref="IQueryInterceptor"/> 是查询语义钩子
/// （builder 读/写终结符等既有覆盖面）。新项目做审计/脱敏/多租户强制校验请用本接口
/// （<see cref="DbOptions.CommandInterceptors"/> 或 <see cref="DataSession{TProvider}.AddCommandInterceptor"/>）；
/// 两者同时注册会产生两份事件，不要叠加。</para>
/// <para><b>批量语义</b>：按数据库命令计数，不逐行——<c>BulkInsertAsync</c> 分 N 批即 N 个事件，
/// <see cref="CommandResult.Rows"/> 为该批受影响行数。</para>
/// <para><b>异常契约</b>：<see cref="OnExecuting"/> 抛出的异常传播并使该命令失败；
/// <see cref="OnExecuted"/> 抛出的异常同样传播（命令已执行，调用方会收到失败）；
/// <see cref="OnFailed"/> 处于异常处理通路，其自身异常被吞并计入
/// <see cref="PalORMMetrics.InterceptorOnErrorFailures"/>（与 <see cref="IQueryInterceptor.OnError"/> 同口径）。</para>
/// <para><b>默认不覆盖</b>：迁移 DDL、会话 setup SQL、健康检查探针（它们不携带用户数据；
/// 需要时打开 <see cref="DbOptions.InterceptInternalCommands"/>）。</para></summary>
public interface ICommandInterceptor
{
    /// <summary>优先级——数值越小越先执行（默认 100）。</summary>
    int Priority => 100;

    /// <summary>命令执行前调用（归一之后的最终 SQL 与参数）。</summary>
    void OnExecuting(in CommandContext context);

    /// <summary>命令成功完成后调用（写命令为执行完成；读命令为物化完成）。</summary>
    void OnExecuted(in CommandContext context, in CommandResult result);

    /// <summary>命令失败时调用（此时不调用 <see cref="OnExecuted"/>）。实现抛出的异常被吞掉。</summary>
    void OnFailed(in CommandContext context, Exception exception);
}

/// <summary>Internal contract: not a public API. 命令完成句柄——读路径在物化完成后调
/// <see cref="Complete"/> 回填行数；异常路径调 <see cref="Fail"/>。写路径由内核直接完成。
/// <b>只能调用一次</b>（重复调用会重复通知）。default 实例（未配置拦截器与观测）为全空操作。</summary>
internal readonly struct CommandCompletion
{
    private readonly List<ICommandInterceptor>? _interceptors;
    private readonly CommandContext _context;
    private readonly QueryObservation? _observation;
    private readonly long _startTimestamp;

    internal CommandCompletion(
        List<ICommandInterceptor>? interceptors, in CommandContext context,
        QueryObservation? observation, long startTimestamp)
    {
        _interceptors = interceptors;
        _context = context;
        _observation = observation;
        _startTimestamp = startTimestamp;
    }

    internal void Complete(int? rows)
    {
        // F04（2026-12-09，P1-02）：观测收尾先行——OnExecuted 抛异常时 Activity/指标不得悬挂
        //（命令已成功，收尾为 success 是事实）。OnExecuted 的异常按契约继续传播给调用方，
        //但不触发 OnFailed、不把已成功命令误判为失败。
        _observation?.Complete("success");
        if (_interceptors is { Count: > 0 } interceptors)
        {
            var result = new CommandResult
            {
                Elapsed = Stopwatch.GetElapsedTime(_startTimestamp),
                Rows = rows,
            };
            for (int i = 0; i < interceptors.Count; i++)
                interceptors[i].OnExecuted(in _context, in result);
        }
    }

    internal void Fail(Exception exception, bool cancelled = false)
    {
        if (_interceptors is { Count: > 0 } interceptors)
        {
            for (int i = 0; i < interceptors.Count; i++)
            {
                try { interceptors[i].OnFailed(in _context, exception); }
                catch { PalORMMetrics.RecordInterceptorOnErrorFailure(); }
            }
        }
        // P1-6：取消归类沿用 builder 既有口径——用户取消（ct 已置位）记 cancelled，
        // 其余失败记 error（原内核一律记 error，WithMetrics 的取消维度在归内核后丢失）。
        _observation?.Complete(cancelled ? "cancelled" : "error");
    }
}

/// <summary>Internal contract: not a public API. 读内核返回：reader + 物化完成回填句柄。</summary>
internal readonly struct CommandReader
{
    internal DbDataReader Reader { get; init; }
    internal CommandCompletion Completion { get; init; }
    /// <summary>F08（2026-12-25）：读内核本次尝试的超时计时起点（0 = 未启用 D7 耗时判定），
    /// 供物化阶段 catch 与内核使用同一窗口归一。</summary>
    internal long TimeoutStartTimestamp { get; init; }
    /// <summary>F08：本次尝试的有效超时秒数（取自命令 CommandTimeout / 批 Timeout，与驱动
    /// 实际门槛同源；物化阶段归一沿用它，不能用会话默认值覆盖 builder 的覆盖值）。</summary>
    internal int TimeoutSeconds { get; init; }
}
