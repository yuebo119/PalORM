#pragma warning disable CS0618 // 本文件同时声明 Obsolete 的 Interceptors 属性并读取自身 copy ctor
namespace PalORM;

/// <summary>数据库配置——record 类型(值相等+with 表达式)。
/// <para><b>为什么是 record</b>: init-only 属性+with 表达式——修改配置返回新实例, 原实例不变。
/// 符合"零全局可变状态"原则——每个测试创建独立 DbOptions, 互不干扰。</para>
/// <para><b>为什么不是 IConfiguration</b>: 配置值在编译时已知。不需要运行时从 JSON/环境变量解析的灵活性。</para>
/// <para><b>凭据卫生（重要）</b>: ToString() 已脱敏连接串，但按属性解构的路径不受保护——
/// 请勿将本对象整体序列化（STJ/Newtonsoft）或以结构化日志解构（Serilog <c>{@Options}</c>），
/// 这些路径会输出 ConnectionString/ReadConnectionString 明文。日志请使用 <c>{Options}</c>（走 ToString）。</para></summary>
public sealed record DbOptions
{
    /// <summary>F2b（2026-11-06）：本实例已通过 <see cref="Validate"/> 的标志。
    /// <c>CreateAsync</c> 每会话调用一次 <see cref="Validate"/>（约 24 项纯数值比较），
    /// 同一 <c>DbOptions</c> 实例反复建会话时短路跳过。<see cref="DbOptions"/> 是 init-only
    /// record，实例属性构造后不可变，故一次通过即恒通过。</summary>
    private bool _validated;

    /// <summary>F2b：显式 copy constructor——<c>with</c> 表达式产生的新实例必须重新校验。
    /// <para>C# 默认生成的 copy ctor 会复制<b>全部字段</b>（含 <see cref="_validated"/>），
    /// 实测 <c>a with { ... }</c> 后新实例的 <c>_validated</c> 仍为 true——若沿用默认实现，
    /// <c>WithPool</c> / 环境变量覆盖 / 用户 <c>with</c> 改出非法配置后会被静默跳过校验
    ///（ITM-517 守护失效）。故显式定义副本构造：复制全部状态，唯独把标志归零。</para>
    /// <para><b>维护契约</b>：本类新增 init 属性时必须同步在此复制一条，否则 <c>with</c>
    /// 会静默丢值（编译器不报「漏复制」）。由 <c>test/PalORM.Core.Tests/DbOptionsTests.cs</c> 的
    /// <c>ValidatedOptions_WithExpression_ResetsFlag_AndPreservesAllProperties</c> 逐属性锁定。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144",
        Justification = "record 的 copy constructor 由 with 表达式隐式调用，不构成「未使用的私有构造器」；删除它会导致 _validated 被 with 复制、非法配置校验失效。")]
    private DbOptions(DbOptions original)
    {
        ConnectionString = original.ConnectionString;
        ReadConnectionString = original.ReadConnectionString;
        ConnectionTimeout = original.ConnectionTimeout;
        PoolConnectionValidationInterval = original.PoolConnectionValidationInterval;
        CommandTimeout = original.CommandTimeout;
        MaxRetries = original.MaxRetries;
        RetryBackoff = original.RetryBackoff;
        OverallDeadline = original.OverallDeadline;
        MaxPoolSize = original.MaxPoolSize;
        MinPoolSize = original.MinPoolSize;
        PoolIdleTimeoutSeconds = original.PoolIdleTimeoutSeconds;
        PoolLifetimeMinutes = original.PoolLifetimeMinutes;
        CircuitBreakerThreshold = original.CircuitBreakerThreshold;
        CircuitBreakerResetAfter = original.CircuitBreakerResetAfter;
        CircuitBreakerScope = original.CircuitBreakerScope;
        Interceptors = original.Interceptors;
        CommandInterceptors = original.CommandInterceptors;
        InterceptInternalCommands = original.InterceptInternalCommands;
        EnableCommandTracing = original.EnableCommandTracing;
        EnableCommandMetrics = original.EnableCommandMetrics;
        ValidateQueryColumnOrder = original.ValidateQueryColumnOrder;
        ValidateMigrationDrift = original.ValidateMigrationDrift;
        IgnoreSoftDeleteOnUpdate = original.IgnoreSoftDeleteOnUpdate;
        UseSynchronousRowRead = original.UseSynchronousRowRead;
        PrepareCacheSize = original.PrepareCacheSize;
        PrepareThreshold = original.PrepareThreshold;
        ConnectionStringTuning = original.ConnectionStringTuning;
        QueryCache = original.QueryCache;
        SessionSetupSql = original.SessionSetupSql;
        ReadSessionSetupSql = original.ReadSessionSetupSql;
        LoggerFactory = original.LoggerFactory;
        _validated = false;
    }

    /// <summary>主库连接串（必需）。支持环境变量引用：$ENV:VAR_NAME。</summary>
    public required string ConnectionString { get; init; }

    /// <summary>只读副本连接串（可选）。配置后 ForRead() 自动路由到副本。</summary>
    public string? ReadConnectionString { get; init; }

    /// <summary>连接超时（默认 15 秒）。</summary>
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>池化会话空闲超过该时长后，租出时做一次轻量探活（SELECT 1），默认 30 秒；
    /// <see cref="TimeSpan.Zero"/> = 关闭。仅对空闲队列复用的会话生效，新建会话不探测。
    /// 探活失败时 <c>DataSessionPool.RentAsync</c> 丢弃该会话并换新（P2-2）。</summary>
    public TimeSpan PoolConnectionValidationInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>命令默认超时（默认 30 秒）。</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>命令超时的 ADO.NET 秒值——向上取整，保证亚秒超时不塌缩为 0（ADO.NET 中
    /// CommandTimeout=0 语义是"无限等待"，与调用方设置亚秒超时的意图正相反，ITM-501）。
    /// 显式 <see cref="TimeSpan.Zero"/> 表示无限等待，原样透传 0。</summary>
    internal int CommandTimeoutSeconds => ToCommandTimeoutSeconds(CommandTimeout);

    /// <summary>TimeSpan → ADO.NET 命令超时秒值：正的亚秒值向上取整为 1 秒，
    /// Zero 透传为 0（无限），负值按 0 处理。
    /// <para><b>公开而非 internal</b>：Provider 是独立程序集，其自带命令构造点
    /// （如 PG 的 <c>NotifyAsync</c>）需要同一套 TimeSpan→秒的归一口径，
    /// 否则各处的超时语义会漂移。</para></summary>
    public static int ToCommandTimeoutSeconds(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return 0;
        double seconds = Math.Ceiling(timeout.TotalSeconds);
        if (seconds >= int.MaxValue) return int.MaxValue;
        // P3-10：CancelAfter 上限 = uint.MaxValue-1 毫秒；向上取整的秒值乘 1000 可能越界
        //（如 CommandTimeout 恰为 MaxCancelAfterMilliseconds），钳到秒级上限。
        int maxSeconds = (int)(MaxCancelAfterMilliseconds / 1000);
        int result = (int)seconds;
        return result > maxSeconds ? maxSeconds : result;
    }

    /// <summary>命令超时的库级默认值（30 秒）——Provider 自带命令构造点在调用方未提供
    /// <see cref="DbOptions"/> 时的兜底，与 <see cref="CommandTimeout"/> 的初始值同源。</summary>
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>最大重试次数（默认 3 次）。
    /// <para><b>v5.4 作用域</b>: 连接建立与只读查询内置管线（From&lt;T&gt;() SELECT 家族/
    /// GetAsync/GetAllAsync/聚合）。写入路径不自动重试（幂等性契约，见 DataSession.WithRetry）。</para>
    /// <para><b>SQLite 本地直通配方（2026-09-26 复测算账）</b>：本地 SQLite 的两类瞬时故障已有
    /// 其他层兜底——并发写 BUSY 由引擎内 <c>PRAGMA busy_timeout=5000</c> 吸收（Provider 连接
    /// 初始化默认设置），重试层到不了那一层；余下需要重试的只有连接握手/IO 级故障。弹性机构的
    /// 每查询固定成本（CTS + 委托 + 执行器，探针 2~29µs/op）在 RTT≈0 的本地库上是净开销。
    /// 本地部署建议显式直通：<c>new DbOptions { ConnectionString = cs } with { MaxRetries = 0, CircuitBreakerThreshold = 0 }</c>
    /// ——两项都必须置零（直通判定 = 零重试<b>且</b>熔断禁用，只置 MaxRetries 时默认阈值 5 的
    /// 熔断器仍使弹性管线生效）。远程库（PG/MySQL）维持默认——瞬时故障重试是网络库的真实需求。</para></summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>重试退避策略（默认 100ms→200ms→400ms，含 50%~100% 抖动）。</summary>
    public Func<int, TimeSpan>? RetryBackoff { get; init; }

    /// <summary>整次操作的总预算（默认 <see cref="TimeSpan.Zero"/> = 不设）。
    /// <para><b>为什么需要</b>：单次尝试超时（<see cref="CommandTimeout"/>）不是总时长上界——
    /// 默认 MaxRetries=3 时最坏墙钟 = 4 × CommandTimeout + Σ退避（默认约 120 秒），调用方除
    /// 取消令牌外无从表达"本请求最多 10 秒"。设本项后总预算到期即停止重试，并抛带
    /// <c>PalORM.InfrastructureTimeout</c> 标记的 <see cref="TimeoutException"/>（与单次命令
    /// 超时同口径，可与"我被取消"区分）。</para>
    /// <para>RES-003（2026-09-23）。建议按调用方请求预算设置，取值应大于单次
    /// <see cref="CommandTimeout"/>，否则首次尝试就会被总预算掐断。</para></summary>
    public TimeSpan OverallDeadline { get; init; }

    /// <summary>连接池最大连接数（默认 100）。</summary>
    public int MaxPoolSize { get; init; } = 100;

    /// <summary>连接池空闲保留下限（默认 0 = 驱动默认）。PG 透传 MinPoolSize、MySQL 透传
    /// MinimumPoolSize——两驱动的语义均为<b>空闲修剪保留下限</b>：空闲超时到期时池内至少
    /// 保留这么多条连接不关（依据：Npgsql/MySqlConnector 10.0/2.6 官方 XML 文档）。
    /// 配合空闲超时使用可消除「稀疏流量 + 空闲修剪清池 → 突发查询重建物理连接」的延迟尖峰
    /// （远程建连实测 ~8.5 ms/条）。启动即预热请用 DataSession.PreWarmAsync。
    /// SQLite 无池不适用。C4（v5.6.0）。</summary>
    public int MinPoolSize { get; init; } = 0;

    /// <summary>连接池空闲超时（秒）。
    /// <para><b>0（默认）= 不覆盖驱动默认值</b>（Npgsql 300 秒 / MySqlConnector 180 秒）——
    /// 由 Provider 原样保留。正数才覆盖。</para>
    /// <para>为什么默认不再取 30：v5.6 实测该值会把驱动的空闲超时砍到 1/10~1/6，代价是
    /// 间隔超过它之后的首次查询必须重建物理连接——跨网段实测 <c>SELECT 1</c> 池内 0.300 ms
    /// vs 新建连接 13.523 ms（**多付 13.2 ms，44 倍**）。稀疏流量（查询间隔 &gt; 30 秒）会稳定踩到，
    /// 且现象是"PalORM 慢"而非"配置不当"，极难归因。省服务端连接的收益改由显式配置获取。</para></summary>
    public int PoolIdleTimeoutSeconds { get; init; }

    /// <summary>连接最大生命周期（默认 60 分钟）。</summary>
    public int PoolLifetimeMinutes { get; init; } = 60;

    /// <summary>断路器：连续失败次数阈值（0 = 禁用）。</summary>
    public int CircuitBreakerThreshold { get; init; } = 5;

    /// <summary>断路器：熔断后恢复等待时间（默认 30 秒）。</summary>
    public TimeSpan CircuitBreakerResetAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>熔断器作用域（默认 <see cref="CircuitBreakerScope.Process"/>，S10 起；
    /// 会话级仍可显式选择）。
    /// <para><b>为什么默认进程级</b>：会话级熔断器的失败计数随会话销毁——"一个请求一个会话"的
    /// 推荐用法下默认阈值 5 几乎不可能达到，数据库真挂时每个请求各自重试再失败，熔断器形同虚设。
    /// <see cref="CircuitBreakerScope.Process"/> 让同一 (Provider, 连接串) 的失败跨会话累计。
    /// 原实现默认会话级（S10，2026-12-12 全量重读审计缺陷 11 的默认面）。</para>
    /// <para>进程级的键含阈值与冷却时间——不同配置视为不同熔断器，避免 WithCircuitBreaker
    /// 改配置后仍复用旧阈值。代价：同一连接串上的所有会话共享开闸状态，多库/多租户部署请用
    /// 独立连接串，或显式选择 <see cref="CircuitBreakerScope.Session"/>。</para>
    /// <para>RES-002（2026-09-23）。</para></summary>
    public CircuitBreakerScope CircuitBreakerScope { get; init; } = CircuitBreakerScope.Process;

    /// <summary>查询拦截器列表（7.2.0 起随 <see cref="IQueryInterceptor"/> 标 Obsolete，v9 删除）。
    /// <para>迁移：改用 <see cref="CommandInterceptors"/>（覆盖全部执行路径）。</para></summary>
    [Obsolete("DbOptions.Interceptors is deprecated with IQueryInterceptor; use CommandInterceptors "
        + "(full execution paths). Removed in v9.")]
    public IReadOnlyList<IQueryInterceptor>? Interceptors { get; init; }

    /// <summary>命令拦截器列表（S2，2026-12-05）——覆盖全部执行路径（读/写/批量/存储过程/原始 SQL）。
    /// <para>与 <see cref="Interceptors"/> 分工：本项是命令审计入口，<see cref="Interceptors"/> 是
    /// 查询语义钩子（覆盖 builder 读/写等既有面）。两者同时注册会产生两份事件，不要叠加。</para></summary>
    public IReadOnlyList<ICommandInterceptor>? CommandInterceptors { get; init; }

    /// <summary>框架内部命令（迁移 DDL、会话 setup SQL、健康检查探针）是否也触发命令拦截器（默认 false）。
    /// 打开后内部命令以 <see cref="CommandKind.Ddl"/> / <see cref="CommandKind.Setup"/> /
    /// <see cref="CommandKind.HealthCheck"/> 出现在事件流中。</summary>
    public bool InterceptInternalCommands { get; init; }

    /// <summary>命令级 Activity 观测（默认 false）——开启后每个公共执行入口产生一个
    /// <c>PalORM.Query</c> Activity（含 db.system.name / db.operation.name / palorm.outcome 标签）。
    /// <para>builder 面的 <c>WithTracing()</c> 是逐查询开关；本项是会话级默认，两者互不冲突
    /// （同一命令可能产生两个 Activity：命令级与会话级开关同时开启时）。</para></summary>
    public bool EnableCommandTracing { get; init; }

    /// <summary>命令级 Meter 观测（默认 false）——开启后每个公共执行入口记录
    /// <c>palorm.query.executions</c> / <c>palorm.query.duration</c>（tag = provider/operation/outcome）。
    /// 无 <see cref="System.Diagnostics.Metrics.MeterListener"/> 监听时指标上报自身短路，开销仅一次开关判断。</summary>
    public bool EnableCommandMetrics { get; init; }

    /// <summary>原生 SQL 查询（QueryAsync 家族）首行列名校验（默认开启，ADR-A）。
    /// 结果集按 ordinal 映射实体，列序错位会静默交换同型列数据；开启后首行比对
    /// 结果列名与实体声明序列名，不匹配抛异常。仅校验首行——每查询一次、O(映射列数) 的
    /// GetName 比较（亚微秒级，远低于一次数据库往返），不是严格零开销。
    /// 使用列别名/表达式列的查询需关闭此项并自行保证列序。</summary>
    public bool ValidateQueryColumnOrder { get; init; } = true;

    /// <summary>迁移后检测 schema 漂移（默认开启）。开启时
    /// <c>MigrateWithResultAsync</c> 比对实体声明列与库内实际列，把"实体已加列、库里没有"的
    /// 项填入 <see cref="MigrationResult.SchemaDrift"/> 并以 Warning 记录（配置了 LoggerFactory 时）。
    /// <para><b>默认开启的成本</b>：PostgreSQL/MySQL 一次 <c>information_schema</c> 查询取全部表列
    /// （常量 SQL、零参数），SQLite 逐表 <c>PRAGMA table_xinfo</c>（本地无网络往返）。
    /// 一次往返对启动路径可忽略，换来"迁移返回成功但少列"在调用点暴露，而不是推迟到首次写入。
    /// 确认不需要的部署（例如迁移只在离线 DBA 流程中执行）可显式关闭。</para></summary>
    public bool ValidateMigrationDrift { get; init; } = true;

    /// <summary>迁移锁开关（2026-12-10，默认开启）：<c>MigrateWithResultAsync</c> 在执行迁移 DDL
    /// 期间持有数据库级命名锁，防止多实例/多测试并发迁移撞元数据锁（MySQL 1213 死锁）或交错建表。
    /// <para><b>锁原语</b>：PostgreSQL 用两级 <c>pg_try_advisory_lock</c> 轮询（库级隔离，键由
    /// 库名派生）；MySQL 用 <c>GET_LOCK</c>（服务器级命名空间，键含库名）；SQLite 无跨进程
    /// 锁原语，Provider 不支持时自动跳过（迁移本身在事务内持文件写锁）。</para>
    /// <para>锁按<b>会话连接</b>持有：PG advisory lock 与 MySQL GET_LOCK 都是连接级原语，
    /// 迁移路径不会换连接（判死重建仅在命令前发生）。连接异常断开时锁随会话自动释放。</para>
    /// <para>关闭场景：单实例且迁移只在启动期执行的部署；关闭后并发迁移回到旧行为（依赖
    /// IF NOT EXISTS 与 <see cref="IDbProvider.IsDuplicateSchemaObject"/> 兜底）。</para></summary>
    public bool EnableMigrationLock { get; init; } = true;

    /// <summary>迁移锁等待上限（默认 30 秒）。<see cref="TimeSpan.Zero"/> = 不等待、立即失败；
    /// <see cref="Timeout.InfiniteTimeSpan"/> = 无限等待（仅建议在已知单实例排障时使用）。
    /// 超时抛 <see cref="MigrationLockTimeoutException"/>，此时迁移 DDL 未执行。</summary>
    public TimeSpan MigrationLockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>M15（2026-12-03，2026-12-04 扩至批量与 UPSERT 面）：跳过 <c>[SoftDelete]</c>
    /// 实体的 <c>deleted_at IS NULL</c> 护栏（默认 false = 禁止改已软删行）。覆盖
    /// <c>UpdateAsync</c> / <c>UpdateColumnsAsync</c> / <c>BulkUpdateAsync</c> /
    /// <c>SaveAsync</c> / <c>BulkMergeAsync</c>。
    /// <para><b>为什么默认禁止</b>：软删后再普通更新会把已删行写活（数据在查询面不可见但被改写），
    /// 属静默数据损坏。默认 false 时 UPDATE 追加 <c>deleted_at IS NULL</c>，UPSERT 的冲突更新
    /// 在 PG/SQLite 追加同条件 WHERE、MySQL 用逐赋值项 <c>IF(...)</c>；命中 0 行按现有更新
    /// 结果语义返回（无并发令牌返回 0；有并发令牌的 0 行仍抛并发冲突）。
    /// <b>逃生口</b>：确需改写已软删行（如离线数据修复）时置 true——恢复软删行请优先用
    /// <c>RestoreAsync</c>；本开关不恢复行，只放行更新。</para>
    /// <para>该标志参与 UPDATE / UPSERT SQL 形状缓存键（租户位/软删位同键），会话态变化不会复用错误 SQL。</para></summary>
    public bool IgnoreSoftDeleteOnUpdate { get; init; }

    /// <summary>全量物化的逐行读取使用同步 <see cref="System.Data.Common.DbDataReader.Read"/>
    /// （默认 false）。当前由 MySQL 消费（Provider 声明 <see cref="IDbProvider.SupportsSynchronousRowRead"/>）；
    /// SQLite 因 <see cref="IDbProvider.PreferSynchronousIo"/> 恒走同步逐行读，无需本开关。
    /// MySQL 本机 5 轮交替实测：同步约 998 ns/行 vs 异步 1846~2043 ns/行；
    /// PostgreSQL 两者持平，因此不受本开关影响。
    /// <para><b>代价</b>：结果集仍在流式输出时，同步读会阻塞调用线程直到下一行到达；高并发
    /// 服务端请先做线程池压力验证。流式 API（<c>QueryAsyncEnumerable</c>/<c>ForEachAsync</c>）
    /// 始终异步，不受本项影响。</para></summary>
    public bool UseSynchronousRowRead { get; init; }

    /// <summary>PostgreSQL 的 AutoPrepare 缓存容量（默认 100；0 = 禁用自动预编译）。
    /// 映射到 Npgsql 连接串的 <c>Max Auto Prepare</c>；连接串显式给出该键时不覆盖。
    /// 查询形状超过默认 100 的应用应调高，避免预编译缓存抖动（形状数 × 每连接常驻）。
    /// 其余方言忽略本项。</summary>
    public int PrepareCacheSize { get; init; } = 100;

    /// <summary>PostgreSQL 同一 SQL 使用多少次后自动预编译（默认 2，最小 1）。
    /// 映射到 Npgsql 的 <c>Auto Prepare Min Usages</c>；连接串显式给出时不覆盖。
    /// 其余方言忽略本项。</summary>
    public int PrepareThreshold { get; init; } = 2;

    /// <summary>S01（2026-12-12 全量重读审计缺陷 2/17）：连接串调优旋钮的显式清单。
    /// <para><b>三态语义</b>：属性为 <c>null</c> 时按 PalORM 推荐策略改写（仅当连接串未显式
    /// 给出该键且驱动仍是默认值）；非 <c>null</c> 时为用户显式值（直接写入改写结果，
    /// 覆盖连接串内嵌值与推荐策略）。<c>ConnectionStringTuning</c> 本身为 null 时，
    /// 沿用 <see cref="MaxPoolSize"/> 等既有字段与推荐策略（行为与旧版本逐位一致）。</para>
    /// <para>实际生效的改写项在首次建连时经 <see cref="LoggerFactory"/> 打印一次
    /// （Information 级，按连接串指纹去重）。</para></summary>
    public ConnectionStringTuning? ConnectionStringTuning { get; init; }

    /// <summary>查询缓存实现（ADR-C）。未设置时使用进程级共享的有界默认缓存（1024 条）。
    /// 注入独立实例可实现会话/租户级缓存隔离；实现需线程安全。</summary>
    public IQueryCache? QueryCache { get; init; }

    /// <summary>v5.0 阶段 5.2：主连接首次激活后执行的 SQL（一次性会话级配置）。
    /// <para>典型用途：<c>SET TIME ZONE 'UTC'</c>、<c>SET search_path TO 'app, public'</c>、
    /// <c>SET statement_timeout = 30000</c> 等。多条 SQL 用分号分隔，PalORM 一次
    /// ExecuteNonQueryAsync 执行（PG/MySQL/SQLite 均支持多语句）。</para>
    /// <para><b>作用域</b>：仅主连接（<see cref="DataSession{TProvider}.CreateAsync"/> 打开后）。
    /// 读副本连接请用 <see cref="ReadSessionSetupSql"/>。</para>
    /// <para><b>用户责任</b>：SQL 方言正确性由调用方保证。PalORM 不解析、不验证内容，
    /// 原样提交给数据库执行。</para>
    /// <para><b>池化连接（2026-10-02）</b>：执行前会话层调用
    /// <see cref="IDbProvider.InvalidateConnectionInitialization"/>——SQLite 据此让该物理连接下次被取用时
    /// 重新执行整组初始化 PRAGMA，本会话的定制不会带入不设本项的会话。会话内改连接级设置且需每会话
    /// 复位时应放在本项，而非会话中途的原始 SQL。</para></summary>
    public string? SessionSetupSql { get; init; }

    /// <summary>v5.0 阶段 5.2：读副本连接首次激活后执行的 SQL（一次性会话级配置）。
    /// <para>语义同 <see cref="SessionSetupSql"/>，但作用于 ForRead 路由到的只读副本连接。
    /// 未设置时读副本不执行任何额外 SQL。</para></summary>
    public string? ReadSessionSetupSql { get; init; }

    /// <summary>校验配置数值合法性（ITM-517）——init 属性可绕过 WithPool 的构造校验直接设非法值，
    /// 在会话创建入口统一兜底。CommandTimeout=Zero 是合法的"无限等待"，此处不拒绝。
    /// <para><b>v4.6 公开化</b>：用户可在 CreateAsync 前主动调用，实现 fail-fast。</para>
    /// <para><b>F2b（2026-11-06）</b>：本实例已通过校验则短路（record 属性 init-only 不可变，
    /// 一次通过即恒通过）。<c>with</c> 新实例经显式 copy ctor 把标志归零，非法配置仍会抛。</para></summary>
    public void Validate()
    {
        if (_validated) return;
        ArgumentOutOfRangeException.ThrowIfNegative(CommandTimeout.Ticks, nameof(CommandTimeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            CommandTimeout.TotalMilliseconds, MaxCancelAfterMilliseconds, nameof(CommandTimeout));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ConnectionTimeout.Ticks, nameof(ConnectionTimeout));
        ArgumentOutOfRangeException.ThrowIfNegative(
            PoolConnectionValidationInterval.Ticks, nameof(PoolConnectionValidationInterval));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRetries, nameof(MaxRetries));
        // ITM-838（r23 实修）：上界补齐——env 覆盖入口可传入极大值，重试风暴的最坏墙钟
        // = (MaxRetries+1)×CommandTimeout+Σ退避，上界使该乘积可推理（10 次 = 11×超时）。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxRetries, 10, nameof(MaxRetries));
        ArgumentOutOfRangeException.ThrowIfNegative(OverallDeadline.Ticks, nameof(OverallDeadline));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            OverallDeadline.TotalMilliseconds, MaxCancelAfterMilliseconds, nameof(OverallDeadline));
        ArgumentOutOfRangeException.ThrowIfNegative(PrepareCacheSize, nameof(PrepareCacheSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(PrepareThreshold, 1, nameof(PrepareThreshold));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPoolSize, nameof(MaxPoolSize));
        // C4：MinPoolSize 负数非法；大于 MaxPoolSize 是配置矛盾（透传后驱动行为未定义），提前报错
        ArgumentOutOfRangeException.ThrowIfNegative(MinPoolSize, nameof(MinPoolSize));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinPoolSize, MaxPoolSize, nameof(MinPoolSize));
        // 0 = 不覆盖驱动默认值（合法值，见属性文档）；仅负数非法
        ArgumentOutOfRangeException.ThrowIfNegative(PoolIdleTimeoutSeconds, nameof(PoolIdleTimeoutSeconds));
        // ITM-838：上界 24h——空闲回收超过一天等价于永不回收，误配置响亮失败优于静默泄漏。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PoolIdleTimeoutSeconds, 86400, nameof(PoolIdleTimeoutSeconds));
        // r19/ITM-695：PG 侧 checked(分钟*60) 会在极大值抛 OverflowException（Npgsql 连接串
        // 的 ConnectionLifetime 为 int 秒）——Validate 统一兜底上限，三 Provider 行为一致。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            PoolLifetimeMinutes, int.MaxValue / 60, nameof(PoolLifetimeMinutes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PoolLifetimeMinutes, nameof(PoolLifetimeMinutes));
        ArgumentOutOfRangeException.ThrowIfNegative(CircuitBreakerThreshold, nameof(CircuitBreakerThreshold));
        // ITM-838：上界 10000——阈值高于此的熔断器形同虚设，配置意图应为禁用（Threshold=0）。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(CircuitBreakerThreshold, 10000, nameof(CircuitBreakerThreshold));
        ArgumentOutOfRangeException.ThrowIfNegative(CircuitBreakerResetAfter.Ticks, nameof(CircuitBreakerResetAfter));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            CircuitBreakerResetAfter.TotalMilliseconds, MaxCancelAfterMilliseconds,
            nameof(CircuitBreakerResetAfter));
        // ITM-749(r21)：ConnectionTimeout 无上限——CreateAsync 用
        // CancellationTokenSource.CancelAfter(TimeSpan)，该 API 的 delay 上限是 uint.MaxValue-1
        // 毫秒（约 49.7 天），超出抛 ArgumentOutOfRangeException("delay") 且与配置项无关
        //（实测 49 天 OK、50/60 天均抛）。与 ITM-695 同族，此处补齐上限。
        // 2026-10-22 审计 C5：同一上限现在覆盖 CommandTimeout/OverallDeadline（Resilience 的
        // CancelAfter 消费者）与 CircuitBreakerResetAfter（开闸窗口诊断显示），见 Validate 开头
        // 与熔断段；自定义 RetryBackoff 的 Task.Delay 上界由 ResilienceExecutor 构造期守卫承担。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            ConnectionTimeout.TotalMilliseconds, MaxCancelAfterMilliseconds, nameof(ConnectionTimeout));
        _validated = true;
    }

    /// <summary>CancellationTokenSource.CancelAfter / Task.Delay 的 delay 上限（uint.MaxValue-1 毫秒）。
    /// ITM-749 起用于 ConnectionTimeout；2026-10-22 审计 C5 扩到 CommandTimeout/OverallDeadline。</summary>
    internal const double MaxCancelAfterMilliseconds = uint.MaxValue - 1;

    /// <summary>连接池配置入口。<paramref name="maxSize"/> 与 <paramref name="lifetimeMinutes"/>
    /// 必须为正数；<paramref name="idleTimeoutSeconds"/> 可为 0（= 不覆盖驱动默认值，见属性文档）；
    /// <paramref name="minSize"/> 可为 0（= 不预热，见 <see cref="MinPoolSize"/>），不得大于 maxSize。</summary>
    public DbOptions WithPool(int maxSize, int idleTimeoutSeconds = 0, int lifetimeMinutes = 60, int minSize = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSize);
        ArgumentOutOfRangeException.ThrowIfNegative(idleTimeoutSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lifetimeMinutes);
        ArgumentOutOfRangeException.ThrowIfNegative(minSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minSize, maxSize);
        return this with
        {
            MaxPoolSize = maxSize,
            MinPoolSize = minSize,
            PoolIdleTimeoutSeconds = idleTimeoutSeconds,
            PoolLifetimeMinutes = lifetimeMinutes
        };
    }

    // ── v4.6 预设配置：常见场景一键初始化 ──────────────────────────────

    /// <summary>开发环境预设：宽松超时 + 禁用熔断 + 单次重试。
    /// <para>快速迭代优先，遇到错误快速失败而非重试堆积。</para></summary>
    public static DbOptions Development(string connectionString) => new DbOptions
    {
        ConnectionString = connectionString,
        CommandTimeout = TimeSpan.FromSeconds(60),
        ConnectionTimeout = TimeSpan.FromSeconds(30),
        MaxRetries = 1,
        CircuitBreakerThreshold = 0
    };

    /// <summary>生产环境预设：严格超时 + 高重试 + 激进熔断。
    /// <para>稳定性优先，瞬时故障自动重试，连续失败快速熔断保护下游。
    /// <b>熔断作用域为 Process</b>（行为变更自 6.4.0）：一请求一会话的短会话形态下 Session 级
    /// 计数随会话销毁、阈值形同虚设（RES-002），故预设按 (Provider, 连接串, 阈值, 冷却) 跨会话
    /// 累计失败。多租户共用一个连接串时熔断器为租户间共享粒度——基础设施故障（连接失败/超时）
    /// 全租户同受保护也同受开闸影响；需要租户级隔离的部署用独立连接串，或
    /// <c>with { CircuitBreakerScope = CircuitBreakerScope.Session }</c> 显式回退。</para></summary>
    public static DbOptions Production(string connectionString, string? readConnectionString = null) => new DbOptions
    {
        ConnectionString = connectionString,
        ReadConnectionString = readConnectionString,
        CommandTimeout = TimeSpan.FromSeconds(30),
        ConnectionTimeout = TimeSpan.FromSeconds(15),
        MaxRetries = 5,
        CircuitBreakerThreshold = 10,
        CircuitBreakerResetAfter = TimeSpan.FromSeconds(60),
        CircuitBreakerScope = CircuitBreakerScope.Process
    }.WithPool(maxSize: 100);

    /// <summary>测试环境预设：短超时 + 零重试 + 禁用熔断。
    /// <para>测试确定性优先，瞬时故障应立即暴露而非重试掩盖。</para></summary>
    public static DbOptions Testing(string connectionString) => new DbOptions
    {
        ConnectionString = connectionString,
        CommandTimeout = TimeSpan.FromSeconds(5),
        ConnectionTimeout = TimeSpan.FromSeconds(5),
        MaxRetries = 0,
        CircuitBreakerThreshold = 0,
        ValidateQueryColumnOrder = true
    };

    // ── v4.6 环境变量覆盖：Docker/K8s 部署友好 ──────────────────────

    /// <summary>从环境变量构建配置。未设置的环境变量使用默认值。
    /// <para>支持的变量：PALORM_CONNECTION（必需）、PALORM_READ_CONNECTION、
    /// PALORM_COMMAND_TIMEOUT、PALORM_CONNECTION_TIMEOUT、PALORM_MAX_RETRIES、
    /// PALORM_CIRCUIT_BREAKER_THRESHOLD、PALORM_MAX_POOL_SIZE。</para></summary>
    /// <param name="connectionEnv">主库连接串环境变量名（默认 PALORM_CONNECTION）。</param>
    public static DbOptions FromEnvironment(string connectionEnv = "PALORM_CONNECTION")
    {
        string? cs = Environment.GetEnvironmentVariable(connectionEnv)
            ?? throw new InvalidOperationException(
                $"Environment variable '{connectionEnv}' is not set. "
                + "Set it to your database connection string.");

        var options = new DbOptions { ConnectionString = cs };

        string? readCs = Environment.GetEnvironmentVariable("PALORM_READ_CONNECTION");
        if (readCs is not null)
            options = options with { ReadConnectionString = readCs };

        if (TryParseEnvInt("PALORM_COMMAND_TIMEOUT") is { } cmdTimeout)
            options = options with { CommandTimeout = TimeSpan.FromSeconds(cmdTimeout) };

        if (TryParseEnvInt("PALORM_CONNECTION_TIMEOUT") is { } connTimeout)
            options = options with { ConnectionTimeout = TimeSpan.FromSeconds(connTimeout) };

        if (TryParseEnvInt("PALORM_MAX_RETRIES") is { } retries)
            options = options with { MaxRetries = retries };

        if (TryParseEnvInt("PALORM_CIRCUIT_BREAKER_THRESHOLD") is { } cbThreshold)
            options = options with { CircuitBreakerThreshold = cbThreshold };

        if (TryParseEnvInt("PALORM_MAX_POOL_SIZE") is { } poolSize)
            options = options with { MaxPoolSize = poolSize };

        // ITM-636：环境变量是用户输入面——组装完立即 Validate（非法值在此报，
        // 而非延迟到 CreateAsync）。预设方法为编译期字面量，正确性由代码审查保证。
        options.Validate();
        return options;
    }

    /// <summary>M5（2026-12-03）：显式解析环境变量整数（InvariantCulture），非法值直接抛出而非静默回退默认。</summary>
    private static int? TryParseEnvInt(string name)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        throw new FormatException($"Environment variable '{name}' must be a valid integer.");
    }

    /// <summary>日志工厂。设置后 DataSession 经其创建 ILogger。
    /// 级别过滤请在 LoggerFactory 配置（AddFilter / appsettings Logging 节），
    /// 那里的过滤对全部日志出口生效。</summary>
    public Microsoft.Extensions.Logging.ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>解析主库连接串中的环境变量引用。</summary>
    public string ResolveConnectionString() => ResolveConnectionString(ConnectionString);

    /// <summary>解析只读副本连接串中的环境变量引用；未配置时返回 <see langword="null"/>。</summary>
    public string? ResolveReadConnectionString()
        => ReadConnectionString is null ? null : ResolveConnectionString(ReadConnectionString);

    private static string ResolveConnectionString(string connectionString)
    {
        if (!connectionString.StartsWith("$ENV:", StringComparison.Ordinal))
            return connectionString;

        string envName = connectionString[5..];
        return Environment.GetEnvironmentVariable(envName)
            ?? throw new InvalidOperationException($"Environment variable '{envName}' not set.");
    }

    /// <summary>脱敏输出——连接串含凭据，record 合成的 ToString 会打印全部属性明文。
    /// 覆写后连接串与会话级 SQL（可能内嵌敏感字面量，ITM-650）以掩码代替，
    /// 日志/异常/调试器场景不泄露密码。</summary>
    public override string ToString()
        => $"DbOptions {{ ConnectionString = ***MASKED***, " +
           $"ReadConnectionString = {(ReadConnectionString is null ? "null" : "***MASKED***")}, " +
           $"SessionSetupSql = {(SessionSetupSql is null ? "null" : "***MASKED***")}, " +
           $"ReadSessionSetupSql = {(ReadSessionSetupSql is null ? "null" : "***MASKED***")}, " +
           $"ConnectionTimeout = {ConnectionTimeout}, CommandTimeout = {CommandTimeout}, " +
           $"MaxRetries = {MaxRetries}, MaxPoolSize = {MaxPoolSize}, MinPoolSize = {MinPoolSize}, " +
           $"CircuitBreakerThreshold = {CircuitBreakerThreshold} }}";
}

/// <summary>熔断器作用域（RES-002，2026-09-23）。</summary>
public enum CircuitBreakerScope
{
    /// <summary>每个 <c>DataSession</c> 一个熔断器（默认，历史行为）。失败计数随会话销毁——
    /// 长生命周期会话（一个会话跑多批操作）能正常累计；"一请求一会话"下几乎不可能达到阈值。</summary>
    Session,

    /// <summary>按 (Provider, 连接串, 阈值, 冷却) 进程级共享。适用于短生命周期会话
    /// （每请求一个）——否则熔断器不会触发。</summary>
    Process
}

/// <summary>S01（2026-12-12 全量重读审计缺陷 2）：连接串调优旋钮的显式清单，覆盖两个 Provider
/// 改写函数涉及的全部旋钮（池参数 4、预编译 2、缓冲 1、取消 1、环境事务/复位/本地文件 5、
/// 服务端重定向 1 = 14 项）。
/// <para><b>三态语义</b>：属性为 <c>null</c> = 按推荐策略改写（连接串未显式给出该键且驱动
/// 仍为默认值时）；非 <c>null</c> = 用户显式值（写入改写结果，覆盖连接串内嵌值）。
/// 方言不相干的旋钮在另一方言上被忽略。</para></summary>
public sealed class ConnectionStringTuning
{
    /// <summary>连接池上限（映射 MySQL Maximum Pool Size / PG Maximum Pool Size）。</summary>
    public int? MaxPoolSize { get; init; }

    /// <summary>连接池空闲保留下限（映射 Minimum Pool Size）。</summary>
    public int? MinPoolSize { get; init; }

    /// <summary>池空闲超时秒数（映射 MySQL Connection Idle Timeout / PG Connection Idle Lifetime）。</summary>
    public int? PoolIdleTimeoutSeconds { get; init; }

    /// <summary>池连接寿命（分钟，映射 Connection Lifetime）。</summary>
    public int? PoolLifetimeMinutes { get; init; }

    /// <summary>PG 自动预编译缓存容量（映射 Max Auto Prepare）。</summary>
    public int? PrepareCacheSize { get; init; }

    /// <summary>PG 自动预编译使用次数门槛（映射 Auto Prepare Min Usages）。</summary>
    public int? PrepareThreshold { get; init; }

    /// <summary>PG 读写缓冲字节数（映射 Read Buffer Size / Write Buffer Size，两键同值）。</summary>
    public int? BufferSize { get; init; }

    /// <summary>MySQL 命令取消超时秒数（映射 Cancellation Timeout）。</summary>
    public int? CancellationTimeoutSeconds { get; init; }

    /// <summary>MySQL 环境事务是否自动登记（映射 Auto Enlist）。</summary>
    public bool? AutoEnlist { get; init; }

    /// <summary>MySQL 归池连接是否由驱动复位（映射 Connection Reset；PalORM 另有会话级复位策略）。</summary>
    public bool? ConnectionReset { get; init; }

    /// <summary>MySQL 是否允许 LOAD DATA LOCAL INFILE（映射 Allow Load Local Infile）。</summary>
    public bool? AllowLoadLocalInfile { get; init; }

    /// <summary>PG 归池连接是否跳过 DISCARD ALL（映射 No Reset On Close）。</summary>
    public bool? NoResetOnClose { get; init; }

    /// <summary>PG 环境事务是否自动登记（映射 Enlist）。</summary>
    public bool? Enlist { get; init; }

    /// <summary>MySQL 服务端重定向是否偏好（映射 Server Redirection Mode）。</summary>
    public bool? ServerRedirectionPreferred { get; init; }
}
