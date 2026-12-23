using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace PalORM.Sqlite;

/// <summary>SQLite Provider —— Microsoft.Data.Sqlite 适配。
/// <para><b>S11（2026-12-12 缺陷 22）事务语义</b>：驱动 <c>BeginTransaction(level)</c> 的
/// <c>deferred</c> 参数缺省 false，非 deferred 事务把 Serializable 映射 <c>BEGIN IMMEDIATE</c>
/// ——事务开始即取写锁；<c>busy_timeout=5000</c> 由连接初始化 PRAGMA 统一设置（见
/// <see cref="InitializeConnection"/>）。迁移路径据此显式传 Serializable，多进程/多连接
/// 并发迁移在写锁上串行化，不依赖额外锁表。</para></summary>
public sealed class SqliteProvider : IDbProvider
{
    /// <summary>连接判死（2026-11-04，FLT-4；2026-11-09 FLT4-1 修正匹配式；2026-12-20 T06 错误码优先）：
    /// 外部关闭连接后 <c>DbConnection.State</c> 可能仍报 Open，PalORM 靠这条判定把会话标脏并在
    /// 下次建命令前重建连接。
    /// <para><b>主判据（F-05）</b>：① <see cref="SqliteException"/> 的连接级错误码（SQLITE_IOERR 10 /
    /// SQLITE_CORRUPT 11 / SQLITE_CANTOPEN 14 / SQLITE_MISUSE 21 / SQLITE_NOTADB 26——句柄失效或
    /// IO 断裂）；② <see cref="ObjectDisposedException"/>（底层原生句柄被关闭/释放而 State 仍报 Open
    /// 的外部终止形态，实测 Microsoft.Data.Sqlite 抛 "Cannot access a disposed object."）。这两类
    /// 不依赖任何英文消息文本，驱动本地化或文案变化仍可判定。</para>
    /// <para><b>兼容回退</b>：托管层在 State != Open 时抛 <see cref="InvalidOperationException"/>
    /// （"ExecuteScalar can only be called when the connection is open."），该形态没有错误码可用，
    /// 保留消息子串回退并计入 <see cref="MessageFallbackHitsForTests"/>（驱动升级/文案漂移可观测）。</para>
    /// <para><b>非连接故障</b>：约束错误（19）、BUSY/LOCKED（5/6，属 <see cref="IsTransient"/>）、
    /// READONLY（8）等不在此列。</para></summary>
    public static bool IsConnectionFailure(Exception exception)
    {
        if (exception is SqliteException sqlite && IsConnectionErrorCode(sqlite.SqliteErrorCode))
            return true;
        if (exception is ObjectDisposedException)
            return true;
        if (exception is InvalidOperationException invalid
            && invalid.Message.Contains("when the connection is open", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _messageFallbackHits);
            return true;
        }
        return false;
    }

    /// <summary>F-05：SQLite 连接级错误码（主码）。10 IOERR / 11 CORRUPT / 14 CANTOPEN /
    /// 21 MISUSE（句柄关闭/API 误用）/ 26 NOTADB。</summary>
    private static bool IsConnectionErrorCode(int sqliteErrorCode)
        => sqliteErrorCode is 10 or 11 or 14 or 21 or 26;

    private static long _messageFallbackHits;

    /// <summary>F-05 观测点：连接判死走消息文本兼容回退的累计命中次数（驱动升级/文案漂移可见）。</summary>
    internal static long MessageFallbackHitsForTests => Interlocked.Read(ref _messageFallbackHits);

    /// <summary>F-05：重置消息回退计数器（测试隔离用）。</summary>
    internal static void ResetMessageFallbackHitsForTests()
        => Interlocked.Exchange(ref _messageFallbackHits, 0);

    /// <summary>C5：SQLitePCL bundle 初始化改走 <see cref="ModuleInitializerAttribute"/>。
    /// <para><b>为什么</b>：显式静态构造器使类型失去 <c>beforefieldinit</c>，CLR 在<b>每次</b>
    /// 静态成员访问前都要插入类型初始化检查——<see cref="Name"/>、<see cref="QuoteIdentifier"/>、
    /// <see cref="CreateParameter"/> 等静态方法在批量路径上被作为方法组反复传递
    /// （<c>MultiValueBulkInsert</c> 的 BulkContext、<c>DataSession_Bulk</c> 的
    /// <c>TProvider.CreateParameter</c> 传参），每次都白付一次检查。</para>
    /// <para><b>语义等价</b>：ModuleInitializer 在程序集加载后、任何类型被触达前由运行时
    /// 保证恰好执行一次，与原静态构造器的"首次使用前恰好一次"等价；且不含在
    /// "首次静态访问"路径上。</para></summary>
    // CA2255 的适用面是"库代码不应依赖模块初始化副作用"；本场景是 Provider 自身的原生
    // bundle 初始化（SQLite3MC README 明示要求显式 Init，ITM-317），属正当例外：初始化
    // 必须在任何连接创建前完成，且必须是库侧而非应用侧行为（应用引用 PalORM.Sqlite 时
    // 不可能知道要 Init SQLitePCL）。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255",
        Justification = "SQLite3MC bundle must be initialized by the provider assembly before any connection is created (ITM-317); "
            + "ModuleInitializer gives once-only semantics without the per-static-access type-init check of an explicit static ctor.")]
    [ModuleInitializer]
    internal static void InitializeSqliteNativeBundle()
    {
        // SQLite3MC.PCLRaw.bundle 要求显式初始化（其 README 明示）；Microsoft.Data.Sqlite.Core
        // 不含自动 bundle 探测，NativeAOT/裁剪下更不能依赖反射发现（ITM-317）。
        // Init 幂等，本方法由运行时保证恰好执行一次。
        SQLitePCL.Batteries_V2.Init();
        // C3：连接模式解析缓存在此初始化（不得用字段初始化器——见字段 doc 的形态约束）。
        ConnectionModeCache = new();
        InitializedHandles = [];
        // D11：后台 optimize 的每库调度状态（同上，字段初始化器会破坏 beforefieldinit）。
        OptimizeStates = new();
    }

    /// <summary>Provider 名称:SQLite。</summary>
    public static string Name => "SQLite";

    /// <summary>S07（2026-12-10）：SQLite 无连接级会话态需要会话层复位——PRAGMA 由
    /// <see cref="InitializeConnectionAsync"/> 的句柄脏标记在初始化期完整重跑。</summary>
    public static SessionResetStrategy SessionResetStrategy => SessionResetStrategy.None;

    /// <summary>C3（2026-10-01 全 API 逐项轮）：(连接串 → isInMemory/isReadOnly) 解析缓存——
    /// 原实现每会话 Open 都付一次 SqliteConnectionStringBuilder 解析；解析是连接串的纯函数
    /// （含解析失败 → 保守文件库的固定结果）。键 = 完整连接串；容量守卫防动态连接串无界增长
    /// （超限不写，仅退化重建）。
    /// <para><b>形态约束</b>：不得写成字段初始化器（<c>= new()</c>）——那会生成隐式静态构造器、
    /// 使本类型丢失 beforefieldinit（C5 检查 SqliteProvider_IsBeforeFieldInit_NoExplicitStaticConstructor
    /// 锁定），批量路径的方法组传递将每次白付类型初始化检查。故为可空字段，在
    /// <see cref="InitializeSqliteNativeBundle"/>（ModuleInitializer）内一次性赋值——
    /// 其"模块任何代码执行前恰好一次"的语义保证使用点就绪。</para></summary>
    private const int MaxConnectionModeCacheEntries = 64;
    /// <summary>D06（2026-12-09，P2）：键改连接串 64 位指纹（原以连接串原文为键——含
    /// SQLite3MC 密码键的连接串以明文常驻进程堆）。指纹碰撞只表现为共享解析结果
    /// （解析是连接串的纯函数，同 PG/MySQL 改写缓存口径）。</summary>
    private static System.Collections.Concurrent.ConcurrentDictionary<
        ulong, (bool IsInMemory, bool IsReadOnly, bool IsPooled)>? ConnectionModeCache;

    /// <summary>已完整执行过初始化 PRAGMA 的原生句柄（键 = <see cref="SqliteConnection.Handle"/>）。
    /// <para>Microsoft.Data.Sqlite 默认池化：连接归还后原生句柄留在池中，下次 Open 取回同一句柄，
    /// 句柄上的连接级 PRAGMA 全部保留（探针实测五项设值经归还/复用读回不变）。整组 PRAGMA 每会话
    /// 重跑是纯冗余——文件库 8.6µs / 3KB，占"每请求一会话"单键直查与手写 ADO 差距的八成以上。</para>
    /// <para><b>脏标记（2026-10-22）</b>：会话经原生 SQL / 存储过程 / 批量脚本 / DDL 改过连接态后，
    /// 经 <see cref="MarkConnectionStateUnknown"/> 把句柄标脏——下一次初始化只重设
    /// <c>foreign_keys</c>（会话级完整性约束），干净句柄连这一步都跳过（实测每会话省 1.05µs / 520B）。
    /// 需要完整重跑的入口（<see cref="DbOptions.SessionSetupSql"/> 等）仍走
    /// <see cref="InvalidateConnectionInitialization"/> 摘除登记。</para>
    /// <para>弱键表：句柄被池释放后条目随 GC 消失；不池化（Pooling=False）时每次 Open 都是新句柄，
    /// 自然每次完整初始化。形态约束同 <see cref="ConnectionModeCache"/>（ModuleInitializer 内赋值）。</para></summary>
    private static ConditionalWeakTable<object, HandleState>? InitializedHandles;

    /// <summary>原生句柄的连接态是否被会话 SQL 改写过（会话间可见的弱表值）。</summary>
    private sealed class HandleState
    {
        internal volatile bool Dirty;
        internal ulong LibraryKey;
        internal bool OptimizeEligible;
        internal bool OptimizeResolved;
    }

    /// <summary>SQL 方言标识:<see cref="SqlDialect.Sqlite"/>。</summary>
    public static SqlDialect Dialect => SqlDialect.Sqlite;

    /// <summary>创建连接。<b>池参数在 SQLite 上被忽略</b>（不再抛异常）——依据与取舍见方法体注释。
    /// 原生 bundle 由 <see cref="InitializeSqliteNativeBundle"/>（ModuleInitializer）保证就绪。</summary>
    public static DbConnection CreateConnection(string connectionString, DbOptions options)
    {
        // V03（2026-12-10）：null 连接串统一按参数异常（与两方言 Provider 同口径）
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        // v5.6：池参数在此被忽略，不再抛 NotSupportedException。
        //
        // 原实现见（v6.0 已删除的）PoolExplicitlyConfigured 标记即抛——但该标记由 WithPool(...) 与
        // PALORM_MAX_POOL_SIZE 环境变量设置，而 DbOptions.Production(...) 内部就调用 WithPool，
        // 于是「Production 预设 + SQLite」必然在构造期失败：走预设或走环境变量的 SQLite 部署
        // 全都装不起来。（ITM-315 把「与默认值比对」改成显式标记位是对的，误的是把
        // 「无意义的配置」升级成了「不可用的部署」。）
        //
        // 忽略的依据：SQLite 是进程内嵌入式库，没有服务端连接池可供调这三个旋钮——
        // 驱动自带的池只有 Pooling=on/off 一个开关，无法表达最大连接数/空闲寿命/存活期，
        // 故 MaxPoolSize / PoolIdleTimeoutSeconds / PoolLifetimeMinutes 在 SQLite 上
        // 没有可映射的目标。它们对 PostgreSQL / MySQL 仍然生效。
        //
        // 这不是静默失效：本类型与 README 的配置项表都显式标注了这三项在 SQLite 上无效。
        return new SqliteConnection(connectionString);
    }

    /// <summary>双引号引用标识符(SQL 标准风格),内部双引号以 "" 转义。</summary>
    public static string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        // ITM-584/593: NUL 会截断驱动/服务端 C 层语句；C0 控制字符族 + DEL 同样不稳。
        // 三方言共享 IdentifierSafety 守卫（替换 ITM-584 仅查 NUL 的补丁式实现）。
        IdentifierSafety.ThrowIfUnsafe(identifier);
        // L3：无内嵌引号时 string.Replace 仍返回新实例——走 Concat 免掉一次纯拷贝。
        return identifier.Contains('"', StringComparison.Ordinal)
            ? $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : string.Concat("\"", identifier, "\"");
    }

    /// <summary>schema 与表名分别引用后以点连接;SQLite 中 schema 对应 ATTACH 数据库别名(main/temp/自定义)。</summary>
    public static string QuoteQualifiedIdentifier(string? schema, string identifier)
        => string.IsNullOrWhiteSpace(schema)
            ? QuoteIdentifier(identifier)
            : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(identifier)}";

    /// <summary>SQLite 3.35+ 支持 RETURNING 子句。</summary>
    public static bool SupportsReturningClause => true;

    /// <summary>SQLite 是进程内引擎，Microsoft.Data.Sqlite 的异步 API 内部同样是同步执行；
    /// 走异步形态只多付 Task/状态机脚手架，故叶子执行点优先同步调用（见
    /// <see cref="IDbProvider.PreferSynchronousIo"/>）。取消令牌在调用前显式检查。</summary>
    public static bool PreferSynchronousIo => true;

    /// <summary>SQLite 的异步 API 本来就是同步执行——逐行读同样走同步叶子（ResultListReader
    /// 经 <see cref="IDbProvider.PreferSynchronousIo"/> 自动启用，无需额外配置）。</summary>
    public static bool SupportsSynchronousRowRead => true;

    /// <summary>SQLite 的 CURRENT_TIMESTAMP 恒为 UTC；MySQL/PG 为会话时区——
    /// 软删除 deleted_at 跨库混用时语义不同（ITM-326）。</summary>
    public static string CurrentTimestampExpression => "CURRENT_TIMESTAMP";

    /// <summary>PRAGMA 初始化文本（窄分支：内存/只读库）——L32（2026-09-26）：文本恒定常量，
    /// 消除每次连接初始化的运行时拼接分配（BDN 每操作一会话形态下每操作省数百字节）。
    /// 不含 optimize：内存库无持久统计面；只读连接上 ANALYZE 写 sqlite_stat1 会抛
    /// SQLITE_READONLY（引擎语义），故只落在 <see cref="PragmaFileDb"/>。</summary>
    private const string PragmaNarrow =
        "PRAGMA foreign_keys = ON; PRAGMA busy_timeout=5000; PRAGMA cache_size=-2000; PRAGMA analysis_limit=400";

    /// <summary>PRAGMA 初始化文本（宽分支：文件读写库）。H23：optimize 拆出独立尽力执行。</summary>
    private const string PragmaFileDb =
        "PRAGMA foreign_keys = ON; PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; "
        + "PRAGMA synchronous=NORMAL; PRAGMA cache_size=-2000; "
        + "PRAGMA temp_store=MEMORY; PRAGMA wal_autocheckpoint=1000; "
        + "PRAGMA journal_size_limit=67108864; "
        + "PRAGMA mmap_size=268435456; PRAGMA analysis_limit=400";

    private const string PragmaOptimizeOnOpen = "PRAGMA optimize=0x10002";

    /// <summary>同步初始化（2026-11-04，FLT-4）。</summary>
    public static void InitializeConnection(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        (bool isInMemory, bool isReadOnly, bool isPooled) = ResolveConnectionMode(connection.ConnectionString);
        object? handle = isPooled ? (connection as SqliteConnection)?.Handle : null;
        // H23②（2026-12-06）：干净句柄零往返；新句柄与**脏句柄**都走完整初始化。
        // 脏句柄原实现只重设 foreign_keys，用户经原始 SQL 改过的其它 PRAGMA（journal_mode/
        // synchronous/cache_size/mmap_size/secure_delete 等）会跨租期泄漏；完整重跑整组
        // 成本 8.6µs，只在执行过原始 SQL 的句柄上发生一次（MarkConnectionStateUnknown 之后）。
        if (handle is not null && InitializedHandles!.TryGetValue(handle, out HandleState? state) && !state.Dirty)
        {
            // 干净句柄可跳过整组 PRAGMA，但库级 optimize 可能仍处于待执行/退避窗口；
            // 已成功或永久跳过的句柄在稳态直接返回，不重复计算指纹。
            if (state.OptimizeEligible && !state.OptimizeResolved)
                TryRunOptimizeOnce(connection, state);
            return;
        }

        using (DbCommand command = connection.CreateCommand())
        {
            command.CommandText = isInMemory || isReadOnly ? PragmaNarrow : PragmaFileDb;
            command.ExecuteNonQuery();
        }
        // D11（2026-12-09，P2）：PRAGMA optimize 从"每物理句柄首开"降为"每数据库文件一次"
        // （进程内指纹集合）——大库多句柄场景不再重复付统计刷新。后台化裁决为不做：
        // 后台独立连接会与业务会话的 PRAGMA/写查询竞争 SQLite 写锁（实测并行测试 flake），
        // 并发正确性风险高于首开延迟收益（方案 §10.1 风险表同口径）。
        if (!isInMemory && !isReadOnly)
            TryRunOptimizeOnce(connection);
        if (handle is not null)
        {
            ulong libraryKey = ConnectionStringFingerprint.Compute(connection.ConnectionString);
            InitializedHandles!.AddOrUpdate(handle, new HandleState
            {
                LibraryKey = libraryKey,
                OptimizeEligible = !isInMemory && !isReadOnly,
                OptimizeResolved = !isInMemory && !isReadOnly && IsOptimizeTerminal(libraryKey),
            });
        }
    }

    /// <summary>F-04（2026-12-20 全量审计）：PRAGMA optimize 的每库状态机。
    /// <para><b>旧缺陷</b>：先写入「已执行」指纹再执行 optimize，BUSY/LOCKED/READONLY 被吞后标记
    /// 保留，当前进程后续连接永久跳过该库的优化——瞬态锁竞争使统计刷新永久缺失且不可观测。</para>
    /// <para><b>新状态</b>：<see cref="SqliteOptimizeStatus"/> 四态（Pending/InProgress/Succeeded/
    /// RetryableFailure/PermanentSkip）。只有执行成功才发布 Succeeded；BUSY(5)/LOCKED(6) 记
    /// RetryableFailure + 失败次数 + 有限退避（下次连接到期后重试）；READONLY(8) 记 PermanentSkip
    /// 不进入重试；InProgress 互斥保证并发首次打开只有一个线程执行（不放大锁竞争）。</para>
    /// <para>形态约束同 <see cref="ConnectionModeCache"/>——ModuleInitializer 内赋值保持 beforefieldinit。</para></summary>
    private static System.Collections.Concurrent.ConcurrentDictionary<ulong, OptimizeState>? OptimizeStates;

    /// <summary>F-04：每库 optimize 状态（并发安全：字段在锁内更新）。</summary>
    private sealed class OptimizeState
    {
        internal SqliteOptimizeStatus Status;
        internal int Failures;
        internal long NextRetryTimestamp;
    }

    /// <summary>F-04：optimize 状态枚举（测试可见）。</summary>
    internal enum SqliteOptimizeStatus : byte
    {
        /// <summary>尚未尝试。</summary>
        Pending = 0,

        /// <summary>有线程正在执行（并发首开的其他线程直接跳过）。</summary>
        InProgress = 1,

        /// <summary>执行成功——不再重复执行。</summary>
        Succeeded = 2,

        /// <summary>瞬态失败（BUSY/LOCKED）——退避到期后下一次连接可重试。</summary>
        RetryableFailure = 3,

        /// <summary>永久跳过（READONLY）——不进入无限重试。</summary>
        PermanentSkip = 4,
    }

    private static long _optimizeAttempts;
    private static long _optimizeFailures;

    /// <summary>F-04 观测点：optimize 实际执行次数。</summary>
    internal static long OptimizeAttemptsForTests => Interlocked.Read(ref _optimizeAttempts);

    /// <summary>F-04 观测点：optimize 失败次数（BUSY/LOCKED/READONLY 命中）。</summary>
    internal static long OptimizeFailuresForTests => Interlocked.Read(ref _optimizeFailures);

    /// <summary>F-04 测试钩子：optimize 命令执行器（null = 真实 ExecuteNonQuery）。
    /// 测试替换为抛出指定错误码的委托以注入 BUSY/LOCKED/READONLY。进程级状态，测试须 NotInParallel。</summary>
    internal static Action<DbCommand>? OptimizeCommandExecutorForTests { get; set; }

    /// <summary>F-04 测试钩子：时间戳提供器（null = Environment.TickCount64）；测试推进退避窗口。</summary>
    internal static Func<long>? OptimizeTimestampProviderForTests { get; set; }

    /// <summary>F-04：查询某连接串的 optimize 状态（测试观测）。</summary>
    internal static (SqliteOptimizeStatus Status, int Failures) OptimizeStateForTests(string connectionString)
    {
        ulong key = ConnectionStringFingerprint.Compute(connectionString);
        if (OptimizeStates!.TryGetValue(key, out OptimizeState? state))
        {
            lock (state)
                return (state.Status, state.Failures);
        }
        return (SqliteOptimizeStatus.Pending, 0);
    }

    /// <summary>F-04：清空状态与计数器（测试隔离用）。</summary>
    internal static void ResetOptimizeStateForTests()
    {
        OptimizeStates!.Clear();
        Interlocked.Exchange(ref _optimizeAttempts, 0);
        Interlocked.Exchange(ref _optimizeFailures, 0);
        Interlocked.Exchange(ref _messageFallbackHits, 0);
    }

    /// <summary>F-04：进入 optimize 执行权。返回 true 仅当本次调用负责执行（InProgress 互斥 +
    /// 成功/永久跳过/退避窗口内均拒绝）。</summary>
    private static bool TryEnterOptimize(ulong libraryKey, out OptimizeState state)
    {
        state = OptimizeStates!.GetOrAdd(libraryKey, static _ => new OptimizeState());
        lock (state)
        {
            if (state.Status is SqliteOptimizeStatus.Succeeded
                or SqliteOptimizeStatus.PermanentSkip
                or SqliteOptimizeStatus.InProgress)
            {
                return false;
            }
            if (state.Status == SqliteOptimizeStatus.RetryableFailure
                && CurrentOptimizeTimestamp() < state.NextRetryTimestamp)
            {
                return false;
            }
            state.Status = SqliteOptimizeStatus.InProgress;
            return true;
        }
    }

    /// <summary>F-04：发布成功状态（只有执行成功才到达）。</summary>
    private static void CompleteOptimizeSuccess(OptimizeState state)
    {
        lock (state)
        {
            state.Status = SqliteOptimizeStatus.Succeeded;
        }
    }

    /// <summary>F-04：记录失败——READONLY(8) 永久跳过；BUSY(5)/LOCKED(6) 可重试并退避。</summary>
    private static void RecordOptimizeFailure(OptimizeState state, int sqliteErrorCode)
    {
        Interlocked.Increment(ref _optimizeFailures);
        lock (state)
        {
            state.Failures++;
            if (sqliteErrorCode == 8)
            {
                state.Status = SqliteOptimizeStatus.PermanentSkip;
                return;
            }
            // 有限指数退避：200ms → 400ms → … → 上限 30s，避免持续锁竞争时每次连接都等待 busy_timeout。
            int shift = Math.Min(state.Failures - 1, 7);
            long delayMs = Math.Min(30_000L, 200L << shift);
            state.NextRetryTimestamp = CurrentOptimizeTimestamp() + delayMs;
            state.Status = SqliteOptimizeStatus.RetryableFailure;
        }
    }

    private static long CurrentOptimizeTimestamp()
        => OptimizeTimestampProviderForTests?.Invoke() ?? Environment.TickCount64;

    private static bool IsOptimizeTerminal(ulong libraryKey)
    {
        if (OptimizeStates!.TryGetValue(libraryKey, out OptimizeState? state))
        {
            lock (state)
                return state.Status is SqliteOptimizeStatus.Succeeded or SqliteOptimizeStatus.PermanentSkip;
        }
        return false;
    }

    private static void ReleaseOptimize(OptimizeState state)
    {
        // 取消/未分类异常只释放执行权并恢复 Pending；不写入 BUSY/LOCKED/READONLY 专用的
        // 失败计数与退避（原异常由调用方传播，下一次连接可立即重试）。
        lock (state)
        {
            if (state.Status == SqliteOptimizeStatus.InProgress)
            {
                state.Status = SqliteOptimizeStatus.Pending;
                state.NextRetryTimestamp = 0;
            }
        }
    }

    private static void MarkOptimizeResolved(HandleState? handleState, ulong libraryKey)
    {
        if (handleState is not null && IsOptimizeTerminal(libraryKey))
            handleState.OptimizeResolved = true;
    }

    private static void TryRunOptimizeOnce(DbConnection connection, HandleState? handleState = null)
    {
        ulong libraryKey = handleState?.LibraryKey
            ?? ConnectionStringFingerprint.Compute(connection.ConnectionString);
        if (!TryEnterOptimize(libraryKey, out OptimizeState state))
        {
            MarkOptimizeResolved(handleState, libraryKey);
            return;
        }
        Interlocked.Increment(ref _optimizeAttempts);
        bool resolved = false;
        try
        {
            using DbCommand opt = connection.CreateCommand();
            opt.CommandText = PragmaOptimizeOnOpen;
            if (OptimizeCommandExecutorForTests is { } executor)
                executor(opt);
            else
                opt.ExecuteNonQuery();
            CompleteOptimizeSuccess(state);
            resolved = true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 8)
        {
            // F-04：BUSY/LOCKED 可重试（有限退避），READONLY 永久跳过；不再永久记忆失败。
            RecordOptimizeFailure(state, ex.SqliteErrorCode);
            resolved = ex.SqliteErrorCode == 8;
        }
        catch
        {
            // 取消/未分类异常必须释放 InProgress，避免当前库永久失去重试机会；
            // 原异常继续向调用方传播。
            ReleaseOptimize(state);
            throw;
        }
        if (handleState is not null)
            handleState.OptimizeResolved = resolved;
    }

    private static async Task TryRunOptimizeOnceAsync(
        DbConnection connection, CancellationToken ct, HandleState? handleState = null)
    {
        ulong libraryKey = handleState?.LibraryKey
            ?? ConnectionStringFingerprint.Compute(connection.ConnectionString);
        if (!TryEnterOptimize(libraryKey, out OptimizeState state))
        {
            MarkOptimizeResolved(handleState, libraryKey);
            return;
        }
        Interlocked.Increment(ref _optimizeAttempts);
        bool resolved = false;
        try
        {
            await using DbCommand opt = connection.CreateCommand();
            opt.CommandText = PragmaOptimizeOnOpen;
            if (OptimizeCommandExecutorForTests is { } executor)
                executor(opt);
            else
                await opt.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            CompleteOptimizeSuccess(state);
            resolved = true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 8)
        {
            RecordOptimizeFailure(state, ex.SqliteErrorCode);
            resolved = ex.SqliteErrorCode == 8;
        }
        catch
        {
            ReleaseOptimize(state);
            throw;
        }
        if (handleState is not null)
            handleState.OptimizeResolved = resolved;
    }

    /// <summary>SQLite 连接初始化：开启 FK 约束 + WAL 模式 + 写入/读取 PRAGMA 调优。
    /// 数据库文件被其他进程锁定时受调用方取消/超时约束。
    /// <para><b>PRAGMA 调优</b>（统一执行一次，单次往返）：
    /// busy_timeout=5000（并发写下 BUSY 在引擎内等待至多 5s，替代上层重试的 CTS+退避循环；
    /// 2026-09-25 引入）；
    /// synchronous=NORMAL（WAL 下安全，减少 fsync，写性能提升）；
    /// cache_size=-2000（2MB 页缓存 = 引擎默认；C4 双轴实测 2026-12-06：
    /// 97MB 库 + mmap 256MB 下，64MB 与 2MB 的点查/扫描吞吐无显著差（2MB+mmap 组
    /// 点查 5.7µs / 扫描 9.8ms 反而略优），而 32 连接扫描时 64MB 组进程 WorkingSet
    /// 增量约 +103MB、2MB 组约 +14MB——mmap 已承担文件页缓存，pager cache 再加 64MB
    /// 是重复缓存。原 64MB 是「每连接上限」而非预分配，多连接下按需求填满后形成放大）；
    /// temp_store=MEMORY（临时表/索引走内存；引擎编译选项 TEMP_STORE=2 已内置，此处显式
    /// 固定防第三方引擎漂移）；
    /// journal_size_limit=67108864（64MB 上限防 WAL 无界膨胀拖慢检查点；2026-09-25 引入）；
    /// wal_autocheckpoint=1000（WAL 自动检查点，默认即 1000，显式固定防部署漂移）；
    /// analysis_limit=400（约束后续 PRAGMA optimize/ANALYZE 的采样成本，官方推荐值）；
    /// <b>optimize=0x10002</b>（2026-10-14 SQLite 3.54 适配轮）：官方对<b>长生命周期连接</b>的
    /// 推荐形态——"when first opened, run PRAGMA optimize=0x10002"。M.D.S 池化的原生句柄正是
    /// 长生命周期物理连接，整组 PRAGMA 每句柄只执行一次的池化去重恰好等价于"first opened"。
    /// 掩码语义（官方 pragma.html）：0x02 分析可能受益的表 + 0x10000 检查<b>全部</b>表尺寸
    /// （默认掩码只看近期用过的表）；0x10 位默认开启（ANALYZE 期间施加临时 analysis_limit），
    /// 加上前置的 analysis_limit=400，成本有界。收益：查询计划统计（sqlite_stat1）随首开建立，
    /// 数据演化的长跑应用不再依赖应用侧手动 ANALYZE。</para>
    /// <para><b>mmap_size=268435456</b>（256MB mmap I/O）仅文件数据库追加。C4 实测（2026-12-06）：
    /// mmap 是单连接读吞吐的实际贡献项——有 mmap 组点查 5.6~5.7µs、扫描 9.8~10.1ms，
    /// 无 mmap 组 7.8~9.0µs、11.1~13.5ms；内存增量由 pager cache 贡献较小（2MB cache + mmap
    /// 组的 32 连接增量约 14MB）。</para>
    /// <para><b>内存库分支收窄</b>：<c>:memory:</c> 库仅执行 foreign_keys / busy_timeout /
    /// cache_size / analysis_limit——journal_mode=WAL / synchronous(fsync) / wal_autocheckpoint
    /// (检查点) / journal_size_limit / mmap_size 对无文件 I/O 的内存库均无语义（SQLite 静默
    /// 返回不报错但徒增误导）；temp_store 本就以内存为目标；optimize 同样不落（内存库无
    /// 持久统计面）。</para>
    /// <para><b>进阶调优入口</b>（建库参数/内存足迹/安全取舍，经既有
    /// <see cref="DbOptions.SessionSetupSql"/> 通道，Provider 初始化后执行、可覆盖上述默认）：
    /// <c>PRAGMA page_size=16384</c>（批量/大行负载，须在库首次创建前生效——对既有库为静默
    /// no-op，改页大小需 VACUUM）；<c>PRAGMA mmap_size=1073741824</c>（读密集型提至 1GB）；
    /// <c>PRAGMA secure_delete=OFF</c>（删除密集负载消除删页覆写写放大——引擎默认 ON，
    /// 关闭属安全取舍：已删内容不再清零，加密库上意味着 forensic 残留，请按威胁模型评估）；
    /// 定期 <c>PRAGMA optimize</c>（官方对长跑应用的建议节奏为小时/天级——首开已由本
    /// Provider 的 0x10002 形态覆盖，数据快速演化的应用可经应用侧定时器补跑；<c>Pooling=False</c>
    /// 的短生命周期真实关闭形态，官方建议在关闭前执行一次 <c>PRAGMA optimize</c>，可放入
    /// 会话末尾的 SessionSetupSql 或应用侧关闭序列）。</para>
    /// <para><b>池化复用（2026-10-02，H23② 2026-12-06 修订）</b>：整组 PRAGMA 每个物理连接
    ///（池化原生句柄）只执行一次；未标脏的复用零往返。会话执行过原始 SQL/存储过程等可能改写
    /// 连接态的操作后句柄被标脏（<see cref="MarkConnectionStateUnknown"/>），下次取用**完整重跑
    /// 整组 PRAGMA**（实测整组 8.6µs / 3KB）——原实现只重设 foreign_keys，用户改过的其它
    /// PRAGMA 会跨租期泄漏。需要每会话复位的设置请放进
    /// <see cref="DbOptions.SessionSetupSql"/>：执行会话 SQL 前会话层先调用
    /// <see cref="InvalidateConnectionInitialization"/>，该句柄下次被取用时同样完整初始化。</para></summary>
    public static async Task InitializeConnectionAsync(DbConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        (bool isInMemory, bool isReadOnly, bool isPooled) = ResolveConnectionMode(connection.ConnectionString);
        // 只有池化文件库会复用原生句柄（探针实测：共享内存库与 Pooling=False 每次 Open 都是新句柄）——
        // 其余形态不登记，免去每会话一次弱表写入（BDN 共享内存库形态实测 +25~33B/会话）
        object? handle = isPooled ? (connection as SqliteConnection)?.Handle : null;
        // H23②（2026-12-06）：干净句柄零往返；新句柄与脏句柄都走完整初始化（理由见同步版）。
        if (handle is not null && InitializedHandles!.TryGetValue(handle, out HandleState? state) && !state.Dirty)
        {
            if (state.OptimizeEligible && !state.OptimizeResolved)
                await TryRunOptimizeOnceAsync(connection, ct, state).ConfigureAwait(false);
            return;
        }

        await using DbCommand command = connection.CreateCommand();
        command.CommandText = isInMemory || isReadOnly ? PragmaNarrow : PragmaFileDb;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (!isInMemory && !isReadOnly)
            await TryRunOptimizeOnceAsync(connection, ct).ConfigureAwait(false);   // D11：每数据库文件一次
        // 只在整组成功后登记——中途失败的句柄下次仍走完整路径
        if (handle is not null)
        {
            ulong libraryKey = ConnectionStringFingerprint.Compute(connection.ConnectionString);
            InitializedHandles!.AddOrUpdate(handle, new HandleState
            {
                LibraryKey = libraryKey,
                OptimizeEligible = !isInMemory && !isReadOnly,
                OptimizeResolved = !isInMemory && !isReadOnly && IsOptimizeTerminal(libraryKey),
            });
        }
    }

    /// <summary>会话执行过可能改写连接态的原生 SQL（含存储过程/批量脚本/DDL/裸连接）——
    /// 把已初始化句柄标脏：下一次初始化**完整重跑整组 PRAGMA**（H23②，2026-12-06；原实现只
    /// 重设 <c>foreign_keys</c>，用户经原始 SQL 改过的其它调优/安全项会跨租期泄漏）。</summary>
    public static void MarkConnectionStateUnknown(DbConnection connection)
    {
        if ((connection as SqliteConnection)?.Handle is { } handle
            && InitializedHandles!.TryGetValue(handle, out HandleState? state))
        {
            state.Dirty = true;
        }
    }

    /// <summary>连接串 → (内存库, 只读, 池化文件库)，按连接串缓存。
    /// <para>v5.0 阶段 3.5：检测 :memory: 数据库——文件 I/O 治理类 PRAGMA 仅对文件库有意义。
    /// ITM-733(r20)：原用 ConnectionString.Contains(":memory:") 子串判定——DataSource 恰含该子串
    /// 的真实文件库（Linux 合法文件名，如 /tmp/mem:memory:1.db）被误判为内存库，静默跳过
    /// WAL/synchronous/mmap 配置。改走 SqliteConnectionStringBuilder 结构化解析。
    /// C3（2026-10-01 全 API 逐项轮）：解析结果按连接串缓存——原实现每会话 Open 都付一次
    /// builder 解析（含内部键值解析分配）；解析是连接串的纯函数。容量守卫防动态连接串无界。</para></summary>
    private static (bool IsInMemory, bool IsReadOnly, bool IsPooled) ResolveConnectionMode(string connectionString)
    {
        // ModuleInitializer 保证非 null（见字段 doc 的形态约束）。
        System.Collections.Concurrent.ConcurrentDictionary<ulong, (bool IsInMemory, bool IsReadOnly, bool IsPooled)> modeCache =
            ConnectionModeCache!;
        // D06：键 = 连接串指纹（明文不入静态字典）
        ulong cacheKey = ConnectionStringFingerprint.Compute(connectionString);
        if (modeCache.TryGetValue(cacheKey, out (bool IsInMemory, bool IsReadOnly, bool IsPooled) cachedMode))
            return cachedMode;

        (bool IsInMemory, bool IsReadOnly, bool IsPooled) mode;
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            string dataSource = builder.DataSource ?? string.Empty;
            // H23（2026-12-03）：识别 file: URI 的 mode=ro / mode=memory 参数
            // V03（2026-12-10）：file::memory:?cache=shared 是 SQLite 官方共享内存库写法——探针实测
            // Microsoft.Data.Sqlite 把 DataSource 保留为整个 URI（Mode 仍是 ReadWriteCreate），
            // 原判定只看 mode=memory 参数，此形态被当文件库（对内存库执行 WAL/mmap PRAGMA 且判可池化）。
            bool uriMemory = false;
            bool uriReadOnly = false;
            if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                int q = dataSource.IndexOf('?', StringComparison.Ordinal);
                ReadOnlySpan<char> path = q >= 0 ? dataSource.AsSpan(0, q) : dataSource.AsSpan();
                // 去掉 file: 前缀后的主体恰为 :memory:（file::memory: 与 file::memory:?cache=shared 两形态）
                uriMemory = path["file:".Length..].Equals(":memory:", StringComparison.OrdinalIgnoreCase);
                if (q >= 0)
                {
                    ReadOnlySpan<char> query = dataSource.AsSpan(q + 1);
                    uriMemory |= query.Contains("mode=memory", StringComparison.OrdinalIgnoreCase);
                    uriReadOnly = query.Contains("mode=ro", StringComparison.OrdinalIgnoreCase)
                        && !query.Contains("mode=rw", StringComparison.OrdinalIgnoreCase);
                }
            }
            bool isInMemory = builder.Mode == SqliteOpenMode.Memory
                || uriMemory
                || string.IsNullOrEmpty(dataSource)
                || string.Equals(dataSource, ":memory:", StringComparison.Ordinal);
            bool isReadOnly = builder.Mode == SqliteOpenMode.ReadOnly || uriReadOnly;
            mode = (isInMemory, isReadOnly, builder.Pooling && !isInMemory);
        }
        catch (ArgumentException)
        {
            // 非法连接串由后续命令执行报错；此处保守按文件库处理（不静默降级耐久性配置），且不登记句柄
            mode = (false, false, false);
        }
        if (modeCache.Count < MaxConnectionModeCacheEntries)
            modeCache.TryAdd(cacheKey, mode);
        return mode;
    }

    /// <summary>作废该连接原生句柄的"已完整初始化"登记——会话层在执行用户会话 SQL 之前调用
    /// （会话 SQL 可改写连接级 PRAGMA）；该句柄下次被取用时重新执行整组 PRAGMA。</summary>
    public static void InvalidateConnectionInitialization(DbConnection connection)
    {
        if ((connection as SqliteConnection)?.Handle is { } handle)
            InitializedHandles!.Remove(handle);
    }

    /// <summary>用 PRAGMA table_xinfo 查询列信息，列名位于结果集序号 1。
    /// SQLite 不支持实体 Schema——schema 非空时抛 <see cref="NotSupportedException"/>。
    /// <para><b>为什么用 table_xinfo 而不是 table_info</b>：table_info 不返回 GENERATED 列，
    /// <c>[Computed]</c> 映射的 <c>GENERATED ALWAYS AS (...) STORED</c> 列会被
    /// <c>ValidateSchemaAsync</c> 与迁移漂移检测误报为"库内缺失"。table_xinfo 返回含
    /// hidden 与 generated 列；对无虚拟列的普通表，列集与 table_info 完全一致（多出的只有
    /// 虚拟表的 hidden 列，本项目不生成虚拟表）。最低引擎 3.26。</para></summary>
    public static int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!string.IsNullOrWhiteSpace(schema))
            throw new NotSupportedException("The SQLite provider does not support entity schema configuration.");
        // S2077 报备（M1-5）：PRAGMA 不支持参数占位——表名经 QuoteIdentifier 转义（标识符面）
#pragma warning disable S2077
        command.CommandText = $"PRAGMA table_xinfo({QuoteIdentifier(tableName)})";
#pragma warning restore S2077
        return 1;
    }

    /// <summary>创建 SqliteParameter;value 为 null 时转为 <see cref="DBNull.Value"/>(ADO.NET 中 null 参数值不会被发送)。</summary>
    public static DbParameter CreateParameter(string name, object? value)
        => new SqliteParameter(name, value ?? DBNull.Value);

    /// <summary>B（7.9.0）：SQLite 不支持 Provider 私有参数类型名——明确拒绝并建议通用 DbType 提示。</summary>
    public static void ApplyParameterTypeHint(DbParameter parameter, string providerType)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        throw new NotSupportedException(
            $"The SQLite provider does not support provider-specific parameter type hints (requested '{providerType}'). " +
            "Use SqlParam.WithDbType(value, dbType) for generic DbType hints.");
    }

    /// <summary>SQLITE_BUSY (5) / SQLITE_LOCKED (6)——数据库或表被其他连接锁定,属可重试瞬时故障。</summary>
    public static bool IsTransient(Exception exception)
        => exception is SqliteException { SqliteErrorCode: 5 or 6 };

    /// <summary>SQLITE_CONSTRAINT_UNIQUE (2067) / SQLITE_CONSTRAINT_PRIMARYKEY (1555)——
    /// 仅唯一/主键冲突。主码 19 涵盖 NOT NULL(1299)/FK(787) 等全部约束违规，
    /// 按主码判定会把数据完整性错误误报为"记录已存在"（ITM-403）。
    /// R4（v6.0）：对统一翻译异常幂等——InsertAsync 抛出的 UniqueConstraintViolationException
    /// 再判定仍为 true（Inner 承载原生扩展码）。</summary>
    public static bool IsUniqueViolation(Exception exception)
        => exception is UniqueConstraintViolationException
            or SqliteException { SqliteErrorCode: 19, SqliteExtendedErrorCode: 2067 or 1555 };

    /// <summary>批量插入——A 方案（2026-10-25）：行预编译形态，单行 INSERT 语句 +
    /// 列数个参数一次建立，事务内逐行只写 Value（命令文本恒定命中连接级语句缓存）。
    /// 探针实测每行 2.2~2.6µs，对多值形态 8.6~9.4µs（UpsertProbe 2026-10-25）。
    /// <para><b>batchSize 语义变更</b>：不再决定语句形状（兼容保留，≤0 仍拒绝）；
    /// 整批一个事务，全有或全无。联网方言的多值/加载器形态不受影响（MySQL 走
    /// <see cref="MultiValueBulkInsert"/>、PG 走 Binary COPY）。</para>
    /// <para><b>999 参数上限的适用面</b>：行预编译语句参数数恒为列数，单语句上限
    /// 不再约束批宽；<see cref="SqlLimits.MaxBindParametersFor"/> 的大值证伪结论
    /// （大批参数使多值语句劣化 6~16×）针对多值形态，与本路径无冲突。</para></summary>
    /// <para>r6-N2：隔离级别参数仅为接口形态同步（SQLite 事务隔离单一 Serializable，
    /// BeginTransactionAsync 忽略隔离参数差异；r9-S4：本调用点走 BulkContext 默认值（ReadCommitted），非透传——行为中性，措辞订正）。</para>
    public static Task<long> BulkInsertAsync<T>(DbConnection conn, DbTransaction? transaction,
        IReadOnlyList<T> entities, int batchSize, int commandTimeoutSeconds, CancellationToken ct,
        System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted)
        where T : class, new()
        => RowPreparedBulkInsert.ExecuteAsync(
            conn, transaction, entities,
            new BulkContext(
                batchSize,
                // S05（2026-12-10）：原硬编码 999 与 SqlLimits.MaxBindParametersFor(Sqlite) 同值但无同源
                // 约束（两处各自可漂移）——收敛到单一真源。
                MaxParametersPerStatement: SqlLimits.MaxBindParametersFor(SqlDialect.Sqlite),
                QuoteIdentifier, CreateParameter, commandTimeoutSeconds, isolationLevel),
            ct);
}
