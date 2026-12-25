#pragma warning disable CS0618 // IQueryInterceptor/DbOptions.Interceptors 自 7.2.0 标 Obsolete（v9 删除）；框架内部保留既有覆盖面
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace PalORM;

/// <summary>builder → 内核的执行选项（P1-2/P1-6，2026-12-06）：查询构建期已知、
/// 执行期内核需要的横切信息——敏感列掩码与逐查询观测开关。全部可选（default = 无掩码、
/// 不额外开观测），非 builder 入口保持原行为。</summary>
internal readonly record struct QueryExecutionOptions
{
    /// <summary><c>[SensitiveData]</c> 列掩码（见 <see cref="CommandContext.SensitiveParameterMasks"/>）。</summary>
    internal IReadOnlyDictionary<string, string>? SensitiveMasks { get; init; }

    /// <summary>builder 的 <c>WithTracing</c>。</summary>
    internal bool Tracing { get; init; }

    /// <summary>builder 的 <c>WithMetrics</c>。</summary>
    internal bool Metrics { get; init; }

    /// <summary>builder 的业务名（<c>palorm.query.name</c>）。</summary>
    internal string? MetricName { get; init; }

    /// <summary>观测操作名覆盖（P1-6）：聚合/分页等入口的 operation 名（count/avg/sum…）与
    /// <see cref="CommandKind"/> 分类是两个轴——Kind 报入口语义，观测名保持既有取值不变
    /// （T21 要求 PerfHub 指标项名不变）。null = 用内核按 Kind 推导的名字。</summary>
    internal string? Operation { get; init; }

    /// <summary>本次执行实际走了读路由连接（T30，2026-12-06）：由执行内核在拿到连接后按
    /// 「连接不是主连接」判定并回填——<see cref="CommandContext.IsReadRoute"/> 的真实生产者。</summary>
    internal bool IsReadRoute { get; init; }
}

/// <summary>S3b：QueryBuilder 与具体会话之间的最小弹性契约（QueryBuilder 是顶层泛型类型，
/// 不能直接命名 DataSession&lt;TProvider&gt;；会话实现此接口后 builder 只持一个引用）。</summary>
internal interface IQuerySessionResilience
{
    ResilienceExecutor GetResilienceExecutor();
    bool SessionResilienceConfigured { get; }
    bool SessionDirectFirstAllowed { get; }
    int ResilienceGeneration { get; }

    /// <summary>Q4（2026-12-15）：会话当前租期代际——池化会话每次租出递增，builder 捕获该值
    /// 用于流水线入队时判定「是否属于当前租期」（同对象引用跨租期不算同一会话）。</summary>
    long SessionRentEpoch { get; }

    /// <summary>P0-2（2026-12-14）：会话当前过滤开关——终结符前置检查用它比对 builder 创建时的
    /// 快照（<c>_sessionIgnoreFilters</c>），漂移即显式失败，避免静默带回软删/跨租户行。</summary>
    bool SessionIgnoreFilters { get; }

    /// <summary>原始 SQL 入口的连接态标脏：同时设置会话级脏标记与 Provider 钩子。
    /// <para>PG/MySQL 的 <see cref="IDbProvider.MarkConnectionStateUnknown"/> 默认是空操作，
    /// 只有会话级标记才能让池化租出路径执行 <c>RESET ALL</c>/<c>COM_RESET_CONNECTION</c>。</para></summary>
    void MarkRawSqlStateUnknown(DbConnection connection);

    /// <summary>连接判死置位（LINQ 栈的失败路径）：命中 <see cref="IDbProvider.IsConnectionFailure"/>
    /// 才置位，其余异常无副作用（过滤在实现内）。
    /// <para><b>为什么需要</b>：LINQ 栈用裸连接建命令（不经会话的 <c>CreateCommand</c>），
    /// 不置位则判死标记恒为 0，重建永不触发——外部 kill 连接后同一会话持续失败。
    /// 与直查栈/批量/裸连接族的既有实现同一入口。</para></summary>
    void MarkConnectionPoisoned(Exception exception);

    /// <summary>执行前按方言归一已绑定参数（C4，2026-12-03：封堵复用命令绕过 CreateParameter 归一）。</summary>
    void NormalizeCommandParameters(DbCommand command);

    /// <summary>取执行用主连接：已判死则<b>先重建再返回会话当前的连接</b>。
    /// <para><b>为什么不能直接用 builder 快照</b>：<see cref="QueryBuilder{T}"/> 在
    /// <c>From&lt;T&gt;()</c> 时缓存连接快照，判死重建会整体替换会话的 <c>_conn</c>——
    /// 快照因此指向已释放连接。本成员返回会话现值，是「单条命令失败一次、下一次操作自愈」
    /// 语义在 LINQ 栈的落点，与直查栈经 <c>CreateCommand</c> 重建同口径。</para></summary>
    DbConnection GetPrimaryConnectionForExecution();
    /// <summary>C7（2026-12-03）：异步带超时判死重建并取会话当前主连接。</summary>
    ValueTask<DbConnection> GetPrimaryConnectionForExecutionAsync(CancellationToken ct);

    /// <summary>命令级拦截（S2b，2026-12-05）：builder 路径把命令交给会话内核——参数归一、
    /// 命令拦截、判死、观测在核心里一次性完成（不再于 builder 侧各自补）。
    /// <para>P1-2/P1-6（2026-12-06）：<paramref name="options"/> 携带构建期掩码与逐查询观测开关，
    /// 由内核合并后统一交给拦截器与观测（同一命令只产生一份样本）。</para></summary>
    ValueTask<int> ExecuteRowsCommandAsync(DbCommand command, CommandKind kind, CancellationToken ct,
        QueryExecutionOptions options = default);

    /// <summary>命令级拦截（读路径）：返回 reader 与物化完成回填句柄。</summary>
    ValueTask<CommandReader> ExecuteReaderCommandAsync(DbCommand command, CommandKind kind, CancellationToken ct,
        QueryExecutionOptions options = default);

    /// <summary>命令级拦截（读路径，Q01a）：打开 reader、物化、成功回填行数或失败收尾
    /// （OnFailed + 判死）在同一内核方法内完成——读入口不再各自手写 Completion 的这一对调用
    /// （此前物化阶段异常既不触发 OnFailed 也不判死，见缺陷 Q1 / L4）。</summary>
    ValueTask<TResult> ExecuteReaderMaterializeCommandAsync<TMaterializer, TState, TResult>(
        DbCommand command, CommandKind kind, TState state, CancellationToken ct,
        QueryExecutionOptions options = default)
        where TMaterializer : IReaderMaterializer<TState, TResult>;

    /// <summary>命令级拦截（标量路径）。</summary>
    ValueTask<object?> ExecuteScalarCommandAsync(DbCommand command, CommandKind kind, CancellationToken ct,
        QueryExecutionOptions options = default);

    /// <summary>命令级拦截（批写路径）。</summary>
    ValueTask<int> ExecuteBatchRowsCommandAsync(DbBatch batch, CommandKind kind, CancellationToken ct,
        QueryExecutionOptions options = default);

    /// <summary>命令级拦截（批读路径）。</summary>
    ValueTask<CommandReader> ExecuteBatchReaderCommandAsync(DbBatch batch, CommandKind kind, CancellationToken ct,
        QueryExecutionOptions options = default);

    /// <summary>命令级拦截（批读路径，Q06）：批 reader、物化、成功回填行数或失败收尾
    /// （OnFailed + 判死）在同一内核方法内完成——多结果集编排由物化策略承担。</summary>
    ValueTask<TResult> ExecuteBatchReaderMaterializeCommandAsync<TMaterializer, TState, TResult>(
        DbBatch batch, CommandKind kind, TState state, CancellationToken ct,
        QueryExecutionOptions options = default)
        where TMaterializer : IReaderMaterializer<TState, TResult>;
}

/// <summary>类型安全链式查询构建器——struct（值类型）。
/// <para><b>为什么是 struct</b>: class 方案每次 From&lt;T&gt;() 都会分配堆内存，高 QPS 下增加 GC 压力。</para>
/// <para><b>为什么执行方法在扩展类</b>: struct 的 async 实例方法会装箱，静态扩展方法可避免该分配。</para>
/// <para><b>可变 struct 语义（P1-4，2026-12-05 A/B 实测后定案）</b>: 链式方法修改接收者自身并返回
/// <c>this</c>——<c>var b2 = b1.Where(x)</c> 后 <c>b1</c> 与 <c>b2</c> 都含该条件（值类型方法在变量上
/// 调用按引用传接收者）。需要互不污染的分支时从源头重建（各自 <c>session.From&lt;T&gt;()</c> 再链式），
/// 不要把已变异的实例复制出来再期待隔离。单独成句的调用（<c>From&lt;T&gt;().Where(x);</c>）无效果，
/// 由 PALORM059 拦截。不可变副本方案因构建路径实测回退 22.5%（门槛 10%）被否，数据见
/// <c>docs/架构与API终态方案-2026-12-05.md</c> §4.5。</para></summary>
public struct QueryBuilder<T> where T : class, new()
{
    // v4.1 极致降内存：引用 ParameterNameCache 消除每次 $"@p{N}" 插值分配
    internal static string GetParameterName(int index) => ParameterNameCache.GetName(index);

    // v4.6：HasClause 位掩码 -- O(1) 判断子句存在，消除 List.Exists 的 O(n) 扫描 + Predicate 委托分配
    private int _clauseBitmask;

    // T5c 形状哈希：BuildSql 时由形状成分现算（见 BuildSql）——不维护增量状态。
    // 审计 2026-09-19 A2 整改：原增量维护有三个写入者（AddClause/API/克隆重建+扩展方法
    // 字段直赋），克隆与直赋路径旁路 Combine 产生残缺哈希。哈希是形状的纯函数后，
    // 任意构建路径（含 CloneForExecution 重建链、ToPageAsync 覆写字段）自动一致。
    internal DbConnection _conn;
    /// <summary>读路由连接提供者——v5.6 起由会话级复用：提供者首次建连并执行 Provider
    /// 初始化，之后返回同一连接（原为每次查询新建连接的工厂 + 初始化器两件套）。</summary>
    internal readonly Func<CancellationToken, ValueTask<DbConnection>>? _readConnProvider;
    /// <summary>读连接失效上报（READ-001，2026-09-23）——读路由下命令因瞬时故障失败时通知会话丢弃
    /// 缓存的读连接（静默掐断后 State 仍为 Open，不丢弃则后续查询复用死连接）。
    /// 无参：会话丢弃自己缓存的那条读连接即可（读路由失败时若因活动事务回退主连接，
    /// 最多多一次读连接重建，无害）。未配置读路由时为 null。</summary>
    internal readonly Func<ValueTask>? _readConnInvalidator;
    /// <summary>并行读连接归还回调（ARCH-001，2026-09-23）——执行路径在读操作完成后调用；
    /// 会话侧仅在并行读作用域内对池内连接生效（其余为空操作）。第二参数为读是否成功完成（A1）：
    /// 失败则丢弃池连接而非归还。</summary>
    internal readonly Func<DbConnection, bool, ValueTask>? _readConnReturner;
    internal readonly SqlDialect _dialect;
    /// <summary>r5-S2：会话隔离级别（WithIsolationLevel 透传，null=驱动默认）。</summary>
    internal readonly System.Data.IsolationLevel? _isolationLevel;
    internal readonly bool _validateColumnOrder;
    /// <summary>A-05（7.9.0）：按列名映射开关（From&lt;T&gt;() 从会话 DbOptions 快照；仅 QueryMultiple/GridReader 消费）。</summary>
    internal readonly bool _mapQueryColumnsByName;
    internal readonly Func<string, string> _quoteIdentifier;
    // v3.1: 字段类型 IRowFactory<T> → Func<DbDataReader, T>——消除接口虚分发，每行调用直接 invoke 委托。
    internal readonly Func<DbDataReader, T> _factory;
    internal readonly List<IQueryInterceptor> _interceptors;
    internal readonly Func<string, object?, DbParameter> _paramFactory;
    /// <summary>D1（2026-12-03）：Provider 的参数拷贝委托（保留 <c>NpgsqlDbType</c> 等扩展类型）——
    /// 批分页 COUNT 命令的参数拷贝经此进行，替代手写 Name/DbType/Value 三件套（后者会把
    /// PG 数组参数的 <c>NpgsqlDbType.Array|X</c> 退化为 <c>Unknown</c>，COUNT 与页查询过滤不一致）。
    /// null 时回退三件套（第三方 Provider 未覆写 <see cref="IDbProvider.CopyParameterValue"/> 的默认实现）。</summary>
    internal readonly Action<DbParameter, DbParameter>? _copyParameter;
    internal readonly string _tableName;
    internal readonly IReadOnlyList<string> _columnNames;
    internal readonly SessionOperationState _operationState;
    /// <summary>会话弹性策略快照（From&lt;T&gt;() 时捕获，与 _commandTimeout 同口径）——
    /// 只读执行管线据此决定是否经重试。<b>S3b</b>：可为 null（From&lt;T&gt; 不再提前
    /// 物化执行器），执行时经 <see cref="GetResilience"/> 懒取会话实例。</summary>
    internal readonly ResilienceExecutor? _resilience;
    /// <summary>S3b：创建本 builder 的会话引用（仅供执行期懒取弹性执行器；测试手工构造的
    /// builder 可为 null，此时必须自带非空 _resilience）。</summary>
    internal readonly IQuerySessionResilience? _session;

    /// <summary>Q4（2026-12-15）：创建本 builder 时会话的租期代际（池化会话跨租期防误绑）。</summary>
    internal long _sessionRentEpoch;
    /// <summary>S3b：创建时捕获的弹性配置代际与 options 快照——配置在 From 之后被 With*
    /// 重建时，builder 仍按旧配置自建执行器（原有快照语义）。</summary>
    internal readonly int _resilienceGeneration;
    internal readonly DbOptions? _optionsSnapshot;
    internal readonly Func<Exception, bool>? _isTransient;
    internal TimeSpan _commandTimeout;
    // T5b：持久化链表（cons list）替代 List——AddClause 每次只分配一个节点、零复制。
    // 链节点不可变，显式复制出的 struct 副本（var fork = root;）各自换头互不影响；
    // 注意 var fork = root.Where(x) 的调用发生在 root 上（可变 struct 语义），root 同样被改。
    // 只读遍历经 MaterializeClauses() 取倒排数组（惰性物化、按 builder 缓存，
    // 子句数作有效期哨兵：链增长后缓存必然长度不符而重建）。
    internal ClauseNode? _clauseChain;
    internal QueryClause[]? _materializedClauses;
    // T5a：平铺参数列表已删除——QueryClause 自带本子句参数（Parameters），扁平视图
    // 只在执行期按 Kind 过滤时组装（GetParametersForKinds 本就从子句读取）。
    // 此处仅保留计数，供参数全局编号（@pN 跨子句递增）与 WhereIn 65535 守卫使用。
    // 删除它使 AddClause 的写时复制从两列表降为单列表（每次 AddClause 少 2 次分配）。
    internal int _parameterCount;
    /// <summary>显式投影的裸列名（构建时才限定表/CTE 名）。</summary>
    internal string[]? _selectColumns;
    internal int? _take;
    internal int? _skip;
    /// <summary>Take 是否内联为 SQL 字面量而非 @pN 占位——仅 First/Single 族设置
    ///（它们的 take 由 API 固定为 1/2 且不带 Skip），见 <see cref="LiteralTakeValue"/>。</summary>
    internal bool _takeLiteral;
    internal string? _cteName;
    /// <summary>M11（2026-12-03）：多 CTE 链式调用时记录全部曾定义的 CTE 名称，使中间 CTE 别名也能被重限定。</summary>
    internal List<string>? _previousCteNames;
    internal bool _prepared;
    internal bool _tracing;
    internal bool _metrics;
    /// <summary>R5（v6.0）：WithMetrics(name) 的业务名——透传为 metrics tag
    /// <c>palorm.query.name</c>；null = 未设置（tag 集与历史行为逐位一致，时间序列基数不变）。
    /// 低基数契约：name 应为静态业务名（如"订单查询"），禁止拼接动态值。</summary>
    internal string? _metricsName;
    internal bool _splitQuery;
    internal bool _useReadRoute;
    internal DbTransaction? _transaction;
    /// <summary>ITM-763(r21)：参数名 → [SensitiveData] 掩码。Set() 写入敏感列时登记，
    /// 执行管线经 QueryContext.SensitiveParameterMasks 交给拦截器脱敏。null = 无敏感参数
    /// （零分配；绝大多数实体无敏感列）。<b>S-09</b>：Set 登记走写时复制（每次替换为新字典），
    /// struct 分叉（值拷贝）后两实例的后续登记互不污染；CloneForExecution 另按执行快照深拷贝。</summary>
    internal Dictionary<string, string>? _sensitiveMasks;
    /// <summary>J01（2026-12-12）：主实体的软删默认过滤条件文本（由会话按 Provider 引用符
    /// 静态缓存后传入，零分配）；null = 未生效（IgnoreFilters 或非 [SoftDelete] 实体）。
    /// 不复用子句链共享节点：WHERE 段按当前 FROM 源生成，JOIN 下按主表名限定——两个带过滤
    /// 实体 JOIN 时才不产生 ambiguous column。</summary>
    internal string? _softDeleteFilterCondition;
    /// <summary>J01：主实体的租户默认过滤条件文本（静态串，参数名为
    /// <see cref="QueryBuilderShared.TenantFilterParameterName"/>）；null = 未生效。
    /// 参数值取 <see cref="_sessionTenantId"/>，编号占 <see cref="_parameterCount"/> 1 位
    ///（与旧单参 DefaultFilter 子句的计数增量逐位一致，用户 @pN 编号不变）。</summary>
    internal string? _tenantFilterCondition;
    /// <summary>J01/J02：会话租户快照（与 From&lt;T&gt;() 的过滤注入同一拍取，ITM-866 单快照
    /// 纪律）。Join 注入租户过滤时复用同一参数名与值，主实体租户过滤的参数值也取此字段。</summary>
    internal object? _sessionTenantId;
    /// <summary>J02：会话 IgnoreFilters 快照——对全部参与实体生效（主表与被连接表）。</summary>
    internal bool _sessionIgnoreFilters;
    /// <summary>J02：至少一个被连接实体注入了租户过滤。主实体无租户过滤时参数由此字段产生
    ///（Join 租户参数不占 @pN 编号，参数名固定）。</summary>
    internal bool _joinTenantFilter;
    /// <summary>A9（2026-10-01）：读查询命令复用槽（会话所有，builder 仅持引用）——
    /// 惰性晋升复用同 SQL 文本的命令，见 TryAcquireReusableCommand。</summary>
    internal readonly ReusableQuerySlot? _querySlot;
    /// <summary>P0-2（2026-10-12 全量重读）：数组参数委托（UNNEST 族同源的 Provider 能力面）
    /// ——WhereIn/WhereNotIn 的 PG 数组形态用；null（MySQL/SQLite 接口默认）时回退占位符。</summary>
    internal readonly Func<string, Array, DbParameter?>? _createArrayParameter;
    /// <summary>B（7.9.0）：类型化数组参数委托（SqlAny.Of 的显式元素类型绑定）。</summary>
    internal readonly Func<string, Array, Type, DbParameter?>? _createTypedArrayParameter;
    /// <summary>B（7.9.0）：Provider 私有参数类型提示钩子（SqlParam.WithProviderType）。</summary>
    internal readonly Action<DbParameter, string>? _applyTypeHint;
    /// <summary>原生/状态改写 SQL 的宿主通知器（Raw/Set/裸执行）——Provider 实现把连接标脏。</summary>
    internal readonly Action<DbConnection>? _markStateUnknown;
    /// <summary>全量物化逐行读是否走同步叶子（会话 <see cref="DbOptions.UseSynchronousRowRead"/>
    /// + Provider 能力的合并结果）。流式执行（ForEach/QueryAsyncEnumerable）不消费本字段。</summary>
    internal readonly bool _syncRowRead;
    /// <summary>Provider 声明 <c>PreferSynchronousIo</c>（进程内引擎恒真）——reader 打开与
    /// 逐行读的同步叶子门（M4.2，2026-10-31）：与 _syncRowRead 分离，MySQL 开
    /// UseSynchronousRowRead 时行读同步而 reader 打开保持真异步。</summary>
    internal readonly bool _syncIo;

    internal QueryBuilder(QueryBuilderContext<T> ctx)
    {
        _validateColumnOrder = ctx.ValidateColumnOrder;
        _mapQueryColumnsByName = ctx.MapQueryColumnsByName;
        _conn = ctx.Connection;
        _readConnProvider = ctx.ReadConnProvider;
        _readConnInvalidator = ctx.ReadConnInvalidator;
        _readConnReturner = ctx.ReadConnReturner;
        _dialect = ctx.Services.Dialect;
        _isolationLevel = ctx.Services.IsolationLevel;
        _quoteIdentifier = ctx.Services.QuoteIdentifier;
        _factory = ctx.Services.Factory;
        _interceptors = ctx.Services.Interceptors;
        _paramFactory = ctx.Services.ParamFactory;
        _copyParameter = ctx.Services.CopyParameter;
        _tableName = ctx.TableName;
        _columnNames = ctx.ColumnNames;
        _operationState = ctx.Services.OperationState;
        _resilience = ctx.Services.Resilience;
        _session = ctx.Services.Session as IQuerySessionResilience;
        _sessionRentEpoch = _session?.SessionRentEpoch ?? 0;
        _resilienceGeneration = ctx.Services.ResilienceGeneration;
        _optionsSnapshot = ctx.Services.OptionsSnapshot;
        _isTransient = ctx.Services.IsTransient;
        _commandTimeout = ctx.Services.CommandTimeout;
        // v5.6：初始容量 0——AddClause 的写时复制按 Count+4 预留（见 AddClause 注释），
        // 首次写入即拿到足够余量，故预先分配的空数组只会成为首个子句时被丢弃的垃圾
        // （原 (4)/(8) 在每次查询上白分配 4 个 QueryClause 槽与 8 个参数槽）。
        _clauseChain = null;
        _materializedClauses = null;
        _parameterCount = 0;
        _selectColumns = null;
        _take = null;
        _skip = null;
        _cteName = null;
        _previousCteNames = null;
        _prepared = false;
        _tracing = false;
        _metrics = false;
        _metricsName = null;
        _splitQuery = false;
        _useReadRoute = false;
        _transaction = null;
        _sensitiveMasks = null;
        _softDeleteFilterCondition = null;
        _tenantFilterCondition = null;
        _sessionTenantId = null;
        _sessionIgnoreFilters = false;
        _joinTenantFilter = false;
        _querySlot = ctx.QuerySlot;
        _createArrayParameter = ctx.Services.CreateArrayParameter;
        _createTypedArrayParameter = ctx.Services.CreateTypedArrayParameter;
        _applyTypeHint = ctx.Services.ApplyTypeHint;
        _markStateUnknown = ctx.Services.MarkConnectionStateUnknown;
        _syncRowRead = ctx.Services.SyncRowRead;
        _syncIo = ctx.Services.SyncIo;
    }

    /// <summary>S3b：执行期懒取弹性执行器——From&lt;T&gt;() 不再提前物化，成功的首次尝试
    /// 零执行器；失败路径与显式配置路径在此取得会话实例。
    /// <para>M2（2026-12-10）：四级解析链与 <see cref="QueryBuilderExtensions.ResilienceContext.Resolve"/>
    /// 共用同一实现（顺序：已有执行器 → 代际一致复用 → options 快照新建 → 回退会话）。
    /// 顺序由参数化测试锁定，交换任一级会破坏 From 之后的 With* 快照语义。</para></summary>
    internal ResilienceExecutor GetResilience()
        => new QueryBuilderExtensions.ResilienceContext(
            Configured: SessionResilienceConfigured,
            DirectFirst: SessionDirectFirstAllowed,
            Existing: _resilience,
            Session: _session,
            Generation: _resilienceGeneration,
            OptionsSnapshot: _optionsSnapshot,
            IsTransient: _isTransient).Resolve();

    /// <summary>会话是否配置了任何弹性语义。优先用创建时的 options 快照（保留 From 之后的
    /// With* 不影响既有 builder 的原快照语义）；测试手工构造的 builder 走自带执行器。</summary>
    internal bool SessionResilienceConfigured
        => _optionsSnapshot is { } options
            ? options.MaxRetries > 0
                || options.OverallDeadline > TimeSpan.Zero
            : _session?.SessionResilienceConfigured ?? true;

    /// <summary>首发直接执行是否可用（未设总预算时允许首发直路）。</summary>
    internal bool SessionDirectFirstAllowed => _session?.SessionDirectFirstAllowed ?? false;

    /// <summary>S4：把弹性相关字段一次投影为只读上下文，执行管线不再持有 builder。</summary>
    internal QueryBuilderExtensions.ResilienceContext CreateResilienceContext()
        => new(
            SessionResilienceConfigured,
            SessionDirectFirstAllowed,
            _resilience,
            _session,
            _resilienceGeneration,
            _optionsSnapshot,
            _isTransient);

    /// <summary>链式追加条件表达式。条件本体直接传入，不需要写 <c>AND</c>/<c>OR</c> 前缀：
    /// 链式调用自动在相邻条件间补 AND，OR 组合用 <see cref="OrWhere"/>（带前缀会抛 ArgumentException）。
    /// 用户条件整体括号包裹并与默认过滤（软删/租户）分组组合：
    /// WHERE defaults AND ((A) OR (B))，用户 OR 无法绕过默认过滤（ITM-401 根治）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Where(FormattableString clause)
    {
        ArgumentNullException.ThrowIfNull(clause);  // ITM-664：null 在 BindFormattableString 处 NRE，入口显式拒绝
        AddParenthesizedClause(
            HasClause(QueryClauseKind.Where)
                ? FormattableSqlFormatter.ClauseModeAndParen
                : FormattableSqlFormatter.ClauseModeParen,
            clause);
        return this;
    }

    /// <summary>链式追加 OR 条件——仅与既有用户条件 OR 组合；默认过滤（软删/租户）恒以 AND 前置，不受影响。
    /// <para>首个用户子句使用 OrWhere 时无既有条件可 OR，语义等价 <see cref="Where"/>。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> OrWhere(FormattableString clause)
    {
        ArgumentNullException.ThrowIfNull(clause);  // ITM-664
        // 用户子句在独立分组内组合，默认过滤恒以 AND 前置（AppendWhereSection）——
        // 首个用户子句用 OrWhere 时无既有条件可 OR，语义等价 Where。
        AddParenthesizedClause(
            HasClause(QueryClauseKind.Where)
                ? FormattableSqlFormatter.ClauseModeOrParen
                : FormattableSqlFormatter.ClauseModeParen,
            clause);
        return this;
    }

    /// <summary>按调用方显式选择的组合模式追加括号子句（P3 修订，2026-12-04：原实现以
    /// <c>prefix[0] == 'O'</c> 嗅探字符串首字符判 OR，新增前缀（如 "ORDER"）会静默归类错误；
    /// 改为直接传模式常量）。</summary>
    private void AddParenthesizedClause(byte mode, FormattableString clause)
        => AddFormattableClauseWithMode(QueryClauseKind.Where, clause, mode);

    internal static string CloseParenthesisSuffix(string sql, SqlDialect dialect)
        => FormattableSqlFormatter.CloseParenthesisSuffix(sql, dialect);

    /// <summary>排序。重复调用退化为多键续排（等价 ThenBy）——避免生成双 ORDER BY 非法 SQL（ITM-306）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> OrderBy<TKey>(Expression<Func<T, TKey>> member, bool descending = false)
    {
        AddOrderBy(member, descending);
        return this;
    }

    // ─── 属性名字符串重载（2026-10-31 极致性能轮）─────────────────
    // 表达式树在调用点每次构造（实测 512B/次），固定形状的热路径可改用属性名字面量：
    // 列名经 PropertyToColumn 静态映射解析，SQL 文本与表达式重载逐字节一致。
    // 属性名不在映射内时在构建期抛 InvalidOperationException（与表达式重载同一错误消息）。

    /// <summary>按属性名排序（字符串重载）——省略调用点表达式树，列名仍走 [Column] 映射校验。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> OrderBy(string propertyName, bool descending = false)
    {
        MemberResolver.GetColumnName<T>(propertyName);   // 未映射属性构建期失败（与表达式重载同口径）
        AddOrderByProperty(propertyName, descending);
        return this;
    }

    /// <summary>降序排序——<see cref="OrderBy{TKey}"/> 的 <c>descending: true</c> 便捷形态。
    /// <para>补此方法是因为 <c>docs/API参考.md</c> 一直把它和 <see cref="ThenByDescending{TKey}"/>
    /// 列为可用 API，而源码里从未存在：调用方写出 <c>.OrderByDescending(x =&gt; x.Id)</c> 时，
    /// 编译器会去匹配 LINQ 的 <c>OrderByDescending</c> 扩展并抛出难以归因的
    /// CS0411「无法推断类型参数」，而不是"方法不存在"。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> member)
        => OrderBy(member, descending: true);

    /// <summary>按属性名降序排序（字符串重载）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> OrderByDescending(string propertyName)
        => OrderBy(propertyName, descending: true);

    /// <summary>在既有排序上追加次级排序键。无前置 <see cref="OrderBy{TKey}"/> 时抛 <see cref="InvalidOperationException"/>。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ThenBy<TKey>(Expression<Func<T, TKey>> member, bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (!HasClause(QueryClauseKind.OrderBy))
            throw new InvalidOperationException("ThenBy requires a preceding OrderBy.");
        AddOrderByProperty(MemberResolver.GetMemberName(member), descending);
        return this;
    }

    /// <summary>按属性名追加次级排序键（字符串重载）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ThenBy(string propertyName, bool descending = false)
    {
        if (!HasClause(QueryClauseKind.OrderBy))
            throw new InvalidOperationException("ThenBy requires a preceding OrderBy.");
        MemberResolver.GetColumnName<T>(propertyName);
        AddOrderByProperty(propertyName, descending);
        return this;
    }

    /// <summary>降序次级排序键——<see cref="ThenBy{TKey}"/> 的 <c>descending: true</c> 便捷形态。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> member)
        => ThenBy(member, descending: true);

    /// <summary>按属性名降序追加次级排序键（字符串重载）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ThenByDescending(string propertyName)
        => ThenBy(propertyName, descending: true);

    /// <summary>仅用于 ToSql/AsDryRun 预览；实体执行入口（ToListAsync/FirstAsync/...）会抛 NotSupportedException。
    /// <para><b>投影查询请用 <c>QueryStructsAsync&lt;T&gt;</c> 配合 <c>[Projection]</c> struct</b>——AOT 下
    /// 任意列子集的实体物化需要编译期预生成全部形态，与来源生成器定位冲突，故实体路径不提供部分投影。
    /// 本方法只影响生成的 SELECT 列清单（预览/自定义 SQL 拼接），运行期守卫见各终结符。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Select(params Expression<Func<T, object?>>[] members)
    {
        ArgumentNullException.ThrowIfNull(members);
        // ITM-663：空数组合法但 _selectColumns=[] 与"未调用（null=全列）"语义分叉，
        // 生成 SELECT  FROM 非法 SQL——入口显式拒绝。
        if (members.Length == 0)
            throw new ArgumentException("Select requires at least one member.", nameof(members));
        // ITM-622：存裸列名，构建时以当前 FROM 源（_cteName ?? _tableName）限定——
        // 调用时点固化限定名会在 Select 先于 With(cte) 时投影指向旧表名
        // （与 OrderBy/GroupBy 的构建时动态求值不对称）。限定语义（ITM-537）不变。
        _selectColumns = members.Select(GetColumnName).ToArray();
        return this;
    }

    /// <summary>按属性名配置 SQL 投影（字符串重载）——省略调用点表达式树，列名仍走 [Column] 映射校验。
    /// 与表达式重载同一存储形态（裸列名），限定名在构建时按当前 FROM 源求值。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Select(params string[] propertyNames)
    {
        ArgumentNullException.ThrowIfNull(propertyNames);
        if (propertyNames.Length == 0)
            throw new ArgumentException("Select requires at least one member.", nameof(propertyNames));
        string[] columns = new string[propertyNames.Length];
        for (int i = 0; i < propertyNames.Length; i++)
            columns[i] = MemberResolver.GetColumnName<T>(propertyNames[i]);
        _selectColumns = columns;
        return this;
    }

    /// <summary>限制返回行数（LIMIT）。n 必须为正数。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Take(int n)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(n);
        _take = n;
        return this;
    }

    /// <summary>跳过前 n 行（OFFSET）。n 不能为负；裸 OFFSET 的方言差异（SQLite/MySQL）由构建器自动处理。
    /// <para>Skip(0) 是明确 no-op：不写 OFFSET 0，也不清除链上已有的 Skip（否则 .Skip(5).Skip(0)
    /// 会意外取消分页）。此前 setter 存入 0，而构建器按 <c>HasValue</c> 判定，实际会输出
    /// OFFSET 0 并禁用 SQLite 字面量 LIMIT 快路径；2026-12-08 Core 对抗轮修正。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Skip(int n)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        if (n == 0)
            return this;
        _skip = n;
        return this;
    }

    /// <summary>追加参数化 IN 条件，与既有条件 AND 组合。
    /// <para>列名经表名/CTE 名限定（ITM-641——JOIN 下与关联表同名列不再产生 ambiguous column，
    /// 与 OrderBy/GroupBy/AddWhereComparison 的 GetQualifiedColumnName 口径对齐）。</para>
    /// <para>空集合生成恒假条件 1=0（IN () 是非法 SQL）；超过 500 个值按批次切分为多个 IN 片段 OR 组合，规避各数据库参数上限。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WhereIn<TValue>(Expression<Func<T, TValue>> member, IEnumerable<TValue> values)
        => AddInClause(member, values, negated: false, nameof(WhereIn));

    /// <summary>按属性名追加参数化 IN 条件（字符串重载）——列名走 [Column] 映射校验，
    /// 与表达式重载同一内核与同一 SQL 文本。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WhereIn<TValue>(string propertyName, IEnumerable<TValue> values)
        => AddInClause(GetQualifiedColumnName(propertyName), MemberResolver.GetColumnName<T>(propertyName),
            values, negated: false, nameof(WhereIn));

    /// <summary>追加参数化 NOT IN 条件，与既有条件 AND 组合。
    /// <para>列名经表名/CTE 名限定（同 <c>WhereIn</c>，ITM-641）。</para>
    /// <para>空集合为 no-op（排除空集等于不过滤）；超过 500 个值按批次切分为多个 NOT IN 片段 AND 组合。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WhereNotIn<TValue>(Expression<Func<T, TValue>> member, IEnumerable<TValue> values)
        => AddInClause(member, values, negated: true, nameof(WhereNotIn));

    /// <summary>按属性名追加参数化 NOT IN 条件（字符串重载）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WhereNotIn<TValue>(string propertyName, IEnumerable<TValue> values)
        => AddInClause(GetQualifiedColumnName(propertyName), MemberResolver.GetColumnName<T>(propertyName),
            values, negated: true, nameof(WhereNotIn));

    /// <summary>WhereIn/WhereNotIn 共享内核：仅 IN/NOT IN 与 OR/AND 连接词不同。
    /// 单 <see cref="ValueStringBuilder"/> 顺序写出整条 IN 体；SQL 文本逐字节不变，
    /// 既有 WHERE 时前缀 <c>AND </c>。历史测量与替代方案见 ADR-T。
    /// <para>Q02：列名解析一次，限定名用于 SQL、未限定名用于敏感掩码登记。</para></summary>
    private QueryBuilder<T> AddInClause<TValue>(Expression<Func<T, TValue>> member,
        IEnumerable<TValue> values, bool negated, string callerName)
        => AddInClause(GetQualifiedColumnName(member), MemberResolver.GetColumnName<T, TValue>(member),
            values, negated, callerName);

    /// <summary>字符串形态的 IN 内核（与表达式重载共用）——<paramref name="column"/> 已是限定列名，
    /// <paramref name="sensitiveColumn"/> 是未限定列名——IN 的值按该列掩码登记
    /// （两种形态各自经 CreateBinding / RegisterSensitiveMask 走同一登记点）。</summary>
    private QueryBuilder<T> AddInClause<TValue>(string column, string sensitiveColumn,
        IEnumerable<TValue> values, bool negated, string callerName)
    {
        ArgumentNullException.ThrowIfNull(values);
        IReadOnlyList<TValue> items = values as IReadOnlyList<TValue> ?? values.ToList();
        if (items.Count == 0)
        {
            // 空 IN 恒假（IN () 是非法 SQL）；空 NOT IN 是 no-op（排除空集等于不过滤）
            if (!negated)
                AddClause(QueryClauseKind.Where, HasClause(QueryClauseKind.Where) ? "AND 1=0" : "1=0");
            return this;
        }
        // P0-2（2026-10-12 全量重读）：PG 数组形态——`col = ANY(@pN)` / `col != ALL(@pN)`，
        // 整个列表一个类型化数组参数（UNNEST 族在批量写路径的同构推广，查询路径的漏项）。
        // 收益不止参数对象（500 值省 499 个参数对象与 ~3KB SQL 文本）：SQL 文本与值数量解耦后
        // 形状缓存对 WhereIn 从几乎无效（占位符文本长度随值数变化，每个数量都是新形状）变为
        // 恒命中。元素类型不在 Provider 支持面（char/uint 等）或 Provider 无数组能力时回退
        // 下方占位符形态。NULL 语义逐位等价：数组 NULL 元素在 = ANY 下永不匹配（同 IN）；
        // != ALL 含 NULL 元素时全部行被过滤（同 NOT IN 的经典语义）。
        if (TryAddArrayInClause(column, sensitiveColumn, items, negated))
            return this;
        // ITM-514: 分批规避单条 IN 的参数上限，但参数总量仍受协议约束——超限
        // 应改用临时表 JOIN 或分批查询，而非静默生成越界 SQL。
        // ITM-562: 判定按"存量 + 增量"累计——两次 40k 的 WhereIn 各自增量合规但总量越界，
        // 只查增量会静默通过、运行期协议层才报错。
        // ITM-827（r23 实修本体）：LIMIT/OFFSET 参数由 BuildLimitClause 从 _parameterCount 起
        // 编号但**不计入 _parameterCount**（只有 AddClause 计数）——守卫按"存量 + 增量 +
        // LIMIT 余量"判定，_parameterCount 恰为上限时不再放行实际越界 1-2 参数的 SQL
        //（正是 ITM-514/562 要"提前拒绝"的形态；字面量 LIMIT（First/Single 族）零余量）。
        // ITM-885（r24 补全余量）：按 BuildLimitClause 实际建参形态核算——take±skip 非字面量
        // 时 MySQL/default 均建 2 个参数（take + skip??0 参数化的 0），只 reserve 1 会在
        // "参数和恰为上限"时放行越界 1 个的 SQL；skip-only 单参数（MySQL 上限哨兵是字面量）。
        int dialectLimit = SqlLimits.MaxBindParametersFor(_dialect);
        int limitReserve = 0;
        if (LiteralTakeValue == 0)
        {
            if (_take.HasValue) limitReserve = 2;
            else if (_skip.HasValue) limitReserve = 1;
        }
        if (_parameterCount + items.Count + limitReserve > dialectLimit)
            throw new ArgumentException(
                $"{callerName} received {items.Count} values on a builder holding {_parameterCount} parameters; " +
                $"the total exceeds the {dialectLimit} bind-parameter limit for {_dialect.GetName()}. " +
                "Use a temp table join or split the query into batches.", nameof(values));

        string operatorName = negated ? " NOT IN (" : " IN (";
        string batchSeparator = negated ? " AND " : " OR ";
        // O2 预分配：参数总量在进循环前已知
        var parameters = new List<ParameterBinding>(items.Count);
        var sb = new ValueStringBuilder(stackalloc char[512]);
        try
        {
            if (HasClause(QueryClauseKind.Where)) sb.Append("AND ");
            sb.Append('(');
            AppendInBatches(ref sb, items, parameters, column, sensitiveColumn, operatorName, batchSeparator);
            sb.Append(')');
            AddClause(QueryClauseKind.Where, sb.ToString(), parameters, qualifyColumn: true);
        }
        finally { sb.Dispose(); }
        return this;
    }

    /// <summary>P0-2：WhereIn/WhereNotIn 的 PG 数组形态子句——成功即已 AddClause 并返回 true。
    /// <para>守卫链：Provider 数组能力委托非空、方言为 PG（ANY/ALL 是 PG 专有语法，能力检测
    /// 与 SQL 构造同源——UseUnnestArraysForUpdate 同纪律）、Provider 接受该元素类型
    ///（<see cref="IDbProvider.CreateArrayParameter"/> 对元素类型返回 null = 不支持，char/uint
    /// 等在映射面外）。数组元素类型由 TValue 编译期类型决定（Nullable&lt;T&gt; 由 Provider 解包
    /// 映射），泛型数组 new 是 AOT 安全形态。</para>
    /// <para><b>防御性拷贝</b>：值在构建期快照进新数组——调用方随后变更输入集合不得影响已构建
    /// 子句（占位符形态同样在构建期快照进参数，两路径语义对齐）。</para></summary>
    private bool TryAddArrayInClause<TValue>(string column, string sensitiveColumn,
        IReadOnlyList<TValue> items, bool negated)
    {
        Func<string, Array, DbParameter?>? createArray = _createArrayParameter;
        if (createArray is null || _dialect != SqlDialect.PostgreSql)
            return false;

        // M2'：数组形态只加 1 个参数，但也受绑定参数上限约束（与 AddInClause 同型守卫）
        int dialectLimit = SqlLimits.MaxBindParametersFor(_dialect);
        int limitReserve = 0;
        if (LiteralTakeValue == 0)
        {
            if (_take.HasValue) limitReserve = 2;
            else if (_skip.HasValue) limitReserve = 1;
        }
        if (_parameterCount + 1 + limitReserve > dialectLimit)
            throw new ArgumentException(
                $"WhereIn received an array value on a builder holding {_parameterCount} parameters; " +
                $"the total exceeds the {dialectLimit} bind-parameter limit for {_dialect.GetName()}. " +
                "Use a temp table join or split the query into batches.", nameof(items));

        if (!TryBuildProviderArray(items, sensitiveColumn, out Array providerValues))
            return false;
        DbParameter? parameter = createArray(GetParameterName(_parameterCount), providerValues);
        if (parameter is null)
            return false;   // Provider 不接受该元素类型：调用方回退占位符形态
        // Q02：数组参数同样按敏感列登记（占位符形态经 CreateBinding，两形态同一登记点语义）。
        RegisterSensitiveMask(parameter.ParameterName, sensitiveColumn);

        var sb = new ValueStringBuilder(stackalloc char[128]);
        try
        {
            if (HasClause(QueryClauseKind.Where)) sb.Append("AND ");
            sb.Append('(');
            sb.Append(column);
            sb.Append(negated ? " != ALL(" : " = ANY(");
            sb.Append(parameter.ParameterName);
            sb.Append("))");
            AddClause(QueryClauseKind.Where, sb.ToString(), [new ParameterBinding(parameter)], qualifyColumn: true);
            return true;
        }
        finally { sb.Dispose(); }
    }

    /// <summary>M1：按列名取生成的双向转换器（普通同型列不存在 → null，走直接传值）。</summary>
    private static ColumnValueConverter? GetColumnValueConverter(string columnName)
        => PalORM_Runtime.TryGetColumnConverter(typeof(T), columnName, out ColumnValueConverter converter)
            ? converter
            : null;

    /// <summary>M1：PG 数组形态的元素数组构造——普通同型列直接复制，特殊列（枚举/转换器）
    /// 按生成转换器构造 Provider 侧类型化数组（元素的 CLR 类型不可直接作数组元素）。</summary>
    private static bool TryBuildProviderArray<TValue>(
        IReadOnlyList<TValue> items, string sensitiveColumn, out Array providerValues)
    {
        var values = new TValue[items.Count];
        for (int i = 0; i < items.Count; i++)
            values[i] = items[i];
        providerValues = values;
        if (GetColumnValueConverter(sensitiveColumn) is not { } converter)
            return true;
        var boxed = new object?[items.Count];
        for (int i = 0; i < boxed.Length; i++)
            boxed[i] = items[i];
        Array? convertedValues = converter.ToProviderArray(boxed);
        if (convertedValues is null)
            return false;
        providerValues = convertedValues;
        return true;
    }

    /// <summary>把 items 按 500 一批写成 <c>col IN (@p…)</c> 片段，批间以 <paramref name="batchSeparator"/>
    /// 连接。参数按写入顺序创建并追加到 <paramref name="parameters"/>，参数名序号与旧实现逐位一致。
    /// <para>Q02：<paramref name="sensitiveColumn"/> 下沉到 <see cref="CreateBinding"/>——IN 的值
    /// 按该列掩码登记（此前 WHERE IN 参数不脱敏）。M1：按列转换器转为存储值。</para></summary>
    private void AppendInBatches<TValue>(ref ValueStringBuilder sb, IReadOnlyList<TValue> items,
        List<ParameterBinding> parameters, string column, string sensitiveColumn,
        string operatorName, string batchSeparator)
    {
        ColumnValueConverter? converter = GetColumnValueConverter(sensitiveColumn);
        const int maxBatch = SqlLimits.InClauseBatchSize;
        for (int start = 0; start < items.Count; start += maxBatch)
        {
            int end = Math.Min(start + maxBatch, items.Count);
            if (start > 0) sb.Append(batchSeparator);
            sb.Append(column);
            sb.Append(operatorName);
            for (int index = start; index < end; index++)
            {
                if (index > start) sb.Append(", ");
                object? value = converter is { } columnConverter
                    ? columnConverter.ToProvider(items[index])
                    : items[index];
                ParameterBinding parameter = CreateBinding(value, parameters.Count, sensitiveColumn);
                parameters.Add(parameter);
                sb.Append(parameter.Name);
            }
            sb.Append(')');
        }
    }

    /// <summary>INNER JOIN 已注册实体 TJoin 的表，ON 条件参数化绑定。TJoin 需有 [Table] 且经源生成器注册。
    /// <para><b>默认过滤（7.6.1）</b>：主实体的软删/租户条件按主表名限定；TJoin 为 [SoftDelete]/
    /// [TenantAware] 实体时其条件注入 ON（会话有租户时）。<c>IgnoreFilters()</c> 对两侧同时生效。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> InnerJoin<TJoin>(FormattableString onClause) where TJoin : class, new()
        => AddJoin<TJoin>("INNER", onClause);

    /// <summary>LEFT JOIN 已注册实体 TJoin 的表，ON 条件参数化绑定。TJoin 需有 [Table] 且经源生成器注册。
    /// <para><b>默认过滤（7.6.1）</b>：被连接实体的过滤注入 ON 而非 WHERE——保留侧左行不因
    /// 过滤退化为内连接（无匹配时左行仍返回）。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> LeftJoin<TJoin>(FormattableString onClause) where TJoin : class, new()
        => AddJoin<TJoin>("LEFT", onClause);

    /// <summary>RIGHT JOIN 已注册实体 TJoin 的表，ON 条件参数化绑定。TJoin 需有 [Table] 且经源生成器注册。
    /// <para><b>默认过滤限制（7.6.1）</b>：RIGHT JOIN 的保留侧是被连接表，ON 无法过滤保留行——
    /// 任一侧存在默认过滤（[SoftDelete]/[TenantAware] 且会话有租户）时抛
    /// <see cref="NotSupportedException"/>；请改用 LEFT JOIN，或显式 <c>IgnoreFilters()</c> 声明跳过。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> RightJoin<TJoin>(FormattableString onClause) where TJoin : class, new()
        => AddJoin<TJoin>("RIGHT", onClause);

    /// <summary>追加 GROUP BY 分组列。重复调用追加多列；列名带表限定，JOIN 下不产生 ambiguous column。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> GroupBy(Expression<Func<T, object?>> member)
    {
        ArgumentNullException.ThrowIfNull(member);
        AddGroupByProperty(MemberResolver.GetMemberName(member));
        return this;
    }

    /// <summary>按属性名追加 GROUP BY 分组列（字符串重载）——列名走 [Column] 映射校验，
    /// 与表达式重载同一表限定与拼接规则。文本与 ORDER BY 同款按输入六元组记忆化。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> GroupBy(string propertyName)
    {
        MemberResolver.GetColumnName<T>(propertyName);   // 未映射属性构建期失败
        AddGroupByProperty(propertyName);
        return this;
    }

    /// <summary>属性名形态的 GROUP BY 子句——记忆化口径同 <see cref="AddOrderByProperty"/>
    ///（键补 IsGroupBy 位，两族共用一张表；成分全部编译期确定，同输入恒同输出）。</summary>
    private void AddGroupByProperty(string propertyName)
    {
        bool continueClause = HasClause(QueryClauseKind.GroupBy);
        var key = new QueryBuilderShared.OrderByClauseKey(
            typeof(T), _dialect, _cteName ?? _tableName, propertyName, Descending: false, Continue: continueClause)
            with { IsGroupBy = true };
        string? cached = QueryBuilderShared.OrderByClauseText.TryGetValue(key, out string? text) ? text : null;
        if (cached is null)
        {
            string prefix = continueClause ? ", " : "GROUP BY ";
            // 表限定与其余子句对齐（ITM-425）：JOIN 下裸列名产生 ambiguous column
            cached = prefix + GetQualifiedColumnName(propertyName);
            QueryBuilderShared.TryAddOrderByClauseText(key, cached);
        }
        AddClause(QueryClauseKind.GroupBy, cached, qualifyColumn: true);
    }

    /// <summary>追加 HAVING 条件（作用于分组后），参数化绑定；重复调用以 AND 组合。
    /// 条件本体直接传入，不需要写 <c>HAVING</c>/<c>AND</c> 前缀（带前缀会抛 ArgumentException）。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Having(FormattableString clause)
    {
        ArgumentNullException.ThrowIfNull(clause);  // ITM-664
        AddFormattableClause(QueryClauseKind.Having,
            HasClause(QueryClauseKind.Having) ? "AND " : "HAVING ", clause);
        return this;
    }

    /// <summary>追加 UPDATE 的 SET 赋值项，值参数化绑定。至少一个 Set 才能执行 ExecuteNonQueryAsync。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Set<TValue>(Expression<Func<T, TValue>> member, TValue value)
    {
        ArgumentNullException.ThrowIfNull(member);
        return Set(MemberResolver.GetMemberName(member), value);
    }

    /// <summary>按属性名追加 UPDATE 的 SET 赋值项（字符串重载）——列名走 [Column] 映射校验，
    /// 与表达式重载同一参数化与敏感列掩码登记。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Set<TValue>(string propertyName, TValue value)
    {
        // PT-1（2026-12-03）：不再标脏连接态。UPDATE 的 SET 值全部经 @pN 参数化、列名经
        // [Column] 映射校验，语句结构由构建器生成，无法改写连接级会话状态；原标脏让池化会话
        // 每次 QueryBuilder 写之后的下一次租出多付一次 RESET ALL / COM_RESET_CONNECTION 往返。
        // 真正可能改写连接态的片段入口（Raw）在各自方法内标脏。
        string columnName = MemberResolver.GetColumnName<T>(propertyName);
        object? providerValue = value;
        if (GetColumnValueConverter(columnName) is { } converter)
            providerValue = converter.ToProvider(value);
        ParameterBinding parameter = CreateBinding(providerValue, sensitiveColumn: columnName);
        string prefix = HasClause(QueryClauseKind.Set) ? ", " : "SET ";
        AddClause(QueryClauseKind.Set,
            $"{prefix}{_quoteIdentifier(columnName)} = {parameter.Name}", [parameter]);
        return this;
    }

    /// <summary>仅生成 JOIN，不装配导航：按外键/主键 INNER JOIN 已注册子实体 TChild 的表。
    /// <para><b>与 EF Core 的 Include 不同</b>：结果实体只有根表列，子实体对象不会被填充
    ///（导航装配不在微 ORM 的物化契约内）。一对多关系下 JOIN 还会使根实体行重复——
    /// 需要去重时配合 <c>Select</c> 预览或改写为两次查询。</para>
    /// <para><b>默认过滤（7.6.1）</b>：TChild 为 [SoftDelete]/[TenantAware] 实体时其条件注入
    /// ON，与本表 JOIN 走同一路径（会话有租户或实体有软删时生效）。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> JoinRelated<TChild>(Expression<Func<T, object?>> fk,
        Expression<Func<TChild, object?>> pk) where TChild : class, new()
    {
        string childTable = GetRegisteredTableName(typeof(TChild));
        // ITM-515: With(CTE) 后 FROM 已切 CTE 名，JOIN ON 右端须与 GetQualifiedColumnName 一致用
        // _cteName ?? _tableName，否则 ON 引用了不在 FROM 中的实体表名，SQL 报未知表别名。
        string leftSource = _cteName ?? _tableName;
        // J02：导航 JOIN 与被连接实体的默认过滤同路径（修复前 JoinRelated 绕过软删/租户过滤）
        string onSql = $"{_quoteIdentifier(childTable)}.{_quoteIdentifier(GetColumnName(pk))} = "
            + $"{_quoteIdentifier(leftSource)}.{_quoteIdentifier(GetColumnName(fk))}";
        string onExpression = AppendJoinedEntityFilters<TChild>("INNER", childTable, onSql);
        AddClause(QueryClauseKind.Join,
            $"INNER JOIN {_quoteIdentifier(childTable)} ON ({onExpression}{CloseParenthesisSuffix(onExpression, _dialect)}",
            qualifyColumn: true);
        return this;
    }

    /// <summary>在 <see cref="JoinRelated{TChild}"/> 基础上按两端键继续 INNER JOIN 孙实体 TGrandChild 的表。
    /// 两实体均需已注册；仅生成 JOIN 子句，不装配导航对象。
    /// <para><b>默认过滤（7.6.1）</b>：TGrandChild 为 [SoftDelete]/[TenantAware] 实体时其条件
    /// 注入 ON（与 JoinRelated 同路径）。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ThenJoinRelated<TGrandChild, TParent>(
        Expression<Func<TGrandChild, object?>> grandChildKey,
        Expression<Func<TParent, object?>> parentKey)
        where TGrandChild : class, new()
        where TParent : class, new()
    {
        string grandChildTable = GetRegisteredTableName(typeof(TGrandChild));
        string parentTable = GetRegisteredTableName(typeof(TParent));
        // ITM-551: 与 Include（ITM-515）对称——若 TParent 恰为根实体（parentTable == _tableName）且已 With(CTE)，
        // FROM 已切 CTE 名，JOIN ON 右端须用 _cteName 否则引用了不在 FROM 中的实体表名。
        // 但 TParent 可为任意祖先类型（不一定是根 T），故仅在等于根表名时重映射，其余祖先保持真实表名。
        string parentSource = parentTable == _tableName ? _cteName ?? _tableName : parentTable;
        // J02：导航 JOIN 与被连接实体的默认过滤同路径
        string onSql = $"{_quoteIdentifier(grandChildTable)}.{_quoteIdentifier(GetColumnName(grandChildKey))} = "
            + $"{_quoteIdentifier(parentSource)}.{_quoteIdentifier(GetColumnName(parentKey))}";
        string onExpression = AppendJoinedEntityFilters<TGrandChild>("INNER", grandChildTable, onSql);
        AddClause(QueryClauseKind.Join,
            $"INNER JOIN {_quoteIdentifier(grandChildTable)} ON ({onExpression}{CloseParenthesisSuffix(onExpression, _dialect)}",
            qualifyColumn: true);
        return this;
    }

    /// <summary>追加调用方负责安全性的窗口 SQL 片段。不得传入不可信内容。
    /// <para><b>ITM-886</b>：与 <see cref="Raw(string)"/> 同款控制字符防线（ITM-584 NUL 截断
    /// 向量）——"调用方负责"约定下仍拒绝驱动/服务端 C 层可截断/重定界的字符，三入口防线一致。</para></summary>
    /// <remarks>
    /// <para><b>本入口接受调用方提供的 SQL 片段，不转义、不参数化</b>。</para>
    /// <para><b>调用方责任</b>：只传可信来源或白名单校验后的值；用户输入必须走参数化路径；
    /// 控制字符已被拒绝，引号与关键字平衡不在防线内（见 <see cref="IdentifierSafety.IsControlChar"/>）。</para>
    /// <para><b>安全替代</b>：只接受预定义常量（窗口函数名与 OVER 片段来自固定集合），
    /// 排序列用枚举映射，值一律参数化。</para>
    /// </remarks>
    [MustUseReturnValue]
    public QueryBuilder<T> UnsafeWindowOver(string func, string over)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(func);
        ArgumentException.ThrowIfNullOrWhiteSpace(over);
        ThrowIfContainsControlChar(func, nameof(func));
        ThrowIfContainsControlChar(over, nameof(over));
        AddClause(QueryClauseKind.Window, $"{func} OVER ({over})");
        return this;
    }

    /// <summary>ITM-886：SQL 片段入参的控制字符防线（与 Raw 同消息形态，手写循环零分配）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "构建器热路径上的防线：LINQ Where+Any 分配委托+迭代器。手写循环零分配（同 Raw/SqlShapeCache.FindMatch 口径）。")]
    private static void ThrowIfContainsControlChar(string value, string paramName)
    {
        foreach (char ch in value)
        {
            if (IdentifierSafety.IsForbiddenSqlFragmentChar(ch))
                throw new ArgumentException(
                    $"SQL fragment contains forbidden control character U+{(int)ch:X4}: control characters "
                    + "can truncate or re-delimit the statement at the driver/server C layer (NUL truncation proven, ITM-584); "
                    + "line breaks and tabs are allowed. Remove the character from the fragment.", paramName);
        }
    }

    /// <summary>定义 CTE（WITH cteName AS (subquery)），子查询参数化绑定；后续主查询 FROM 该 CTE 而非实体表。
    /// <para>列名限定与 OrderBy/GroupBy 也切换为 CTE 名——子查询需输出实体全部列。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> With(string cteName, FormattableString subquery)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cteName);
        ArgumentNullException.ThrowIfNull(subquery);  // ITM-664
        var (sql, parameters) = BindFormattableString(subquery);
        // ITM-745(r20)：空 CTE 子查询生成 `AS ()` 非法 SQL——入口拒绝
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException(
                "CTE subquery must not be empty or whitespace.", nameof(subquery));
        if (_cteName is not null && !string.Equals(_cteName, cteName, StringComparison.Ordinal))
        {
            _previousCteNames = _previousCteNames is null ? [_cteName] : [.. _previousCteNames, _cteName];
        }
        _cteName = cteName;
        AddClause(QueryClauseKind.CommonTableExpression,
            $"{_quoteIdentifier(cteName)} AS ({sql}{CloseParenthesisSuffix(sql, _dialect)}", parameters);
        return this;
    }

    /// <summary>标记为拆分查询：构建 SQL 时移除 JOIN 只查根实体，JOIN 参数同步排除。
    /// <para>当前不执行导航对象装配，仅影响根查询构建。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> SplitJoinQuery()
    {
        _splitQuery = true;
        return this;
    }

    /// <summary>追加 FOR UPDATE 行锁；skipLocked 为 true 时附加 SKIP LOCKED 跳过已锁行。需在事务内使用才有意义。
    /// <para><b>SQLite 上构建期拒绝</b>（ITM-639 终态）：SQLite 没有行级锁，'FOR UPDATE'/'FOR SHARE'
    /// 是非法语法。旧形态是构建期放过、执行期由数据库报语法错；现在改为调用即抛
    /// <see cref="NotSupportedException"/>，错误定位到调用点而不是执行期。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ForUpdate(bool skipLocked = false)
    {
        ThrowIfRowLockUnsupported(nameof(ForUpdate));
        AddClause(QueryClauseKind.Lock, $"FOR UPDATE{(skipLocked ? " SKIP LOCKED" : "")}");
        return this;
    }

    /// <summary>追加 FOR SHARE 共享锁——允许并发读、阻止并发写。需在事务内使用才有意义。
    /// <para><b>SQLite 上构建期拒绝</b>：同 <see cref="ForUpdate"/>（ITM-639 终态）。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ForShare()
    {
        ThrowIfRowLockUnsupported(nameof(ForShare));
        AddClause(QueryClauseKind.Lock, "FOR SHARE");
        return this;
    }

    private void ThrowIfRowLockUnsupported(string api)
    {
        if (_dialect != SqlDialect.Sqlite) return;
        throw new NotSupportedException(
            $"{api} is not supported on SQLite: the engine has no row-level locking and rejects "
            + "'FOR UPDATE' / 'FOR SHARE' as a syntax error. Use PostgreSQL or MySQL when row locks are required, "
            + "or rely on a write transaction (BEGIN IMMEDIATE) for serialization.");
    }

    /// <summary>追加调用方负责安全性的原始 SQL 片段。不得传入不可信内容。
    /// <para><b>控制字符防线（独立审计 M1-1，breaking-behavior）</b>：拒绝 NUL 与 C0/C1/DEL
    /// 控制字符（与 <see cref="IdentifierSafety"/> 同一谓词，NUL 截断向量 ITM-584 已证——
    /// 片段含 NUL 时驱动截断语句可使后续条件失效、扩大 UPDATE 影响面）。引号/反引号不拒——
    /// Raw 的合法用途必然含它们；引号平衡与关键字检查不可判定，不在本防线内。</para>
    /// <para>ITM-645(r4) 契约登记：Raw 在 SELECT 构建中追加于 OrderBy 之后（全句尾、
    /// LIMIT 前——测试锁定的既定位置）；COUNT 构建中位于 Having 后（过滤段语义）。
    /// 组合 OrderBy+Raw 且 Raw 为 WHERE 补充形态（如 "AND deleted=0"）时页 SQL 会产
    /// 无效后缀——WHERE 补充请用 Where()，Raw 的位置语义是"尾部追加"。</para></summary>
    /// <remarks>
    /// <para><b>本入口接受调用方提供的 SQL 片段，不转义、不参数化</b>。</para>
    /// <para><b>调用方责任</b>：只传可信来源或白名单校验后的值；用户输入必须走参数化路径；
    /// 控制字符已被拒绝，引号与关键字平衡不在防线内（见 <see cref="IdentifierSafety.IsControlChar"/>）。</para>
    /// <para><b>安全替代</b>：排序列用枚举映射到固定列名，表名用白名单字典校验，值一律参数化。</para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "构建器热路径上的防线：LINQ Where+Any 分配委托+迭代器。手写循环零分配（同 SqlShapeCache.FindMatch 口径）。")]
    [MustUseReturnValue]
    public QueryBuilder<T> Raw(string literal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(literal);
        foreach (char ch in literal)
        {
            if (IdentifierSafety.IsForbiddenSqlFragmentChar(ch))
                throw new ArgumentException(
                    $"Raw SQL fragment contains forbidden control character U+{(int)ch:X4}: control characters "
                    + "can truncate or re-delimit the statement at the driver/server C layer (NUL truncation proven, ITM-584); "
                    + "line breaks and tabs are allowed. Remove the character from the fragment.", nameof(literal));
        }
        AddClause(QueryClauseKind.Raw, literal);
        return this;
    }

    /// <summary>F06（2026-12-09，P1-04）：执行期连接态标脏——含 <see cref="Raw"/> 子句的查询在
    /// <b>真正执行前</b>才通知"连接态不可信"；构建期（<see cref="ToSql"/>/快照）不置位。
    /// 原实现在 <see cref="Raw"/> 内标脏，<c>ToSql()</c> 预览、缓存键计算等纯构建路径都会
    /// 误标脏，导致下一次租出/释放白付一次连接态复位。</summary>
    internal void MarkRawSqlStateUnknownIfNeeded()
    {
        if (!HasClause(QueryClauseKind.Raw)) return;
        if (_session is { } session)
            session.MarkRawSqlStateUnknown(_conn);
        else
            _markStateUnknown?.Invoke(_conn);
    }

    /// <summary>为 SQL 附加块注释标记（业务标识/排查关联）。拒绝注释定界符与 NUL 字符。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> Tag(string name)
    {
        AddClause(QueryClauseKind.Comment, $"/* {ValidateSqlComment(name)} */");
        return this;
    }

    /// <summary>以调用方源码位置为 Tag。
    /// r19/ITM-705：只取文件名（[CallerFilePath] 是编译机绝对路径——完整路径随 SQL 注释
    /// 发送到数据库服务器会泄露内部目录结构）；行号+成员名保留排查价值。
    /// 生产环境仍建议使用 Tag(name) 传业务标识。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> TagWithCaller([CallerMemberName] string? member = null,
        [CallerFilePath] string? file = null, [CallerLineNumber] int line = 0)
        => Tag($"{System.IO.Path.GetFileName(file)}:{line} {member}");

    /// <summary>路由到只读连接（若配置了读连接工厂）。活跃事务或写操作时自动回退主连接。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ForRead() { _useReadRoute = true; return this; }

    /// <summary>强制路由回主（写）连接，撤销 <see cref="ForRead"/> 的读路由。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> ForWrite() { _useReadRoute = false; return this; }

    /// <summary>覆盖本查询的命令超时（秒）。必须为正数；仅影响当前构建器。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WithCommandTimeout(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        _commandTimeout = TimeSpan.FromSeconds(seconds);
        return this;
    }

    /// <summary>在参数绑定完成后调用 Provider 的 <see cref="DbCommand.PrepareAsync(CancellationToken)"/>。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> AsPrepared()
    {
        _prepared = true;
        return this;
    }

    /// <summary>绑定既有事务。事务必须属于本构建器的主连接，否则抛 <see cref="ArgumentException"/>。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WithTransaction(DbTransaction tran)
    {
        ArgumentNullException.ThrowIfNull(tran);
        // ITM-637：已释放事务在 Npgsql 上读 Connection 抛 ODE（Microsoft.Data.Sqlite 返 null）——
        // 统一走 SessionOperationState.IsTransactionAlive，两方言都给 ArgumentException
        if (!SessionOperationState.IsTransactionAlive(tran))
            throw new ArgumentException(
                "Cannot bind the transaction: it has been disposed (its Connection is null).", nameof(tran));
        if (!ReferenceEquals(tran.Connection, _session is { } s ? s.GetPrimaryConnectionForExecution() : _conn))
            throw new ArgumentException(
                "The transaction must belong to the QueryBuilder's primary connection.", nameof(tran));
        _transaction = tran;
        return this;
    }

    /// <summary>为查询执行启用 PalORM Activity。追踪数据不包含 SQL、参数或调用方路径。</summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WithTracing()
    {
        _tracing = true;
        return this;
    }

    /// <summary>为查询执行启用 PalORM Meter，name 作为业务维度标签（v6.0 R5 转正）。
    /// <para><b>低基数契约</b>：name 应为<b>静态业务名</b>（如 "订单查询"、"库存刷新"），
    /// 禁止拼接动态值（Id/时间戳等）——高基数会在指标后端（Prometheus 等）裂出海量时间序列。</para>
    /// <para>name 透传为 metrics tag <c>palorm.query.name</c>（Activity tracing 的 tag 集不变）；
    /// 指标维度原有 operation/provider/outcome 三维保持。</para></summary>
    [MustUseReturnValue]
    public QueryBuilder<T> WithMetrics(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains("*/", StringComparison.Ordinal) || name.Contains('\0'))
            throw new ArgumentException("Metric name contains an invalid character.", nameof(name));
        _metrics = true;
        _metricsName = name;
        return this;
    }

    /// <summary>本构建器的 SQL 方言（只读）。ITM-770(r21)：方言敏感的扩展方法（如 PG 的
    /// WhereJson）据此守卫——误用于其他方言的会话时明确失败而非生成静默错误的 SQL。</summary>
    public SqlDialect Dialect => _dialect;

    /// <summary>仅用于预览：不执行查询，返回构建好的 SQL 与参数快照（<see cref="DryRunResult"/>），用于预览/测试断言。
    /// 参数为防御性副本——修改快照参数不影响后续对同一 builder 的真实执行（ITM-511）。
    /// <para><b>P3-11 持有警示</b>：<see cref="DryRunResult.Parameters"/> 中的 <c>DbParameter</c> 是活对象，
    /// 只保证在本次调用返回值内有效——不要跨调用持有或放进长期缓存（会话复用槽可能覆盖其 Value）。</para>
    /// <para>ITM-563: 含 Set 子句时返回 UPDATE 预览（与 ExecuteUpdateAsync 实际执行一致），
    /// 不再返回丢弃 Set 的 SELECT 误导预览。</para></summary>
    public DryRunResult AsDryRun()
    {
        bool isUpdate = HasClause(QueryClauseKind.Set);
        IReadOnlyList<DbParameter> live = isUpdate ? GetUpdateParameters() : GetQueryParameters();
        // B05（2026-12-04，P2-09）：快照参数经 CopyParameterValue 复制——原仅 factory 重建
        // （Name/Value），扩展类型（NpgsqlDbType 等）在 DryRun 产物上丢失，与真实执行参数不一致。
        var snapshot = new DbParameter[live.Count];
        for (int i = 0; i < live.Count; i++)
        {
            DbParameter liveParameter = live[i];
            DbParameter copy = _paramFactory(liveParameter.ParameterName, liveParameter.Value);
            if (_copyParameter is { } copyParameter)
                copyParameter(liveParameter, copy);
            else
                copy.DbType = liveParameter.DbType;
            snapshot[i] = copy;
        }
        return new(isUpdate ? BuildUpdateSql() : BuildSql(), Array.AsReadOnly(snapshot));
    }

    /// <summary>M3-6（独立审计 A5）：取得本次执行的连接——原 ConnectionLease 自 v5.6 起
    /// 恒为借用语义（主连接与会话级复用的读连接都由会话持有，租约无资源可释放却每查询
    /// 分配一次并保留一段不可达异常处理），已退场为直传连接。同步分支零分配。</summary>
    internal ValueTask<DbConnection> AcquireExecutionConnectionAsync(bool writeOperation,
        CancellationToken cancellationToken)
    {
        // ARCH-001（2026-09-23）：并行读作用域内只读操作必须走独立连接（同一连接无法承载并发
        // reader）——作用域本身就是"我要并行读"的声明，故不要求显式 ForRead()。
        // M1（2026-12-10）：判定抽为 ConnectionRouting 纯函数，与 Extensions 版共用真值表。
        if (ConnectionRouting.ShouldUsePrimaryConnection(
            GetActiveTransaction() is not null, writeOperation, _useReadRoute, _operationState.ParallelReadsEnabled))
        {
            // FLT-5（2026-11-23）+ C7（2026-12-03）：主连接经会话取现值（若判死则异步带超时重建）。
            // 健康路径同步返回 ValueTask.FromResult(_conn)，零分配。
            return _session is { } session
                ? session.GetPrimaryConnectionForExecutionAsync(cancellationToken)
                : ValueTask.FromResult(_conn);
        }

        return AcquireRoutedConnectionAsync(cancellationToken);
    }

    /// <summary>读路由连接——来自会话级复用（不释放，归会话持有）。
    /// 抽为独立方法而非在 <see cref="AcquireExecutionConnectionAsync"/> 内 await：后者是每查询
    /// 必经的热路径，同步返回分支不应被 async 状态机包裹。</summary>
    private async ValueTask<DbConnection> AcquireRoutedConnectionAsync(CancellationToken cancellationToken)
        => await _readConnProvider!(cancellationToken).ConfigureAwait(false);

    /// <summary>上报读连接失效（READ-001，2026-09-23）：读路由下命令因<b>瞬时</b>故障失败时调用，
    /// 让会话丢弃缓存的读连接——静默掐断（NAT 超时 / LB 空闲切断、无 FIN/RST）后
    /// <c>State</c> 仍为 Open，不丢弃则后续查询复用同一条死连接。未配置读路由时零开销。</summary>
    internal ValueTask InvalidateReadConnectionAsync()
        => _readConnInvalidator is null ? default : _readConnInvalidator();

    internal DbTransaction? GetActiveTransaction()
    {
        // ITM-524: 用户经 WithTransaction 显式绑定的事务若已释放，不得静默回退到
        // 会话事务或无事务执行——那会让本应在指定事务内的写操作脱离事务。显式失效应显式失败。
        // P1-33/T7（2026-09-26）：Npgsql 已释放事务读 Connection 抛 ODE（SQLite 返 null），
        // 同一走 IsTransactionAlive 使两方言都得 InvalidOperationException 而非裸 ODE。
        if (_transaction is not null && !SessionOperationState.IsTransactionAlive(_transaction))
            throw new InvalidOperationException(
                "The transaction bound via WithTransaction has been disposed (its Connection is null); " +
                "the query would silently execute outside the intended transaction. Bind a live transaction.");
        return _transaction is not null
            ? _transaction
            : _operationState.GetActiveTransaction();
    }

    /// <summary>API-25（2026-12-05）：未初始化守卫——<c>default(QueryBuilder&lt;T&gt;)</c> 没有连接、
    /// 方言与元数据，终结符执行会在深处 NRE；读/写/聚合/多结果集内核入口统一给出明确异常。
    /// <para>P0-2（2026-12-14）：同一前置检查比对会话当前过滤开关与 builder 快照
    /// （<c>From&lt;T&gt;()</c> 时定格）——<c>IgnoreFilters()</c> 只影响之后创建的 builder，
    /// 已创建的 builder 若会话过滤状态已变则显式失败，防止静默带回软删/跨租户行。</para></summary>
    internal void ThrowIfUninitialized()
    {
        if (_conn is null && _readConnProvider is null)
            throw new InvalidOperationException(
                "This QueryBuilder is uninitialized (default(QueryBuilder<T>)); it has no connection or dialect. "
                + "Create it with session.From<T>() before executing.");
        if (_session is { } session)
        {
            if (session.SessionRentEpoch != _sessionRentEpoch)
            {
                throw new InvalidOperationException(
                    "The query builder was created during a previous rental of this pooled DataSession; "
                    + "create a new builder with From<T>() for the current rental.");
            }
            if (session.SessionIgnoreFilters != _sessionIgnoreFilters)
            {
                throw new InvalidOperationException(
                    "The session's filter state changed after this QueryBuilder was created: the builder keeps the "
                    + "filter snapshot captured at From<T>() (IgnoreFilters() applies only to builders created after it). "
                    + "Call IgnoreFilters() before From<T>() or rebuild the builder.");
            }
        }
    }

    /// <summary>A9（2026-10-01 全 API 逐项轮）：读查询命令的惰性晋升复用（PL-2 泛化）——
    /// 同 SQL 文本（形状缓存命中即同文本）+ 同连接 + 非并行读作用域时返回晋升命令
    ///（调用方负责逐位置就地写参数值与"不 Dispose 归还"）；未晋升返回 null（调用方走新建路径）。
    /// 晋升时旧命令替换即释放（单操作门禁保证无飞行 reader）。收益上限探针：
    /// KeyLookupCommandDiag（-504B/op、-2.57µs）。
    /// <para>R-UNNESTB（2026-10-02）：命中分支不再 Clear 参数集合——PG 连接串的 auto-prepare
    /// 调优（v5.0 阶段 3.1 默认开启）下，「Clear + Add 新参数实例」会让驱动沿用 prepare 时的
    /// 绑定值（探针 mergearray 变体 C 实测）。故复用命令的参数集合持久持有，命中时逐位置就地
    /// 写 Value；形状漂移则保守回退新建命令。
    /// P1-1（2026-10-12）：命中/计数/晋升逻辑收敛至 ReusableQuerySlot.TryAcquire 单一真源
    ///（直查族命令复用共用同一段判据），本方法只保留 From&lt;T&gt; 管线的并行读守卫。</para></summary>
    /// <summary>读/写查询命令的惰性晋升复用（S5 起写形态共用同一槽）——同 SQL 文本 +
    /// 同连接 + 非并行读作用域时返回晋升命令（调用方负责逐位置就地写参数值与"不 Dispose 归还"）；
    /// 未晋升返回 null（调用方走新建路径）。</summary>
    internal DbCommand? TryAcquireReusableCommand(DbConnection connection, string sql)
    {
        var slot = _querySlot;
        // 并行读作用域禁用：并发 reader 不能共用命令（各走新建 + 自持连接）
        if (slot is null || _operationState.ParallelReadsEnabled)
            return null;
        return slot.TryAcquire(connection, sql);
    }

    internal void AddDefaultFilter(string condition)
        => AddClause(QueryClauseKind.DefaultFilter, condition);

    /// <summary>带参数的默认过滤（租户）——参数编号进入统一 @p{N} 空间（ITM-401：
    /// 走 DefaultFilter 类别，与用户 WHERE 组恒 AND 组合，OrWhere 无法绕过）。</summary>
    internal void AddDefaultFilter(FormattableString condition)
    {
        var (sql, parameters) = BindFormattableString(condition);
        AddClause(QueryClauseKind.DefaultFilter, sql, parameters);
    }

    /// <summary>S5：租户过滤直绑——条件文本与单个参数（名/值）由调用方给出，跳过
    /// FormattableString 格式化与参数对象创建（执行期才物化 DbParameter）。</summary>
    internal void AddDefaultFilter(string sql, string parameterName, object? value)
        => AddSingleParameterClause(QueryClauseKind.DefaultFilter, sql, new ParameterBinding(parameterName, value));

    /// <summary>G3（2026-10-13）的共享默认过滤节点路径已由 J01（2026-12-12）移除：
    /// 软删/租户条件改存 <see cref="_softDeleteFilterCondition"/> 与
    /// <see cref="_tenantFilterCondition"/>，由 WHERE 段按当前 FROM 源生成（JOIN 下按主表名
    /// 限定）。共享节点的固定文本无法限定列名，是 ambiguous column 的结构根因。</summary>

    internal QueryBuilder<T> CloneForExecution()
    {
        var clone = new QueryBuilder<T>(new QueryBuilderContext<T>(
            _conn,
            new QueryBuilderServices<T>(_dialect, _factory, _interceptors, _paramFactory,
                _quoteIdentifier, _operationState, _resilience, _commandTimeout, _isolationLevel,
                _createArrayParameter, Session: _session,
                ResilienceGeneration: _resilienceGeneration,
                OptionsSnapshot: _optionsSnapshot,
                IsTransient: _isTransient,
                MarkConnectionStateUnknown: _markStateUnknown,
                SyncRowRead: _syncRowRead,  // S3b：克隆透传会话引用与配置快照
                SyncIo: _syncIo,
                CopyParameter: _copyParameter,
                CreateTypedArrayParameter: _createTypedArrayParameter,
                ApplyTypeHint: _applyTypeHint),
            _tableName, _columnNames, _readConnProvider, _validateColumnOrder,
            _readConnInvalidator, _readConnReturner, _querySlot,
            MapQueryColumnsByName: _mapQueryColumnsByName))
        {
            _sessionRentEpoch = _sessionRentEpoch,
            _selectColumns = _selectColumns,
            _take = _take,
            _skip = _skip,
            _takeLiteral = _takeLiteral,   // 克隆漏传会让字面量形态静默退回参数化
            _cteName = _cteName,
            _previousCteNames = _previousCteNames is null ? null : [.. _previousCteNames],
            _prepared = _prepared,
            _tracing = _tracing,
            _metrics = _metrics,
            _metricsName = _metricsName,
            _splitQuery = _splitQuery,
            _useReadRoute = _useReadRoute,
            _transaction = _transaction,
            _sensitiveMasks = _sensitiveMasks is null ? null : new Dictionary<string, string>(_sensitiveMasks),
            // J01/J02：默认过滤构建态与执行快照同步（链上已无软删/租户子句，不拷贝则克隆体丢过滤）
            _softDeleteFilterCondition = _softDeleteFilterCondition,
            _tenantFilterCondition = _tenantFilterCondition,
            _sessionTenantId = _sessionTenantId,
            _sessionIgnoreFilters = _sessionIgnoreFilters,
            _joinTenantFilter = _joinTenantFilter,
            // v4.6：同步位掩码到克隆体
            _clauseBitmask = _clauseBitmask
        };
        // v5.6：ctor 现以容量 0 起步（见 ctor 注释）。本方法是唯一绕过 AddClause 直接
        // 写 _clauses/子句参数的路径，故在此按源 Count 一次性预分配——否则以下循环
        // 会走 List 的 0→4→8→16 逐级扩容。余量不与源 builder 共享（新列表）。
        // 深拷贝参数（克隆体的参数对象必须与源隔离），但链结构本身不可变可安全共享——
        // 重建链仅为挂载拷贝后的参数列表。克隆的物化缓存置空（参数实例已不同）。
        ClauseNode? chain = null;
        foreach (QueryClause clause in MaterializeClauses())
        {
            var parameters = new List<ParameterBinding>(clause.Parameters.Count);
            foreach (ParameterBinding parameter in clause.Parameters)
            {
                parameters.Add(parameter.Eager is { } eager
                    ? new ParameterBinding(CloneEager(clone, eager), parameter.HasExplicitHint)
                    : parameter);
            }
            clone._parameterCount += parameters.Count;
            // P1-3：克隆必须保留 QualifyColumn 位——否则 With(CTE) 下同文本子句的
            // 形状比较失配，克隆体重复占用形状缓存条目。
            chain = new ClauseNode(chain,
                new QueryClause(clause.Kind, clause.Sql, parameters, clause.QualifyColumn));
        }
        clone._clauseChain = chain;
        clone._materializedClauses = null;
        // J01：主实体租户过滤参数不在链上，克隆按链重建的计数少 1——按同条件补回，
        // 保证克隆体 @pN 起始编号与源 builder 一致。
        if (_tenantFilterCondition is not null)
            clone._parameterCount += 1;
        return clone;
    }

    /// <summary>F11/P2-09：克隆 Eager 参数——factory 建新实例 + Provider 拷贝器保留扩展类型
    /// （NpgsqlDbType 等；未注入拷贝器时退回 DbType/Value 三件套语义）。</summary>
    private static DbParameter CloneEager(QueryBuilder<T> clone, DbParameter eager)
    {
        DbParameter copy = clone._paramFactory(eager.ParameterName, eager.Value);
        if (clone._copyParameter is { } copyParameter)
            copyParameter(eager, copy);
        else
            copy.DbType = eager.DbType;
        return copy;
    }

    internal void AddWhereComparison<TKey>(Expression<Func<T, TKey>> member,
        string operation, TKey value)
        => AddWhereComparison(ResolveColumn(member), operation, value,
            MemberResolver.GetColumnName<T, TKey>(member));

    /// <summary>C16（2026-10-12 审读收敛）：预解析列名形态——ToPageAsync 对同一 orderBy
    /// 先后调 AddWhereComparison 与 AddOrderBy，原各自做一次成员解析；调用方解析一次复用。
    /// <para>Q02：<paramref name="sensitiveColumn"/> 为未限定列名——键集续页比较的游标值
    /// 按该列的敏感掩码登记（WHERE 比较此前不脱敏）。</para></summary>
    internal void AddWhereComparison<TKey>(string qualifiedColumn, string operation, TKey value,
        string? sensitiveColumn = null)
        // ITM-555：键集续页条件走 DefaultFilter 类别而非 Where——AppendWhereSection 对
        // DefaultFilter 恒以 AND 拼在用户子句组括号之外（WHERE keyset AND ((A) OR (B))）。
        // 若并入 Where 组，用户 OrWhere 的 OR 优先级会使续页条件仅约束末分支，
        // 页间重复、分页不推进（ITM-401 括组根因的新入口，真库探针实测）。
        => AddKeysetComparison(qualifiedColumn, operation, value, null, null, sensitiveColumn, null);

    /// <summary>成员表达式 → 限定列名（C16：暴露给 ToPageAsync 单次解析复用）。</summary>
    internal string ResolveColumn<TKey>(Expression<Func<T, TKey>> member)
        => GetQualifiedColumnName(member);

    /// <summary>列名 → 限定列名（已解析列名的复用形态，避免 ToPageAsync 对表达式二次解析）。</summary>
    internal string ResolveQualifiedColumn(string columnName)
        => $"{_quoteIdentifier(_cteName ?? _tableName)}.{_quoteIdentifier(columnName)}";

    /// <summary>Q1（2026-12-15）：键集续页谓词——单排序键与完整双键（排序键 + 主键）共用。
    /// 双键形如 <c>(grp &gt; @a OR (grp = @a AND id &gt; @b))</c>（降序同步翻转两列方向），
    /// 整体括组后经 DefaultFilter 与其他条件取交（AND），同值组中间切开不再漏行。</summary>
    internal void AddKeysetComparison(
        string qualifiedOrderColumn, string operation, object? orderValue,
        string? qualifiedTieColumn, object? tieValue,
        string? sensitiveOrderColumn, string? sensitiveTieColumn)
    {
        if (sensitiveOrderColumn is not null
            && GetColumnValueConverter(sensitiveOrderColumn) is { } orderConverter)
        {
            orderValue = orderConverter.ToProvider(orderValue);
        }
        if (qualifiedTieColumn is null)
        {
            ParameterBinding parameter = CreateBinding(orderValue, sensitiveColumn: sensitiveOrderColumn);
            AddClause(QueryClauseKind.DefaultFilter,
                $"{qualifiedOrderColumn} {operation} {parameter.Name}", [parameter], qualifyColumn: true);
            return;
        }
        if (sensitiveTieColumn is not null
            && GetColumnValueConverter(sensitiveTieColumn) is { } tieConverter)
        {
            tieValue = tieConverter.ToProvider(tieValue);
        }
        ParameterBinding orderParameter = CreateBinding(orderValue, 0, sensitiveOrderColumn);
        ParameterBinding tieParameter = CreateBinding(tieValue, 1, sensitiveTieColumn);
        AddClause(QueryClauseKind.DefaultFilter,
            $"({qualifiedOrderColumn} {operation} {orderParameter.Name} OR "
            + $"({qualifiedOrderColumn} = {orderParameter.Name} AND "
            + $"{qualifiedTieColumn} {operation} {tieParameter.Name}))",
            [orderParameter, tieParameter], qualifyColumn: true);
    }

    internal void AddOrderBy<TKey>(Expression<Func<T, TKey>> member, bool descending)
        => AddOrderByProperty(MemberResolver.GetMemberName(member), descending);

    internal void AddOrderBy(string qualifiedColumn, bool descending)
        => AddClause(QueryClauseKind.OrderBy,
            $"{(HasClause(QueryClauseKind.OrderBy) ? ", " : "ORDER BY ")}" +
            $"{qualifiedColumn}{(descending ? " DESC" : "")}", qualifyColumn: true);

    /// <summary>属性名形态的 ORDER BY 子句——文本按 (实体, 方言, FROM 源, 属性, 方向, 续排位)
    /// 记忆化（2026-10-31 极致性能轮）：排序键的成分全部来自编译期注册表与字面量，同输入恒同输出；
    /// 命中路径零 QuoteIdentifier 扫描与零字符串拼接（实测每次 OrderBy 构建省约 240B 与 ~200ns）。
    /// 未命中路径构建的文本与原内联形态逐字节一致（快照锁定）。</summary>
    internal void AddOrderByProperty(string propertyName, bool descending)
    {
        bool continueClause = HasClause(QueryClauseKind.OrderBy);
        var key = new QueryBuilderShared.OrderByClauseKey(
            typeof(T), _dialect, _cteName ?? _tableName, propertyName, descending, continueClause);
        string? cached = QueryBuilderShared.OrderByClauseText.TryGetValue(key, out string? text) ? text : null;
        if (cached is null)
        {
            string prefix = continueClause ? ", " : "ORDER BY ";
            cached = $"{prefix}{GetQualifiedColumnName(propertyName)}{(descending ? " DESC" : "")}";
            QueryBuilderShared.TryAddOrderByClauseText(key, cached);
        }
        AddClause(QueryClauseKind.OrderBy, cached, qualifyColumn: true);
    }

    /// <summary>查询参数绑定（延迟物化形态）——执行热路径消费；LIMIT/OFFSET 追加与子句参数
    /// 组合成新数组（子句参数表可能是单贡献者快路径的直引用，不得就地变异）。
    /// M2.7（2026-10-31 极致性能轮）：LIMIT 片段直接写入组合数组，去掉中间 limitBindings
    /// 小数组（每次带 Take/Skip 的查询省一次 32~48B 分配与一次拷贝）。</summary>
    internal IReadOnlyList<ParameterBinding> GetQueryParameterBindings()
    {
        IReadOnlyList<ParameterBinding> parameters = GetParametersForKinds(
            _splitQuery ? QueryClauseKinds.QuerySplit : QueryClauseKinds.Query);
        int limitCount = LimitBindingCount;
        if (limitCount == 0) return ValidateParameterBudget(parameters);
        if (parameters.Count == 0)
        {
            var limitOnly = new ParameterBinding[limitCount];
            FillLimitBindings(limitOnly);
            return ValidateParameterBudget(limitOnly);
        }
        var combined = new ParameterBinding[parameters.Count + limitCount];
        for (int i = 0; i < parameters.Count; i++)
            combined[i] = parameters[i];
        FillLimitBindings(combined.AsSpan(parameters.Count));
        return ValidateParameterBudget(combined);
    }

    internal IReadOnlyList<ParameterBinding> GetCountParameterBindings()
        => ValidateParameterBudget(GetParametersForKinds(_splitQuery ? QueryClauseKinds.CountSplit : QueryClauseKinds.Count));

    internal IReadOnlyList<ParameterBinding> GetUpdateParameterBindings()
        => ValidateParameterBudget(GetParametersForKinds(QueryClauseKinds.Update));

    /// <summary>DELETE 参数路由：DefaultFilter + Where + Raw（无 Set）。
    /// 与 <see cref="GetUpdateParameterBindings"/> 同源，只在语句类型上不同。</summary>
    internal IReadOnlyList<ParameterBinding> GetDeleteParameterBindings()
        => ValidateParameterBudget(GetParametersForKinds(QueryClauseKinds.Delete));

    /// <summary>Q03：最终绑定清单的协议预算校验。早期 WhereIn 守卫可能看不到随后追加的
    /// LIMIT/OFFSET 或另一子句参数；所有终结入口在发送命令前统一按实际清单计数。</summary>
    private IReadOnlyList<ParameterBinding> ValidateParameterBudget(IReadOnlyList<ParameterBinding> parameters)
    {
        int limit = SqlLimits.MaxBindParametersFor(_dialect);
        if (parameters.Count > limit)
        {
            throw new ArgumentException(
                $"The query binds {parameters.Count} parameters, exceeding the {limit} bind-parameter limit for " +
                $"{_dialect.GetName()}. Reduce the parameter count or split the query into batches.");
        }
        return parameters;
    }

    /// <summary>物化后的查询参数视图（DryRun/测试/管道等非热路径；执行热路径用 bindings）。</summary>
    internal IReadOnlyList<DbParameter> GetQueryParameters()
        => QueryBuilderShared.Materialize(GetQueryParameterBindings(), _paramFactory);

    internal IReadOnlyList<DbParameter> GetCountParameters()
        => QueryBuilderShared.Materialize(GetCountParameterBindings(), _paramFactory, _copyParameter);

    internal IReadOnlyList<DbParameter> GetUpdateParameters()
        => QueryBuilderShared.Materialize(GetUpdateParameterBindings(), _paramFactory);

    internal string BuildCountSql()
    {
        // ITM-642(r4)：Set 守卫对齐 BuildSql——`.Set().ToPageAsync()` 原本 COUNT 先真实
        // 执行（一轮 DB 往返+事务回滚）后页构建才抛，构建期拒绝消除无效往返。
        if (HasClause(QueryClauseKind.Set))
            throw new InvalidOperationException(
                "This builder has Set() clauses; COUNT would silently discard them. " +
                "Use ExecuteNonQueryAsync for UPDATE, or remove Set() for COUNT/paging.");
        // S08a（2026-12-10）：COUNT SQL 接入形状缓存（BuildKind=1）——与 SELECT 共享桶哈希、
        // 靠 BuildKind 区分；命中核对含子句序列与字段包，碰撞只回落重建不产出错误 SQL。
        var countFields = new SqlShapeCache.ShapeFields(
            _dialect, _splitQuery, HasTake: false, HasSkip: false,
            _tableName, _cteName, TakeLiteral: 0, typeof(T), _parameterCount, BuildKind: 1,
            DefaultFilterFlags: DefaultFilterFlags);
        int countHash = ComputeShapeHash(literalTake: 0);
        if (SqlShapeCache.FindMatch(countHash, _clauseChain, countFields) is { } cachedCountSql)
            return cachedCountSql;
        var sb = new ValueStringBuilder(stackalloc char[384]);
        try
        {
            AppendComments(ref sb);
            AppendCtes(ref sb);
            sb.Append("SELECT COUNT(*) FROM (SELECT 1 FROM ");
            sb.Append(_quoteIdentifier(_cteName ?? _tableName));
            sb.Append(' ');
            if (!_splitQuery) AppendClauses(ref sb, QueryClauseKind.Join);
            AppendWhereSection(ref sb);
            AppendClauses(ref sb, QueryClauseKind.GroupBy);
            AppendClauses(ref sb, QueryClauseKind.Having);
            // ITM-609：Raw 子句进 Count——与 BuildSql 的过滤语义对齐，否则 .Raw("AND deleted=0")
            // 后 ToPageAsync 的页查询生效而 Total 虚高（Raw 在 BuildSql 中位于 Having/OrderBy 后）。
            AppendClauses(ref sb, QueryClauseKind.Raw);
            sb.Append(") AS count_source");
            sb.TrimEnd();
            string builtCountSql = sb.ToString();
            SqlShapeCache.Add(countHash, MaterializeClauses(), countFields, builtCountSql);
            return builtCountSql;
        }
        finally { sb.Dispose(); }  // 构建中途异常时归还池数组；ToString 已释放则为幂等 no-op
    }

    /// <summary>API-19：builder 聚合 SQL 单一定义点（六终结符共享）。派生表外层聚合：
    /// <c>SELECT FN(col) FROM (SELECT col FROM table [默认过滤+Where+Raw]) AS agg_source</c>。
    /// 只支持 Where/Raw 用户子句——其余子句与执行修饰符在 <see cref="ThrowIfAggregateUnsupported"/>
    /// 显式拒绝（会改变聚合基数或偏离 session 聚合语义）。</summary>
    internal string BuildAggregateSql(string function, string? propertyName)
    {
        ThrowIfAggregateUnsupported();
        // S08a（2026-12-10）：聚合 SQL 接入形状缓存（BuildKind=2，函数+列进 AggregateSpec）
        var aggregateFields = new SqlShapeCache.ShapeFields(
            _dialect, _splitQuery, HasTake: false, HasSkip: false,
            _tableName, _cteName, TakeLiteral: 0, typeof(T), _parameterCount,
            BuildKind: 2, AggregateSpec: function + ":" + (propertyName ?? ""),
            DefaultFilterFlags: DefaultFilterFlags);
        int aggregateHash = ComputeShapeHash(literalTake: 0);
        if (SqlShapeCache.FindMatch(aggregateHash, _clauseChain, aggregateFields) is { } cachedAggregateSql)
            return cachedAggregateSql;
        var sb = new ValueStringBuilder(stackalloc char[384]);
        try
        {
            AppendComments(ref sb);
            sb.Append("SELECT ");
            sb.Append(function);
            sb.Append('(');
            if (propertyName is null)
            {
                sb.Append("1");
            }
            else
            {
                // 外层引用派生表列名（裸列名），内层用限定列名（派生表列名取自 SELECT 列名）。
                sb.Append(_quoteIdentifier(MemberResolver.GetColumnName<T>(propertyName)));
            }
            sb.Append(") FROM (SELECT ");
            sb.Append(propertyName is null
                ? "1"
                : _quoteIdentifier(_tableName) + "." + _quoteIdentifier(MemberResolver.GetColumnName<T>(propertyName)));
            sb.Append(" FROM ");
            sb.Append(_quoteIdentifier(_tableName));
            sb.Append(' ');
            AppendWhereSection(ref sb);
            AppendClauses(ref sb, QueryClauseKind.Raw);
            sb.Append(") AS agg_source");
            sb.TrimEnd();
            string builtAggregateSql = sb.ToString();
            SqlShapeCache.Add(aggregateHash, MaterializeClauses(), aggregateFields, builtAggregateSql);
            return builtAggregateSql;
        }
        finally { sb.Dispose(); }
    }

    /// <summary>API-19：builder Any 的 EXISTS 语义（LIMIT 1，避免全表 COUNT）。</summary>
    internal string BuildAnySql()
    {
        ThrowIfAggregateUnsupported();
        // S08a（2026-12-10）：Any SQL 接入形状缓存（BuildKind=3）
        var anyFields = new SqlShapeCache.ShapeFields(
            _dialect, _splitQuery, HasTake: false, HasSkip: false,
            _tableName, _cteName, TakeLiteral: 0, typeof(T), _parameterCount, BuildKind: 3,
            DefaultFilterFlags: DefaultFilterFlags);
        int anyHash = ComputeShapeHash(literalTake: 0);
        if (SqlShapeCache.FindMatch(anyHash, _clauseChain, anyFields) is { } cachedAnySql)
            return cachedAnySql;
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            AppendComments(ref sb);
            sb.Append("SELECT 1 FROM ");
            sb.Append(_quoteIdentifier(_tableName));
            sb.Append(' ');
            AppendWhereSection(ref sb);
            AppendClauses(ref sb, QueryClauseKind.Raw);
            sb.Append(" LIMIT 1");
            sb.TrimEnd();
            string builtAnySql = sb.ToString();
            SqlShapeCache.Add(anyHash, MaterializeClauses(), anyFields, builtAnySql);
            return builtAnySql;
        }
        finally { sb.Dispose(); }
    }

    /// <summary>API-19 聚合守卫：Set 子句与会变更聚合基数的子句/修饰符显式拒绝，
    /// 与 session 聚合（单值标量、无分组/排序概念）的语义对齐。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "构建期守卫热路径：LINQ Where+Any 分配委托+迭代器；手写循环零分配（同 ThrowIfContainsControlChar 口径）。")]
    internal void ThrowIfAggregateUnsupported()
    {
        if (HasClause(QueryClauseKind.Set))
            throw new InvalidOperationException(
                "This builder has Set() clauses; aggregate terminals would silently discard them. "
                + "Use ExecuteUpdateAsync for UPDATE, or remove Set() for aggregates.");
        QueryClauseKind[] unsupported =
        [
            QueryClauseKind.Join, QueryClauseKind.GroupBy, QueryClauseKind.Having,
            QueryClauseKind.OrderBy, QueryClauseKind.Lock, QueryClauseKind.Window,
            QueryClauseKind.CommonTableExpression,
        ];
        foreach (QueryClauseKind kind in unsupported)
        {
            if (HasClause(kind))
                throw new NotSupportedException(
                    $"Builder aggregate terminals do not support {kind} clauses; they would change the aggregation basis. "
                    + "Remove the clause, or run the query and aggregate the result set yourself.");
        }
        if (HasIgnoredExecutionModifiers)
            throw new NotSupportedException(
                "Builder aggregate terminals do not support Take/Skip/Select/SplitJoinQuery modifiers; "
                + "they would be silently ignored.");
    }

    internal IReadOnlyList<ParameterBinding> GetAggregateParameterBindings()
        => ValidateParameterBudget(GetParametersForKinds(QueryClauseKinds.Aggregate));

    internal string BuildUpdateSql()
    {
        if (!HasClause(QueryClauseKind.Set))
            throw new InvalidOperationException("ExecuteNonQueryAsync requires at least one Set clause.");
        if (HasClause(QueryClauseKind.CommonTableExpression))
            throw new NotSupportedException("CTE is not supported by the current UPDATE builder.");
        // ITM-522: UPDATE 构建只消费 Set/Where/Raw——Join/OrderBy/Lock/Window 会被静默丢弃，
        // 让调用方误以为已生效。与 CTE 守卫并列，显式拒绝这些不受支持的子句。
        // ITM-623：GroupBy/Having 同属"会被静默丢弃"（构建输出无这两类）——一并显式拒绝。
        if (HasClause(QueryClauseKind.Join) || HasClause(QueryClauseKind.OrderBy)
            || HasClause(QueryClauseKind.Lock) || HasClause(QueryClauseKind.Window)
            || HasClause(QueryClauseKind.GroupBy) || HasClause(QueryClauseKind.Having))
            throw new NotSupportedException(
                "UPDATE does not support Join/OrderBy/Lock/Window/GroupBy/Having clauses; they would be silently dropped. " +
                "Remove them, or express the filter via Where.");
        // r8-D1(P1)：Take/Skip 是字段非子句位掩码，守卫族结构性看不见——静默丢弃 LIMIT
        // 会扩大更新范围（用户期望限 N 行实为全量匹配行），比其他子句丢弃后果更重
        if (_take > 0 || _skip > 0)
            throw new NotSupportedException(
                "UPDATE does not support Take/Skip; the LIMIT would be silently dropped and widen the affected rows. " +
                "Use Where() to bound the update, or BulkUpdateAsync for row-by-row.");
        // DIG-E4（2026-11-24）：与 DELETE 的 HasIgnoredExecutionModifiers 同口径——Select/
        // AsSplitQuery 在 UPDATE 路径同样静默丢弃，此前只拒 Take/Skip。
        if (_selectColumns is not null || _splitQuery)
            throw new NotSupportedException(
                "UPDATE does not support Select/SplitJoinQuery; they would be silently dropped. " +
                "Use ExecuteUpdateAsync with the full entity mapping, or remove the modifier.");
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            AppendComments(ref sb);
            sb.Append("UPDATE ");
            sb.Append(_quoteIdentifier(_tableName));
            sb.Append(' ');
            AppendClauses(ref sb, QueryClauseKind.Set);
            AppendWhereSection(ref sb);
            AppendClauses(ref sb, QueryClauseKind.Raw);
            sb.TrimEnd(); return sb.ToString();
        }
        finally { sb.Dispose(); }
    }

    /// <summary>构建删除语句：物理实体为 <c>DELETE FROM</c>，[SoftDelete] 实体改写成
    /// <c>UPDATE deleted_at = CURRENT_TIMESTAMP</c>（与 <c>DeleteAsync</c> 同语义，不产生物理删除）。
    /// <para><b>Where 必填</b>：默认过滤（软删/租户）不计入用户子句，表级清空必须显式表达，
    /// 与 Take/Skip 守卫同源——静默扩大影响面是本项目拒绝的失败形态。清表请用
    /// <c>ExecuteAsync</c> 写显式语句。</para>
    /// <para><b>子句守卫</b>：与 <see cref="BuildUpdateSql"/> 同构。CTE/Join/OrderBy/Lock/Window/
    /// GroupBy/Having 在构建输出里不存在，静默丢弃会让调用方误以为过滤已生效。MySQL 的
    /// <c>DELETE ... ORDER BY ... LIMIT</c> 不在支持面内：跨方言不一致，且"删前 N 行"需要
    /// 调用方用 Where 显式表达。</para>
    /// <para><b>默认过滤</b>：WHERE 段由 <see cref="AppendWhereSection"/> 注入，软删与租户条件
    /// 自动前置，用户 OR 无法绕过（与 SELECT/UPDATE 同一机制）。</para></summary>
    internal string BuildDeleteSql()
    {
        if (HasClause(QueryClauseKind.Set))
            throw new InvalidOperationException(
                "ExecuteDeleteAsync does not accept Set clauses; DELETE has no SET section. " +
                "Use ExecuteNonQueryAsync for UPDATE, or remove Set() for DELETE.");
        if (!HasClause(QueryClauseKind.Where))
            throw new InvalidOperationException(
                "ExecuteDeleteAsync requires at least one Where clause; deleting every row must be explicit. " +
                "Add Where(), or use ExecuteAsync with an explicit statement to clear the table.");
        if (HasClause(QueryClauseKind.CommonTableExpression))
            throw new NotSupportedException("CTE is not supported by the current DELETE builder.");
        if (HasClause(QueryClauseKind.Join) || HasClause(QueryClauseKind.OrderBy)
            || HasClause(QueryClauseKind.Lock) || HasClause(QueryClauseKind.Window)
            || HasClause(QueryClauseKind.GroupBy) || HasClause(QueryClauseKind.Having))
            throw new NotSupportedException(
                "DELETE does not support Join/OrderBy/Lock/Window/GroupBy/Having clauses; they would be silently dropped. " +
                "Remove them, or express the filter via Where.");
        if (HasIgnoredExecutionModifiers)
            throw new NotSupportedException(
                "DELETE does not support Take/Skip/Select/SplitJoinQuery; they would be silently dropped " +
                "and widen the affected rows. Use Where() to bound the deletion, or BulkDeleteAsync for key lists.");
        // [SoftDelete] 实体与 DataSession.DeleteAsync 同语义：改写成 UPDATE deleted_at。
        // 默认过滤里的 "deleted_at IS NULL" 天然构成幂等条件（重复删除返回 0 行）。
        bool isSoftDelete = PalORM_Runtime.EntityFeatures.TryGetValue(typeof(T), out EntityFeatures features)
            && (features & EntityFeatures.SoftDelete) != 0;
        var sb = new ValueStringBuilder(stackalloc char[128]);
        try
        {
            AppendComments(ref sb);
            if (isSoftDelete)
            {
                sb.Append("UPDATE ");
                sb.Append(_quoteIdentifier(_tableName));
                sb.Append(" SET ");
                sb.Append(_quoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(typeof(T))));
                sb.Append(" = ");
                sb.Append(CurrentTimestampExpressionFor(_dialect));
                sb.Append(' ');
            }
            else
            {
                sb.Append("DELETE FROM ");
                sb.Append(_quoteIdentifier(_tableName));
                sb.Append(' ');
            }
            // M6：软删条件恒保留（与 DeleteAsync 同语义），即使 IgnoreFilters 跳过了默认过滤注入。
            // 默认过滤缺失时手动补 deleted_at IS NULL，保证幂等（重复删除返回 0 行）。
            // J01：软删过滤条件改存构建态字段，由 WHERE 段生成——判定同源改字段。
            if (isSoftDelete && _softDeleteFilterCondition is null)
            {
                sb.Append("WHERE ");
                sb.Append(_quoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(typeof(T))));
                sb.Append(" IS NULL");
                if (HasClause(QueryClauseKind.Where))
                {
                    sb.Append(" AND (");
                    AppendUserWhereClauses(ref sb);
                    sb.TrimEnd();
                    sb.Append(')');
                }
                sb.Append(' ');
            }
            else
            {
                AppendWhereSection(ref sb);
            }
            AppendClauses(ref sb, QueryClauseKind.Raw);
            sb.TrimEnd(); return sb.ToString();
        }
        finally { sb.Dispose(); }
    }

    /// <summary>软删改写使用的时间表达式。三方言当前同值，仍按方言分支以满足 G31
    /// 方言感知门禁；未来某方言分化时只改这一处。</summary>
    private static string CurrentTimestampExpressionFor(SqlDialect dialect) => dialect switch
    {
        SqlDialect.MySql => "CURRENT_TIMESTAMP",
        SqlDialect.PostgreSql => "CURRENT_TIMESTAMP",
        SqlDialect.Sqlite => "CURRENT_TIMESTAMP",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    /// <summary>构建 SQL 预览（含参数）。等同于 AsDryRun().Sql，但不创建 DryRunResult。
    /// 含 Set 子句时返回 UPDATE 预览（ITM-563）。DELETE 预览暂无等价入口——
    /// <see cref="BuildDeleteSql"/> 为 internal，需要预览请用 <c>AsDryRun</c> 的 UPDATE 形态
    /// 或直接在测试中反射调用。</summary>
    public string ToSql() => HasClause(QueryClauseKind.Set) ? BuildUpdateSql() : BuildSql();

    /// <summary>SQL 形状哈希——<see cref="BuildSql"/> 的缓存桶选择的唯一真源（F01，2026-12-04）。
    /// <para>哈希只用于分桶，碰撞表现为一次缓存 miss（良性）——概率与 <see cref="SqlShapeCache"/>
    /// 一致（同 HashCode 机制），且形状哈希在桶选择中仅作命名空间，不做 SQL 复用核对。</para></summary>
    internal int ComputeShapeHash()
    {
        int literalTake = LiteralTakeValue;
        return ComputeShapeHash(literalTake);
    }

    private int ComputeShapeHash(int literalTake)
    {
        int shapeHash = System.HashCode.Combine(17, _tableName, typeof(T));
        shapeHash = System.HashCode.Combine(shapeHash, _clauseChain?.ClausesHash ?? 0);
        if (_cteName is not null) shapeHash = System.HashCode.Combine(shapeHash, _cteName);
        if (_splitQuery) shapeHash = System.HashCode.Combine(shapeHash, true);
        if (_take.HasValue) shapeHash = System.HashCode.Combine(shapeHash, true);
        if (!_take.HasValue && _skip.HasValue) shapeHash = System.HashCode.Combine(shapeHash, true);
        if (literalTake != 0) shapeHash = System.HashCode.Combine(shapeHash, literalTake);
        if (_parameterCount != 0) shapeHash = System.HashCode.Combine(shapeHash, _parameterCount);
        // J01：主实体默认过滤位进哈希（子句链已不再承载软删/租户条件，见 ShapeFields）
        byte defaultFilterFlags = DefaultFilterFlags;
        if (defaultFilterFlags != 0) shapeHash = System.HashCode.Combine(shapeHash, defaultFilterFlags);
        return System.HashCode.Combine(shapeHash, _dialect);
    }

    /// <summary>J01：主实体默认过滤位（与 <see cref="SqlShapeCache.ShapeFields.DefaultFilterFlags"/> 同源）。</summary>
    private byte DefaultFilterFlags
        => (byte)((_softDeleteFilterCondition is not null ? 1 : 0)
            | (_tenantFilterCondition is not null ? 2 : 0));

    /// <summary>按 QueryClauseKind 构建完整 SQL，调用顺序不再决定 SQL 语法顺序。
    /// <para>SplitQuery 当前只构建根查询并移除 JOIN，不执行导航对象装配。</para></summary>
    internal string BuildSql()
    {
        // ITM-563：SELECT 构建拒绝 Set 子句（ITM-522 的反向对称）——`Set(...).ToListAsync()`
        // 静默丢 Set 误导；`Set+Where` 的 AsDryRun/ToSql 会返回 SELECT 预览而非 UPDATE。
        // UPDATE 请走 ExecuteNonQueryAsync（BuildUpdateSql 独立路径，不受此守卫影响）。
        if (HasClause(QueryClauseKind.Set))
            throw new InvalidOperationException(
                "This builder has Set() clauses; SELECT execution/preview would silently discard them. " +
                "Use ExecuteNonQueryAsync for UPDATE, or remove Set() for SELECT.");
        // T5c SQL 文本缓存：BuildSql 输出由「子句 Sql 文本序列 + _splitQuery + LIMIT/OFFSET 形状」
        // 决定——参数化形状的 Take/Skip 值经 @pN 绑定不进文本；First/Single 族的字面量形状
        // 把值内联进文本（LiteralTakeValue），该值必须进键。
        // 命中核对是全量的（子句序列值相等 + 字段包值相等），哈希碰撞不会产出错误 SQL；
        // 带显式投影（Select）的预览不走缓存（投影列集由调用方决定）。
        // 方言参与键与哈希（理由见 ShapeFields 文档）。
        int literalTake = LiteralTakeValue;
        // H14（2026-12-03）：_parameterCount 纳入形状键与哈希，避免带 LIMIT/OFFSET 占位符编号
        // （从 _parameterCount 起排）的查询因参数数不同而撞同一缓存 SQL。
        var shapeFields = new SqlShapeCache.ShapeFields(
            _dialect, _splitQuery, _take.HasValue, !_take.HasValue && _skip.HasValue,
            _tableName, _cteName, literalTake, typeof(T), _parameterCount,
            DefaultFilterFlags: DefaultFilterFlags);
        int shapeHash = ComputeShapeHash(literalTake);
        if (_selectColumns is null)
        {
            // OPT-4（2026-12-03）：直接沿 _clauseChain 链表查表，命中路径零 MaterializeClauses() 数组分配
            string? cachedSql = SqlShapeCache.FindMatch(shapeHash, _clauseChain, shapeFields);
            if (cachedSql is not null)
                return cachedSql;
        }
        var sb = new ValueStringBuilder(stackalloc char[512]);
        try
        {
            AppendComments(ref sb);
            AppendCtes(ref sb);
            sb.Append("SELECT ");
            AppendSelectColumns(ref sb);
            AppendWindowClauses(ref sb);
            sb.Append(" FROM ");
            sb.Append(_quoteIdentifier(_cteName ?? _tableName));
            sb.Append(' ');
            if (!_splitQuery) AppendClauses(ref sb, QueryClauseKind.Join);
            AppendWhereSection(ref sb);
            AppendClauses(ref sb, QueryClauseKind.GroupBy);
            AppendClauses(ref sb, QueryClauseKind.Having);
            AppendClauses(ref sb, QueryClauseKind.OrderBy);
            AppendClauses(ref sb, QueryClauseKind.Raw);
            // OPT-12（2026-12-03）：直接写入外层 VSB，消除 BuildLimitClause 的临时 string 分配
            AppendLimitClause(ref sb);
            sb.Append(' ');
            AppendClauses(ref sb, QueryClauseKind.Lock);
            // v4.4：先 TrimEnd 再 ToString，省 1 次 string 分配（TrimEnd 前已用 VSB 原地裁剪）
            sb.TrimEnd();
            string built = sb.ToString();
            if (_selectColumns is null)
            {
                SqlShapeCache.Add(shapeHash, MaterializeClauses(), shapeFields, built);
            }
            return built;
        }
        finally { sb.Dispose(); }
    }

    /// <summary>追加 SELECT 子句的列列表：显式列 vs 全列（带表名前缀）。
    /// <para><b>v5.6 缓存</b>：全列形态的输入（表名 + 列名数组 + 方言引用规则）全部来自
    /// 编译期注册表，同一 (Type, Dialect) 恒产出同一字符串，故按 (Type, Dialect) 缓存。
    /// 命中路径为 O(1) 查找且零分配；未命中才逐列 QuoteIdentifier 构建
    /// （4 列实体实测省 5 次引用分配，约 280B）。</para>
    /// <para>本路径需要<b>表名限定</b>（JOIN 下防 ambiguous column，ITM-641），故走
    /// <see cref="QualifiedColumnSlots{T}"/>（F2a）——它与 GetAllAsync 用的
    /// 裸列清单缓存值不同，不可混用。</para>
    /// <para>带 CTE 或显式投影时不走缓存：前者的限定名是 CTE 名而非表名，
    /// 后者的列集由调用方决定。</para></summary>
    private void AppendSelectColumns(ref ValueStringBuilder sb)
    {
        if (_selectColumns is not null)
        {
            // ITM-622：构建时限定（sourceName 为当前 FROM 源）
            string source = _cteName ?? _tableName;
            for (int index = 0; index < _selectColumns.Length; index++)
            {
                if (index > 0) sb.Append(", ");
                sb.Append(_quoteIdentifier(source));
                sb.Append('.');
                sb.Append(_quoteIdentifier(_selectColumns[index]));
            }
            return;
        }
        if (_cteName is null)
        {
            sb.Append(GetQualifiedColumnList());
            return;
        }
        // 有 CTE：限定名为 CTE 名，与缓存的表名限定形态不同，逐列构建
        string quotedCte = _quoteIdentifier(_cteName);
        for (int index = 0; index < _columnNames.Count; index++)
        {
            if (index > 0) sb.Append(", ");
            sb.Append(quotedCte);
            sb.Append('.');
            sb.Append(_quoteIdentifier(_columnNames[index]));
        }
    }

    /// <summary>取本实体本方言的表名限定列清单，走闭式泛型静态槽（F2a，2026-11-06）。
    /// <para>BuildSql 命中必走的一次 <c>(Type, SqlDialect)</c> ConcurrentDictionary 读迁为
    /// 按 T 分片的定长数组槽：命中路径 = 一次数组读 + 一次不可变槽引用读，零哈希、零元组
    /// 装箱、零 CD 同步。未命中时先构建再发布；QueryBuilder 是 struct，lambda 不能捕获
    /// <c>this</c>（CS1673），故构建留在实例方法、发布走槽的 <c>Set</c>。</para>
    /// <para>并发下同一 (T, Dialect) 可能被构建多次，只有首个值进入槽；冗余构建的代价是
    /// 每键一次的少量分配，正确性无影响（与迁移前的字典口径一致）。</para></summary>
    private string GetQualifiedColumnList()
    {
        if (QualifiedColumnSlots<T>.TryGet(_dialect, out string cached))
            return cached;
        string built = BuildQualifiedColumnList();
        QualifiedColumnSlots<T>.Set(_dialect, built);
        return built;
    }

    /// <summary>逐列构建限定列清单——仅缓存未命中时执行。</summary>
    private string BuildQualifiedColumnList()
    {
        string quotedSource = _quoteIdentifier(_tableName);
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            for (int index = 0; index < _columnNames.Count; index++)
            {
                if (index > 0) sb.Append(", ");
                sb.Append(quotedSource);
                sb.Append('.');
                sb.Append(_quoteIdentifier(_columnNames[index]));
            }
            return sb.ToString();
        }
        finally { sb.Dispose(); }
    }

    /// <summary>追加窗口函数列——出现在 SELECT 列表后段（与普通列以逗号分隔）。</summary>
    private void AppendWindowClauses(ref ValueStringBuilder sb)
    {
        foreach (QueryClause window in MaterializeClauses())
        {
            if (window.Kind != QueryClauseKind.Window) continue;
            sb.Append(", ");
            sb.Append(window.Sql);
        }
    }

    internal static string FormatFormattableSql(
        FormattableString sql, int baseIndex, SqlDialect dialect)
        => FormattableSqlFormatter.FormatCached(sql.Format, baseIndex, sql.ArgumentCount, dialect);

    private QueryBuilder<T> AddJoin<TJoin>(string joinType, FormattableString onClause)
        where TJoin : class, new()
    {
        ArgumentNullException.ThrowIfNull(onClause);  // ITM-664
        string joinTable = GetRegisteredTableName(typeof(TJoin));
        var (sql, parameters) = BindFormattableString(onClause);
        // ITM-757(r21)：空/空白 ON 生成 `JOIN t ON ()` 非法 SQL 晚失败——入口拒绝
        //（与 Where/OrWhere/Having/With 的 ITM-745 守卫同族，Join 一族此前漏覆盖）。
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException(
                "JOIN ON clause must not be empty or whitespace; an empty clause produces invalid SQL.", nameof(onClause));
        string onExpression = AppendJoinedEntityFilters<TJoin>(joinType, joinTable, sql);
        AddClause(QueryClauseKind.Join,
            $"{joinType} JOIN {_quoteIdentifier(joinTable)} ON ({onExpression}{CloseParenthesisSuffix(onExpression, _dialect)}", parameters);
        return this;
    }

    /// <summary>J02（2026-12-12）：被连接实体的默认过滤注入 ON——软删条件与租户条件都限定到
    /// JOIN 表名；租户参数复用主实体过滤的同一参数名
    ///（<see cref="QueryBuilderShared.TenantFilterParameterName"/>），不占 @pN 编号（参数集合由
    /// <see cref="GetParametersForKinds"/> 统一注入，见 <see cref="_joinTenantFilter"/>）。
    /// <para><b>为什么放 ON 而不是 WHERE</b>（决策 10）：LEFT JOIN 把被连接表的过滤放 WHERE
    /// 会退化为内连接、丢失保留侧左行；ON 条件对 INNER 与 LEFT 都是正确语义。</para>
    /// <para><b>RIGHT JOIN 拒绝</b>：RIGHT JOIN 的保留侧是被连接表，ON 无法过滤保留行——
    /// 任一侧存在默认过滤时显式抛 <see cref="NotSupportedException"/>，不静默错语义。</para></summary>
    private string AppendJoinedEntityFilters<TJoin>(string joinType, string joinTable, string onSql)
        where TJoin : class, new()
    {
        if (_sessionIgnoreFilters) return onSql;
        EntityFeatures features = EntityInfoCache.Get<TJoin>()?.Features
            ?? (PalORM_Runtime.EntityFeatures.TryGetValue(typeof(TJoin), out EntityFeatures loaded) ? loaded : default);
        bool softDelete = (features & EntityFeatures.SoftDelete) != 0;
        bool tenant = (features & EntityFeatures.TenantAware) != 0 && _sessionTenantId is not null;
        ThrowIfRightJoinWithDefaultFilters(joinType, softDelete, tenant);
        if (!softDelete && !tenant) return onSql;
        return AppendJoinedFilterConditions<TJoin>(onSql, joinTable, softDelete, tenant);
    }

    /// <summary>J02：RIGHT JOIN 守卫——保留侧是被连接表，ON 无法过滤保留行。任一侧存在
    /// 默认过滤时显式拒绝（决策 10），不静默错语义。</summary>
    private void ThrowIfRightJoinWithDefaultFilters(string joinType, bool joinedSoftDelete, bool joinedTenant)
    {
        if (joinType != "RIGHT" || (!joinedSoftDelete && !joinedTenant
            && _softDeleteFilterCondition is null && _tenantFilterCondition is null))
            return;
        throw new NotSupportedException(
            "RIGHT JOIN is not supported when any joined side has default filters ([SoftDelete]/[TenantAware]): "
            + "ON cannot filter the preserved side of a RIGHT JOIN, so the filters would be silently bypassed. "
            + "Use LEFT JOIN with the sides swapped, or call IgnoreFilters() to opt out explicitly.");
    }

    /// <summary>J02：把被连接实体的软删/租户条件追加到 ON 表达式（列名限定到 JOIN 表）。
    /// 用户 ON 片段尾部若有行注释，条件前必须换行——否则条件被注释吞掉（同
    /// <see cref="CloseParenthesisSuffix"/> 判据）。
    /// F10（2026-12-25）：列名取 <typeparamref name="TJoin"/> 自身映射（原用主表 T 的
    /// SoftDeleteColumnOrDefault/TenantColumnOrDefault，被连接表列名大小写/写法不同时错指主表列）。</summary>
    private string AppendJoinedFilterConditions<TJoin>(string onSql, string joinTable, bool softDelete, bool tenant)
        where TJoin : class
    {
        string quotedTable = _quoteIdentifier(joinTable);
        string? condition = null;
        if (softDelete)
            condition = quotedTable + "." + _quoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(typeof(TJoin))) + " IS NULL";
        if (tenant)
        {
            string tenantCondition = quotedTable + "." + _quoteIdentifier(PalORM_Runtime.TenantColumnOrDefault(typeof(TJoin)))
                + " = " + QueryBuilderShared.TenantFilterParameterName;
            condition = condition is null ? tenantCondition : condition + " AND " + tenantCondition;
            _joinTenantFilter = true;
        }
        string separator = CloseParenthesisSuffix(onSql, _dialect) == "\n)" ? "\n" : "";
        return onSql + separator + " AND " + condition;
    }

    private (string Sql, IReadOnlyList<ParameterBinding> Parameters) BindFormattableString(FormattableString sql)
        => BindFormattableStringWithMode(sql, FormattableSqlFormatter.ClauseModeNone);

    private (string Sql, IReadOnlyList<ParameterBinding> Parameters) BindFormattableStringWithMode(
        FormattableString sql, byte clauseMode)
    {
        int baseIndex = _parameterCount;
        if (FormattableSqlFormatter.HasWrapperArguments(sql))
        {
            FormattableCommandSql wrapped = FormattableSqlFormatter.FormatCommandSql(sql, baseIndex, _dialect, clauseMode);
            return (wrapped.Sql, BuildWrappedBindings(wrapped.Plan!));
        }
        string formatted = FormattableSqlFormatter.FormatClauseCached(
            sql.Format, baseIndex, sql.ArgumentCount, _dialect, clauseMode);
        if (sql.ArgumentCount == 0)
            return (formatted, QueryBuilderShared.EmptyParameters);
        if (sql.ArgumentCount == 1)
        {
            return (formatted, new[]
            {
                new ParameterBinding(GetParameterName(baseIndex), sql.GetArgument(0)),
            });
        }
        var parameters = new ParameterBinding[sql.ArgumentCount];
        for (int i = 0; i < sql.ArgumentCount; i++)
            parameters[i] = new ParameterBinding(GetParameterName(baseIndex + i), sql.GetArgument(i));
        return (formatted, parameters);
    }

    /// <summary>OPT-4（2026-12-03）：单参数子句直接内联进 ClauseNode，彻底消除 new ParameterBinding[1] 分配。</summary>
    private void AddFormattableClauseWithMode(QueryClauseKind kind, FormattableString clause, byte clauseMode)
    {
        int baseIndex = _parameterCount;
        if (FormattableSqlFormatter.HasWrapperArguments(clause))
        {
            FormattableCommandSql wrapped = FormattableSqlFormatter.FormatCommandSql(clause, baseIndex, _dialect, clauseMode);
            if (wrapped.Sql.Length == 0)
                throw new ArgumentException(
                    "Query clause must not be empty or whitespace; an empty clause produces invalid SQL.", nameof(clause));
            AddClause(kind, wrapped.Sql, BuildWrappedBindings(wrapped.Plan!));
            return;
        }
        string clauseText = FormattableSqlFormatter.FormatClauseCached(
            clause.Format, baseIndex, clause.ArgumentCount, _dialect, clauseMode);
        if (clauseText.Length == 0)
            throw new ArgumentException(
                "Query clause must not be empty or whitespace; an empty clause produces invalid SQL.", nameof(clause));
        if (clause.ArgumentCount == 0)
        {
            AddClause(kind, clauseText, QueryBuilderShared.EmptyParameters);
            return;
        }
        if (clause.ArgumentCount == 1)
        {
            AddSingleParameterClause(kind, clauseText, new ParameterBinding(GetParameterName(baseIndex), clause.GetArgument(0)));
            return;
        }
        var parameters = new ParameterBinding[clause.ArgumentCount];
        for (int i = 0; i < clause.ArgumentCount; i++)
            parameters[i] = new ParameterBinding(GetParameterName(baseIndex + i), clause.GetArgument(i));
        AddClause(kind, clauseText, parameters);
    }

    /// <summary>B（7.9.0）：把含包装类型的绑定计划转为 QueryBuilder 的参数绑定列表；数组/类型提示
    /// 参数在此一次性建为 Eager DbParameter（Provider 类型信息随克隆经 CopyParameterValue 保留）。</summary>
    private ParameterBinding[] BuildWrappedBindings(FormattableBindPlan plan)
    {
        var bindings = new ParameterBinding[plan.Count];
        var factory = BuildFormattableFactory();
        int index = 0;
        foreach (FormattableBindSegment segment in plan.Segments)
        {
            if (segment.Values is { } values)
            {
                for (int j = 0; j < values.Length; j++)
                {
                    bindings[index++] = new ParameterBinding(
                        GetParameterName(segment.Index + j), values.GetValue(j));
                }
                continue;
            }
            bool explicitHint = segment.DbType is not null || segment.ProviderType is not null;
            bindings[index++] = segment.IsArray || explicitHint
                ? new ParameterBinding(
                    FormattableBinding.CreateParameter(
                        segment.Index, segment.Value, segment.IsArray, segment.ArrayElementType,
                        segment.DbType, segment.ProviderType, factory),
                    explicitHint)
                : new ParameterBinding(GetParameterName(segment.Index), segment.Value);
        }
        return bindings;
    }

    private FormattableParameterFactory BuildFormattableFactory()
        => new(_paramFactory, _createTypedArrayParameter, _applyTypeHint);

    /// <summary>B（7.9.0）：多结果集入口的格式化/绑定助手（与 Where 子句共用同一描述符单点）。</summary>
    internal FormattableCommandSql FormatFormattableCommand(FormattableString sql, int baseIndex = 0)
        => FormattableSqlFormatter.FormatCommandSql(sql, baseIndex, _dialect);

    /// <summary>B（7.9.0）：把格式化结果绑定到命令（含包装类型走统一绑定计划）。</summary>
    internal void BindFormattableParameters(DbCommand command, in FormattableCommandSql formatted)
    {
        if (formatted.Plan is { } plan)
        {
            FormattableBinding.AddParameters(command.Parameters, plan, BuildFormattableFactory());
            return;
        }
        FormattableString source = formatted.Source;
        for (int i = 0; i < source.ArgumentCount; i++)
            command.Parameters.Add(_paramFactory(GetParameterName(i), source.GetArgument(i)));
    }

    private void AddFormattableClause(QueryClauseKind kind, string prefix, FormattableString formattable)
    {
        byte mode = prefix switch
        {
            "HAVING " => FormattableSqlFormatter.ClauseModeHaving,
            "AND " => FormattableSqlFormatter.ClauseModeHavingAnd,
            _ => FormattableSqlFormatter.ClauseModeNone,
        };
        if (mode != FormattableSqlFormatter.ClauseModeNone)
        {
            AddFormattableClauseWithMode(kind, formattable, mode);
            return;
        }
        var (sql, fallbackParams) = BindFormattableString(formattable);
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException(
                "Query clause must not be empty or whitespace; an empty clause produces invalid SQL.", nameof(formattable));
        AddClause(kind, prefix + sql, fallbackParams);
    }

    /// <summary>构造参数绑定。<paramref name="sensitiveColumn"/> 非空时按敏感列注册表登记掩码
    /// （Q02：判定与登记下沉到绑定构造——SET、WHERE 比较与 WHERE IN 走同一点，不再由各入口
    /// 各自补；写时复制的理由见 <see cref="RegisterSensitiveMask"/>）。</summary>
    private ParameterBinding CreateBinding(object? value, int localOffset = 0, string? sensitiveColumn = null)
    {
        ParameterBinding binding = new(GetParameterName(_parameterCount + localOffset), value);
        if (sensitiveColumn is not null)
            RegisterSensitiveMask(binding.Name, sensitiveColumn);
        return binding;
    }

    /// <summary>Q02：敏感列掩码登记（ITM-763 语义）。注册表由生成器发射
    /// （<c>SensitiveColumnMasks</c>），仅实体有敏感列时才产生分配。
    /// <para><b>S-09（2026-12-03）写时复制</b>：<see cref="QueryBuilder{T}"/> 是 struct，
    /// <c>var fork = root;</c> 让两个实例共享同一字典引用；就地在共享字典上写入会让分叉 builder
    /// 的掩码互相污染（fork 的列掩码泄漏进 root 的执行快照）。每次登记复制现有条目：敏感参数
    /// 极少（每个 builder 通常 0-2 条），成本可忽略；CloneForExecution 仍按执行快照深拷贝。</para></summary>
    private void RegisterSensitiveMask(string parameterName, string columnName)
    {
        if (!PalORM_Runtime.SensitiveColumnMasks.TryGetValue(typeof(T), out var columnMasks)
            || !columnMasks.TryGetValue(columnName, out string? mask))
        {
            return;
        }
        Dictionary<string, string> masks = _sensitiveMasks is null
            ? new Dictionary<string, string>(4)
            : new Dictionary<string, string>(_sensitiveMasks);
        masks[parameterName] = mask;
        _sensitiveMasks = masks;
    }

    private void AddSingleParameterClause(
        QueryClauseKind kind, string sql, in ParameterBinding parameter, bool qualifyColumn = false)
    {
        _clauseChain = new ClauseNode(_clauseChain, kind, sql, parameter, qualifyColumn);
        _materializedClauses = null;
        _clauseBitmask |= 1 << (int)kind;
        _parameterCount += 1;
    }

    private void AddClause(QueryClauseKind kind, string sql,
        IReadOnlyList<ParameterBinding>? parameters = null, bool qualifyColumn = false)
    {
        // T5b：链节点替代 List+COW——链节点不可变，字段换头只作用于本次调用的接收者
        // （显式 var fork = root 后的调用互不影响；var fork = root.Where(x) 会同时改 root）。
        // （原 COW 注释：QUERY-001 副本隔离需求；v5.6 的 Count+4 预留容量优化随 COW 一并废弃）。
        IReadOnlyList<ParameterBinding> ownedParameters = parameters ?? Array.Empty<ParameterBinding>();
        _clauseChain = new ClauseNode(_clauseChain,
            new QueryClause(kind, sql, ownedParameters, qualifyColumn));
        _materializedClauses = null;
        // v4.6：同步设置位掩码
        _clauseBitmask |= 1 << (int)kind;
        _parameterCount += ownedParameters.Count;
    }

    /// <summary>把持久化链倒排物化为数组（调用顺序）——惰性缓存，子句数为有效期哨兵：
    /// 链增长后缓存长度必然不符而重建；struct 副本共享缓存数组，但链相同时内容恒同。</summary>
    internal QueryClause[] MaterializeClauses()
    {
        if (_materializedClauses is not null)
            return _materializedClauses;
        var array = new QueryClause[_clauseChain?.Count ?? 0];
        var node = _clauseChain;
        for (int i = array.Length - 1; i >= 0; i--)
        {
            array[i] = node!.Clause;
            node = node.Previous;
        }
        _materializedClauses = array;
        return array;
    }

    // v4.6：位掩码 O(1) 判断，消除 List.Exists 的 O(n) 扫描 + Predicate 委托分配
    internal bool HasClause(QueryClauseKind kind)
        => (_clauseBitmask & (1 << (int)kind)) != 0;

    /// <summary>统计"用户实质子句"数——排除 Comment（Tag/TagWithCaller）与 DefaultFilter
    /// （From&lt;T&gt;() 注入的软删/租户过滤）。QueryMultipleAsync 误用守卫据此判断，
    /// 避免加个 Tag 就误触异常（ITM-523）。</summary>
    internal int CountUserSubstantiveClauses()
    {
        int count = 0;
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind is QueryClauseKind.Comment or QueryClauseKind.DefaultFilter) continue;
            count++;
        }
        return count;
    }

    /// <summary>ITM-715(r20)：是否存在"非子句形态的执行修饰符"——Take/Skip/Select/
    /// AsSplitQuery 是字段而非子句，<see cref="CountUserSubstantiveClauses"/> 对它们
    /// 结构性失明。QueryMultipleAsync 逐字执行提供的 SQL，这些修饰符会被静默忽略；同族守卫
    /// 在 BuildUpdateSql 已单独拒绝 Take/Skip（r8-D1），此处补齐查询入口的一致性。
    /// <para>ITM-757(r21)：Take/Skip 用值判定（与 BuildUpdateSql 的 r8-D1 口径一致）——
    /// Skip(0) 是明确 no-op，存在性判定会误拒合法形态；Take(0) 在入口即抛
    /// （<c>ThrowIfNegativeOrZero</c>），不会以 0 进入本判定。</para></summary>
    internal bool HasIgnoredExecutionModifiers => _take > 0 || _skip > 0
        || _selectColumns is not null || _splitQuery;

    // v4.1：去 AsReadOnly 包装（省 1 次 ReadOnlyCollection 分配），改用 Array.IndexOf 去 LINQ 迭代器
    private IReadOnlyList<ParameterBinding> GetParametersForKinds(QueryClauseKind[] kinds)
    {
        // J01/J02（2026-12-12）：主实体的租户过滤与 Join 注入的租户过滤都不在子句链上，
        // 由此处按种类数组统一注入（数组含 DefaultFilter 才需要）。主实体租户参数已计入
        // _parameterCount（占用 @__tenant0 的 1 位，与旧单参子句一致）；Join 注入的租户参数
        // 不占 @pN 编号，名字固定，来自会话租户快照。
        bool hasDefaultFilterParameter = TryGetDefaultFilterParameter(kinds, out ParameterBinding defaultFilterParameter);
        // PERF-005 + R3（2026-10-12）：零参数查询返回共享空表（原 `[]` 每次新建 List ~32B）。
        // 不可变约定：返回共享空表的调用方不得向其 Add——GetQueryParameters 的 LIMIT 追加
        // 已在 Count==0 时改走数组直返，新增调用方须遵守同约定。
        if (_parameterCount == 0)
            return hasDefaultFilterParameter
                ? new[] { defaultFilterParameter }
                : QueryBuilderShared.EmptyParameters;
        // R2-#2（2026-10-13）：单贡献者快路径——恰有一个子句贡献参数时直返该子句的参数表
        //（Where($"…") 单条件是绝对主流形态，省外层 List + 扩容数组 ~64B/查询）。
        // 返回的子句表被调用方只读消费（AddParameters/TryCopyParameterValues/QueryContext
        // 均不变异）；LIMIT 组合路径在 GetQueryParameters 里拷贝，不触碰本表。
        IReadOnlyList<ParameterBinding>? single = FindSingleParameterContributor(kinds);
        if (single is not null)
        {
            // 默认过滤参数在用户参数之前（与旧子句链顺序一致）
            return hasDefaultFilterParameter
                ? PrependDefaultFilterParameter(defaultFilterParameter, single)
                : single;   // 单贡献者且无默认过滤参数：直引用，零分配
        }
        // 预分配至全参数量上限--绝大多数查询全部子句类别都被选中，扩容为零
        var parameters = new List<ParameterBinding>(_parameterCount + (hasDefaultFilterParameter ? 1 : 0));
        if (hasDefaultFilterParameter)
            parameters.Add(defaultFilterParameter);
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (Array.IndexOf(kinds, clause.Kind) < 0) continue;
            parameters.AddRange(clause.Parameters);
        }
        return parameters;
    }

    /// <summary>J01/J02：本次参数路由是否需要注入默认过滤（租户）参数。</summary>
    private bool TryGetDefaultFilterParameter(QueryClauseKind[] kinds, out ParameterBinding parameter)
    {
        parameter = default;
        if (Array.IndexOf(kinds, QueryClauseKind.DefaultFilter) < 0)
            return false;
        if (_tenantFilterCondition is null && !_joinTenantFilter)
            return false;
        if (_sessionTenantId is null)
            return false;
        parameter = new ParameterBinding(QueryBuilderShared.TenantFilterParameterName, _sessionTenantId);
        return true;
    }

    /// <summary>R2-#2：扫描恰有一个参数贡献者时返回其参数表；两个以上返回 null（走聚合）。</summary>
    private IReadOnlyList<ParameterBinding>? FindSingleParameterContributor(QueryClauseKind[] kinds)
    {
        IReadOnlyList<ParameterBinding>? single = null;
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (Array.IndexOf(kinds, clause.Kind) < 0) continue;
            if (clause.Parameters.Count == 0) continue;
            if (single is not null)
                return null;   // 第二个贡献者：退出扫描走聚合
            single = clause.Parameters;
        }
        return single;
    }

    /// <summary>J01：默认过滤参数前置合并（子句参数集合只读，不得就地变异）。</summary>
    private static ParameterBinding[] PrependDefaultFilterParameter(
        in ParameterBinding defaultFilterParameter, IReadOnlyList<ParameterBinding> values)
    {
        var combined = new ParameterBinding[values.Count + 1];
        combined[0] = defaultFilterParameter;
        for (int i = 0; i < values.Count; i++)
            combined[i + 1] = values[i];
        return combined;
    }

    private void AppendComments(ref ValueStringBuilder builder)
    {
        // BuildSql 热路径：手写循环替代 LINQ Where（每次查询省委托+迭代器分配）
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind != QueryClauseKind.Comment) continue;
            builder.Append(clause.Sql);
            builder.Append(' ');
        }
    }

    private void AppendCtes(ref ValueStringBuilder builder)
    {
        bool first = true;
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind != QueryClauseKind.CommonTableExpression) continue;
            builder.Append(first ? "WITH " : ", ");
            builder.Append(clause.Sql);
            first = false;
        }
        if (!first) builder.Append(' ');
    }

    /// <summary>组装 WHERE 段：默认过滤（软删/租户）与用户子句组恒以 AND 组合——
    /// <c>WHERE d1 AND d2 AND ((A) OR (B))</c>。用户 OR 被括组隔离，无法绕过默认过滤（ITM-401）。
    /// <para>J01（2026-12-12）：主实体的软删/租户条件由本方法按当前 FROM 源生成，不再走
    /// 子句链共享节点——存在 JOIN 时按主表名（或 CTE 名）限定，两个带过滤实体 JOIN 不再
    /// 报 ambiguous column；单表与 CTE 单表形态的文本与旧共享节点逐字一致（快照锁定）。
    /// 链上 DefaultFilter 子句（键集续页，ITM-555）仍按原序追加在主实体过滤之后。</para></summary>
    private void AppendWhereSection(ref ValueStringBuilder builder)
    {
        bool hasPrimaryDefault = _softDeleteFilterCondition is not null || _tenantFilterCondition is not null;
        bool hasChainDefault = HasClause(QueryClauseKind.DefaultFilter);
        bool hasDefault = hasPrimaryDefault || hasChainDefault;
        bool hasUser = HasClause(QueryClauseKind.Where);
        if (!hasDefault && !hasUser) return;

        builder.Append("WHERE ");
        if (hasPrimaryDefault)
        {
            AppendPrimaryDefaultFilter(ref builder);
            // 链上 DefaultFilter（键集续页）以首条无前缀的形式追加，主实体过滤后需先补 AND；
            // 无链上子句时由用户段自己的 "AND (" 承接（多加会产出 `AND AND (` 语法错误）。
            if (hasChainDefault) builder.Append("AND ");
        }
        // 默认过滤（软删/租户）恒以 AND 前置；用户 OR 无法绕过默认过滤（ITM-401 根治）。
        AppendClauseKind(ref builder, QueryClauseKind.DefaultFilter, separator: "AND ");
        if (hasUser)
        {
            if (hasDefault) builder.Append("AND (");
            AppendUserWhereClauses(ref builder);
            if (hasDefault)
            {
                builder.TrimEnd();
                builder.Append(") ");
            }
        }
    }

    /// <summary>J01：主实体默认过滤的条件文本。限定条件与 BuildSql 的输出形态同源——
    /// 实际输出 JOIN 时（非 SplitQuery）按 <c>_cteName ?? _tableName</c> 限定；单表形态
    /// 保持旧共享节点的裸列文本，SQL 快照不变。软删在租户之前追加，与旧子句链顺序一致。</summary>
    private void AppendPrimaryDefaultFilter(ref ValueStringBuilder builder)
    {
        string? qualifier = HasClause(QueryClauseKind.Join) && !_splitQuery
            ? _quoteIdentifier(_cteName ?? _tableName) + "."
            : null;
        bool first = true;
        if (_softDeleteFilterCondition is { } softDelete)
        {
            if (qualifier is not null) builder.Append(qualifier);
            builder.Append(softDelete);
            first = false;
        }
        if (_tenantFilterCondition is { } tenant)
        {
            if (!first) builder.Append(" AND ");
            if (qualifier is not null) builder.Append(qualifier);
            builder.Append(tenant);
        }
        builder.Append(' ');
    }

    /// <summary>组装用户 WHERE 子句组——H18③（2026-12-06）改为**标准左结合**序列化。
    /// <para>旧行为按「AND 分段、段内 OR」：<c>Where(A).Where(B).OrWhere(C)</c> 产出
    /// <c>(A) AND ((B) OR (C))</c>（= <c>A AND (B OR C)</c>），与链式调用直觉
    /// <c>((A) AND (B)) OR (C)</c> 不同。C16（2026-10-12）只修了
    /// <c>Where(A).OrWhere(B).Where(C)</c> 一侧，另一侧仍是分段语义。</para>
    /// <para>新行为：从左到右折叠；AND 追加到含顶层 OR 的累积串时给累积串加括号，
    /// OR 追加到含顶层 AND 的累积串时同样加括号——标准 SQL 左结合，括号最少且与既有文本
    /// 兼容：纯 AND 链与 <c>Where(A).OrWhere(B).Where(C)</c> 逐字不变。本方法只在形状缓存
    /// 未命中的组装路径执行，中间 StringBuilder 不进命中热路径。</para></summary>
    private void AppendUserWhereClauses(ref ValueStringBuilder builder)
    {
        List<QueryClause> userClauses = CollectUserWhereClauses();
        if (userClauses.Count == 0) return;

        var combined = new System.Text.StringBuilder(QualifyClauseSql(userClauses[0]));
        bool hasTopLevelOr = false;
        bool hasTopLevelAnd = false;
        for (int i = 1; i < userClauses.Count; i++)
        {
            string clauseText = QualifyClauseSql(userClauses[i]);
            bool isOr = clauseText.StartsWith("OR ", StringComparison.Ordinal);
            if (isOr)
            {
                if (hasTopLevelAnd)
                {
                    combined.Insert(0, '(').Append(')');
                    hasTopLevelAnd = false;
                }
                combined.Append(' ').Append(clauseText);
                hasTopLevelOr = true;
            }
            else
            {
                if (hasTopLevelOr)
                {
                    combined.Insert(0, '(').Append(')');
                    hasTopLevelOr = false;
                }
                combined.Append(' ').Append(clauseText);
                hasTopLevelAnd = true;
            }
        }
        builder.Append(combined.ToString());
        // 尾空格与旧 AppendWhereGroup 逐项追加的分隔一致：无默认过滤时外层不 TrimEnd，
        // 后续 ORDER BY/LIMIT 拼接依赖此处留白（否则产出 `IN (@p0)ORDER BY` 粘连 SQL）。
        builder.Append(' ');
    }

    private List<QueryClause> CollectUserWhereClauses()
    {
        List<QueryClause> userClauses = [];
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind == QueryClauseKind.Where)
                userClauses.Add(clause);
        }
        return userClauses;
    }

    /// <summary>追加指定类别的全部子句。separator 用于条目间分隔（如 "AND "）。
    /// 同一调用负责遍历 _clauses 内的全部目标类别子句，避免重复循环。</summary>
    /// <summary>2026-10-22 终审 P1-3：生成的列引用在 With(CTE) 后按当前 FROM 源重限定。
    /// 子句在调用时可能已固化为实体表名（OrderBy/GroupBy/WhereIn/Keyset/Include），
    /// 构建时把该前缀替换为 CTE 名；用户手写 Where/Raw/Join 的 QualifyColumn 为 false，原样保留。</summary>
    private string QualifyClauseSql(in QueryClause clause)
    {
        if (!clause.QualifyColumn || _cteName is not { } cteName)
            return clause.Sql;
        string to = _quoteIdentifier(cteName) + ".";
        string sql = clause.Sql;
        string fromTable = _quoteIdentifier(_tableName) + ".";
        if (sql.Contains(fromTable, StringComparison.Ordinal))
            sql = sql.Replace(fromTable, to, StringComparison.Ordinal);
        // M11（2026-12-03）：多 With(CTE) 链式时，中间 CTE 别名在子句内固化的前缀也需重限定为最终 CTE 名
        if (_previousCteNames is { Count: > 0 } prevs)
        {
            for (int i = 0; i < prevs.Count; i++)
            {
                string prevFrom = _quoteIdentifier(prevs[i]) + ".";
                if (sql.Contains(prevFrom, StringComparison.Ordinal))
                    sql = sql.Replace(prevFrom, to, StringComparison.Ordinal);
            }
        }
        return sql;
    }

    private void AppendClauseKind(
        ref ValueStringBuilder builder, QueryClauseKind kind, string? separator)
    {
        bool first = true;
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind != kind) continue;
            if (!first && separator is not null) builder.Append(separator);
            builder.Append(QualifyClauseSql(clause));
            builder.Append(' ');
            first = false;
        }
    }

    private void AppendClauses(ref ValueStringBuilder builder, QueryClauseKind kind)
    {
        foreach (QueryClause clause in MaterializeClauses())
        {
            if (clause.Kind != kind) continue;
            builder.Append(QualifyClauseSql(clause));
            builder.Append(' ');
        }
    }

    /// <summary>LIMIT 走字面量时应内联的值（0 = 走参数化）。三个条件同时成立才内联：
    /// 由 First/Single 族设置了 <see cref="_takeLiteral"/>、没有 Skip、且方言是 SQLite。
    /// <para><b>为什么只有 First/Single 族</b>：它们的 take 由 API 固定为 1/2，内联后形状仍是有界集，
    /// 不违背 SHAPE-010（用户 <see cref="Take"/> 的值域无界，保持参数化；带 Skip 的动态分页同理）。</para>
    /// <para><b>为什么只有 SQLite</b>：实测（2026-09-22，ADO.NET 层同连接同物化）字面量
    /// <c>limit 1</c> 5.658 µs 对参数化 <c>limit @L offset @O</c> 13.557 µs；PG/MySQL 上该项被
    /// 网络往返淹没到不可测量（PG 地板自身行间差 9%），无证据支持改动其文本。</para></summary>
    private int LiteralTakeValue
        => _takeLiteral && !_skip.HasValue && _take.HasValue && _dialect == SqlDialect.Sqlite
            ? _take.Value
            : 0;

    /// <summary>LIMIT/OFFSET 子句的参数化构建（SHAPE-010 根解，v4.4 的 VSB 直写基础上改造）——
    /// 值经 @pN 占位绑定（不再内联进 SQL 文本），动态分页（页码无界）的形状由此回归有限集。
    /// 占位符编号从 <see cref="_parameterCount"/> 起排（子句参数之后），同形态恒同编号，
    /// 故文本稳定可进形状缓存；<see cref="GetQueryParameters"/> 同源附加参数对象。
    /// 方言文本形态保持既有契约（DialectDifferenceTests 锁定）：MySQL 用
    /// <c>LIMIT skip, take</c> 位置形态、skip-only 用上限哨兵字面量；SQLite skip-only 用
    /// <c>LIMIT -1</c>；PG skip-only 裸 <c>OFFSET</c>。参数对象每次现建（builder 可变，
    /// 缓存参数对象会在 Take/Skip 改值后失真）。
    /// <para><b>例外：First/Single 族的字面量形态</b>（见 <see cref="LiteralTakeValue"/>）——
    /// SQLite 上该族发 <c>LIMIT 1</c> 字面量且不带 OFFSET，理由与实测数据记在 LiteralTakeValue。</para></summary>
    private void AppendLimitClause(ref ValueStringBuilder sb)
    {
        if (!_take.HasValue && !_skip.HasValue) return;
        if (LiteralTakeValue != 0)
        {
            sb.Append("LIMIT ");
            Span<char> numBuf = stackalloc char[16];
            if (LiteralTakeValue.TryFormat(numBuf, out int written, default, System.Globalization.CultureInfo.InvariantCulture))
                sb.Append(numBuf[..written]);
            else
                sb.Append(LiteralTakeValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        if (!_take.HasValue)
        {
            string skipName = GetParameterName(_parameterCount);
            switch (_dialect)
            {
                case SqlDialect.MySql:
                    sb.Append("LIMIT ");
                    sb.Append(skipName);
                    sb.Append(", ");
                    sb.Append(SqlLimits.MySqlOffsetOnlyLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case SqlDialect.Sqlite:
                    sb.Append("LIMIT -1 OFFSET ");
                    sb.Append(skipName);
                    break;
                default:
                    sb.Append("OFFSET ");
                    sb.Append(skipName);
                    break;
            }
        }
        else
        {
            string first = GetParameterName(_parameterCount);
            string second = GetParameterName(_parameterCount + 1);
            switch (_dialect)
            {
                case SqlDialect.MySql:
                    sb.Append("LIMIT ");
                    sb.Append(first);
                    sb.Append(", ");
                    sb.Append(second);
                    break;
                default:
                    sb.Append("LIMIT ");
                    sb.Append(first);
                    sb.Append(" OFFSET ");
                    sb.Append(second);
                    break;
            }
        }
    }

    /// <summary>R3（2026-10-12）：LIMIT 参数的单一真源——文本侧只消费参数名，值在
    /// <see cref="GetQueryParameterBindings"/> 组装时写入。形态：skip-only 单参数；
    /// take 在场恒两参数（skip 缺省 0 占位，MySQL 序为 [skip, take]，其余 [take, skip]）。
    /// M2.7（2026-10-31）：数量与填充拆开，组合数组一次分配。</summary>
    private int LimitBindingCount
    {
        get
        {
            if (!_take.HasValue && !_skip.HasValue) return 0;
            if (LiteralTakeValue != 0) return 0;
            return _take.HasValue ? 2 : 1;
        }
    }

    /// <summary>把 LIMIT 绑定写入目标区间（长度必须等于 <see cref="LimitBindingCount"/>）。</summary>
    private void FillLimitBindings(Span<ParameterBinding> destination)
    {
        if (!_take.HasValue)
        {
            destination[0] = CreateBinding(_skip!.Value, 0);
            return;
        }
        if (_dialect == SqlDialect.MySql)
        {
            // MySQL 裸 OFFSET 无 LIMIT 需补位哨兵：LIMIT skip, max（skip 在前）
            destination[0] = CreateBinding(_skip ?? 0, 0);
            destination[1] = CreateBinding(_take.Value, 1);
            return;
        }
        destination[0] = CreateBinding(_take.Value, 0);
        destination[1] = CreateBinding(_skip ?? 0, 1);
    }

    private static string GetRegisteredTableName(Type entityType)
        => PalORM_Runtime.TableNames.TryGetValue(entityType, out string? tableName)
            ? tableName
            : throw new InvalidOperationException(
                $"Type '{entityType.Name}' is not registered; ensure it has [Table] and the source generator ran.");

    private static string ValidateSqlComment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        // 同时拒绝 /*：PostgreSQL 块注释支持嵌套，未配对的 /* 会让整条语句解析失败。
        if (value.Contains("*/", StringComparison.Ordinal)
            || value.Contains("/*", StringComparison.Ordinal)
            || value.Contains('\0'))
        {
            throw new ArgumentException(
                "SQL comment must not contain comment delimiters (/* or */) or NUL characters.", nameof(value));
        }
        return value;
    }

    private string GetQualifiedColumnName<TKey>(Expression<Func<T, TKey>> member)
        => MemberResolver.GetQualifiedColumnName(member, _cteName ?? _tableName, _quoteIdentifier);

    /// <summary>属性名形态的限定列名（字符串重载共用）——列名走 PropertyToColumn 映射校验，
    /// 限定源与表达式形态一致（With(CTE) 后取 CTE 名）。</summary>
    private string GetQualifiedColumnName(string propertyName)
        => $"{_quoteIdentifier(_cteName ?? _tableName)}.{_quoteIdentifier(MemberResolver.GetColumnName<T>(propertyName))}";

    private static string GetColumnName<TEntity, TKey>(Expression<Func<TEntity, TKey>> member)
        where TEntity : class
        => MemberResolver.GetColumnName(member);
}

/// <summary>QueryBuilder 的非泛型共享常量载体（S2743：泛型类静态字段不跨 T 共享）。</summary>
internal static class QueryBuilderShared
{
    /// <summary>J01/J02（2026-12-12）：租户过滤参数名单一定义点——会话的默认过滤注入、
    /// Join 的租户过滤注入与批量路径的租户参数共用。固定名不进 @pN 编号空间，
    /// 多处文本引用同一 DbParameter。</summary>
    internal const string TenantFilterParameterName = "@__tenant0";

    /// <summary>零参数查询的共享空表（R3，2026-10-12）——只读共享；
    /// 不可变约定见 QueryBuilder&lt;T&gt;.GetParametersForKinds。</summary>
    internal static readonly List<ParameterBinding> EmptyParameters = [];

    /// <summary>ORDER BY / GROUP BY 子句文本记忆化的键（2026-10-31 极致性能轮）。
    /// 成分全部编译期确定（实体注册表 + 方言 + FROM 源 + 属性名 + 方向/续排位），同输入恒同输出；
    /// 放非泛型宿主类（S2743：泛型静态字典不跨 T 共享，键含 typeof(T) 已完备分片）。</summary>
    internal readonly record struct OrderByClauseKey(
        Type EntityType,
        SqlDialect Dialect,
        string SourceName,
        string PropertyName,
        bool Descending,
        bool Continue,
        bool IsGroupBy = false);

    /// <summary>子句文本缓存（进程级）。<b>容量纪律（PERF-3.1，2026-11-05）</b>：总量上限
    /// <see cref="OrderByClauseTextMaxEntries"/>，满则拒写（与 <c>SqlShapeCache</c> 同纪律）——
    /// 原注释称"键成分不含用户值、无界放大源不存在"不成立：<c>SourceName</c> 取
    /// <c>_cteName ?? _tableName</c>，而 <c>With(cteName, …)</c> 的 CTE 名由调用方提供
    /// （<c>QueryBuilderExtensions</c> 的 With 重载），动态 CTE 名下键空间随调用方可变。
    /// 被拒的形状此后逐次重建——行为等同缓存不存在，正确性不受影响。</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<OrderByClauseKey, string> OrderByClauseText = new();

    /// <summary>ORDER BY / GROUP BY 文本缓存上限（1024，对齐 <c>SqlShapeCache.MaxEntries</c>）。</summary>
    internal const int OrderByClauseTextMaxEntries = 1024;

    private static int _orderByClauseTextCount;

    /// <summary>满员拒写式写入：未满才登记并计数（并发窗口下可略超，偏差量 = 并发 Add 数，无害）。
    /// 用计数器而非 <c>Dictionary.Count</c>——后者对 ConcurrentDictionary 是全表锁 O(n)。</summary>
    internal static void TryAddOrderByClauseText(OrderByClauseKey key, string text)
    {
        if (Volatile.Read(ref _orderByClauseTextCount) >= OrderByClauseTextMaxEntries) return;
        if (OrderByClauseText.TryAdd(key, text)) Interlocked.Increment(ref _orderByClauseTextCount);
    }

    /// <summary>清空 ORDER BY 文本缓存——测试隔离专用（注册表恢复后源名/列名可能变化）。</summary>
    internal static void ClearOrderByClauseText()
    {
        OrderByClauseText.Clear();
        Volatile.Write(ref _orderByClauseTextCount, 0);
    }

    /// <summary>F2a（2026-11-06）：限定列清单静态槽的代际版本号。闭式泛型静态类
    /// <see cref="QualifiedColumnSlots{T}"/> 无法被静态枚举（每个闭合 T 一份），测试隔离
    /// 不能用「遍历全部槽清空」；改用全局代际标记——Clear 时递增版本，槽读取时版本不
    /// 匹配即视为失效并重建，语义等价于清空且命中路径只多一次 Volatile.Read。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
        Justification = "代际版本号必须可变（Interlocked.Increment 作废旧槽）；仅缓存基础设施读写，无生产可写面。")]
    internal static int QualifiedColumnVersion;

    /// <summary>作废旧代际的全部限定列清单槽——测试隔离专用（注册表恢复后同一 T 可能换
    /// 表名/列集，旧 SQL 会让 BuildSql 读到陈旧列清单）。</summary>
    internal static void ClearQualifiedColumnSlots()
        => Interlocked.Increment(ref QualifiedColumnVersion);

    /// <summary>把延迟绑定物化为驱动参数——只由非热路径（DryRun/测试/管道/ToPage）与
    /// 拦截器上下文消费；执行热路径直接使用绑定。</summary>
    /// <summary>物化参数绑定（copyParameter 非 null 时克隆 Eager 实例）。
    /// <para><b>F11（2026-12-04，P1-07）</b>：<c>copyParameter</c> 非 null 时 Eager 参数
    /// <b>不复用原实例</b>，而是经 factory 新建并经它复制属性（含 Provider 扩展类型，如
    /// NpgsqlDbType）。分页的 COUNT 与页 SELECT 是两条命令，同一 Eager 实例分属两个参数
    /// 集合会让驱动抛"parameter already belongs to a collection"；原实现把同一实例挂两条命令。</para></summary>
    internal static IReadOnlyList<DbParameter> Materialize(
        IReadOnlyList<ParameterBinding> bindings, Func<string, object?, DbParameter> factory,
        Action<DbParameter, DbParameter>? copyParameter = null)
    {
        if (bindings.Count == 0)
            return System.Array.Empty<DbParameter>();
        var parameters = new DbParameter[bindings.Count];
        for (int index = 0; index < bindings.Count; index++)
        {
            ParameterBinding binding = bindings[index];
            if (binding.Eager is { } eager)
            {
                parameters[index] = copyParameter is null
                    ? eager
                    : CloneEagerParameter(eager, factory, copyParameter);
            }
            else
            {
                parameters[index] = factory(binding.Name, binding.Value);
            }
        }
        return parameters;
    }

    /// <summary>F11：Eager 参数克隆——factory 建新实例，<paramref name="copyParameter"/>
    /// 复制名称/DbType/Value 及 Provider 扩展属性（NpgsqlDbType 等）。</summary>
    internal static DbParameter CloneEagerParameter(
        DbParameter eager, Func<string, object?, DbParameter> factory,
        Action<DbParameter, DbParameter> copyParameter)
    {
        DbParameter clone = factory(eager.ParameterName, eager.Value);
        copyParameter(eager, clone);
        return clone;
    }
}

/// <summary>Provider 能力聚合——把 dialect/factory/interceptors/paramFactory/quoteIdentifier/
/// operationState/resilience/commandTimeout 八项打包为单参数，消除 QueryBuilder 14 参 ctor 的 S107 警告。
/// 一次构造，多个 QueryBuilder 实例共享。
/// <para><b>v5.6 为什么是 struct</b>：本类型每个 From&lt;T&gt;() 构造一次。作为 class 时
/// 每次查询产生一笔堆分配（实测与 Context 合计 200B/查询）；改为 readonly record struct
/// 后随 ctor 参数走栈，零堆分配。字段全为引用/值类型，按值传递成本是栈上的字节拷贝。</para></summary>
internal readonly record struct QueryBuilderServices<T>(
    SqlDialect Dialect,
    Func<DbDataReader, T> Factory,
    List<IQueryInterceptor> Interceptors,
    Func<string, object?, DbParameter> ParamFactory,
    Func<string, string> QuoteIdentifier,
    SessionOperationState OperationState,
    ResilienceExecutor? Resilience,
    TimeSpan CommandTimeout,
    System.Data.IsolationLevel? IsolationLevel = null,  // r5-S2：会话隔离级别透传（ToPageAsync 自开事务 honoring WithIsolationLevel）
    Func<string, Array, DbParameter?>? CreateArrayParameter = null,  // P0-2：数组参数委托（Provider 无数组能力时为接口默认 null，WhereIn 回退占位符形态）
    object? Session = null,  // S3b：IQuerySessionResilience 引用（object 避免为 Services 增加 TProvider 泛型参数）
    int ResilienceGeneration = 0,
    DbOptions? OptionsSnapshot = null,
    Func<Exception, bool>? IsTransient = null,
    Action<DbConnection>? MarkConnectionStateUnknown = null,
    bool SyncRowRead = false,
    bool SyncIo = false,
    Action<DbParameter, DbParameter>? CopyParameter = null,
    Func<string, Array, Type, DbParameter?>? CreateTypedArrayParameter = null,
    Action<DbParameter, string>? ApplyTypeHint = null)
    where T : class, new();

/// <summary>QueryBuilder 构造上下文——把 Services + 连接 + 表元数据 + 读路由全部聚合。
/// 用 record struct 而非 class：仅用于构造期传参，生命周期不超出 ctor；作为 class 时
/// 每次 From&lt;T&gt;() 产生一笔堆分配（v5.6 实测与 Services 合计 200B/查询），struct 随
/// ctor 参数走栈。</summary>
internal readonly record struct QueryBuilderContext<T>(
    DbConnection Connection,
    QueryBuilderServices<T> Services,
    string TableName,
    IReadOnlyList<string> ColumnNames,
    Func<CancellationToken, ValueTask<DbConnection>>? ReadConnProvider = null,
    bool ValidateColumnOrder = false,
    Func<ValueTask>? ReadConnInvalidator = null,
    Func<DbConnection, bool, ValueTask>? ReadConnReturner = null,
    ReusableQuerySlot? QuerySlot = null,
    bool MapQueryColumnsByName = false) where T : class, new();

/// <summary>F2a（2026-11-06）：BuildSql 命中必走的「表名限定列清单」缓存；F2a 之前由
/// 会话级 <c>DataSessionCache</c> 内按 (Type, SqlDialect) 键的 ConcurrentDictionary 承载。
/// <para><b>形态</b>：按 T 闭式分片的定长数组（3 方言值直接作索引），命中路径 =
/// 一次数组读 + 一次不可变槽引用读 + 一次 Volatile.Read，零哈希、零键元组装箱、零
/// ConcurrentDictionary 桶同步。泛型按 T 天然隔离不同实体，方言由数组下标隔离。</para>
/// <para><b>并发</b>：槽用不可变 <see cref="Slot"/> 引用承载 (版本, 值)，
/// <c>Volatile.Read/Write</c> 保证引用读写的原子性——避免值元组两字段在并发写下的撕裂。
/// 未命中时允许多个线程各自构建，首个写入生效，与原字典「并发下可能构建多次」同口径。</para>
/// <para><b>测试隔离</b>：版本取自非泛型宿主 <see cref="QueryBuilderShared.QualifiedColumnVersion"/>，
/// <c>DataSessionCache.ClearForTesting</c> 递增版本即作废旧代际全部闭合类型的槽。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2326",
    Justification = "闭式泛型按 T 分片正是本缓存的目的（每实体一份静态槽），与 SqlSlots<T> 同型。")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
    Justification = "静态槽按 (T, Dialect) 分片正是本缓存的目的（每闭合类型一份），非跨泛型实例共享事故；与 SqlSlots<T> 同型。")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
    Justification = "缓存槽字段必须可变（null → 构建值的单次写入）；版本号须经 Interlocked 递增实现测试隔离。仅缓存基础设施读写，无生产可写面；与 SqlSlots<T> 同型。")]
internal static class QualifiedColumnSlots<T> where T : class, new()
{
    private sealed class Slot(int version, string value)
    {
        internal readonly int Version = version;
        internal readonly string Value = value;
    }

    // SqlDialect 三个值 PostgreSql=0 / MySql=1 / Sqlite=2 直接作下标。
    private static readonly Slot?[] Slots = new Slot?[3];

    internal static bool TryGet(SqlDialect dialect, out string value)
    {
        int version = Volatile.Read(ref QueryBuilderShared.QualifiedColumnVersion);
        Slot? slot = Volatile.Read(ref Slots[(int)dialect]);
        if (slot is not null && slot.Version == version)
        {
            value = slot.Value;
            return true;
        }
        value = "";
        return false;
    }

    internal static void Set(SqlDialect dialect, string value)
    {
        int version = Volatile.Read(ref QueryBuilderShared.QualifiedColumnVersion);
        Volatile.Write(ref Slots[(int)dialect], new Slot(version, value));
    }
}
