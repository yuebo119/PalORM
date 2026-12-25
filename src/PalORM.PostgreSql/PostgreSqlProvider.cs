using System.Data.Common;
using System.Diagnostics;
using Npgsql;
using Microsoft.Extensions.Logging;
using NpgsqlTypes;

namespace PalORM.PostgreSql;

/// <summary>PostgreSQL Provider —— Npgsql 适配 + JSONB/NOTIFY/Binary COPY。
/// <para><b>调优配方（均非默认，须用户显式启用，README「PostgreSQL 进阶配方」表同款）</b>：
/// ① 本机 PG 用 Unix domain socket（<c>Host=/var/run/postgresql</c>）；
/// ② GSS 协商长尾削峰（<c>GssEncryptionMode=Disable</c>，探针实测长尾 149ms→≤21ms、中位不变，
/// 属安全策略变更）；
/// ③ 非关键表批量写在事务内首条 <c>SET LOCAL synchronous_commit TO off</c>（PG 官方 28.4，
/// 风险窗 ≈600ms 崩溃丢提交，账务类不可）。
/// <c>NoResetOnClose=true</c> 的会话状态取舍见 ITM-652：raw SQL 的 SET/角色由池租出复位
/// （P1-8），临时表仍跨池租客可见，需隔离时用独立连接。</para></summary>
public sealed class PostgreSqlProvider : IDbProvider
{
    /// <summary>连接判死（2026-11-04，FLT-4；M13 2026-12-03 补全）：57P01/57P02/57P03 = 管理命令终止、
    /// 后端崩溃、无法连接；另覆盖 SqlState == null 时的底层 IOException/SocketException 断线。
    /// <para><b>D05（2026-12-09，P1-26）</b>：并入驱动 <c>IsTransient</c> 语义——连接超时
    /// （<c>NpgsqlException.IsTransient</c>）此前不在判据内，一次超时使 NOTIFY 监听永久终止、
    /// DataSession 不自愈。transient 错误重试前重建物理连接是安全的上界（死锁等也走重建，
    /// 略贵但正确）。</para></summary>
    public static bool IsConnectionFailure(Exception exception)
        // S08（2026-12-12 全量重读审计缺陷 16）：判死只看驱动状态与错误码——原实现的
        // `DbException { IsTransient: true }` 首条把驱动瞬态（序列化失败 40001、死锁 40P01、
        // 查询取消等）一并判成连接故障，触发不必要的连接重建。消息子串只用于 SqlState 缺失
        // 且无内层网络异常时的驱动特有形态（末位兜底）。
        => (exception is NpgsqlException { SqlState: "57P01" or "57P02" or "57P03" or "57P05"
                or "08001" or "08003" or "08004" or "08006" })
            || (exception is NpgsqlException { SqlState: null } npg
                && (npg.InnerException is System.IO.IOException or System.Net.Sockets.SocketException
                    || npg.Message.Contains("Reading as fast as possible", System.StringComparison.Ordinal)
                    || npg.Message.Contains("Exception while reading from stream", System.StringComparison.Ordinal)
                    || npg.Message.Contains("Exception while writing to stream", System.StringComparison.Ordinal)))
            // 连接被外部终止后驱动抛的是普通 InvalidOperationException（非 NpgsqlException）
            || (exception is InvalidOperationException invalid && invalid.Message.Contains("Connection is not open", System.StringComparison.Ordinal));

    /// <summary>Provider 名称:PostgreSql。</summary>
    public static string Name => "PostgreSql";

    /// <summary>S07（2026-12-10）：PG 的复位动作是原地命令（RESET ALL; RESET ROLE + 重放连接串
    /// 会话参数），不销毁 prepared statements——显式声明便于与 MySQL 的策略对读。</summary>
    public static SessionResetStrategy SessionResetStrategy => SessionResetStrategy.ResetCommand;

    /// <summary>SQL 方言标识:<see cref="SqlDialect.PostgreSql"/>。</summary>
    public static SqlDialect Dialect => SqlDialect.PostgreSql;

    /// <summary>2026-10-22 终审 P1-8：池化租出复位——RESET ALL 清 GUC、RESET ROLE 清角色。
    /// 不用 DISCARD ALL：Npgsql auto-prepare 语句会被服务端销毁而客户端缓存仍持有。
    /// <para><b>F16（2026-12-04，P1-12）</b>：RESET ALL 把会话 GUC 回到<b>启动默认</b>——
    /// Npgsql 对连接串 <c>Search Path</c>/<c>Timezone</c>/<c>Application Name</c> 的设置在
    /// 连接打开后下发（非 startup packet 语义），RESET 后即丢失：带
    /// <c>Search Path=foo</c> 的池化连接第二次租出起查的是默认 <c>"$user", public</c>。
    /// 复位末尾经 <c>set_config</c> 重放这三个连接串显式值（参数化，值不经字符串拼接）。
    /// 同一命令文本内顺序执行，单次往返。</para></summary>
    public static async Task ResetConnectionStateAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        await using DbCommand command = connection.CreateCommand();
        command.CommandTimeout = commandTimeoutSeconds;
        var sql = new System.Text.StringBuilder("RESET ALL; RESET ROLE");
        // S05（2026-12-12 全量重读审计缺陷 4）：RESET 只清 GUC 与角色，不清会话级临时对象——
        // 补齐三类残留：临时表（DISCARD TEMP，含临时表上的索引/视图等临时对象）、
        // 会话级 advisory lock（pg_advisory_unlock_all）、LISTEN 订阅（UNLISTEN *）。
        // 池化连接归还后下一个租客不应看到前任的临时表、持有前任的锁或被前任的通知唤醒。
        sql.Append("; DISCARD TEMP; UNLISTEN *; SELECT pg_advisory_unlock_all()");
        AppendReplay(command, sql, builder.SearchPath, "search_path");
        AppendReplay(command, sql, builder.Timezone, "timezone");
        AppendReplay(command, sql, builder.ApplicationName, "application_name");
        command.CommandText = sql.ToString();
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>F16：把连接串显式给出的会话参数经 <c>set_config</c> 重放（参数化——值不进 SQL 文本）。
    /// 空/未给出时跳过（RESET 已回到正确默认）。</summary>
    private static void AppendReplay(DbCommand command, System.Text.StringBuilder sql, string? value, string gucName)
    {
        if (string.IsNullOrEmpty(value))
            return;
        string parameterName = "@replay_" + gucName;
        sql.Append("; SELECT set_config('").Append(gucName).Append("', ").Append(parameterName).Append(", false)");
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = parameterName;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>D02（2026-12-09）：释放路径复位失败时清池——脏物理连接不再被下一逻辑会话取用。</summary>
    public static void ClearPool(DbConnection connection)
    {
        if (connection is NpgsqlConnection npgsqlConnection)
            NpgsqlConnection.ClearPool(npgsqlConnection);
    }

    /// <summary>P2-2：池化空闲会话租出前的轻量探活。
    /// <para><b>D09（2026-12-09，P2）</b>：独立上限 <c>min(commandTimeout, 5s)</c>——原实现
    /// 透传 CommandTimeout，配置为 0（ADO.NET 无限等待）时黑洞地址/半开连接可让租出探活
    /// 无界挂起。实现与 MySQL 共用 <see cref="ConnectionValidator"/>。</para></summary>
    public static Task ValidateConnectionAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
        => ConnectionValidator.ValidateAsync(connection, commandTimeoutSeconds, ct);

    /// <summary>创建连接并把 <see cref="DbOptions"/> 池配置映射到 Npgsql 连接串:
    /// MaxPoolSize / ConnectionIdleLifetime(秒)/ ConnectionLifetime(分钟换算为秒,checked 防溢出)。
    /// <para><b>v5.0 阶段 3.1 调优</b>：对每个调优参数，如果用户连接串里的值等于该参数的
    /// ADO.NET 默认值（即用户未显式调优），则覆盖为推荐调优值：
    /// MaxAutoPrepare: 0→100（自动预编译，跨连接复用，查询延迟 -30~50%）；
    /// AutoPrepareMinUsages: 5→2（第 2 次执行起 Prepare）；
    /// NoResetOnClose: false→true（归还连接跳过 DISCARD ALL，+30% localhost 吞吐）；
    /// ReadBufferSize/WriteBufferSize: 默认(8192)→16384（大结果集/大值写入吞吐）；
    /// Enlist: true→false（跳过 TransactionScope 检查）。
    /// <see cref="SslNegotiation"/> 不在此默认追加——Direct 值要求同时 SslMode=Require+，
    /// 用户场景各异，应由用户按需显式设置。</para>
    /// <para><b>判断策略说明（PROV-001，2026-09-23 修订）</b>：判据 = 连接串未显式给出该键
    /// （见 <see cref="HasExplicitKey"/>，按 <c>Keys</c> 集合判定）<b>且</b>属性当前值
    /// 等于驱动默认值。前者管用户意图（显式设成默认值不再被静默改写），后者管驱动默认值漂移
    /// （未来驱动改默认时仍能识别"未设置"）。键名经 Npgsql 10.0.3 探针实测——注意规范键是
    /// "Maximum Pool Size" 而非 "Max Pool Size"，写错会静默失效。
    /// <b>布尔旋钮边界（审计 PROV-011）</b>：NoResetOnClose/Enlist 这类布尔参数显式给出时
    /// 不再被改写（此前"显式 true 与默认不可区分"会导致会话状态泄漏 ITM-652 与环境事务
    /// 脱离 ITM-643）。</para></summary>
    public static DbConnection CreateConnection(string connectionString, DbOptions options)
    {
        // V03（2026-12-10）：null 连接串此前落到后续 builder 解析才失败（NRE 而非参数异常）
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(options);        // PG-6（2026-09-27）：改写结果按全部输入缓存——单次 CreateConnection 的固定成本 =
        // 连接串解析 9.44µs + 10× Keys.Contains 旋钮扫描 2.46µs ≈ 12µs；每操作自建会话的用法
        // 全额支付它——会话税 24µs 的近一半。缓存命中后 CreateConnection 只剩字典查询 +
        // new NpgsqlConnection（0.09µs）。
        // F-01（2026-12-20 全量审计）：缓存键改由 ConnectionRewriteKey 强类型承载全部输入
        //（连接串指纹 + Provider + 策略版本 + 池/预编译默认旋钮 + ConnectionStringTuning 全字段快照），
        // 不再手工维护 tuple 字段清单——旧键漏 tuning 字段导致同串跨配置串值。
        // F-02：缓存值改为结构化改写计划（不含凭据明文）；会话池绑定的档案缓存优先。
        // 工厂失败（非法连接串）不缓存，异常照旧传播。
        ConnectionRewriteKey cacheKey = ConnectionRewriteKey.Create(
            ConnectionRewriteProvider.PostgreSql, connectionString, options);
        ConnectionRewritePlanCache cache = DbOptionsRewritePlanCache.TryGet(options) ?? StaticRewritePlanCache;
        // OPT-3（2026-12-03）：无锁 TryGetValue 快路径，仅未命中时检查容量，消除每次建连的 Count 全桶锁
        if (!cache.TryGet(cacheKey, out ConnectionRewritePlan plan))
        {
            plan = RewriteConnectionString(connectionString, options, cacheKey);
            cache.Add(cacheKey, plan);
        }
        return new NpgsqlConnection(MaterializeConnectionString(plan, connectionString));
    }

    /// <summary>PG-6：改写计划缓存——键 = <see cref="ConnectionRewriteKey"/> 承载的全部改写输入
    ///（F-01 起含 <see cref="ConnectionStringTuning"/> 全部字段与 null 状态）。
    /// F-02 起值为结构化改写计划（原始串含敏感键时不保存凭据值）。
    /// 键空间上限 = 连接串变体数 × 配置组合数；工厂失败（非法连接串）不缓存，异常照旧传播。</summary>
    /// <remarks>F19（2026-12-04，P1-15）：键用连接串 64 位指纹（FNV-1a）而非明文——明文键会让
    /// 含密码的连接串常驻进程堆并可被内存 dump 读出（P0 凭据红线）。指纹碰撞仅表现为两个
    /// 连接串共享改写结果（改写是纯函数，同旋钮下结果一致；不同旋钮组合由其余键字段隔开），
    /// 不会产生错误连接串。</remarks>
    private static readonly ConnectionRewritePlanCache StaticRewritePlanCache = new();

    /// <summary>F-01/F-02 测试观测点：进程级静态改写计划缓存。</summary>
    internal static ConnectionRewritePlanCache RewritePlanCacheForTests => StaticRewritePlanCache;

    /// <summary>F-02：敏感键规范名（<c>builder.Keys</c> 的规范化输出）。值不入计划缓存。</summary>
    private static readonly HashSet<string> PgSensitiveKeySet = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password", "SSL Password", "SSL Certificate", "SSL Key", "Root Certificate", "Passfile",
    };

    /// <summary>PG-6：连接串旋钮改写的实际逻辑（从 CreateConnection 原样抽出，逻辑零变更）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "PG-6：连接串调优旋钮改写（原 CreateConnection 主体原样抽出）——线性旋钮清单，（池参数 + 预编译/缓冲/环境事务），"
            + "复杂度来自旋钮数量而非嵌套；PROV-001 起每个旋钮多一个显式键判定条件。"
            + "拆分会把 ITM-612 的'单点覆盖口径'打散到多处，反而增加漂移风险。")]
    private static ConnectionRewritePlan RewriteConnectionString(
        string connectionString, DbOptions options, ConnectionRewriteKey cacheKey)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        // S01（2026-12-12 全量重读审计缺陷 2）：改写清单收集（仅配置 LoggerFactory 时分配），
        // 首次建连打印一次（按连接串指纹去重）。
        List<string>? changes = options.LoggerFactory is null ? null : [];
        // S01：显式清单优先——非 null 的旋钮直接写入，覆盖连接串内嵌值与下方推荐策略。
        var tuning = options.ConnectionStringTuning;
        if (tuning is not null)
        {
            if (tuning.MaxPoolSize is { } maxPool)
            {
                builder.MaxPoolSize = maxPool;
                changes?.Add($"Maximum Pool Size={maxPool}");
            }
            if (tuning.MinPoolSize is { } minPool)
            {
                builder.MinPoolSize = minPool;
                changes?.Add($"Minimum Pool Size={minPool}");
            }
            if (tuning.PoolIdleTimeoutSeconds is { } idle)
            {
                builder.ConnectionIdleLifetime = idle;
                changes?.Add($"Connection Idle Lifetime={idle}");
            }
            if (tuning.PoolLifetimeMinutes is { } lifetime)
            {
                builder.ConnectionLifetime = checked(lifetime * 60);
                changes?.Add($"Connection Lifetime={lifetime * 60}s");
            }
            if (tuning.PrepareCacheSize is { } prepareCache)
            {
                builder.MaxAutoPrepare = prepareCache;
                changes?.Add($"Max Auto Prepare={prepareCache}");
            }
            if (tuning.PrepareThreshold is { } prepareThreshold)
            {
                builder.AutoPrepareMinUsages = prepareThreshold;
                changes?.Add($"Auto Prepare Min Usages={prepareThreshold}");
            }
            if (tuning.BufferSize is { } buffer)
            {
                builder.ReadBufferSize = buffer;
                builder.WriteBufferSize = buffer;
                changes?.Add($"Read/Write Buffer Size={buffer}");
            }
            if (tuning.NoResetOnClose is { } noReset)
            {
                builder.NoResetOnClose = noReset;
                changes?.Add($"No Reset On Close={noReset}");
            }
            if (tuning.Enlist is { } enlist)
            {
                builder.Enlist = enlist;
                changes?.Add($"Enlist={enlist}");
            }
        }
        // ITM-612：池参数遵循下方系列的"仅默认时覆盖"策略——原对象初始化器在连接串解析后
        // 无条件覆盖，连接串内嵌 "Max Pool Size=500" 被静默改写为 DbOptions 默认值。
        // Npgsql 10 实测默认值：MaxPoolSize=100 / ConnectionIdleLifetime=300 / ConnectionLifetime=3600
        //（注意 Lifetime 默认非 0——曾按 0 写判据致 WithPool 值永不应用，实证修正）。
        // PROV-001（2026-09-23）：判据补 ContainsKey（键集只含显式出现的键）——"值 == 驱动默认"
        // 无法区分"用户没设"与"用户显式设成默认值"（后者会被静默改写，用户意图落空）。
        // 两个条件同时保留：ContainsKey 管用户意图，值比对管驱动默认值漂移（未来驱动改默认时
        // 仍能识别"未设置"）。键名经 Npgsql 10.0.3 探针实测（注意规范键是 "Maximum Pool Size"，
        // 不是 "Max Pool Size"——写错会静默失效）。
        if (!HasExplicitKey(builder, "Maximum Pool Size") && builder.MaxPoolSize == 100)
        {
            builder.MaxPoolSize = options.MaxPoolSize;
            changes?.Add($"Maximum Pool Size={options.MaxPoolSize}");
        }
        // C4（v5.6.0）：空闲保留下限——0 = 不覆盖（Npgsql 默认 0）。>0 时空闲修剪
        // （ConnectionIdleLifetime 到期）至少保留这么多条连接，避免稀疏流量清池后
        // 突发查询重建物理连接（远程建连实测 ~8.5 ms/条）。
        if (options.MinPoolSize > 0 && !HasExplicitKey(builder, "Minimum Pool Size") && builder.MinPoolSize == 0)
        {
            builder.MinPoolSize = options.MinPoolSize;
            changes?.Add($"Minimum Pool Size={options.MinPoolSize}");
        }
        // v5.6：0 = 不覆盖（保留 Npgsql 默认 300 秒）——原默认 30 秒把驱动的空闲超时砍到 1/10，
        // 间隔超过 30 秒的首次查询须重建物理连接（跨网段实测多付 13.2 ms）。
        if (options.PoolIdleTimeoutSeconds > 0 && !HasExplicitKey(builder, "Connection Idle Lifetime")
            && builder.ConnectionIdleLifetime == 300)
        {
            builder.ConnectionIdleLifetime = options.PoolIdleTimeoutSeconds;
            changes?.Add($"Connection Idle Lifetime={options.PoolIdleTimeoutSeconds}");
        }
        if (!HasExplicitKey(builder, "Connection Lifetime") && builder.ConnectionLifetime == 3600)
        {
            builder.ConnectionLifetime = checked(options.PoolLifetimeMinutes * 60);
            changes?.Add($"Connection Lifetime={options.PoolLifetimeMinutes * 60}s");
        }

        // v5.0 阶段 3.1：仅当属性当前值等于 ADO.NET 默认值（且连接串未显式给出该键）时覆盖为调优推荐值。
        // Npgsql 默认值（已通过 ConnectionStringBuilder 属性默认核实）：MaxAutoPrepare=0，
        // AutoPrepareMinUsages=5，NoResetOnClose=false，ReadBufferSize/WriteBufferSize=8192，Enlist=true。
        if (!HasExplicitKey(builder, "Max Auto Prepare") && builder.MaxAutoPrepare == 0)
        {
            builder.MaxAutoPrepare = options.PrepareCacheSize;
            changes?.Add($"Max Auto Prepare={options.PrepareCacheSize}");
        }
        if (!HasExplicitKey(builder, "Auto Prepare Min Usages") && builder.AutoPrepareMinUsages == 5)
        {
            builder.AutoPrepareMinUsages = options.PrepareThreshold;
            changes?.Add($"Auto Prepare Min Usages={options.PrepareThreshold}");
        }
        // ITM-652(r4) 登记：NoResetOnClose=true 使归池连接跳过 DISCARD ALL——经 raw SQL
        // 的 SET/临时表/会话状态会泄漏给下一个池租客（吞吐收益的既定取舍）。需要会话
        // 状态隔离的场景请用独立连接（连接串 Max Pool Size=1）或显式 DISCARD。
        if (!HasExplicitKey(builder, "No Reset On Close") && !builder.NoResetOnClose)
        {
            builder.NoResetOnClose = true;
            changes?.Add("No Reset On Close=True");
        }
        if (!HasExplicitKey(builder, "Read Buffer Size") && builder.ReadBufferSize == 8192)
        {
            builder.ReadBufferSize = 16384;
            changes?.Add("Read Buffer Size=16384");
        }
        if (!HasExplicitKey(builder, "Write Buffer Size") && builder.WriteBufferSize == 8192)
        {
            builder.WriteBufferSize = 16384;
            changes?.Add("Write Buffer Size=16384");
        }
        // ITM-643(r4) 登记：显式 Enlist=true 与默认 true 此前不可区分（同 ADR-G 的
        // AllowLoadLocalInfile 形态）——依赖 TransactionScope 的用户被静默脱离环境事务。
        // PROV-001（2026-09-23）：ContainsKey 现已可区分（键集只含显式出现的键）。
        // S02（2026-12-12 全量重读审计缺陷 2）：Enlist 默认不再翻转——环境事务语义保留
        // 驱动默认 true；需要关闭时经 ConnectionStringTuning.Enlist=false 或连接串显式键。
        // S02：Enlist 默认不再翻转（保留驱动默认 true）——改写点已移除，
        // 显式关闭经 ConnectionStringTuning.Enlist 或连接串键。

        string rewritten = builder.ConnectionString;
        LogTuningOnce(options, cacheKey, changes);
        return BuildRewritePlan(builder, rewritten);
    }

    /// <summary>F-02：把改写后的 builder 收敛为结构化计划——原始串含敏感键时剥离其值，
    /// 只保留非敏感键值对与敏感键名；不含敏感键时直接保存完整改写串（无凭据）。</summary>
    private static ConnectionRewritePlan BuildRewritePlan(
        NpgsqlConnectionStringBuilder builder, string rewrittenConnectionString)
    {
        string[] sensitiveKeys = [.. builder.Keys.Where(static key => PgSensitiveKeySet.Contains(key))];
        if (sensitiveKeys.Length == 0)
            return ConnectionRewritePlan.ForCredentialFree(rewrittenConnectionString);

        var settings = new List<KeyValuePair<string, object?>>(builder.Keys.Count - sensitiveKeys.Length);
        foreach (string key in builder.Keys)
        {
            if (PgSensitiveKeySet.Contains(key)) continue;
            settings.Add(new KeyValuePair<string, object?>(key, builder[key]));
        }
        (string template, string[] placeholders) = ConnectionRewriteTemplate.Build(builder, sensitiveKeys);
        return ConnectionRewritePlan.ForRedacted([.. settings], sensitiveKeys, template, placeholders);
    }

    /// <summary>F-02：从结构化计划重建连接串。无敏感键的计划直接返回缓存串；含敏感键的计划
    /// 用调用方本次传入的原始连接串提取凭据值（不驻留缓存）后重新组合。扫描器未命中的敏感键
    /// 回退到 builder 解析原始串（罕见路径，正确性优先）。</summary>
    private static string MaterializeConnectionString(
        ConnectionRewritePlan plan, string originalConnectionString)
    {
        if (plan.PlainConnectionString is { } plain)
            return plain;

        // 先由驱动解析本次原始串，保留其引号、空白、转义和别名的完整语义；
        // 再覆盖已决定的非敏感改写项。敏感字段值只在本次调用的临时 builder 中存在。
        if (plan.Template is { } template && plan.SensitiveKeys is { } keys
            && plan.SensitivePlaceholders is { } placeholders
            && ConnectionRewriteTemplate.TryMaterialize(
                template, keys, placeholders, originalConnectionString, out string materialized))
        {
            return materialized;
        }

        // 边界输入（引号/转义/别名/重复键等）回退驱动解析，保留完整语义；
        // 再覆盖已决定的非敏感改写项。敏感字段值只在本次调用的临时 builder 中存在。
        var builder = new NpgsqlConnectionStringBuilder(originalConnectionString);
        foreach (KeyValuePair<string, object?> setting in plan.Settings!)
            builder[setting.Key] = setting.Value;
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
            options.LoggerFactory.CreateLogger("PalORM.PostgreSqlProvider"),
            string.Join("; ", changes), null);
    }

    private static readonly Action<ILogger, string, Exception?> LogTuningApplied =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(1, "ConnectionStringTuning"),
            "PostgreSQL connection string tuning applied: {Changes}");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ConnectionRewriteKey, byte> TuningLogged = new();

    /// <summary>连接串是否显式给出某键（PROV-001，2026-09-23）。
    /// <b>不能用</b> <c>NpgsqlConnectionStringBuilder.ContainsKey</c>——Npgsql 10.0.3 实测对
    /// <b>未设置</b>的已知关键字同样返回 true（<c>Keys.Count</c> 只含显式键，但 ContainsKey
    /// 认的是"已知关键字"），用它做判据会静默关闭全部调优。改用 <c>Keys</c> 集合
    /// （只含显式出现的键）做大小写不敏感匹配。冷路径（每会话一次），LINQ 形式可接受。</summary>
    private static bool HasExplicitKey(NpgsqlConnectionStringBuilder builder, string keyword)
        => builder.Keys.Contains(keyword, StringComparer.OrdinalIgnoreCase);

    /// <summary>双引号引用标识符(PG 标准),内部双引号以 "" 转义;引用后保留大小写敏感。</summary>
    public static string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        // ITM-584/593: 三方言共享 IdentifierSafety 守卫（C0 控制字符族 + DEL）。
        IdentifierSafety.ThrowIfUnsafe(identifier);
        // L3：无内嵌引号时 string.Replace 仍返回新实例——标识符引用在 SQL 构造路径上
        // 被反复调用（MultiValueBulkInsert/BatchUpdateSqlBuilder 的列名清单即由它产出），
        // 无引号场景走 Concat 免掉一次纯拷贝。
        return identifier.Contains('"', StringComparison.Ordinal)
            ? $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : string.Concat("\"", identifier, "\"");
    }

    /// <summary>schema 与表名分别引用后以点连接;schema 为空时省略,落到 search_path 解析。
    /// 实现 static abstract 成员（IDbProvider 不提供默认实现——CS8926，见接口注释）。ITM-871（r23）：订正 doc 残留（原写"覆盖接口默认实现"）。</summary>
    public static string QuoteQualifiedIdentifier(string? schema, string identifier)
        => string.IsNullOrWhiteSpace(schema)
            ? QuoteIdentifier(identifier)
            : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(identifier)}";

    /// <summary>PostgreSQL 原生支持 RETURNING 子句。</summary>
    public static bool SupportsReturningClause => true;

    /// <summary>多条独立只读查询可经 <see cref="NpgsqlBatch"/> 合并为一次往返。
    /// 本机实测 4 条单键读从 232~340 µs/条降至 73~118 µs/条（约 3 倍）。</summary>
    public static bool SupportsQueryPipeline => true;

    /// <summary>管道单批语句上限——避免单次批过大时驱动缓冲与错误归因范围失控。</summary>
    public static int MaxPipelineCommands => 64;

    /// <summary>CURRENT_TIMESTAMP——注意 PG 返回会话时区时间(与 SQLite 的恒 UTC 语义不同,ITM-326)。</summary>
    public static string CurrentTimestampExpression => "CURRENT_TIMESTAMP";

    /// <summary>SQLSTATE 23505 unique_violation——唯一约束冲突。
    /// R4（v6.0）：对统一翻译异常幂等（UniqueConstraintViolationException 的 Inner SqlState 为 23505）。</summary>
    public static bool IsUniqueViolation(Exception exception)
        => exception is UniqueConstraintViolationException
            or PostgresException { SqlState: "23505" };

    /// <summary>并发建表竞态的幂等信号（2026-09-28 实证；2026-10-06 补 42P07）：CREATE TABLE
    /// IF NOT EXISTS 的存在性检查与系统表插入非原子——多会话并发 MigrateAsync 建同名表时，
    /// 后到者撞 <c>pg_type_typname_nsp_index</c>（随行复合类型）或 <c>pg_class_relname_nsp_index</c>
    ///（关系行）两个系统表唯一索引之一（23505，两形态均实测），或直接收 <c>42P07</c>
    ///（duplicate_table/duplicate_object——PG 17 实测主形态，原匹配器盲区致穿透：
    /// CI 与本地空库 6 路并发装置 5/5 复现）。三形态仅在并发建表窗口可达，
    /// 等价于"对方已建成同对象"= IF NOT EXISTS 的期望结果（MySQL 1061 索引兜底同族）。
    /// MigrateAsync 的建表批据此回退逐条执行，索引 DDL 据此幂等跳过。</summary>
    public static bool IsDuplicateSchemaObject(Exception exception)
        => exception is PostgresException pg
        && (pg.SqlState switch
        {
            "23505" => pg.ConstraintName is "pg_type_typname_nsp_index" or "pg_class_relname_nsp_index",
            "42P07" => true,
            _ => false,
        });

    /// <summary>迁移锁（2026-12-11）：两级 advisory lock。classid 固定为 "PALM" 魔数，
    /// objid 由 <c>hashtext(current_database())</c> 派生——advisory lock 本身库级隔离，
    /// 二级键把不同库的锁值进一步分开（单 int8 hashtext 在库名多时有碰撞面）。
    /// <para><c>pg_try_advisory_lock</c> 非阻塞，客户端按 100ms 轮询实现超时与取消
    /// （<c>pg_advisory_lock</c> 无超时变体且不可中断）。锁为会话级，连接断开自动释放。</para></summary>
    public static bool SupportsMigrationLock => true;

    /// <summary>迁移锁键（日志/异常展示用）：当前库名。实际锁值为
    /// (MigrationLockClassId, hashtext(current_database()))。</summary>
    public static string GetMigrationLockKey(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.Database;
    }

    /// <summary>尝试获取 PG 迁移锁（轮询实现，见 <see cref="SupportsMigrationLock"/>）。
    /// <paramref name="timeout"/> 为零时单次尝试；<see cref="Timeout.InfiniteTimeSpan"/> 时无限轮询。
    /// <para><b>S07（2026-12-12 全量重读审计缺陷 7）</b>：调用方事务存在时改用事务级
    /// <c>pg_try_advisory_xact_lock</c>——锁随事务提交/回滚自动释放，事务内迁移失败不会把
    /// 会话级锁留在池化连接上（原实现用会话级锁，事务回滚后仍持有直到 lease 释放或连接关闭）。
    /// 无事务时保留会话级锁（锁由 lease 释放，连接断开由服务端回收）。</para></summary>
    public static async Task<bool> TryAcquireMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction,
        string lockKey, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // S07：事务级锁只在该事务内有效（隐式单语句事务下会立即释放），因此仅当 transaction
        // 非 null 时才用 xact 变体；其余场景保持会话级。
        string acquireSql = transaction is not null
            ? "SELECT pg_try_advisory_xact_lock(@p0, hashtext(current_database()))"
            : "SELECT pg_try_advisory_lock(@p0, hashtext(current_database()))";
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using (DbCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                // 单次 try 是毫秒级；显式上限避免会话 CommandTimeout 零值（无限）时网络黑洞下永久挂起。
                command.CommandTimeout = MigrationLockCommandTimeoutSeconds;
                command.CommandText = acquireSql;
                DbParameter classId = command.CreateParameter();
                classId.ParameterName = "@p0";
                classId.Value = MigrationLockClassId;
                command.Parameters.Add(classId);
                object? result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (result is true)
                    return true;
            }

            TimeSpan elapsed = clock.Elapsed;
            if (timeout != Timeout.InfiniteTimeSpan && elapsed >= timeout)
                return false;
            TimeSpan delay = timeout == Timeout.InfiniteTimeSpan
                ? MigrationLockPollInterval
                : TimeSpan.FromMilliseconds(Math.Min(
                    MigrationLockPollInterval.TotalMilliseconds, (timeout - elapsed).TotalMilliseconds));
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>释放 PG 迁移锁；连接已断开时锁由服务端回收，不抛出。
    /// unlock 返回 false 表示本会话未持有该锁（计数不匹配或已被重置），抛出让 Core 记 Warning。</summary>
    public static async Task ReleaseMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction, string lockKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != System.Data.ConnectionState.Open)
            return;
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = MigrationLockCommandTimeoutSeconds;
        command.CommandText = "SELECT pg_advisory_unlock(@p0, hashtext(current_database()))";
        DbParameter classId = command.CreateParameter();
        classId.ParameterName = "@p0";
        classId.Value = MigrationLockClassId;
        command.Parameters.Add(classId);
        object? unlocked = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (unlocked is false)
        {
            throw new InvalidOperationException(
                $"pg_advisory_unlock returned false for migration lock '{lockKey}': the current session does not hold it.");
        }
    }

    private const int MigrationLockClassId = 0x50414C4D; // "PALM"
    private const int MigrationLockCommandTimeoutSeconds = 30;
    private static readonly TimeSpan MigrationLockPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>用 information_schema.columns 查询列名(参数化,schema 为空时回退 current_schema()),列名位于结果集序号 0。</summary>
    public static int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        command.CommandText = "SELECT column_name FROM information_schema.columns WHERE table_name = @table_name AND table_schema = COALESCE(@table_schema, current_schema())";
        command.Parameters.Add(CreateParameter("@table_name", tableName));
        command.Parameters.Add(CreateParameter("@table_schema", schema));
        return 0;
    }

    /// <summary>H20（2026-12-03）：无装箱值类型 DateTime 归一，供 Binary COPY WriteDateTime 使用。</summary>
    private static DateTime NormalizeDateTimeValue(DateTime dt)
    {
        if (dt.Kind == DateTimeKind.Utc)
            return dt;
        return dt.Kind == DateTimeKind.Local
            ? dt.ToUniversalTime()
            : new DateTime(dt.Ticks, DateTimeKind.Utc);
    }

    /// <summary>DEC-4（ADR-X）：DateTime 归一 UTC——与 timestamptz 列语义一致（Local 转 UTC 时刻，
    /// Unspecified 按 UTC 标记），避免本地时区静默偏移。</summary>
    private static object? NormalizeDateTime(object? value)
        => value is DateTime dt && dt.Kind != DateTimeKind.Utc
            ? NormalizeDateTimeValue(dt)
            : value;

    /// <summary>执行前归一已绑定参数（DEC-4 的兜底面，2026-11-23）：<see cref="IDbProvider.NormalizeCommandParameters"/>。
    /// <para>只处理 <c>DateTime</c>（单值）与 <c>DateTime[]</c>（UNNEST 数组形态的元素），其余原样；
    /// 已归一的值原样返回，故重复调用幂等。<c>DateTimeOffset</c> 自带偏移，不需要归一。</para>
    /// <para><b>成本</b>：每命令 O(参数个数) 的类型检查。单条 CRUD 是个位到十位数；批量 VALUES 形态
    /// 按批付一次（相对该批的往返与解析成本可忽略）；UNNEST 数组形态每列一个参数，仅数组元素需要
    /// 逐元归一，且全 Utc 时直接返回原数组不复制。</para></summary>
    public static void NormalizeCommandParameters(DbCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        NormalizeParameterCollection(command.Parameters);
    }

    /// <summary>B（7.9.0）：PostgreSQL 私有参数类型提示映射——支持 jsonb/json/uuid/bytea/text/timestamptz
    ///（<c>OrdinalIgnoreCase</c>），未知名称抛 <see cref="ArgumentException"/> 列出支持项。</summary>
    public static void ApplyParameterTypeHint(DbParameter parameter, string providerType)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(providerType);
        if (parameter is not NpgsqlParameter npg)
            throw new ArgumentException("Parameter must be an NpgsqlParameter.", nameof(parameter));
        if (string.Equals(providerType, "jsonb", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb;
        else if (string.Equals(providerType, "json", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Json;
        else if (string.Equals(providerType, "uuid", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
        else if (string.Equals(providerType, "bytea", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea;
        else if (string.Equals(providerType, "text", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
        else if (string.Equals(providerType, "timestamptz", StringComparison.OrdinalIgnoreCase))
            npg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz;
        else
            throw new ArgumentException(
                $"Unsupported PostgreSQL parameter type hint '{providerType}'. Supported: jsonb, json, uuid, bytea, text, timestamptz.",
                nameof(providerType));
    }

    /// <summary>OPT-9（2026-12-03）：PG 零装箱强类型参数创建（JIT 编译期按 typeof(T) 折叠分支）。
    /// <para><b>D03（2026-12-09，P1-24）</b>：null 语义按 Npgsql 实测修正——<c>NpgsqlParameter&lt;T&gt;</c>
    /// 接受 null（TypedValue = null）但<b>拒绝</b> <c>DBNull.Value</c>（InvalidCastException）。
    /// 原实现在 null 时构造非泛型 <c>NpgsqlParameter(name, DBNull.Value)</c>：编译查询传 null
    /// 即崩，且 `SetParameterValue&lt;T&gt;` 的泛型类型判断因参数类型不匹配而失效。
    /// 现在所有分支返回与 T 匹配的泛型参数，null 走 <c>TypedValue = default</c>；
    /// <c>DateTime?</c> 非空也保持 <c>NpgsqlParameter&lt;DateTime?&gt;</c>（同因）。</para></summary>
    public static DbParameter? CreateTypedParameter<T>(string name, T value)
    {
        if (typeof(T) == typeof(DateTime))
        {
            DateTime dt = System.Runtime.CompilerServices.Unsafe.As<T, DateTime>(ref value);
            return new NpgsqlParameter<DateTime>(name, NormalizeDateTimeValue(dt));
        }
        if (typeof(T) == typeof(DateTime?))
        {
            DateTime? ndt = System.Runtime.CompilerServices.Unsafe.As<T, DateTime?>(ref value);
            return new NpgsqlParameter<DateTime?>(
                name, ndt.HasValue ? NormalizeDateTimeValue(ndt.Value) : null);
        }
        // D03：引用类型/可空类型 null → TypedValue = default(T)（= null），不写 DBNull
        return new NpgsqlParameter<T>(name, value);
    }

    /// <summary>OPT-9（2026-12-03）：PG 零装箱强类型参数就地更新。
    /// <para><b>F02（2026-12-25）</b>：泛型参数分支自洽覆盖 null 与非 null——<c>NpgsqlParameter&lt;T&gt;</c>
    /// 的 <c>TypedValue</c> 接受 null（映射 SQL NULL），其基类 <c>Value</c> 拒绝 <c>DBNull.Value</c>
    ///（InvalidCastException，D03 已记录）。此前 null 落入 <c>Value = DBNull.Value</c>，编译查询
    /// 首次传非 null 建出泛型参数、第二次传 null 必崩。补 <c>DateTime?</c> 对称归一分支
    ///（非空归一为 UTC、null 写 TypedValue = null），泛型参数无条件写 <c>TypedValue</c>。</para></summary>
    public static void SetParameterValue<T>(DbParameter parameter, T value)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (typeof(T) == typeof(DateTime))
        {
            DateTime dt = NormalizeDateTimeValue(System.Runtime.CompilerServices.Unsafe.As<T, DateTime>(ref value));
            if (parameter is NpgsqlParameter<DateTime> typedDt)
                typedDt.TypedValue = dt;
            else
                parameter.Value = dt;
            return;
        }
        if (typeof(T) == typeof(DateTime?))
        {
            DateTime? ndt = System.Runtime.CompilerServices.Unsafe.As<T, DateTime?>(ref value);
            DateTime? normalized = ndt.HasValue ? NormalizeDateTimeValue(ndt.Value) : null;
            if (parameter is NpgsqlParameter<DateTime?> typedNd)
                typedNd.TypedValue = normalized;
            else
                parameter.Value = normalized.HasValue ? normalized.Value : DBNull.Value;
            return;
        }
        if (parameter is NpgsqlParameter<T> typed)
        {
            typed.TypedValue = value;
            return;
        }
        parameter.Value = value is null ? DBNull.Value : NormalizeDateTime(value);
    }

    /// <summary>H11（2026-12-03）：复制参数到 DbBatchCommand 时保留 <see cref="NpgsqlDbType"/>
    /// （如 Jsonb/Array/TimestampTz 等扩展类型），避免通过通用 DbType 丢失类型提示。</summary>
    public static void CopyParameterValue(DbParameter source, DbParameter target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        target.ParameterName = source.ParameterName;
        if (source is NpgsqlParameter npgSrc && target is NpgsqlParameter npgDst)
            npgDst.NpgsqlDbType = npgSrc.NpgsqlDbType;
        else
            target.DbType = source.DbType;
        target.Value = source.Value;
    }

    /// <summary><see cref="IDbProvider.NormalizeBatchCommandParameters"/> 的 PG 实现：
    /// 批子命令的参数集合与 <see cref="DbCommand"/> 同为 <see cref="DbParameterCollection"/>，
    /// 直接复用同一份归一逻辑（单一定义点，避免两套判据漂移）。</summary>
    public static void NormalizeBatchCommandParameters(DbBatchCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        NormalizeParameterCollection(command.Parameters);
    }

    /// <summary>归一的核心实现——两种宿主（DbCommand / DbBatchCommand）共用。
    /// P02（2026-12-25）：对 <c>NpgsqlParameter&lt;T&gt;</c> 按精确泛型类型分支直接读写
    /// <c>TypedValue</c>，不读 <c>.Value</c>（泛型参数读 <c>.Value</c> 会把 TypedValue 装箱为
    /// object——20K 混合泛型参数实测 241,200 B/op，改后 0 B/op）。非泛型
    /// <see cref="NpgsqlParameter"/> 内部本就缓存 object，走原 switch 零装箱；其余泛型参数
    /// （int/string 等不可能命中日期分支）直接跳过，不读任何推断 getter。</summary>
    private static void NormalizeParameterCollection(DbParameterCollection parameters)
    {
        int count = parameters.Count;
        if (count == 0)
            return;
        for (int i = 0; i < count; i++)
            NormalizeOneParameter(parameters[i]);
    }

    /// <summary>P02：单个参数的日期归一——泛型参数优先走 <see cref="TryNormalizeTypedDateParameter"/>；
    /// 其余 <see cref="NpgsqlParameter"/>（非日期泛型）跳过不读 .Value；非泛型参数走原 switch。</summary>
    private static void NormalizeOneParameter(DbParameter parameter)
    {
        if (TryNormalizeTypedDateParameter(parameter))
            return;
        if (parameter is NpgsqlParameter && parameter.GetType() != typeof(NpgsqlParameter))
            return;   // 其余泛型类型不涉及日期归一，不读 .Value（避免装箱）
        switch (parameter.Value)
        {
            case DateTime value when value.Kind != DateTimeKind.Utc:
                parameter.Value = NormalizeDateTime(value);
                break;
            case DateTime[] array:
                parameter.Value = NormalizeDateTimeArray(array);
                break;
            // 2026-11-24 补救：可空元素数组（DateTime?[]）是**独立运行时类型**——
            // C# 的 `is DateTime[]` 对它返回 false（实测），故必须单列一支。生成物对
            // 可空 DateTime 列发射的正是 DateTime?[]（CommandFactoryEmitter.ArrayElementTypeFor
            // 对 IsNullable 的值类型加 `?`），遗漏该支会让整类可空时间列绕过归一。
            case DateTime?[] nullableArray:
                parameter.Value = NormalizeNullableDateTimeArray(nullableArray);
                break;
            default:
                break;
        }
    }

    /// <summary>P02：精确泛型日期类型分支——直接读写 TypedValue（零装箱，不碰 .Value）。
    /// 返回 true 表示参数是这四类泛型之一并已处理。</summary>
    private static bool TryNormalizeTypedDateParameter(DbParameter parameter)
    {
        if (parameter is NpgsqlParameter<DateTime> typedDateTime)
        {
            DateTime value = typedDateTime.TypedValue;
            if (value.Kind != DateTimeKind.Utc)
                typedDateTime.TypedValue = NormalizeDateTimeValue(value);
            return true;
        }
        if (parameter is NpgsqlParameter<DateTime?> typedNullableDateTime)
        {
            if (typedNullableDateTime.TypedValue is { Kind: not DateTimeKind.Utc } value)
                typedNullableDateTime.TypedValue = NormalizeDateTimeValue(value);
            return true;
        }
        if (parameter is NpgsqlParameter<DateTime[]> typedDateTimeArray)
        {
            if (typedDateTimeArray.TypedValue is { } array)
                typedDateTimeArray.TypedValue = NormalizeDateTimeArray(array);
            return true;
        }
        if (parameter is NpgsqlParameter<DateTime?[]> typedNullableDateTimeArray)
        {
            if (typedNullableDateTimeArray.TypedValue is { } nullableArray)
                typedNullableDateTimeArray.TypedValue = NormalizeNullableDateTimeArray(nullableArray);
            return true;
        }
        return false;
    }

    /// <summary>逐元归一 DateTime 数组；全 Utc 时返回原实例（不复制）。</summary>
    private static DateTime[] NormalizeDateTimeArray(DateTime[] values)
    {
        bool needsNormalization = false;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].Kind != DateTimeKind.Utc)
            {
                needsNormalization = true;
                break;
            }
        }
        if (!needsNormalization)
            return values;

        var normalized = new DateTime[values.Length];
        for (int i = 0; i < values.Length; i++)
            normalized[i] = (DateTime)NormalizeDateTime(values[i])!;
        return normalized;
    }

    /// <summary>逐元归一可空 DateTime 数组；全 Utc 或 null 时返回原实例（不复制）。</summary>
    private static DateTime?[] NormalizeNullableDateTimeArray(DateTime?[] values)
    {
        bool needsNormalization = false;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is { Kind: not DateTimeKind.Utc })
            {
                needsNormalization = true;
                break;
            }
        }
        if (!needsNormalization)
            return values;

        var normalized = new DateTime?[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            normalized[i] = values[i] is { } value ? (DateTime?)NormalizeDateTime(value) : null;
        }
        return normalized;
    }

    /// <summary>创建 NpgsqlParameter;value 为 null 时转为 <see cref="DBNull.Value"/>(ADO.NET 中 null 参数值不会被发送)。
    /// <para><b>R5（2026-09-21）：显式类型</b>——<c>new NpgsqlParameter(name, object)</c> 对装箱的
    /// 值类型<b>不做类型映射</b>，NpgsqlDbType 落在 Unknown，服务端按 text 推断，于是
    /// <c>WHERE "Id" = @p0</c>（@p0 是装箱 long）报 "operator does not exist: text = bigint"。
    /// 该路径覆盖所有手写 SQL 的 Where 条件与原始 SQL 入口，属跨方言通用缺陷
    /// （MySQL/SQLite 容忍弱类型故未暴露）。</para>
    /// <para><b>DateTime 显式声明 TimestampTz（2026-11-23）</b>：本仓 PG 的 DateTime 列恒为
    /// <c>timestamptz</c>（DEC-4）。原映射为 <c>DbType.DateTime</c>（timestamp 无时区），单条命令因
    /// 服务端隐式转换"看起来能用"，但转换按<b>会话时区</b>解释无偏移文本，TZ 非 UTC 的部署会静默
    /// 偏移；<c>DbBatch</c>（<see cref="SessionBatch{TProvider}"/>）在客户端做严格类型解析，直接抛
    /// "Could not bind parameter ... to PostgreSQL type 'timestamp with time zone'"。
    /// 改为显式 <c>NpgsqlDbType.TimestampTz</c>：两条路径类型一致，且不再依赖会话时区。</para></summary>
    public static DbParameter CreateParameter(string name, object? value)
    {
        value = NormalizeDateTime(value);
        var parameter = new NpgsqlParameter(name, value ?? DBNull.Value);
        // 仅对已知基元显式映射——未知类型留给驱动推断（保持既有行为）。
        // C1（2026-10-01 全 API 逐项轮）：case 频率重排——int/long/string/Guid 等高频类型前置
        // （原顺序下 string 至多 13 次、Guid 17 次类型测试才命中）；各 case 为互斥的封闭类型
        // 模式（无类型包含关系），重排纯语义等价。
        switch (value)
        {
            case int: parameter.DbType = System.Data.DbType.Int32; break;
            case long: parameter.DbType = System.Data.DbType.Int64; break;
            case string: parameter.DbType = System.Data.DbType.String; break;
            case Guid: parameter.DbType = System.Data.DbType.Guid; break;
            case bool: parameter.DbType = System.Data.DbType.Boolean; break;
            // DEC-4：DateTime 在 PG 上表示 UTC 时刻，列型 timestamptz——显式声明 TimestampTz，
            // 不依赖服务端按会话时区做 timestamp→timestamptz 隐式转换（DbBatch 下该转换不可用）
            case DateTime: parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz; break;
            case decimal: parameter.DbType = System.Data.DbType.Decimal; break;
            case double: parameter.DbType = System.Data.DbType.Double; break;
            case short: parameter.DbType = System.Data.DbType.Int16; break;
            case byte: parameter.DbType = System.Data.DbType.Byte; break;
            // V03（2026-12-10）：删除 sbyte/ushort/uint/ulong 的 DbType 映射——探针实测 Npgsql 11 对
            // 这四个 DbType 的 NpgsqlDbType 均为 Unknown（DbType 设置只改属性读回值、不产生有效映射），
            // 且 Npgsql 无无符号整型参数支持：执行期由驱动报错与不设映射等价。实体侧 uint 列已由
            // PALORM016 在生成期拒绝，保留这些 case 只会让调用方误以为映射有效。
            case float: parameter.DbType = System.Data.DbType.Single; break;
            case char: parameter.DbType = System.Data.DbType.String; break;
            case DateTimeOffset: parameter.DbType = System.Data.DbType.DateTimeOffset; break;
            default: break;  // 未知类型留给驱动推断（保持既有行为）
        }
        return parameter;
    }

    /// <summary>由调用方给出的**显式元素类型**创建数组参数（UNNEST 阶段 B：批量 UPDATE/UPSERT 用）。
    /// <para>与 <see cref="CreateArrayParameter"/> 的差异：后者从数组运行时类型推断元素类型
    /// （阶段 A 的单键数组够用）；本形态下调用方已由生成物拿到列的元素类型
    /// （<c>UpdateColumnArrayElementTypes</c>），直接给出，省一次推断且能覆盖
    /// "元素类型为引用型但数组已建好"的形态。</para>
    /// <para>元素类型为 <c>Nullable&lt;T&gt;</c> 时按 <c>T</c> 映射（PG 数组本身即承载 NULL）。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3265:Non-flags enums should not be used in bitwise operations",
        Justification = "Npgsql 官方 XML 文档对 NpgsqlDbType.Array 明确要求按位或组合"
            + "（\"This value must be combined with another value from NpgsqlDbType via a bit OR "
            + "(e.g. NpgsqlDbType.Array | NpgsqlDbType.Integer)\"），枚举未标 [Flags] 是驱动侧的标注疏漏。")]
    public static DbParameter? CreateTypedArrayParameter(string name, Array values, Type elementType)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(elementType);
        Type underlying = Nullable.GetUnderlyingType(elementType) ?? elementType;
        if (ArrayElementDbType(underlying) is not { } element)
        {
            return null;  // 不支持的 CLR 元素类型：调用方回退 VALUES 形态
        }

        // G02（2026-12-14，缺陷 18）：PG 的 byte 列在 DDL 上是 SMALLINT，但 CLR 元素数组
        // 是 byte[]——Npgsql 对 byte[] 有 bytea 特判（Array|Smallint 被它覆盖），真库实测
        // `unnest(bytea) does not exist`（42883）。线类型是 SMALLINT 就必须以 short[] 承载。
        Array parameterValues = WidenByteElements(values) ?? values;
        return new NpgsqlParameter(name, parameterValues) { NpgsqlDbType = NpgsqlDbType.Array | element };
    }

    /// <summary>创建数组参数（2026-10-02，UNNEST 形态）——<c>NpgsqlDbType.Array | element</c>。
    /// <para><b>元素类型由数组本身推断</b>（<paramref name="values"/> 的运行时元素类型）：
    /// 生成物构造的是类型化数组（<c>long[]</c>/<c>string[]</c>/…），元素类型即参数类型，
    /// 无需调用方另传 DbType——平行映射表会与生成物元素类型构成第二个真源（B120 同构温床）。</para>
    /// <para><b>为什么必须显式类型</b>：数组参数的类型推断在空数组上无从进行（探针实测：
    /// 不设类型时绑定失败）；显式 <c>Array | element</c> 让空数组与有值形态走同一条路径。
    /// 注意此处用的是 C# 元素 <b>Type</b>（不是泛型 <c>NpgsqlParameter&lt;T&gt;</c>），
    /// <c>values.GetType().GetElementType()</c> 对空数组同样返回元素类型——类型来自数组的
    /// 编译期类型，不来自元素值，故空数组无歧义。</para>
    /// <para><b>值形态</b>：接受 <see cref="Array"/>（含 <c>long[]</c>/<c>string[]</c> 等），
    /// 驱动按元素类型逐项绑定。</para>
    /// <para><b>null 语义</b>：不支持的 CLR 元素类型返回 null，调用方回退 IN 占位符形态
    /// （不静默发一个类型未知的数组参数——那会以服务端推断错误的形式在远端失败，
    /// 错误消息不指向真正的原因）。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3265:Non-flags enums should not be used in bitwise operations",
        Justification = "Npgsql 官方 XML 文档对 NpgsqlDbType.Array 明确要求按位或组合"
            + "（\"This value must be combined with another value from NpgsqlDbType via a bit OR "
            + "(e.g. NpgsqlDbType.Array | NpgsqlDbType.Integer)\"），枚举未标 [Flags] 是驱动侧的标注疏漏。")]
    public static DbParameter? CreateArrayParameter(string name, Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Type elementType = values.GetType().GetElementType() ?? typeof(object);
        if (ArrayElementDbType(elementType) is not { } element)
        {
            return null;  // 不支持的 CLR 元素类型：调用方回退 IN 占位符形态
        }

        // G02：byte 元素数组按 SMALLINT 线类型承载（见 CreateTypedArrayParameter 同注）。
        Array parameterValues = WidenByteElements(values) ?? values;
        var parameter = new NpgsqlParameter(name, parameterValues) { NpgsqlDbType = NpgsqlDbType.Array | element };
        return parameter;
    }

    /// <summary>G02（2026-12-14，缺陷 18）：<c>byte</c> 元素数组拓宽为 <c>short</c> 元素数组。
    /// <para><b>为什么必须拓宽</b>：PG 的 <c>byte</c> 列 DDL 是 SMALLINT（<c>byte[]</c> 列才是
    /// BYTEA），但生成器为 <c>byte</c> 列建的运行时数组是 <c>byte[]</c>；Npgsql 对
    /// <c>byte[]</c> 有 bytea 专用句柄，会覆盖显式设置的 <c>Array | Smallint</c>，真库实测
    /// <c>unnest(bytea) does not exist</c>（42883，探针 2026-12-14）。线类型是 SMALLINT 时
    /// 以 <c>short[]</c> 承载，驱动按 <c>smallint[]</c> 逐项绑定。</para>
    /// <para>可空形态 <c>byte?[]</c> 同理拓宽为 <c>short?[]</c>（PG 数组元素本身承载 NULL）；
    /// 其余元素类型返回 null 表示无需转换。</para></summary>
    private static Array? WidenByteElements(Array values)
    {
        if (values is byte[] bytes)
        {
            var widened = new short[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
                widened[i] = bytes[i];
            return widened;
        }
        if (values is byte?[] nullableBytes)
        {
            var widened = new short?[nullableBytes.Length];
            for (int i = 0; i < nullableBytes.Length; i++)
                widened[i] = nullableBytes[i];
            return widened;
        }
        return null;
    }

    /// <summary>数组元素 CLR 类型 → 驱动的元素 <see cref="NpgsqlDbType"/>。null = 不支持数组形态。
    /// <para><b>映射面是封闭集合，且刻意收窄</b>（登记，2026-10-02）：恰好 15 类——int / long /
    /// short / byte / string / Guid / bool / decimal / double / float / DateTime / DateTimeOffset /
    /// DateOnly / TimeOnly / byte[]。**未列出的类型（含 <c>uint</c>/<c>ulong</c>/<c>sbyte</c>/
    /// <c>ushort</c>/<c>char</c>/<c>TimeSpan</c>/枚举等）返回 null**，调用方据此整体回退
    /// VALUES 形态（能力检测在 BEGIN 之前一次性判定全部列，任一列不支持即回退整条路径，
    /// 不做「部分列走数组」的混合）。</para>
    /// <para><b>回退是静默的</b>（无日志无计数器）——这是能力检测纪律的既定取舍：形态选择不改变
    /// 语义，只是慢一些。含 <c>uint</c> 等列的实体因此拿不到数组形态收益，属已知边界；
    /// 扩展本映射面须先实测该类型在 PG 端数组绑定的行为（探针 mergearray 的 Q1 形态可复用），
    /// 不得凭 CLR 类型相似就顺手加。</para>
    /// <para>可空元素类型（<c>long?</c>）经 <c>Nullable.GetUnderlyingType</c> 解包——
    /// 数组元素是 <c>T?</c> 时运行时元素类型即 <c>Nullable&lt;T&gt;</c>。</para></summary>
    private static NpgsqlDbType? ArrayElementDbType(Type elementType)
    {
        Type underlying = Nullable.GetUnderlyingType(elementType) ?? elementType;
        if (underlying == typeof(int)) return NpgsqlDbType.Integer;
        if (underlying == typeof(long)) return NpgsqlDbType.Bigint;
        if (underlying == typeof(short)) return NpgsqlDbType.Smallint;
        if (underlying == typeof(byte)) return NpgsqlDbType.Smallint;
        if (underlying == typeof(string)) return NpgsqlDbType.Text;
        if (underlying == typeof(Guid)) return NpgsqlDbType.Uuid;
        if (underlying == typeof(bool)) return NpgsqlDbType.Boolean;
        if (underlying == typeof(decimal)) return NpgsqlDbType.Numeric;
        if (underlying == typeof(double)) return NpgsqlDbType.Double;
        if (underlying == typeof(float)) return NpgsqlDbType.Real;
        // DEC-4 同源（2026-11-24 补救）：DateTime 在 PG 上表示 UTC 时刻、列型 timestamptz
        //（MigrationEmitter 统一发射）。数组元素必须与单值 CreateParameter 的
        // TimestampTz 一致——原映射 Timestamp 会让 UNNEST 批量写在非 UTC 会话下
        // 把 UTC 墙钟按会话时区解释（真库实测偏移 8 小时），且 Kind=Utc 时被驱动直接拒绝
        //（"Cannot write DateTime with Kind=UTC to PostgreSQL type 'timestamp without time zone'"）。
        if (underlying == typeof(DateTime)) return NpgsqlDbType.TimestampTz;
        if (underlying == typeof(DateTimeOffset)) return NpgsqlDbType.TimestampTz;
        if (underlying == typeof(DateOnly)) return NpgsqlDbType.Date;
        if (underlying == typeof(TimeOnly)) return NpgsqlDbType.Time;
        if (underlying == typeof(byte[])) return NpgsqlDbType.Bytea;
        return null;
    }

    /// <summary>批量插入——按源生成 InsertColumns 与 BindInsert 执行 Npgsql Binary COPY。
    /// <para><paramref name="batchSize"/> 即每次 COPY 会话的行数：Binary COPY 无参数上限，
    /// 远程库建议传整段行数（单次协议往返）——小批（如多值 VALUES 思维的 1000）会让
    /// 20000 行付出 20 次 BeginBinaryImport/Complete 往返（实测比值 3.3× 量级）。</para>
    /// <para>BeginBinaryImportAsync → StartRowAsync → WriteAsync(value, NpgsqlDbType) → CompleteAsync。</para>
    /// <para>列数与参数数在开始 COPY 前校验，无需运行时类型映射。</para>
    /// <para>命令、Importer、回滚或事务释放失败附加到主异常，不替换原始 COPY 失败。</para>
    /// <para><b>ITM-527 已知限制（待 CI 真库矩阵验证）</b>：本路径复用 BindInsert 产生的
    /// NpgsqlParameter.NpgsqlDbType 作为 COPY 写入类型，依赖 Npgsql 从 CLR 值推断类型。
    /// 两种边界场景可能失败：(1) 整批某可空列全为 null 时，Npgsql 无值可推断类型，
    /// COPY 二进制协议要求显式类型，可能抛类型未知异常——规避方法是该列至少一行给非 null 值，
    /// 或改用逐行 INSERT 路径；(2) DateTime 列的 Kind 为 Local/Unspecified 时，
    /// timestamptz 列写入行为依赖服务器时区，建议实体侧统一用 DateTimeKind.Utc。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1062", Justification = "conn 在外层已有验证")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "表名/列名来自源生成器")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "G7（2026-10-13 五轮微项包）：每批超时 CTS 的非链接形态经 PooledCts.Return 释放"
            + "（未取消 TryReset 入池复用；已取消/池满路径内含 Dispose），链接形态 finally 内显式 Dispose——"
            + "CA2000 的流分析不识别 Return 为释放形态，实际全路径有界。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "PG Binary COPY 批量写入的 4 层 try/catch/finally 是异步 IO 资源管理的必然形态。"
            + "已抽出 ProbeBinderAsync + WriteRowAsync 减少方法体复杂度；余下嵌套是 importer/rowCommand/"
            + "transaction 三级 cleanup 的「主异常保留」模式（ITM-412 防漂移锚点）。")]
    public static async Task<long> BulkInsertAsync<T>(DbConnection conn, DbTransaction? transaction,
        IReadOnlyList<T> entities, int batchSize, int commandTimeoutSeconds, CancellationToken ct,
        System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted)
        where T : class, new()
    {
        // ITM-643：COPY 路径经 NpgsqlBinaryImporter 而非 DbCommand，无 CommandTimeout 挂点——
        // 用联动 CTS 按 commandTimeoutSeconds 取消每次 COPY，履行 IDbProvider 契约
        // "批量命令必须应用超时"（0 = 无限等待，不设超时）。取消与调用方 ct 可区分：
        // 超时触发的 OCE 挂回滚路径，调用方取消原样透传。
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        // ITM-637 同型面：元数据检查先于空列表短路——未注册类型与空/非空列表一致抛
        //（PROV-010：守卫收敛至 BulkOperationFramework.EnsureInsertMetadata 单一实现点）
        // tableName 弃元：B3 起 COPY 目标的引用形态由 GetQuotedInsertTarget 缓存提供
        (CrudMetadata metadata, _) = BulkOperationFramework.EnsureInsertMetadata(typeof(T));
        // 连接类型守卫同口径（2026-10-06，10-05 审计 P3）：契约校验先于空列表短路——
        // 原顺序下空列表 + 非 Npgsql 连接静默返 0、非空则抛，同参数形态结果不对称
        //（ITM-740 MySQL 包装事务守卫的同构修复）
        if (conn is not NpgsqlConnection npgsqlConnection)
            throw new ArgumentException(
                "PostgreSqlProvider.BulkInsertAsync requires an NpgsqlConnection.", nameof(conn));
        // P3-12：事务必须属于同一连接——否则 COPY 在 conn 的环境事务里自动提交，
        // 调用方误以为在外部事务中（静默非事务写）。
        if (transaction is not null && !ReferenceEquals(transaction.Connection, conn))
            throw new ArgumentException(
                "The transaction must belong to the supplied connection.", nameof(transaction));
        if (entities.Count == 0) return 0;

        Action<DbCommand, object, int> binder = metadata.Bindings.BindInsert;
        int columnCount = metadata.Columns.Insert.Count;
        // v5.3：源生成器保证 binder 合法，probe 只需首次验证。
        // R50（2026-09-26）：首次并发经 Lazy<Task> 单实例化——原无锁双检让同 (Type, Dialect)
        // 的并发首触各建一次探测命令（binder 绑定 + 参数数校验 + Dispose，无 I/O）。
        // Lazy(ExecutionAndPublication) 对同键只跑一次，其余并发首触等同一个 Task。
        // 失败即摘除缓存项：Lazy 缓存已完成的 Task（含故障），不摘除会把一次 binder 缺陷
        // 固化为"该类型永不再验证/向后续调用者重放故障"。
        if (!metadata.InsertBinderValidated)
        {
            (Type, SqlDialect, int) probeKey = (typeof(T), Dialect, PalORM_Runtime.RegistryGeneration);
            Lazy<Task> probe = InsertProbeLazyCache.GetOrAdd(
                probeKey,
                static (_, state) => new Lazy<Task>(
                    () => BulkOperationFramework.ProbeBinderAsync(
                        state.Connection, state.Binder, state.First, state.ColumnCount, state.TypeName,
                        "PalORM.ProbeCommandCleanupException", CancellationToken.None).AsTask(),
                    System.Threading.LazyThreadSafetyMode.ExecutionAndPublication),
                (Connection: (DbConnection)npgsqlConnection, Binder: binder, First: entities[0],
                 ColumnCount: columnCount, TypeName: typeof(T).Name));
            try
            {
                await probe.Value.ConfigureAwait(false);
            }
            catch
            {
                InsertProbeLazyCache.TryRemove(probeKey, out _);
                throw;
            }
        }

        // B3：引号后的表名与列清单只由 (Type, Dialect) 决定，是纯函数——原每次调用重算
        // （方法组转委托 + LINQ 迭代器 + string.Join 中间数组 + 每列一次 QuoteIdentifier）。
        // B18（2026-10-01）：COPY 命令文本同缓存，每批不再插值。
        (_, _, string copyCommand) = GetQuotedInsertTarget(typeof(T));
        // S-02（2026-12-04）：COPY 列类型能力判定必须在事务开始前完成——Binary COPY 要求
        // 每列显式 NpgsqlDbType，Unknown 无法写入（旧实现只跳过缓存、仍把数组交给
        // PgCopyRowSink：首行可空列为 null 时真库报"无法写入未知类型"）。检出 Unknown 即
        // 整次 BulkInsert 回退参数化多值 INSERT（MultiValueBulkInsert，与 MySQL
        // local_infile=OFF 回退同一骨架）；该路径自建/接管事务，不能落在本方法随后创建的
        // bulkTransaction 生命周期里。批宽取 SqlLimits.MaxRowsPerBatch——多值语句文本随
        // 行数×列数增长，PG 的 COPY 侧 1000 行上限不适用于此形态。
        Action<IBinaryRowSink, object>? copyWriter = metadata.Bindings.CopyWriteRow;
        Action<DbParameter[], object, int>? valuesBinder = metadata.Bindings.BindInsertValues;
        NpgsqlDbType[]? columnTypes = null;
        if (copyWriter is not null && valuesBinder is not null)
        {
            columnTypes = GetOrBuildColumnTypes<T>(npgsqlConnection, binder, entities[0], columnCount);
            if (Array.IndexOf(columnTypes, NpgsqlDbType.Unknown) >= 0)
            {
                return await MultiValueBulkInsert.ExecuteAsync(
                    npgsqlConnection, transaction, entities,
                    new BulkContext(
                        Math.Min(batchSize, SqlLimits.MaxRowsPerBatch),
                        SqlLimits.MaxBindParametersFor(Dialect),
                        QuoteIdentifier, CreateParameter, commandTimeoutSeconds,
                        IsolationLevel: isolationLevel,
                        // F20（2026-12-04，P1-16）：COPY 回退路径执行前归一——DateTime Kind
                        // 归一（DEC-4 兜底面）原只挂单条 CRUD 执行叶子，回退到多值 INSERT 时被绕过。
                        NormalizeParameters: NormalizeCommandParameters),
                    ct).ConfigureAwait(false);
            }
        }
        long total = 0;
        DbTransaction bulkTransaction = transaction
            ?? await npgsqlConnection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false);  // r6-N2
        bool ownsTransaction = transaction is null;
        Exception? primaryException = null;
        // ITM-870（r23）：提交尝试标志——COMMIT 已尝试且失败形态为服务端错误时跳过回滚
        //（服务端已终止事务，回滚只会得到 "already completed" 噪音 + 一次徒劳往返），
        // 与 Core MultiValueBulkInsert 的 TrySkip 裁决同语义（经 BulkOperationFramework 共享）。
        bool commitAttempted = false;
        // OPT-6（2026-12-03）：commandTimeoutSeconds <= 0 时不会创建超时 CTS，跳过 timeoutFlag 分配与注册
        bool[]? timeoutFlag = commandTimeoutSeconds > 0 ? [false] : null;

        try
        {
            // M2：rowCommand 与参数池提升到批循环外——COPY 路径下 rowCommand 只是参数容器
            // （从不执行），原实现每批 CreateCommand + 每批分配异步释放，千批即千次 DbCommand
            // 与 NpgsqlParameterCollection 分配（与 MultiValueBulkInsert 的跨批复用同范式）。
            DbCommand rowCommand = conn.CreateCommand();
            Exception? rowCommandException = null;
            try
            {
                // v5.6 参数复用：参数对象整批只建一次，逐行只写 Value。
                // 原实现每行 Parameters.Clear() + binder 重建 columnCount 个参数
                // （1 万行 × 4 列 = 4 万个 NpgsqlParameter），是 COPY 路径每行分配的
                // 主项——实测 882 B/行，而已在用参数池的 MySQL 多值 INSERT 只要
                // 361 B/行。绑定改用生成器已产出的 BindInsertValues（只写 Value、
                // 零创建），与 MultiValueBulkInsert 的 v4.6 池同一机制，无需改生成器。
                // 旧版生成器模型程序集 BindInsertValues 为 null 时回退逐行 binder。
                // 池的引用数组：参数对象仍留在 rowCommand.Parameters 内——
                // SampleColumnTypes 从集合读每列 NpgsqlDbType（PG-4），脱离集合会丢失类型来源。
                DbParameter[]? pool = null;
                // O1：copyWriter / valuesBinder / columnTypes 已在事务开始前解析（S-02），
                // 含 Unknown 的形态已整体回退多值 INSERT，此处只消费结果。
                for (int start = 0; start < entities.Count; start += batchSize)
                {
                    int end = Math.Min(start + batchSize, entities.Count);
                    // ITM-643：每次 COPY 一个独立超时窗口（对齐 ADO.NET 每命令超时语义，非整批累计）。
                    // B19（2026-10-01）：timeoutCts 可为 null（无限等待 + 调用方不可取消）——
                    // commandCt 回落 ct（不可取消 token 的 Register 为零开销空注册）。
                    CancellationTokenSource? timeoutCts =
                        CreateCopyTimeoutTokenSource(commandTimeoutSeconds, ct);
                    try
                    {
                        CancellationToken commandCt = timeoutCts?.Token ?? ct;
                        // M13 + OPT-6：每批重置 timeoutFlag；仅实际存在超时 CTS 时注册回调
                        if (timeoutFlag is not null)
                            Volatile.Write(ref timeoutFlag[0], false);
                        using CancellationTokenRegistration reg = timeoutCts is not null && timeoutFlag is not null
                            ? timeoutCts.Token.Register(static state => Volatile.Write(ref ((bool[])state!)[0], true), timeoutFlag)
                            : default;
                        NpgsqlBinaryImporter importer = await npgsqlConnection.BeginBinaryImportAsync(
                            copyCommand, commandCt)
                            .ConfigureAwait(false);
                        Exception? importerException = null;
                        try
                        {
                            // O1：每 COPY 批一个定型行槽（importer + 采样类型数组）；仅
                            // copyWriter 与采样结果同时就绪时启用。
                            PgCopyRowSink? sink =
                                copyWriter is not null && columnTypes is not null
                                    ? new PgCopyRowSink(importer, columnTypes)
                                    : null;
                            for (int index = start; index < end; index++)
                            {
                                if (sink is not null)
                                {
                                    // 行边界取消检查 + StartRow 收进同步助手（与 WriteRow 同形，
                                    // CA1849 只在异步上下文触发）；copyWriter 的非空性由 sink 的
                                    // 创建条件保证（与 columnTypes! 同款流分析豁免）
                                    StartCopyRow(importer, commandCt);
                                    copyWriter!(sink, entities[index]);
                                    total++;
                                    continue;
                                }
                                if (valuesBinder is not null && pool is not null)
                                {
                                    valuesBinder(pool, entities[index], 0);
                                }
                                else
                                {
                                    // PARAM-REUSE-OK[noautoprep] 该回退仅旧模型程序集（无 valuesBinder）
                                    // 可达；PG 对应路径的语句为 Binary COPY/ODku，不经参数集合执行
                                    rowCommand.Parameters.Clear();
                                    binder(rowCommand, entities[index], 0);
                                    if (rowCommand.Parameters.Count != columnCount)
                                        throw new InvalidOperationException(
                                            $"Type '{typeof(T).Name}' generated {columnCount} insert columns but " +
                                            $"{rowCommand.Parameters.Count} parameters.");
                                    // 首行绑定成功后建池：参数数已校验，后续行不再重复校验
                                    // （列数由生成器保证且池大小固定，逐行重验是纯开销）。
                                    if (valuesBinder is not null)
                                    {
                                        pool = new DbParameter[columnCount];
                                        for (int column = 0; column < columnCount; column++)
                                            pool[column] = rowCommand.Parameters[column];
                                    }
                                    // PG-4：类型按列采样一次（含 valuesBinder 为 null 的 legacy 回退路径）
                                    columnTypes ??= SampleColumnTypes(rowCommand, columnCount);
                                }

                                // P1：满批路径直传 pool——原实现经 rowCommand.Parameters 索引器
                                // 取值，每行每列一次跨接口虚调用 + 一次硬转型（10 万行 × 10 列
                                // = 100 万次），而 pool 与 Parameters 持有的是同一批对象。
                                WriteRow(importer, rowCommand, pool, columnTypes!, columnCount, commandCt);
                                total++;
                            }
                            await importer.CompleteAsync(commandCt).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            importerException = exception;
                            throw;
                        }
                        finally
                        {
                            await BulkOperationFramework.DisposePreservingAsync(importer, importerException,
                                "PalORM.ImporterCleanupException").ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested
                        && timeoutCts is not null && timeoutCts.IsCancellationRequested)
                    {
                        if (timeoutFlag is not null)
                            Volatile.Write(ref timeoutFlag[0], true);
                        throw;
                    }
                    finally
                    {
                        // G7（2026-10-13 五轮全量重读微项包）：非链接形态经进程级租借池复用
                        //（F5/PooledCts 同纪律——token 生命周期不超出本批的 await 面，
                        // 驱动在执行完成前注销自己的取消注册；超时已触发的实例由 Return 内
                        // TryReset 失败路径 Dispose，语义零变化）；链接形态（源 token 注册
                        // 不可跨次复用）恒 Dispose。
                        if (timeoutCts is not null)
                        {
                            if (ct.CanBeCanceled)
                                timeoutCts.Dispose();
                            else
                                PooledCts.Return(timeoutCts);
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                rowCommandException = exception;
                throw;
            }
            finally
            {
                await BulkOperationFramework.DisposePreservingAsync(rowCommand, rowCommandException,
                    "PalORM.RowCommandCleanupException").ConfigureAwait(false);
            }

            if (ownsTransaction)
            {
                commitAttempted = true;
                // ITM-910（r24）：收敛到 BulkOperationFramework 委派 Core 的单一实现
                await BulkOperationFramework.CommitWithTimeoutAsync(bulkTransaction, commandTimeoutSeconds, ct)
                    .ConfigureAwait(false);
            }
            return total;
        }
        catch (Exception exception)
        {
            // ITM-759(r21)：rollback/cleanup 异常挂"实际抛出对象"——包装路径下挂原 OCE
            // 会让顶层 TimeoutException.Data 丢失这些键（只能经 InnerException.Data 找回）。
            // 先判定是否包装，再以最终抛出对象为主异常挂载。
            bool wrapAsTimeout = exception is OperationCanceledException
                && !ct.IsCancellationRequested
                && timeoutFlag is not null && Volatile.Read(ref timeoutFlag[0]);
            Exception thrown = exception;
            if (wrapAsTimeout)
            {
                // ITM-726(r20)：COPY 无 CommandTimeout 挂点，超时经 CTS 触发，与调用方 ct 取消
                // 在异常类型上不可区分——包装为 TimeoutException 并打 Data 标记（Resilience 口径）。
                var wrappedTimeout = new TimeoutException(
                    $"COPY bulk insert timed out after {commandTimeoutSeconds}s per batch.", exception);
                wrappedTimeout.Data["PalORM.InfrastructureTimeout"] = true;
                thrown = wrappedTimeout;
            }
            primaryException = thrown;
            // ITM-870（r23）：服务端错误的 COMMIT 失败跳过回滚（三 Provider 与 Core 共享同一份
            // 语义——此前 PG COPY 路径无条件回滚，与同文件注释声称不符）
            if (ownsTransaction
                && BulkOperationFramework.ShouldRollbackAfterFailure(commitAttempted, thrown))
            {
                // D3（2026-12-03）：回滚传 CancellationToken.None（与 DataSession 事务路径的
                // H1 修复同口径）——调用方取消触发的批失败不得让回滚自身被取消，否则服务端
                // 事务悬置到连接归还并持续持锁。
                await BulkOperationFramework.RollbackPreservingAsync(
                    bulkTransaction, thrown, commandTimeoutSeconds, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            throw thrown;
        }
        finally
        {
            if (ownsTransaction)
                await BulkOperationFramework.DisposePreservingAsync(bulkTransaction, primaryException,
                    "PalORM.TransactionCleanupException").ConfigureAwait(false);
        }
    }

    /// <summary>B3：COPY 目标表的引用形态缓存——key 为 (Type, Dialect)，值为 (quotedTable, quotedColumns)。
    /// <para><b>键空间有限</b>：Type 由注册表决定（<c>Register</c> 对重复类型抛异常，故 Type→metadata
    /// 是 1:1 稳定映射），Dialect 只有 3 个值。因此键集上限 = 实体数 × 3，天然有限，只增不减，
    /// 与 <c>DataSessionCache</c> 的有限键集豁免同口径（已登记 docs/静态缓存清单.md）。</para>
    /// <para><b>为什么不在 Core 的 DataSessionCache</b>：那个类是 internal，Provider 是独立程序集
    /// 访问不到；且本缓存的值含 PG 方言引用符，本就该留在 PG 程序集内。</para></summary>
    /// <summary>R49（2026-09-26）：COPY 目标引用形态缓存。<b>存 Lazy 而非裸值</b>——实测本运行时
    /// <c>ConcurrentDictionary.GetOrAdd</c> 的工厂对同键可被并发调用多次（只保证入库值唯一）：
    /// 8 线程首触实测构建 8 次。Lazy(ExecutionAndPublication) 才真正单实例化；败者的 Lazy
    /// 永不被 force（工厂不跑），胜者的 Lazy 被所有调用方共享。失败摘除见
    /// <c>GetQuotedInsertTarget</c>（Lazy 缓存故障，不摘除会把一次构建失败固化为永久异常）。
    /// 键空间 = 实体数 × 3，天然有限。
    /// <para>B18（2026-10-01 全 API 逐项轮）：值扩为三元组含 COPY 命令文本——原实现每批
    /// 1 个插值字符串（内容只由 Type 决定，恒定）。</para></summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect, int Generation),
        Lazy<(string QuotedTable, string QuotedColumns, string CopyCommand)>>
        QuotedInsertTargetCache = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect, int Generation), Lazy<Task>> InsertProbeLazyCache = new();

    /// <summary>R49 可观测面：COPY 目标引用形态的实际构建次数（缓存未命中且抢到桶锁时 +1）。
    /// 仅测试读（Integration 并发夹具断言首次并发只构建一次）；生产路径每次 BulkInsertAsync
    /// 一次 Interlocked 增量，缓存命中为零成本。非 const/readonly 是计数器语义（S2223 抑制：
    /// 可变静态计数器是唯一能承载"构建次数"的形态，且仅 internal）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
        Justification = "构建次数计数器必须可变；仅 internal + 仅测试读，无生产可写面。")]
    internal static int QuotedTargetBuildCount;

    /// <summary>取（或构建并缓存）指定实体类型的 COPY 目标引用形态。
    /// <para><b>R49（2026-09-26）</b>：TryGetValue→build→TryAdd 形态首次并发双构建（纯函数重算
    /// 两遍）；GetOrAdd 工厂仍可被并发多次调用（实测构建 8 次）；收敛为<b>字典存 Lazy</b>——
    /// Lazy(ExecutionAndPublication) 对同键只执行一次构建，其余首触等同一个 Value。
    /// 失败即摘除：Lazy 会缓存已完成的 Task/值（含故障），不摘除会把一次构建失败固化。</para></summary>
    private static (string QuotedTable, string QuotedColumns, string CopyCommand) GetQuotedInsertTarget(Type entityType)
    {
        // H21（2026-12-03）：绑定 RegistryGeneration，重注册/热重载后自动失效不返过期 SQL
        (Type EntityType, SqlDialect Dialect, int Generation) key =
            (entityType, Dialect, PalORM_Runtime.RegistryGeneration);
        Lazy<(string QuotedTable, string QuotedColumns, string CopyCommand)> lazy = QuotedInsertTargetCache.GetOrAdd(
            key,
            static (k, _) => new Lazy<(string QuotedTable, string QuotedColumns, string CopyCommand)>(
                () => BuildQuotedTarget(k.EntityType),
                System.Threading.LazyThreadSafetyMode.ExecutionAndPublication),
            (object?)null);
        try
        {
            return lazy.Value;
        }
        catch
        {
            QuotedInsertTargetCache.TryRemove(key, out _);
            throw;
        }
    }

    /// <summary>构建 COPY 目标引用形态（引号表名 + 引号列清单 + COPY 命令文本）——R49 计数面
    /// 同处递增。B18（2026-10-01）：COPY 文本一并构建缓存。</summary>
    private static (string QuotedTable, string QuotedColumns, string CopyCommand) BuildQuotedTarget(Type entityType)
    {
        string tableName = PalORM_Runtime.TableNames.TryGetValue(entityType, out string? tn)
            ? tn
            : throw new InvalidOperationException(
                $"Type '{entityType.Name}' has no generated table metadata.");
        if (!PalORM_Runtime.CrudMetadatas.TryGetValue(entityType, out CrudMetadata crud))
            throw new InvalidOperationException(
                $"Type '{entityType.Name}' has no generated CRUD.");
        System.Threading.Interlocked.Increment(ref QuotedTargetBuildCount);
        string quotedTable = QuoteIdentifier(tableName);
        string quotedColumns = string.Join(", ", crud.Columns.Insert.Select(QuoteIdentifier));
        return (
            quotedTable,
            quotedColumns,
            $"COPY {quotedTable} ({quotedColumns}) FROM STDIN (FORMAT BINARY)");
    }

    /// <summary>创建单次 COPY 的超时令牌源——ITM-643：COPY 无 CommandTimeout 挂点，
    /// 联动 CTS + CancelAfter 履行"批量命令必须应用超时"契约；0 = 无限等待（不设取消），
    /// 与 DbOptions.ToCommandTimeoutSeconds 的 Zero 透传语义一致。
    /// <para>B19（2026-10-01 全 API 逐项轮）：免构/单构——无限等待且不可取消时无超时事件
    /// 可发生，返回 null（调用方直接用 ct；不可取消 token 的 Register 是零开销空注册）；
    /// ct 不可取消时单构 CTS 替代 linked（省 registration 结构）。</para></summary>
    private static CancellationTokenSource? CreateCopyTimeoutTokenSource(
        int commandTimeoutSeconds, CancellationToken ct)
    {
        if (commandTimeoutSeconds <= 0 && !ct.CanBeCanceled)
            return null;
        // G7（五轮微项包）：非链接形态经 PooledCts 租借（每 COPY 批省 CTS + CancelAfter
        // 定时器分配，约 168B/批——F5 在建连四处落地的同型分支，此处是 Provider 侧补全）；
        // 归还分流见调用方 finally（链接 Dispose / 非链接 Return）。
        var timeoutCts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : PooledCts.Rent();
        if (commandTimeoutSeconds > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(commandTimeoutSeconds));
        return timeoutCts;
    }

    /// <summary>把单行参数写入 PG Binary importer——DBNull 转换为 null 让 importer 用列默认类型。
    /// <para>P1：<paramref name="pool"/> 非 null（满批复用路径）时直接索引取值，避开
    /// <see cref="DbParameterCollection"/> 索引器的跨接口虚调用与硬转型；池尚未建立
    /// （首行）或旧版生成器回退路径下走 rowCommand.Parameters。</para>
    /// <para><b>PROV-002（2026-09-23）</b>：行内改<b>同步</b> Write/StartRow——19 列 × 10 万行原先付
    /// 190 万次 async 状态机（每次只做缓冲区写入，无真实异步 IO）；Npgsql 对 COPY 的建议同样是
    /// CPU 密集段用同步 API（API 面已核对本机 npgsql/10.0.3 包 XML：<c>Write&lt;T&gt;(T, NpgsqlDbType)</c>
    /// 与 <c>StartRow()</c> 存在）。取消检查移到行边界，粒度从"每列"变为"每行"。</para>
    /// <para><b>PG-4（2026-09-26）</b>：每列 NpgsqlDbType 由 <paramref name="columnTypes"/>
    /// 每次调用采样一次后传入——类型是列属性不是单元格值属性，原每单元格读
    /// <c>NpgsqlParameter.NpgsqlDbType</c> getter（探针：设 DbType 后仍 31ns/次，20000 行 × 13 列
    /// ≈ 8ms，占 COPY 路径剩余耗时约四分之一）。</para>
    /// <para><b>D10（2026-12-09，P2）</b>：保留同步写在裁决时明确取舍——<b>行内不可中断</b>：
    /// 取消/CommandTimeout 只在行边界检查（每列 2~8ns 的同步缓冲区写入不可取消，改 async
    /// 会重新引入每列状态机，PROV-002 已证劣）。单行写入是 CPU 密集的内存拷贝，无真实 I/O
    /// 等待；黑洞网络下的阻塞发生在首行/末行 flush（StartRowAsync/CompleteAsync 的异步面），
    /// 不在本方法内。行内唯一可中断点在 <paramref name="ct"/> 检查之后的行边界。</para></summary>
    private static void WriteRow(
        NpgsqlBinaryImporter importer, DbCommand rowCommand, DbParameter[]? pool,
        NpgsqlDbType[] columnTypes, int columnCount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        importer.StartRow();
        for (int parameterIndex = 0; parameterIndex < columnCount; parameterIndex++)
        {
            var parameter = (NpgsqlParameter)(pool is not null
                ? pool[parameterIndex]
                : rowCommand.Parameters[parameterIndex]);
            object? value = parameter.Value is DBNull ? null : parameter.Value;
            // DEC-4 补面（2026-11-24）：COPY 直接写 importer、不经命令执行叶子，故执行叶子的
            // 归一对它无效。Kind != Utc 的 DateTime 写 timestamptz 列会被 Npgsql 拒绝
            //（真库实测），此处兜底归一（value 本就是 object，无额外装箱）。
            if (value is DateTime copyDate && copyDate.Kind != DateTimeKind.Utc)
                value = NormalizeDateTime(copyDate);
            importer.Write(value, columnTypes[parameterIndex]);
        }
    }

    /// <summary>PG-4：每次 COPY 调用采样一次每列 NpgsqlDbType（见 <see cref="WriteRow"/>）。
    /// <para>S3 的显式 DbType 保证首行全 DBNull 的可空列也返回映射类型而非 <c>Unknown</c>
    /// （ITM-527 修复：探针实测 <c>DBNull + DbType.Int32 → Integer</c>，真库执行验证通过），
    /// 因此首行采样对任何列组合都成立。</para>
    /// <para>B17（2026-10-01）：本函数现仅作为 <see cref="GetOrBuildColumnTypes{T}"/> 的
    /// 首次构建真源（缓存命中后不再执行）。</para></summary>
    private static NpgsqlDbType[] SampleColumnTypes(DbCommand rowCommand, int columnCount)
    {
        var columnTypes = new NpgsqlDbType[columnCount];
        for (int column = 0; column < columnCount; column++)
            columnTypes[column] = ((NpgsqlParameter)rowCommand.Parameters[column]).NpgsqlDbType;
        return columnTypes;
    }

    /// <summary>B17（2026-10-01 全 API 逐项轮）：COPY 列类型数组缓存——键 = 实体类型
    /// （类型由生成器静态决定，同一进程内恒定；PG-4/S3 的"binder 显式 DbType → 采样"
    /// 真源仅在首次构建时执行一次）。键空间 = 实体数，天然有限。并发首次构建可重复
    /// （纯函数、同值），与 DataSessionCache 的 TryGetValue/TryAdd 纪律一致。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, int Generation), NpgsqlDbType[]>
        CopyColumnTypesCache = new();

    /// <summary>B17 + H21（2026-12-03）：键纳入 RegistryGeneration；S-02（2026-12-04）：
    /// 未命中时自建探测命令采样（调用方不再传长期存活的 rowCommand），含 Unknown 的数组
    /// 不写缓存（防永久毒化），由调用方据此整批回退非 COPY 路径。缓存命中零命令分配。</summary>
    private static NpgsqlDbType[] GetOrBuildColumnTypes<T>(
        NpgsqlConnection connection, Action<DbCommand, object, int> binder, T firstEntity, int columnCount)
        where T : class
    {
        (Type, int) key = (typeof(T), PalORM_Runtime.RegistryGeneration);
        if (CopyColumnTypesCache.TryGetValue(key, out NpgsqlDbType[]? cached))
            return cached;

        // PARAM-REUSE-OK[carrier] 探测命令仅用于采样列类型，从不执行（类型按类型缓存）
        using DbCommand probeCommand = connection.CreateCommand();
        probeCommand.Parameters.Clear();
        binder(probeCommand, firstEntity, 0);
        if (probeCommand.Parameters.Count != columnCount)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' generated {columnCount} insert columns but " +
                $"{probeCommand.Parameters.Count} parameters.");
        NpgsqlDbType[] built = SampleColumnTypes(probeCommand, columnCount);
        bool hasUnknown = false;
        for (int i = 0; i < built.Length; i++)
        {
            if (built[i] == NpgsqlDbType.Unknown)
            {
                hasUnknown = true;
                break;
            }
        }
        if (!hasUnknown)
            CopyColumnTypesCache.TryAdd(key, built);
        return built;
    }

    /// <summary>O1：定型直写路径的行起始——同步形态与 <see cref="WriteRow"/> 同形
    /// （PROV-002：CPU 密集段用同步 API；CA1849 只在异步上下文触发），行边界取消检查
    /// 保持 ITM-643/869 语义（每行一次轮询）。</summary>
    private static void StartCopyRow(NpgsqlBinaryImporter importer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        importer.StartRow();
    }

    /// <summary>O1（2026-10-01）：Binary COPY 定型行槽——把 <see cref="IBinaryRowSink"/> 的
    /// 定型直调转接为 <see cref="NpgsqlBinaryImporter.Write{T}(T, NpgsqlDbType)"/> 泛型重载，
    /// 值类型单元格不再经 DbParameter.Value 装箱中转（探针账目：S1Row 形态 104 B/行装箱，
    /// 2000 行差额 208KB 与 PerfHub 实测 BulkInsert 分配差精确吻合）。
    /// <para>线类型真源不变：构造时传入按列采样的 NpgsqlDbType 数组（PG-4 单一来源），
    /// 每次写入下标取类型——与参数池路径读 NpgsqlParameter.NpgsqlDbType 同值同语义。</para></summary>
    private sealed class PgCopyRowSink(NpgsqlBinaryImporter importer, NpgsqlDbType[] columnTypes) : IBinaryRowSink
    {
        private readonly NpgsqlBinaryImporter _importer = importer;
        private readonly NpgsqlDbType[] _columnTypes = columnTypes;

        /// <inheritdoc />
        public void WriteNull(int ordinal)
            => _importer.Write((object?)null, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteInt64(int ordinal, long value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteInt32(int ordinal, int value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteInt16(int ordinal, short value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteDecimal(int ordinal, decimal value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteDouble(int ordinal, double value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteSingle(int ordinal, float value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteBoolean(int ordinal, bool value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteGuid(int ordinal, Guid value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteDateTime(int ordinal, DateTime value)
            // H20（2026-12-03）：改走值类型 NormalizeDateTimeValue，彻底消除 UTC/非 UTC 全路径装箱
            => _importer.Write(NormalizeDateTimeValue(value), _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteDateTimeOffset(int ordinal, DateTimeOffset value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        /// <para>P2-2（2026-10-12 扩面）：Npgsql 6+ 的 PG date 映射即 DateOnly——
        /// <c>Write&lt;DateOnly&gt;(value, NpgsqlDbType.Date)</c> 定型直写，真库往返实证。</para>
        public void WriteDateOnly(int ordinal, DateOnly value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        /// <para>P2-2：同 <see cref="WriteDateOnly"/>——PG time 映射即 TimeOnly。</para>
        public void WriteTimeOnly(int ordinal, TimeOnly value)
            => _importer.Write(value, _columnTypes[ordinal]);

        /// <inheritdoc />
        public void WriteString(int ordinal, string? value)
        {
            if (value is null)
            {
                _importer.Write((object?)null, _columnTypes[ordinal]);
                return;
            }
            _importer.Write(value, _columnTypes[ordinal]);
        }

        /// <inheritdoc />
        public void WriteBytes(int ordinal, byte[]? value)
        {
            if (value is null)
            {
                _importer.Write((object?)null, _columnTypes[ordinal]);
                return;
            }
            _importer.Write(value, _columnTypes[ordinal]);
        }
    }

    // ITM-412 防漂移锚点（r22 收敛）：有界回滚与 DisposePreservingAsync 同族，已抽到
    // BulkOperationFramework 单一实现（跨程序集 public 入口，委派 Core 的 TransactionCleanup），
    // 三 Provider 与 Core 共享同一份语义——不再存在需要两侧同步核对的复制体。
    // ITM-910（r24）：COMMIT 超时包装同款收敛（本文件原私有 CommitWithTimeoutAsync 复制体
    // 已删，调用点走 BulkOperationFramework.CommitWithTimeoutAsync）——尾注与实现一致。
}
