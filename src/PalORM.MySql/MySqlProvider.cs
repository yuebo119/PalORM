using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using MySqlConnector;
using Microsoft.Extensions.Logging;

namespace PalORM.MySql;

/// <summary>MySQL Provider —— MySqlConnector 适配。</summary>
public sealed class MySqlProvider : IDbProvider
{
    /// <summary>连接判死（2026-11-04，FLT-4；M13 2026-12-03 补 1053 ServerShutdown）：
    /// 1053 服务端关闭、2006 连接已断、2013 查询中丢失连接、2055 服务器端连接丢失。
    /// <para><b>D05（2026-12-09，P1-26）</b>：并入驱动 <c>IsTransient</c> 语义——连接超时
    /// 此前不在判据内，一次超时使会话不自愈。transient 重试前重建物理连接是安全上界。</para></summary>
    public static bool IsConnectionFailure(Exception exception)
        // S08（2026-12-12 全量重读审计缺陷 16）：判死只看驱动状态与错误码——原实现的
        // `DbException { IsTransient: true }` 首条把驱动瞬态（锁等待超时 1205/1213 等）
        // 一并判成连接故障。消息子串只用于无服务端错误码的驱动特有形态（末位兜底）。
        => (exception is MySqlException { Number: 1053 or 2006 or 2013 or 2055 })
            // 连接被杀后驱动抛的是普通 InvalidOperationException（状态 Broken）
            // 连接被杀后读结果集：驱动抛 Number=0 的 MySqlException（无服务端错误码）
            || (exception is MySqlException mysql && mysql.Number == 0
                && mysql.Message.Contains("Failed to read the result set", System.StringComparison.Ordinal))
            || (exception is InvalidOperationException invalid && invalid.Message.Contains("current state is Broken", System.StringComparison.Ordinal));

    /// <summary>Provider 名称:MySql。</summary>
    public static string Name => "MySql";

    /// <summary>SQL 方言标识:<see cref="SqlDialect.MySql"/>。</summary>
    public static SqlDialect Dialect => SqlDialect.MySql;

    /// <summary>2026-10-22 终审 P1-8：COM_RESET_CONNECTION 清会话变量（sql_mode/用户变量等）。
    /// 连接串 ConnectionReset=false 只跳过自动归还复位，显式调用不受影响。
    /// <para><b>F21（2026-12-04，P1-17）</b>：复位加超时——原实现忽略 <paramref name="commandTimeoutSeconds"/>
    /// 且只吃调用方 ct，黑洞/半开连接上 COM_RESET_CONNECTION 可无界挂起。超时归一为
    /// <see cref="TimeoutException"/> 并打基础设施标记（与命令超时同口径）。</para>
    /// <para><b>7.5.0 弃用（S07）</b>：策略为 <see cref="SessionResetStrategy.CloseAndReopen"/> 后，
    /// 租出路径走关闭重开、释放路径走清池，本方法在库内两条路径上都不可达（CI 覆盖率实测 0%）。
    /// 直接调用仍可用，但驱动池复用的连接对象携带过期 prepared 映射的缺陷（P0-01）由策略层规避，
    /// 调用方不应再依赖本方法复位。保留一个 MINOR 周期，8.0.0 删除。</para></summary>
    [System.Obsolete(
        "MySqlProvider.ResetConnectionStateAsync is not used by the session reset pipeline since 7.5.0 "
        + "(SessionResetStrategy.CloseAndReopen). Direct calls still work, but the P0-01 prepared-statement "
        + "reuse defect makes this reset insufficient; use the session-level reset path. Removed in 8.0.0.")]
    public static async Task ResetConnectionStateAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
    {
        if (connection is not MySqlConnection mySqlConnection)
            return;
        if (commandTimeoutSeconds <= 0)
        {
            await mySqlConnection.ResetConnectionAsync(ct).ConfigureAwait(false);
            return;
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(commandTimeoutSeconds));
        try
        {
            await mySqlConnection.ResetConnectionAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            var timeout = new TimeoutException(
                $"Connection reset exceeded its {commandTimeoutSeconds}s timeout.", ex);
            timeout.Data["PalORM.InfrastructureTimeout"] = true;
            throw timeout;
        }
    }

    /// <summary>D01（2026-12-09）：COM_RESET_CONNECTION 释放服务端语句但不清 MySqlConnector
    /// 客户端预编译映射——复位后复用槽的旧语句 id 会持续发往服务端报 1243（P0-01）。覆盖为
    /// false 使复位路径改走"关闭重开连接"（驱动缓存与服务端语句同时归零）。</summary>
    public static bool PreservesPreparedStatementsOnReset => false;

    /// <summary>S07（2026-12-10）：MySQL 的复位动作是"租出关闭重开 + 释放清池"——
    /// COM_RESET_CONNECTION 与驱动池复用连接对象的组合会产出过期 prepared 映射（见枚举文档）。</summary>
    public static SessionResetStrategy SessionResetStrategy => SessionResetStrategy.CloseAndReopen;

    /// <summary>D02（2026-12-09）：释放路径复位失败时清池——脏物理连接不再被下一逻辑会话取用。</summary>
    public static void ClearPool(DbConnection connection)
    {
        if (connection is MySqlConnection mySqlConnection)
            MySqlConnection.ClearPool(mySqlConnection);
    }

    /// <summary>P2-2：池化空闲会话租出前的轻量探活。
    /// <para><b>D09（2026-12-09，P2）</b>：独立上限 <c>min(commandTimeout, 5s)</c>——CommandTimeout=0
    /// （无限等待）时黑洞地址可让租出探活无界挂起。实现与 PG 共用 <see cref="ConnectionValidator"/>。</para></summary>
    public static Task ValidateConnectionAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
        => ConnectionValidator.ValidateAsync(connection, commandTimeoutSeconds, ct);

    /// <summary>创建连接并把 <see cref="DbOptions"/> 池配置映射到 MySqlConnector 连接串:
    /// MaximumPoolSize / ConnectionIdleTimeout(秒)/ ConnectionLifeTime(分钟换算为秒);
    /// MySqlConnector 池参数为 uint,checked 转换防负值/溢出静默截断。
    /// <para><b>连接串调优（S02，2026-12-12 起）</b>：仅当连接串未显式给出该键且驱动仍是默认值
    /// 时按推荐改写，且三个语义旋钮默认不翻转：
    /// ConnectionReset: true→false（复位归入 PalORM 复位策略，保持改写）；
    /// CancellationTimeout: 2→5（软取消 5 秒后强制关闭，避免连接泄漏）；
    /// ServerRedirectionMode: Disabled→Preferred（Azure MySQL 直连后端）；
    /// AutoEnlist / AllowLoadLocalInfile 保持驱动默认（环境事务与安全语义，需显式开启）；
    /// UseCompression 不写（见下方 ITM-730 订正）。全部旋钮的显式清单见
    /// <see cref="DbOptions.ConnectionStringTuning"/>。</para>
    /// <para><b>判断策略</b>：用"属性当前值 == ADO.NET 默认值"作为"用户未显式设置"的判据
    /// （同 PostgreSqlProvider，详见其注释）。
    /// <b>布尔旋钮边界（审计 PROV-011，PROV-001 起已可区分）</b>：AutoEnlist/ConnectionReset 等
    /// 布尔参数显式给出时不再被改写（此前显式 true 会被静默改为 false，导致环境事务脱离
    /// ITM-643 / 会话状态隔离失效）。唯一例外是 <c>AllowLoadLocalInfile</c>：其改写属安全策略
    /// （ADR-G 三层兜底裁决在案），ADR-G 的前提"builder 层无法区分未设置与显式 false"已被
    /// 实测证伪，但改写与否需用户裁决后再动，当前维持现状。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "本方法是连接串调优旋钮的线性清单（池参数 + 预编译/缓冲/环境事务），"
            + "复杂度来自旋钮数量而非嵌套；PROV-001 起每个旋钮多一个显式键判定条件。"
            + "拆分会把 ITM-612 的'单点覆盖口径'打散到多处，反而增加漂移风险。")]
    public static DbConnection CreateConnection(string connectionString, DbOptions options)
    {
        // V03（2026-12-10）：null 连接串此前落到指纹计算才失败（NRE 而非参数异常）
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        // MySQL-6（2026-09-27，PG-6 同构移植）：改写结果按全部输入缓存——探针十四实测
        // 单次成本 = MySqlConnectionStringBuilder 解析 4.00µs + 9× Keys LINQ 扫描 3.46µs ≈ 7.5µs；
        // PerfHub 夹具用共享连接不经过，但每操作自建会话用法（DataSession.CreateAsync per op）
        // 全额支付。缓存命中后只剩字典查询 + new MySqlConnection（0.04µs）。
        // F-01（2026-12-20 全量审计）：缓存键改由 ConnectionRewriteKey 强类型承载全部输入
        //（连接串指纹 + Provider + 策略版本 + 池/预编译默认旋钮 + ConnectionStringTuning 全字段快照），
        // 不再手工维护 tuple 字段清单——旧键漏 tuning 字段导致同串跨配置串值。
        // F-02：缓存值改为结构化改写计划（不含凭据明文）；会话池绑定的档案缓存优先。
        ConnectionRewriteKey cacheKey = ConnectionRewriteKey.Create(
            ConnectionRewriteProvider.MySql, connectionString, options);
        ConnectionRewritePlanCache cache = DbOptionsRewritePlanCache.TryGet(options) ?? StaticRewritePlanCache;
        // OPT-3（2026-12-03）：无锁 TryGetValue 快路径，仅未命中时检查容量，消除每次建连的 Count 全桶锁
        if (!cache.TryGet(cacheKey, out ConnectionRewritePlan plan))
        {
            plan = RewriteConnectionString(connectionString, options, cacheKey);
            cache.Add(cacheKey, plan);
        }
        return new MySqlConnection(MaterializeConnectionString(plan, connectionString));
    }

    /// <summary>MySQL-6：改写计划缓存——键 = <see cref="ConnectionRewriteKey"/> 承载的全部改写输入
    ///（F-01 起含 <see cref="ConnectionStringTuning"/> 全部字段与 null 状态）。
    /// F-02 起值为结构化改写计划（原始串含敏感键时不保存凭据值）。
    /// 键空间上限 = 连接串变体数 × 配置组合数；工厂失败（非法连接串）不缓存，异常照旧传播。</summary>
    /// <remarks>F19（2026-12-04，P1-15）：键用连接串指纹而非明文（含密码的连接串不得常驻堆，P0 凭据红线）。
    /// 碰撞只表现为共享改写结果（纯函数），不产生错误连接串。</remarks>
    private static readonly ConnectionRewritePlanCache StaticRewritePlanCache = new();

    /// <summary>F-01/F-02 测试观测点：进程级静态改写计划缓存。</summary>
    internal static ConnectionRewritePlanCache RewritePlanCacheForTests => StaticRewritePlanCache;

    /// <summary>F-02：敏感键规范名（<c>builder.Keys</c> 的规范化输出）。值不入计划缓存。</summary>
    private static readonly HashSet<string> MySqlSensitiveKeySet = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password", "SSL Cert", "SSL Key", "SSL CA",
        "Certificate File", "Certificate Password", "Server RSA Public Key File",
    };

    /// <summary>F-02：敏感键别名（规范名 → 原始串可能的写法；其余键由扫描器的
    /// 忽略空白/大小写比较覆盖，如 <c>SslCert</c> ≡ <c>SSL Cert</c>）。</summary>
    private static readonly Dictionary<string, string[]> MySqlSensitiveAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Password"] = ["Pwd"],
    };

    /// <summary>MySQL-6：连接串旋钮改写的实际逻辑（从 CreateConnection 原样抽出，逻辑零变更）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "MySQL-6：连接串调优旋钮改写（原 CreateConnection 主体原样抽出）——线性旋钮清单，"
            + "复杂度来自旋钮数量而非嵌套；拆分会打散 ITM-612 的'单点覆盖口径'。")]
    private static ConnectionRewritePlan RewriteConnectionString(
        string connectionString, DbOptions options, ConnectionRewriteKey cacheKey)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString);
        // S01（2026-12-12 全量重读审计缺陷 2）：改写清单收集（仅配置 LoggerFactory 时分配），
        // 首次建连打印一次（按连接串指纹去重）。
        List<string>? changes = options.LoggerFactory is null ? null : [];
        // S01：显式清单优先——非 null 的旋钮直接写入，覆盖连接串内嵌值与下方推荐策略。
        var tuning = options.ConnectionStringTuning;
        if (tuning is not null)
        {
            if (tuning.MaxPoolSize is { } maxPool)
            {
                builder.MaximumPoolSize = checked((uint)maxPool);
                changes?.Add($"Maximum Pool Size={maxPool}");
            }
            if (tuning.MinPoolSize is { } minPool)
            {
                builder.MinimumPoolSize = checked((uint)minPool);
                changes?.Add($"Minimum Pool Size={minPool}");
            }
            if (tuning.PoolIdleTimeoutSeconds is { } idle)
            {
                builder.ConnectionIdleTimeout = checked((uint)idle);
                changes?.Add($"Connection Idle Timeout={idle}");
            }
            if (tuning.PoolLifetimeMinutes is { } lifetime)
            {
                builder.ConnectionLifeTime = checked((uint)(lifetime * 60));
                changes?.Add($"Connection Lifetime={lifetime * 60}s");
            }
            if (tuning.CancellationTimeoutSeconds is { } cancel)
            {
                builder.CancellationTimeout = cancel;
                changes?.Add($"Cancellation Timeout={cancel}");
            }
            if (tuning.AutoEnlist is { } autoEnlist)
            {
                builder.AutoEnlist = autoEnlist;
                changes?.Add($"Auto Enlist={autoEnlist}");
            }
            if (tuning.ConnectionReset is { } reset)
            {
                builder.ConnectionReset = reset;
                changes?.Add($"Connection Reset={reset}");
            }
            if (tuning.AllowLoadLocalInfile is { } localInfile)
            {
                builder.AllowLoadLocalInfile = localInfile;
                changes?.Add($"Allow Load Local Infile={localInfile}");
            }
            if (tuning.ServerRedirectionPreferred is { } redirect)
            {
                builder.ServerRedirectionMode = redirect
                    ? MySqlServerRedirectionMode.Preferred
                    : MySqlServerRedirectionMode.Disabled;
                changes?.Add($"Server Redirection Mode={(redirect ? "Preferred" : "Disabled")}");
            }
        }
        // ITM-612：池参数遵循下方系列的"仅默认时覆盖"策略——原对象初始化器在连接串解析后
        // 无条件覆盖，连接串内嵌池参数被静默改写为 DbOptions 默认值。
        // MySqlConnector 默认：MaximumPoolSize=100 / ConnectionIdleTimeout=180 / ConnectionLifeTime=0。
        // PROV-001（2026-09-23）：判据补 ContainsKey（键集只含显式出现的键）——"值 == 驱动默认"
        // 无法区分"用户没设"与"用户显式设成默认值"（后者会被静默改写，用户意图落空）。
        // 两条件同时保留：ContainsKey 管用户意图，值比对管驱动默认值漂移。键名经 MySqlConnector
        // 2.6.2 探针实测。
        if (!HasExplicitKey(builder, "Maximum Pool Size") && builder.MaximumPoolSize == 100)
        {
            builder.MaximumPoolSize = checked((uint)options.MaxPoolSize);
            changes?.Add($"Maximum Pool Size={options.MaxPoolSize}");
        }
        // C4（v5.6.0）：空闲保留下限——0 = 不覆盖（MySqlConnector 默认 0）。>0 时
        // ConnectionIdleTimeout 到期修剪至少保留这么多条（官方 XML 文档语义），
        // 避免稀疏流量清池后突发查询重建物理连接。uint 池参数 checked 转换。
        if (options.MinPoolSize > 0 && !HasExplicitKey(builder, "Minimum Pool Size") && builder.MinimumPoolSize == 0)
        {
            builder.MinimumPoolSize = checked((uint)options.MinPoolSize);
            changes?.Add($"Minimum Pool Size={options.MinPoolSize}");
        }
        // v5.6：0 = 不覆盖（保留 MySqlConnector 默认 180 秒）——理由同 PostgreSqlProvider。
        if (options.PoolIdleTimeoutSeconds > 0 && !HasExplicitKey(builder, "Connection Idle Timeout")
            && builder.ConnectionIdleTimeout == 180)
        {
            builder.ConnectionIdleTimeout = checked((uint)options.PoolIdleTimeoutSeconds);
            changes?.Add($"Connection Idle Timeout={options.PoolIdleTimeoutSeconds}");
        }
        if (!HasExplicitKey(builder, "Connection Lifetime") && builder.ConnectionLifeTime == 0)
        {
            builder.ConnectionLifeTime = checked((uint)(options.PoolLifetimeMinutes * 60));
            changes?.Add($"Connection Lifetime={options.PoolLifetimeMinutes * 60}s");
        }

        // v5.0 阶段 3.2：仅当属性当前值等于 ADO.NET 默认值（且连接串未显式给出该键）时覆盖为调优推荐值。
        // MySqlConnector 默认值：AutoEnlist=true，ConnectionReset=true，UseCompression=false，
        // CancellationTimeout=2，AllowLoadLocalInfile=false，ServerRedirectionMode=Disabled。
        // S02（2026-12-12 全量重读审计缺陷 1/2）：AutoEnlist 与 AllowLoadLocalInfile 默认不再翻转——
        // 前者是环境事务语义（静默脱离 TransactionScope 的错误代价高于跳过检查的收益），后者是
        // 安全语义（恶意/被攻陷服务端可借 LOAD DATA LOCAL 读取客户端文件）。需要时经
        // ConnectionStringTuning（显式 true）或连接串显式键开启；LOAD DATA 的按操作启用见 S03。
        // ConnectionReset 归入复位策略并保持改写（PalORM 另有会话级复位，见会话池注释）。
        if (!HasExplicitKey(builder, "Connection Reset") && builder.ConnectionReset)
        {
            builder.ConnectionReset = false;
            changes?.Add("Connection Reset=False");
        }
        // ITM-730(r20) 订正：UseCompression 不在此赋值。本方法签名只接收 connectionString，
        // 无从区分"用户显式 true"与"部署环境注入"——原注释"显式固定防注入"无法实现（假承诺）。
        // 当前行为 = 不干预（用户设置优先），如需强制策略请在传入前构造连接串。
        if (!HasExplicitKey(builder, "Cancellation Timeout") && builder.CancellationTimeout == 2)
        {
            builder.CancellationTimeout = 5;
            changes?.Add("Cancellation Timeout=5");
        }
        // AllowLoadLocalInfile: S02 起默认不翻转——驱动默认 false 保留（安全语义：恶意/被攻陷
        // 服务端可借 LOAD DATA LOCAL 读取客户端本地文件）。需要 BulkCopy 加速时经
        // ConnectionStringTuning.AllowLoadLocalInfile=true 或连接串显式键开启；
        // 按操作启用（LOAD DATA 权限按需申请）见 S03。
        if (!HasExplicitKey(builder, "Server Redirection Mode")
            && builder.ServerRedirectionMode == MySqlServerRedirectionMode.Disabled)
        {
            builder.ServerRedirectionMode = MySqlServerRedirectionMode.Preferred;
            changes?.Add("Server Redirection Mode=Preferred");
        }

        string rewritten = builder.ConnectionString;
        LogTuningOnce(options, cacheKey, changes);
        return BuildRewritePlan(builder, rewritten);
    }

    /// <summary>F-02：把改写后的 builder 收敛为结构化计划——原始串含敏感键时剥离其值，
    /// 只保留非敏感键值对与敏感键名；不含敏感键时直接保存完整改写串（无凭据）。</summary>
    private static ConnectionRewritePlan BuildRewritePlan(
        MySqlConnectionStringBuilder builder, string rewrittenConnectionString)
    {
        string[] sensitiveKeys = [.. builder.Keys.Cast<string>().Where(static key => MySqlSensitiveKeySet.Contains(key))];
        if (sensitiveKeys.Length == 0)
            return ConnectionRewritePlan.ForCredentialFree(rewrittenConnectionString);

        var settings = new List<KeyValuePair<string, object?>>(builder.Keys.Count - sensitiveKeys.Length);
        foreach (string key in builder.Keys)
        {
            if (MySqlSensitiveKeySet.Contains(key)) continue;
            settings.Add(new KeyValuePair<string, object?>(key, builder[key]));
        }
        return ConnectionRewritePlan.ForRedacted([.. settings], sensitiveKeys);
    }

    /// <summary>F-02：从结构化计划重建连接串。无敏感键的计划直接返回缓存串；含敏感键的计划
    /// 用调用方本次传入的原始连接串提取凭据值（不驻留缓存）后重新组合。扫描器未命中的敏感键
    /// 回退到 builder 解析原始串（罕见路径，正确性优先）。</summary>
    private static string MaterializeConnectionString(
        ConnectionRewritePlan plan, string originalConnectionString)
    {
        if (plan.PlainConnectionString is { } plain)
            return plain;

        var builder = new MySqlConnectionStringBuilder();
        foreach (KeyValuePair<string, object?> setting in plan.Settings!)
            builder[setting.Key] = setting.Value;

        Dictionary<string, string> secrets = ConnectionStringSecretScanner.Extract(
            originalConnectionString, plan.SensitiveKeys!, MySqlSensitiveAliases);
        foreach (string sensitiveKey in plan.SensitiveKeys!)
        {
            if (secrets.TryGetValue(sensitiveKey, out string? value))
            {
                builder[sensitiveKey] = value;
            }
            else
            {
                var fallback = new MySqlConnectionStringBuilder(originalConnectionString);
                if (fallback.Keys.Cast<string>().Contains(sensitiveKey, StringComparer.OrdinalIgnoreCase))
                    builder[sensitiveKey] = fallback[sensitiveKey];
            }
        }
        return builder.ConnectionString;
    }

    /// <summary>S01：实际改写的旋钮清单打印一次（F-06 起去重键复用完整 <see cref="ConnectionRewriteKey"/>
    /// ——同连接串不同调优配置各自留下对应记录；上限 256 与改写缓存同纪律；只在配置 LoggerFactory
    /// 且确有改写时发生）。日志只含字段名与非敏感值，禁止输出连接串。</summary>
    private static void LogTuningOnce(DbOptions options, ConnectionRewriteKey cacheKey, List<string>? changes)
    {
        if (changes is not { Count: > 0 } || options.LoggerFactory is null) return;
        if (TuningLogged.Count >= 256) TuningLogged.Clear();
        if (!TuningLogged.TryAdd(cacheKey, 0)) return;
        LogTuningApplied(
            options.LoggerFactory.CreateLogger("PalORM.MySqlProvider"),
            string.Join("; ", changes), null);
    }

    private static readonly Action<ILogger, string, Exception?> LogTuningApplied =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(1, "ConnectionStringTuning"),
            "MySQL connection string tuning applied: {Changes}");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ConnectionRewriteKey, byte> TuningLogged = new();

    /// <summary>连接串是否显式给出某键（PROV-001，2026-09-23）。
    /// <b>不用</b> <c>ContainsKey</c>：MySqlConnector 2.6.2 的 ContainsKey 实测行为正确
    /// （未设置返回 false），但 Npgsql 10.0.3 对未设置的已知关键字返回 true——两 Provider
    /// 用同一判据（<c>Keys</c> 集合，只含显式出现的键）以避免"同一语义两种机制"的漂移。
    /// 冷路径（每会话一次），LINQ 形式可接受。</summary>
    private static bool HasExplicitKey(MySqlConnectionStringBuilder builder, string keyword)
        => builder.Keys.Cast<string>().Contains(keyword, StringComparer.OrdinalIgnoreCase);

    /// <summary>反引号引用标识符(MySQL 方言,非 SQL 标准双引号),内部反引号以 `` 转义。</summary>
    public static string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        // ITM-584/593: 三方言共享 IdentifierSafety 守卫（C0 控制字符族 + DEL）。
        IdentifierSafety.ThrowIfUnsafe(identifier);
        // L3：无内嵌反引号时 string.Replace 仍返回新实例——走 Concat 免掉一次纯拷贝。
        return identifier.Contains('`', StringComparison.Ordinal)
            ? $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`"
            : string.Concat("`", identifier, "`");
    }

    /// <summary>schema 与表名分别反引号引用后以点连接;MySQL 中 schema 即数据库名。
    /// 实现 static abstract 成员（IDbProvider 不提供默认实现——CS8926，见接口注释）。ITM-871（r23）：订正 doc 残留（原写"覆盖接口默认实现"）。</summary>
    public static string QuoteQualifiedIdentifier(string? schema, string identifier)
        => string.IsNullOrWhiteSpace(schema)
            ? QuoteIdentifier(identifier)
            : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(identifier)}";

    /// <summary>PERF-2.2（2026-11-05）：BulkCopy 目标的引用表名与主键列缓存——键 = 实体类型，
    /// 值附注册代际（注册表恢复/热重载后自动失效）。键空间 = 实体数，天然有限，与 PG 的
    /// <c>QuotedInsertTargetCache</c> 同纪律。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        Type, (int Generation, string QuotedTable, IReadOnlyList<string> PkColumns)> InsertTargetCache = new();

    /// <summary>PERF-2.1（2026-11-05）：入口取值下传的载体——把 <c>(CrudMetadata, 表名)</c>
    /// 包成单参，避免 <c>ExecuteBulkCopyAsync</c> 参数列表超长（S107）。</summary>
    private readonly struct InsertMetadata(CrudMetadata crud, string tableName)
    {
        public readonly CrudMetadata Crud = crud;
        public readonly string TableName = tableName;

        public static InsertMetadata FromType(Type entityType)
        {
            (CrudMetadata crud, string tableName) = BulkOperationFramework.EnsureInsertMetadata(entityType);
            return new InsertMetadata(crud, tableName);
        }
    }

    /// <summary>取（或构建并缓存）BulkCopy 目标的引用表名与主键列。未注册主键 → 空列表
    /// （AutoIncrement 缺省形态，读取器按无前缀列处理）。</summary>
    private static (string QuotedTable, IReadOnlyList<string> PkColumns) GetInsertTarget(
        Type entityType, string tableName)
    {
        int generation = PalORM_Runtime.RegistryGeneration;
        if (InsertTargetCache.TryGetValue(entityType, out var cached) && cached.Generation == generation)
        {
            return (cached.QuotedTable, cached.PkColumns);
        }
        string quotedTable = QuoteIdentifier(tableName);
        IReadOnlyList<string> pkColumns =
            PalORM_Runtime.PkColumns.TryGetValue(entityType, out string? pk) ? [pk] : [];
        InsertTargetCache[entityType] = (generation, quotedTable, pkColumns);
        return (quotedTable, pkColumns);
    }

    /// <summary>MySQL 不支持 RETURNING 子句(自增主键回读走 LAST_INSERT_ID 路径)。</summary>
    public static bool SupportsReturningClause => false;

    /// <summary>复用命令晋升时执行一次服务端预编译——MySQL 驱动没有 PostgreSQL 的自动预编译
    /// （逐次文本解析）；命令复用槽保证同 SQL、同参数形态，晋升点正是付一次
    /// COM_STMT_PREPARE 的最佳时点。实测重复单键读约 −10~18%。</summary>
    public static bool PrepareReusedCommands => true;

    /// <summary>全量物化支持同步逐行读（需 <see cref="DbOptions.UseSynchronousRowRead"/> 开启）。
    /// 5 轮交替实测同步 998 ns/行 vs 异步 1846~2043 ns/行。</summary>
    public static bool SupportsSynchronousRowRead => true;

    /// <summary>多条独立只读查询可经 <see cref="MySqlBatch"/> 合并为一次调用（本机单库
    /// 执行耗时时与顺序持平，WAN 下省 RTT；结果集迭代顺序与入队一致）。</summary>
    public static bool SupportsQueryPipeline => true;

    /// <summary>管道单批语句上限。</summary>
    public static int MaxPipelineCommands => 64;

    /// <summary>清空 local_infile 能力探测缓存（测试基础设施入口，经 InternalsVisibleTo 暴露给
    /// Integration 测试）。真库用例在运行中 SET GLOBAL local_infile=OFF 再恢复 ON，恢复后
    /// 缓存仍可能持有 OFF 结论至 60s TTL 到期，导致其余用例静默降级多值路径（BulkCopy 集成
    /// 覆盖率长期 0%，2026-10-18 审计实测）。生产代码不调用本方法。</summary>
    internal static void ResetLocalInfileProbeCache() => CapabilityProbeCache<LocalInfileProbe>.Clear();

    /// <summary>CURRENT_TIMESTAMP——注意 MySQL 返回会话时区时间(与 SQLite 的恒 UTC 语义不同,ITM-326)。</summary>
    public static string CurrentTimestampExpression => "CURRENT_TIMESTAMP";

    /// <summary>MySQL 无 CREATE INDEX IF NOT EXISTS：迁移幂等靠识别 1061 重名索引错误。
    /// <para><b>ITM-528 已知限制</b>：错误码 1061 只表示"索引名已存在"，无法区分
    /// "同名同构"（真正幂等，应跳过）与"同名异构"（旧索引列集不同，实为冲突）。
    /// 因此修改 [Index]/[Unique] 的列集但保留索引名后再迁移，旧索引会被当作幂等静默保留，
    /// 新列集不生效。规避方法：变更被索引列后需手动 DROP INDEX 旧索引再迁移，
    /// 或直接改用新的索引名。运行时无法安全区分两者，故此处不改判定逻辑。</para></summary>
    public static bool IsDuplicateSchemaObject(Exception exception)
        => exception is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyName };

    /// <summary>迁移锁（2026-12-11）：<c>GET_LOCK</c>。命名空间是服务器级，键必须带库名，
    /// 否则同实例不同库互相阻塞。超时由服务端控制（秒级），返回 1 成功 / 0 超时 / NULL 失败。
    /// 锁为连接级，连接断开自动释放。</summary>
    public static bool SupportsMigrationLock => true;

    /// <summary>迁移锁键：<c>palorm:migrate:{database}</c>（连接打开后 Database 才可靠）。</summary>
    public static string GetMigrationLockKey(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return $"palorm:migrate:{connection.Database}";
    }

    /// <summary>尝试获取 MySQL 迁移锁：0 超时返回 false；NULL（锁名过长/服务端拒绝）抛异常。
    /// <para><b>超时语义</b>：GET_LOCK 以秒计，非零超时向上取整；<see cref="TimeSpan.Zero"/>
    /// 为单次非阻塞尝试；<see cref="Timeout.InfiniteTimeSpan"/> 传 -1（MySQL 8.0+ 负数表示无限等待）。</para></summary>
    public static async Task<bool> TryAcquireMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction,
        string lockKey, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        int timeoutSeconds = timeout == Timeout.InfiniteTimeSpan
            ? -1
            : (int)Math.Ceiling(Math.Max(0d, timeout.TotalSeconds));
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        // GET_LOCK 在服务端阻塞等待 timeoutSeconds；驱动超时必须晚于服务端，否则用户拿到的是
        // 通用 MySqlException 超时而非 MigrationLockTimeoutException。无限等待时驱动也无限。
        command.CommandTimeout = timeoutSeconds < 0 ? 0 : Math.Max(30, timeoutSeconds + 5);
        command.CommandText = "SELECT GET_LOCK(@p0, @p1)";
        DbParameter keyParam = command.CreateParameter();
        keyParam.ParameterName = "@p0";
        keyParam.Value = lockKey;
        command.Parameters.Add(keyParam);
        DbParameter timeoutParam = command.CreateParameter();
        timeoutParam.ParameterName = "@p1";
        timeoutParam.Value = timeoutSeconds;
        command.Parameters.Add(timeoutParam);
        object? result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (result is null or DBNull)
        {
            throw new InvalidOperationException(
                $"GET_LOCK('{lockKey}') returned NULL: lock name exceeds 64 characters or the server rejected the request.");
        }
        return Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1L;
    }

    /// <summary>释放 MySQL 迁移锁；连接已断开时锁由服务端回收，不抛出。
    /// RELEASE_LOCK 返回 0（锁不属于本连接）或 NULL（锁不存在）时抛出，由 Core 记 Warning。</summary>
    public static async Task ReleaseMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction, string lockKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != System.Data.ConnectionState.Open)
            return;
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT RELEASE_LOCK(@p0)";
        DbParameter keyParam = command.CreateParameter();
        keyParam.ParameterName = "@p0";
        keyParam.Value = lockKey;
        command.Parameters.Add(keyParam);
        object? released = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (released is null or DBNull
            || Convert.ToInt64(released, CultureInfo.InvariantCulture) != 1L)
        {
            throw new InvalidOperationException(
                $"RELEASE_LOCK('{lockKey}') did not release the lock: the current session does not hold it.");
        }
    }

    /// <summary>1062 Duplicate entry——唯一约束冲突；1169/1586 是同一语义的另两条服务端错误码
    /// （1169 无索引名、1586 带索引名）。
    /// R4（v6.0）：对统一翻译异常幂等（UniqueConstraintViolationException 的 Inner 为 1062）。
    /// V03（2026-12-10）：补 1169/1586——复合唯一键与命名索引冲突此前不被识别为唯一冲突，
    /// 落入通用失败分支（重试/错误分类失准）。</summary>
    public static bool IsUniqueViolation(Exception exception)
        => exception is UniqueConstraintViolationException
            or MySqlException
            {
                ErrorCode: MySqlErrorCode.DuplicateKeyEntry
                    or MySqlErrorCode.DuplicateUnique
                    or MySqlErrorCode.DuplicateEntryWithKeyName
            };

    /// <summary>B（7.9.0）：MySQL 不支持 Provider 私有参数类型名——明确拒绝并建议通用 DbType 提示。</summary>
    public static void ApplyParameterTypeHint(DbParameter parameter, string providerType)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        throw new NotSupportedException(
            $"The MySQL provider does not support provider-specific parameter type hints (requested '{providerType}'). " +
            "Use SqlParam.WithDbType(value, dbType) for generic DbType hints.");
    }

    /// <summary>用 SHOW COLUMNS 查询列信息(表名/库名经反引号引用内联),列名位于结果集序号 0。</summary>
    public static int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        // S2077 报备（M1-5）：表名/schema 经 QuoteQualifiedIdentifier 标识符转义（标识符面）
#pragma warning disable S2077
        command.CommandText = $"SHOW COLUMNS FROM {QuoteQualifiedIdentifier(schema, tableName)}";
#pragma warning restore S2077
        return 0;
    }

    /// <summary>创建 MySqlParameter;value 为 null 时转为 <see cref="DBNull.Value"/>(ADO.NET 中 null 参数值不会被发送)。</summary>
    public static DbParameter CreateParameter(string name, object? value)
        => new MySqlParameter(name, value ?? DBNull.Value);

    /// <summary>批量插入——v5.0 阶段 4.2 改进：local_infile 能力检测分流（替代原 2000 阈值）。
    /// <para>分流判据：<c>local_infile=ON</c>（服务端）走 <c>MySqlBulkCopy</c>（LOAD DATA LOCAL
    /// INFILE 协议，~4.84x），否则走多值 INSERT（无协议初始化开销）。与 PG COPY 永远走最优协议对齐。</para>
    /// <para><b>无阈值</b>：不再用行数阈值（2000 是伪精确），改为环境能力检测——行为可预测。
    /// 检测开销：每次 BulkInsert 额外 1 次 SHOW VARIABLES RTT（&lt;1ms，批量场景占比可忽略）。</para>
    /// <para>MySQL 协议单语句占位符上限 65535（2 字节计数）；宽表大批次经骨架按列数钳制，
    /// 避免超出 max_allowed_packet/预处理参数上限时的晚期运行时错误（ITM-304）。</para>
    /// <para><b>多值回退的批宽</b>：<c>local_infile=OFF</c> 时改走多值 INSERT，该路径把批宽收敛到
    /// 1000 行/语句（<c>MySqlMultiValueMaxRowsPerBatch</c>）。默认重载对 MySQL 传整段行数
    /// （与 BulkCopy 形态对齐），而多值语句文本随「行数 × 列数」增长，整段会生成数百 KB 单语句。</para></summary>
    public static async Task<long> BulkInsertAsync<T>(DbConnection conn, DbTransaction? transaction,
        IReadOnlyList<T> entities, int batchSize, int commandTimeoutSeconds, CancellationToken ct,
        System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(entities);
        // batchSize 校验优先于 entities.Count 检查——调用方契约（ProviderTests 验证）。
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(batchSize, 0);
        // ITM-637 同型面：元数据检查先于空列表短路——未注册类型与空/非空列表一致抛
        //（BulkCopy 与多值 fallback 两分支共用此前置；PROV-010：守卫收敛至单一实现点）
        // PERF-2.1（2026-11-05）：取值一次并下传——原实现入口丢弃结果、ExecuteBulkCopyAsync
        // 内再查一次（每调用两次 FrozenDictionary 查找 + 两次表名称查找）。
        InsertMetadata entryMetadata = InsertMetadata.FromType(typeof(T));
        // ITM-740(r20)/778(r21)：包装/装饰事务（非 MySqlTransaction）在连接上挂起时，能力探测
        // 会因"命令未挂接事务"抛异常并被吞掉 → 静默降级多值路径。守卫置于**空列表短路之前**
        // （ITM-637 口径：契约校验先于短路）——原顺序下空列表+包装事务静默返 0、非空则抛，
        // 同参数形态结果不对称。
        if (conn is MySqlConnection && transaction is not null && transaction is not MySqlTransaction)
            throw new ArgumentException(
                $"External transaction must be a MySqlTransaction (got '{transaction.GetType().Name}'). "
                + "Wrapped/decorated transactions are not supported by the MySQL bulk path.",
                nameof(transaction));
        if (entities.Count == 0) return 0;

        // local_infile 能力检测：开启走 BulkCopy（对齐 PG 永远 COPY），关闭走多值 INSERT。
        // H19（2026-12-03）：先检查客户端连接串 AllowLoadLocalInfile，显式为 false 时零 RTT 直接走多值 INSERT。
        // S03（2026-12-12）：默认连接串（S02 起不再提升 AllowLoadLocalInfile）恒走多值 INSERT；
        // 驱动无 per-operation 本地文件开关，按操作启用需换临时连接（事务绑定与建连开销不划算），
        // 因此保持"显式开启连接串才启用 BulkCopy"的策略（探针结论见 MySqlBulkCopyInserter 类注释）。
        if (conn is MySqlConnection mySqlConnection && IsClientLocalInfileAllowed(mySqlConnection.ConnectionString))
        {
            LocalInfileProbeResult probe = await ProbeLocalInfileAsync(
                mySqlConnection, transaction as MySqlTransaction, ct).ConfigureAwait(false);
            if (probe == LocalInfileProbeResult.Enabled)
            {
                try
                {
                    return await ExecuteBulkCopyAsync(
                        mySqlConnection, transaction, entities,
                        new BulkExecutionSettings(batchSize, commandTimeoutSeconds, isolationLevel),
                        entryMetadata, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return await FallbackOrRethrowAsync(
                        mySqlConnection, transaction, entities,
                        new BulkExecutionSettings(batchSize, commandTimeoutSeconds, isolationLevel),
                        exception, ct).ConfigureAwait(false);
                }
            }
        }

        // 回退路径：local_infile=OFF 或非 MySqlConnection，走多值 INSERT。
        // 批宽钳制：默认重载（2026-11-03 起）对 MySQL 传整段行数，多值形态不适用——语句文本
        // 随行数×列数增长，整段会生成数百 KB 单语句。回退路径固定 1000 行/语句（perf-ledger 表 1
        // "多值回退保持 1000"），显式批宽大于该值时同样收敛到此值。
        return await MultiValueBulkInsert.ExecuteAsync(
            conn, transaction, entities,
            new BulkContext(
                Math.Min(batchSize, MySqlMultiValueMaxRowsPerBatch),
                MaxParametersPerStatement: SqlLimits.MaxBindParameters,
                QuoteIdentifier, CreateParameter, commandTimeoutSeconds,
                IsolationLevel: isolationLevel),  // r7-S1：回退分支同透传
            ct).ConfigureAwait(false);
    }

    /// <remarks>F19（2026-12-04，P1-15）：键用连接串指纹而非明文（P0 凭据红线；碰撞只表现为
    /// 两个连接串共享 allowLocalInfile 判定，判定只取决于连接串选项，不同选项不会碰撞到同值）。</remarks>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool>
        ClientLocalInfileAllowedCache = new();

    private static bool IsClientLocalInfileAllowed(string connectionString)
    {
        ulong fingerprint = ConnectionStringFingerprint.Compute(connectionString);
        if (ClientLocalInfileAllowedCache.TryGetValue(fingerprint, out bool allowed))
            return allowed;
        try
        {
            allowed = new MySqlConnectionStringBuilder(connectionString).AllowLoadLocalInfile;
        }
        catch (ArgumentException)
        {
            allowed = false;
        }
        if (ClientLocalInfileAllowedCache.Count >= ConnectionRewritePlanCache.Capacity)
            ClientLocalInfileAllowedCache.Clear();
        ClientLocalInfileAllowedCache.TryAdd(fingerprint, allowed);
        return allowed;
    }

    private static bool IsLocalInfileDisabledError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException mysql
                && (mysql.Number == 1148
                    || mysql.Number == 3948
                    || mysql.ErrorCode == MySqlErrorCode.NotAllowedCommand))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>BulkCopy 失败后的回退判定（P2-5 + H19）：仅当零行写入且错误指向 local_infile 禁用
    /// （如 MySQL 1148/3948）时才失效探测缓存并重探测回退；业务错误（如 1062 主键冲突）不失效全局缓存。</summary>
    private static async Task<long> FallbackOrRethrowAsync<T>(
        MySqlConnection conn, DbTransaction? transaction, IReadOnlyList<T> entities,
        BulkExecutionSettings settings, Exception exception, CancellationToken ct)
        where T : class, new()
    {
        long rowsWritten = exception is MySqlBulkCopyInserter.BulkCopyPartialFailureException partial
            ? partial.RowsWritten
            : 0;
        Exception original = exception is MySqlBulkCopyInserter.BulkCopyPartialFailureException partialFailure
            ? partialFailure.InnerException!
            : exception;
        if (rowsWritten == 0 && IsLocalInfileDisabledError(original))
        {
            CapabilityProbeCache<LocalInfileProbe>.Invalidate(conn.ConnectionString);
            LocalInfileProbeResult reprobe = await ProbeLocalInfileAsync(
                conn, transaction as MySqlTransaction, ct).ConfigureAwait(false);
            if (reprobe == LocalInfileProbeResult.Disabled)
            {
                return await MultiValueBulkInsert.ExecuteAsync(
                    conn, transaction, entities,
                    new BulkContext(
                        Math.Min(settings.BatchSize, MySqlMultiValueMaxRowsPerBatch),
                        MaxParametersPerStatement: SqlLimits.MaxBindParameters,
                        QuoteIdentifier, CreateParameter, settings.CommandTimeoutSeconds,
                        IsolationLevel: settings.IsolationLevel),
                    ct).ConfigureAwait(false);
            }
        }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
        throw new InvalidOperationException("unreachable: ExceptionDispatchInfo.Throw always throws.");
    }

    /// <summary>PERF-2.1/C2（2026-11-05）：批量执行的三个参数打包——既是回退路径的入参载体，
    /// 也让 BulkCopy 主路径的参数列表留在 S107 线内（原 8 参）。</summary>
    private readonly record struct BulkExecutionSettings(
        int BatchSize, int CommandTimeoutSeconds, System.Data.IsolationLevel IsolationLevel);

    /// <summary>检测服务端 local_infile 是否开启。
    /// <para><b>L1：按连接串缓存探测结果</b>（EPSL 2026-10-11 审计 B 批 #2 修订）——原实现每次
    /// BulkInsertAsync 都付一次 <c>SHOW VARIABLES</c> RTT；L1 首修按连接包装实例键控，但每操作
    /// 自建会话形态（DataSession.CreateAsync per op）每次都是新包装实例，缓存永不命中，per-op
    /// 场景照付全款 RTT（跨网段 0.3~2ms，短事务场景可占总延迟三成以上）。探测结果是
    /// 「同一连接串所指服务端 + 账号」的事实，故键取改写后连接串（CapabilityProbeCache 底座，
    /// RewrittenConnectionStringCache 同族键控），会话间共享、60s TTL 内零探测往返。</para>
    /// <para><b>TTL 与失效</b>：60 秒——服务端变量可运行时变更，短 TTL 让托管环境的配置刷新
    /// 在一分钟内生效；探测异常不写入缓存（下次重探，不把瞬时故障固化为 OFF）；BulkCopy 失败
    /// 后经 <see cref="CapabilityProbeCache{T}.Invalidate"/> 强制失效重探（ITM-892）。</para>
    /// <para><b>R14：降级可观测</b>——探测故障 vs 能力关闭都会走多值路径（慢约 4.84×），
    /// 原实现静默无痕。故障经 <see cref="BulkOperationFramework.RecordCapabilityProbeFailure"/>
    /// 计数，运行期"突然变慢"有归因线索。</para>
    /// <para><b>ITM-633：检测命令挂接外部事务</b>（连接 pending 事务下未挂接命令 MySqlConnector
    /// 会抛 InvalidOperationException）；检测自身故障（网络抖动/超时）降级为 OFF 走多值
    /// INSERT——能力探测不应终止整批插入。</para></summary>
    private sealed record LocalInfileProbe(bool Enabled);

    /// <summary>多值 INSERT 回退路径的单语句行数上限（2026-11-03）。<c>local_infile=OFF</c> 时
    /// 批量插入降级为多值 VALUES，语句文本随「行数 × 列数」线性增长；默认重载对 MySQL 传整段
    /// 行数（对齐 BulkCopy 形态），回退路径必须收敛到本值，否则 2 万行 × N 列会生成数百 KB
    /// 单语句。与 perf-ledger 表 1「多值回退保持 1000」的既有裁决一致。</summary>
    private const int MySqlMultiValueMaxRowsPerBatch = 1000;

    private const int LocalInfileProbeTtlMilliseconds = 60_000;

    /// <summary>检测服务端 local_infile 是否开启——键 = <see cref="MySqlConnection.ConnectionString"/>
    /// （改写后串），命中未过期直接返回；未命中执行 SHOW VARIABLES 并写缓存。探测故障
    /// （异常 / ITM-822 零行形态）经异常路径上抛，由本方法捕获后计数降级（不写缓存）。
    /// R3（2026-10-12）：失败时打负结果标记（10s 窗口）——持续故障形态下原每次 BulkInsert
    /// 重付探测往返 + 3s 超时封顶（最坏延迟洞），窗口内直接降级多值路径不再探测。</summary>
    private const int LocalInfileNegativeTtlMilliseconds = 10_000;

    private enum LocalInfileProbeResult
    {
        Enabled,
        Disabled,
        ProbeFailed,
    }

    /// <summary>检测服务端 local_infile 三态——键 = <see cref="MySqlConnection.ConnectionString"/>
    /// （改写后串），命中未过期直接返回；未命中执行 SHOW VARIABLES 并写缓存。
    /// <para><b>P2-5 三态</b>：负窗口是探测故障，不是能力关闭。启动路径 Enabled 之外的
    /// Disabled/ProbeFailed 都回退多值（尚无写入，安全）；BulkCopy 失败后的重探测只有
    /// Disabled（握手拒绝、零行写入）才回退，ProbeFailed 必须原样透传，避免整批重插。</para></summary>
    private static async ValueTask<LocalInfileProbeResult> ProbeLocalInfileAsync(
        MySqlConnection conn, MySqlTransaction? transaction, CancellationToken ct)
    {
        if (CapabilityProbeCache<LocalInfileProbe>.IsNegativeFresh(conn.ConnectionString))
            return LocalInfileProbeResult.ProbeFailed;
        try
        {
            LocalInfileProbe probe = await CapabilityProbeCache<LocalInfileProbe>.GetOrProbeAsync(
                conn.ConnectionString,
                LocalInfileProbeTtlMilliseconds,
                async token =>
                {
                    using DbCommand cmd = conn.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandTimeout = 3;  // SHOW VARIABLES 是即时查询，3 秒足够
                    cmd.CommandText = "SHOW VARIABLES LIKE 'local_infile'";
                    using DbDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        // ITM-822（r23 实修）：SHOW VARIABLES 恒返回一行，零行=服务端异常形态——
                        // 以异常走失败路径（计数留痕、不写缓存；受限账号每次 BulkInsert 恒付探测
                        // RTT 且计数恒 0 的观测盲区与原形态一致）
                        throw new InvalidOperationException(
                            "SHOW VARIABLES returned no row for 'local_infile'.");
                    }
                    string value = reader.GetString(1);
                    bool enabled = string.Equals(value, "ON", StringComparison.OrdinalIgnoreCase) || value == "1";
                    return new LocalInfileProbe(enabled);
                },
                ct).ConfigureAwait(false);
            return probe.Enabled ? LocalInfileProbeResult.Enabled : LocalInfileProbeResult.Disabled;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // R14：探测故障与能力关闭在多值路径上行为一致，但归因完全不同——计数留痕
            BulkOperationFramework.RecordCapabilityProbeFailure();
            CapabilityProbeCache<LocalInfileProbe>.MarkNegative(
                conn.ConnectionString, LocalInfileNegativeTtlMilliseconds);
            return LocalInfileProbeResult.ProbeFailed;
        }
    }

    /// <summary>v5.0 阶段 4.2：MySqlBulkCopy 路径。从 BulkInsertAsync 抽出以降低认知复杂度（S3776）。
    /// <para><b>事务语义</b>：调用方传入的 transaction 一并使用；未传时不开启事务
    /// （语句级原子，跨批回滚由调用方事务提供）。</para>
    /// <para><b>分批</b>：ITM-710(r20)——<c>settings.BatchSize</c> 透传到 Inserter 分块物化，
    /// 与回退多值路径同口径（此前整表一次性灌入 DataTable，契约静默失效 + 内存峰值）。</para>
    /// <para>PERF-2.1/2.2（2026-11-05）：入口已取的元数据与表名下传（删重复查找）；
    /// 引用表名与主键列走 <see cref="InsertTargetCache"/>（每类型一次，注册代际失效）。</para></summary>
    private static async Task<long> ExecuteBulkCopyAsync<T>(
        MySqlConnection conn, DbTransaction? transaction,
        IReadOnlyList<T> entities, BulkExecutionSettings settings,
        InsertMetadata entryMetadata,
        CancellationToken ct)  // r6-N2（CA1068 ct 末位）
        where T : class, new()
    {
        // MySQL schema=database；当前会话已在连接串指定的库里，表名直接引用。
        // PERF-2.2：引用形态与主键列每类型构建一次（原实现每调用一次 QuoteIdentifier +
        // PkColumns 查找；批量重载会被分块调用，千批 = 千次无谓分配）。
        (string quotedTable, IReadOnlyList<string> pkColumns) =
            GetInsertTarget(typeof(T), entryMetadata.TableName);

        // 事务：BulkCopy 需在事务内执行；未传时内部开新事务保证原子性。
        MySqlTransaction? mySqlTransaction = transaction as MySqlTransaction;
        // ITM-795(r21)：原此处的包装事务守卫已上移至 BulkInsertAsync 入口（ITM-740/778，
        // 探测前拦截）——本 private 方法的同型守卫不可达，删除。新增调用点经公共入口即受守卫。
        bool ownsTransaction = false;
        if (mySqlTransaction is null)
        {
            mySqlTransaction = await conn.BeginTransactionAsync(
                settings.IsolationLevel, ct).ConfigureAwait(false);  // r6-N2
            ownsTransaction = true;
        }
        Exception? primaryException = null;
        // ITM-870（r23）：提交尝试标志——服务端错误的 COMMIT 失败跳过回滚（与 PG COPY 路径
        // 及 Core MultiValueBulkInsert 同语义，经 BulkOperationFramework 共享单一实现）
        bool commitAttempted = false;
        try
        {
            long inserted = await MySqlBulkCopyInserter.ExecuteAsync(
                conn,
                mySqlTransaction,
                entities,
                new MySqlBulkCopyContext(
                    quotedTable,
                    entryMetadata.Crud.Columns.Insert,
                    pkColumns,
                    entryMetadata.Crud.Bindings.BindInsert,
                    settings.CommandTimeoutSeconds,
                    settings.BatchSize,
                    entryMetadata.Crud.Bindings.BindInsertValues),
                ct).ConfigureAwait(false);
            // R2/T2：自管事务的 COMMIT 纳入 commandTimeoutSeconds 超时窗口。
            // BulkCopyTimeout 只覆盖 LOAD DATA，不覆盖 COMMIT——此前 ct == default 时提交
            // 无界等待。超时包装为 TimeoutException 并打 InfrastructureTimeout 标记，
            // 与 PG 路径同口径；同时让 TransactionCleanup 判定"服务端状态未知"以尝试回滚。
            if (ownsTransaction)
            {
                commitAttempted = true;
                // ITM-910（r24）：收敛到 BulkOperationFramework 委派 Core 的单一实现
                await BulkOperationFramework.CommitWithTimeoutAsync(mySqlTransaction, settings.CommandTimeoutSeconds, ct)
                    .ConfigureAwait(false);
            }
            return inserted;
        }
        catch (Exception ex)
        {
            primaryException = ex;
            // T2/P0-32（2026-09-22）：自管事务失败时显式有界回滚，不依赖驱动 Dispose 的隐式语义。
            // 与 PG 路径（PostgreSqlProvider 的 COPY catch）同口径：隐式回滚发生在异常传播路径上
            // 且无超时上界，网络黑洞下把一次快速失败拖成永久卡死；不发起回滚则服务端事务悬置到
            // 连接归还，继续持锁与 undo 日志。显式回滚让"回滚失败"与"未尝试回滚"在诊断上可区分。
            // ITM-870（r23）：服务端错误的 COMMIT 失败跳过回滚——服务端已终止事务，
            // 回滚只会得到 "already completed" 噪音并多一次徒劳往返。
            if (ownsTransaction
                && BulkOperationFramework.ShouldRollbackAfterFailure(commitAttempted, ex))
            {
                // D3（2026-12-03）：回滚传 CancellationToken.None（与 DataSession 事务路径的
                // H1 修复同口径）——调用方取消触发的批失败不得让回滚自身被取消。
                await BulkOperationFramework.RollbackPreservingAsync(
                    mySqlTransaction, ex, settings.CommandTimeoutSeconds, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                await BulkOperationFramework.DisposePreservingAsync(
                    mySqlTransaction, primaryException, "PalORM.TransactionCleanupException")
                    .ConfigureAwait(false);
            }
        }
    }

    // ITM-910（r24）：原私有 CommitWithTimeoutAsync 复制体（与 PG 同构）已删，
    // 调用点走 BulkOperationFramework.CommitWithTimeoutAsync（Core 单一实现）。
}
