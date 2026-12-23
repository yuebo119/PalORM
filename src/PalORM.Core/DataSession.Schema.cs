using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace PalORM;

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    /// <summary>ITM-723：探活类命令（HealthCheck/ValidateSchema）在用户配置"零超时"
    /// （= ADO.NET 无限等待）时的兜底上限——探活语义是"快速失败"，无界等待与意图相反。
    /// <para><b>ITM-769(r21) 契约</b>：DDL（建表/索引）<b>不</b>适用本兜底——大表 CREATE INDEX
    /// 可合理超过 30s，显式配置 Zero（无限）的用户意图应被尊重；探活与 DDL 的超时语义不同。</para></summary>
    private const int DefaultProbeTimeoutSeconds = 30;

    /// <summary>ITM-765(r21)：最近一次 MigrateAsync 因重名对象（如 MySQL 1061）跳过的索引 DDL。
    /// 跳过是幂等设计（ITM-528 裁决，不得改为抛异常），但默认会话无日志时静默无痕——
    /// 本属性是无副作用的事后可观测通道：迁移后检查非空即知有索引被跳过（可能存在
    /// 同名异构冲突，参见 MySqlProvider.IsDuplicateSchemaObject 文档）。每次 MigrateAsync 开头清空。</summary>
    /// <summary>ITM-824（r23）：返回快照——直接暴露内部 List 可被强转改写，且迁移进行中
    /// 并发枚举会撕裂（"集合已修改"）；快照化后调用方安全枚举，写侧单线契约不变。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2365:Properties should not copy collections",
        Justification = "公开 API 形态已发布（7.x），改方法属破坏性变更；快照语义是 ITM-765/ITM-824 定案"
        + "（直接暴露内部 List 会被强转改写、迁移中枚举会撕裂）。迁移后检查属低频路径，每次访问的复制成本可接受。")]
    public IReadOnlyList<string> LastMigrationSkippedIndexes => [.. _lastMigrationSkippedIndexes];

    private List<string> _lastMigrationSkippedIndexes = [];

    /// <summary>最近一次迁移的结构化结果（成功或失败）。失败时异常 Data 的
    /// <c>PalORM.MigrationResult</c> 键携带同一对象；每次 <see cref="MigrateWithResultAsync"/>
    /// 开头清空。</summary>
    public MigrationResult? LastMigrationResult => _lastMigrationResult;

    private MigrationResult? _lastMigrationResult;

    /// <summary>见 DataSession 主文档。</summary>
    public async ValueTask<List<string>> ValidateSchemaAsync<T>(CancellationToken ct = default) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        List<string> issues = [];
        // ITM-671：未注册实体/缺元数据必须显式失败——静默空 issues 与"schema 完全匹配"
        // 不可区分，掩盖未注册/B06 前的生成器问题（与 GetAsync/InsertAsync 未注册失败口径对齐）。
        if (!PalORM_Runtime.TableNames.TryGetValue(typeof(T), out string? tableName))
            throw new InvalidOperationException($"Type '{typeof(T).Name}' has no generated table metadata.");
        if (!PalORM_Runtime.ColumnNames.TryGetValue(typeof(T), out IReadOnlyList<string>? expectedColumns))
            throw new InvalidOperationException($"Type '{typeof(T).Name}' has no generated column metadata.");

        try
        {
            await using DbCommand cmd = CreateCommand();
            // ITM-723(r21)：schema 校验是探活式命令，零超时（= 无限等待）下同样须有限兜底
            // ——原走 CreateCommand 的 _options.CommandTimeoutSeconds，CommandTimeout=Zero
            // 时服务端/网络挂起会让校验永不返回（与 HealthCheckAsync 口径不一致）。
            cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
            int columnNameOrdinal = TProvider.ConfigureSchemaCommand(cmd, tableName);
            await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var dbColumns = new HashSet<string>(SchemaNameComparer);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                dbColumns.Add(reader.GetString(columnNameOrdinal));

            foreach (string colName in expectedColumns.Where(c => !dbColumns.Contains(c)))
                issues.Add($"Column '{colName}' not found in table '{tableName}'");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // ITM-542: 只透出异常类型名，不透传 ex.Message——Message 常含主机/端口/库名等拓扑信息，
        // 会顺 issues 列表泄露到调用方/日志。
        catch (Exception ex) { issues.Add($"Validation failed: {ex.GetType().Name}"); }
        return issues;
    }

    // ─── 迁移 ────────────────────────────────────────────

    /// <summary>C07（2026-12-12 缺陷 14）：schema 名称比较器按方言单一定义——迁移漂移、
    /// ValidateSchemaAsync 与 SQLite 列读取共用，消除三套比较器并存。
    /// PG 引用标识符大小写敏感（Ordinal）；MySQL（lower_case_table_names 折叠小写）与
    /// SQLite（标识符大小写不敏感）用 OrdinalIgnoreCase。</summary>
    private static StringComparer SchemaNameComparer => TProvider.Dialect == SqlDialect.PostgreSql
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    /// <summary>从编译时生成的 DDL 执行迁移——零运行时反射。
    /// 建表后执行 [Index]/[Unique] 索引 DDL（ADR-B）；SQLite/PG 走 IF NOT EXISTS，
    /// MySQL 靠 IsDuplicateSchemaObject 识别重名索引实现幂等。
    /// <para><b>L4（v5.6.0）两阶段</b>：先全集校验（表/索引方言 DDL 键齐全）再执行——
    /// 原实现边校验边执行，type B 缺键在 type A 的 DDL 已执行后才抛，留半成品 schema；
    /// 现在缺键时零副作用。建表 DDL 经 <see cref="CreateBatch"/> 单次往返
    /// （PG 真 DbBatch / MySQL 驱动侧批处理 / SQLite 顺序回退），N 表 N 次往返 → 1 次；
    /// 索引 DDL 保持逐条——MySQL 1061 幂等跳过是逐条 catch 语义，批内单条失败无法定位跳过项。</para>
    /// <para><b>原子性（2026-10-31）</b>：PG/SQLite 的表与索引 DDL 在单个事务内执行，
    /// 失败即回滚；MySQL DDL 自动提交，无法整体回滚，失败时经
    /// <see cref="MigrateWithResultAsync"/> 的结果对象报告已执行与失败项。
    /// 兼容入口保留原签名，内部委托给 <see cref="MigrateWithResultAsync"/> 并丢弃结果。</para>
    /// <para><b>schema 变更后刷新计划器统计（2026-09-26）</b>：SQLite 跑 <c>PRAGMA optimize</c>、
    /// PostgreSQL 跑 <c>ANALYZE</c>（同构对应物，见 <c>docs/性能优化方案-step5.md</c> §九-E）；
    /// MySQL 不自动执行（InnoDB ANALYZE TABLE 是显式运维操作而非迁移副作用，经
    /// <see cref="DbOptions.SessionSetupSql"/> 按需执行）。</para></summary>
    public async ValueTask MigrateAsync(CancellationToken ct = default)
        => _ = await MigrateWithResultAsync(ct).ConfigureAwait(false);

    /// <summary>迁移并返回结构化结果（2026-10-31）：已执行表、已创建索引、重复跳过索引与失败索引。
    /// <para>失败时原异常照常抛出，结果同时挂到 <see cref="Exception.Data"/> 的
    /// <c>PalORM.MigrationResult</c> 键，并保存在 <see cref="LastMigrationResult"/>。
    /// PG/SQLite 失败会回滚事务（<see cref="MigrationResult.RolledBack"/> 为 true）；
    /// MySQL 的 DDL 自动提交，已执行部分不会回滚。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "迁移主流程的锁/事务/漂移/统计刷新是顺序语义，拆分会把事务边界与应用顺序拆散（与本文件批量 DDL 方法同型抑制）。")]
    public async ValueTask<MigrationResult> MigrateWithResultAsync(CancellationToken ct = default)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        // DDL 与会话级 PRAGMA/ANALYZE 都可能改写连接态——标脏，下一次会话初始化统一复位。
        MarkConnectionStateUnknownForRawSql();
        _lastMigrationSkippedIndexes = [];  // ITM-765：每次迁移重置跳过清单
        _lastMigrationResult = null;
        // 评审 2026-09-02 第二批（ADR-J）：实体全集以 TableNames 为键源——legacy CreateTableSql
        // 已从生成物移除，方言 DDL（CreateTableSqlByDialect）是唯一执行真源。
        int entityCount = PalORM_Runtime.TableNames.Count;
        var tableEntries = new List<(Type Type, string Ddl, IReadOnlyList<string> IndexDdls)>(entityCount);
        foreach (var type in PalORM_Runtime.TableNames.Keys)
        {
            // ITM-569：拒绝回退 legacy 单方言 DDL（与 GetCommandSqls 对称）——B06 前的生成器片段缺
            // CreateTableSqlByDialect 键即明确拒绝；其 legacy CreateTableSql 恒为 SQLite 风格
            // 双引号，MySQL 上报语法错而非清晰的"请重新编译"。
            if (!PalORM_Runtime.CreateTableSqlByDialect.TryGetValue(
                    type, out CreateTableSqlSet sqls))
            {
                throw new InvalidOperationException(
                    $"Type '{type.Name}' has no dialect-specific generated DDL. " +
                    "The model assembly was compiled with an older PalORM source generator; recompile it against the current version.");
            }
            // ITM-672 定稿：与建表 DDL 缺键（ITM-569）对称——索引元数据缺键必须显式拒绝，
            // 不能建表成功、索引静默缺失（中间版本生成器的表会以"无索引"形态运行）。
            // r18 配套契约：RegistryEmitter 对零索引实体也发射空 CreateIndexSqlSet，
            // 因此"键缺失"只可能是B06 前的生成器或手工片段——当前生成器永不缺键。
            if (!PalORM_Runtime.CreateIndexSqlByDialect.TryGetValue(
                    type, out CreateIndexSqlSet indexSqls))
            {
                throw new InvalidOperationException(
                    $"Type '{type.Name}' has no dialect-specific generated index DDL. " +
                    "The model assembly was compiled with an older PalORM source generator; recompile it against the current version.");
            }
            tableEntries.Add((type, sqls.Get(TProvider.Dialect), indexSqls.Get(TProvider.Dialect)));
        }

        // ADR-B 限制④：按生成期 FK 依赖拓扑序建表（被引用表先建，空库前向引用可建）。
        // 旧片段无序时按注册字典枚举序兜底；order 未覆盖的实体（跨片段合并的旧片段）
        // 排尾并保持原相对序（稳定排序）。
        IReadOnlyList<Type>? migrationOrder = PalORM_Runtime.TableMigrationOrder;
        Dictionary<Type, int>? orderIndex = migrationOrder is null
            ? null
            : migrationOrder.Select((type, index) => (type, index))
                .ToDictionary(pair => pair.type, pair => pair.index);
        if (orderIndex is not null)
        {
            tableEntries = tableEntries
                .Select((entry, original) => (entry, original))
                .OrderBy(pair => orderIndex.TryGetValue(pair.entry.Type, out int i) ? i : int.MaxValue)
                .ThenBy(pair => pair.original)
                .Select(pair => pair.entry)
                .ToList();
        }

        // P2-12：生成期拓扑序只在单程序集内成立（PALORM003 扫描面同界）。多程序集注册按
        // 注册序拼接后，引用方表可能排在被引用表之前——再按 DDL 的 REFERENCES 边做一次
        // 稳定拓扑（旧片段无 TableMigrationOrder 时这条同样兜底）。
        tableEntries = MigrationOrderSorter.SortByReferences(tableEntries, PalORM_Runtime.TableNames);

        var tableDdls = new List<string>(entityCount);
        var indexDdlGroups = new List<IReadOnlyList<string>>(entityCount);
        var tableNames = new List<string>(entityCount);
        foreach (var (type, ddl, indexDdls) in tableEntries)
        {
            tableDdls.Add(ddl);
            indexDdlGroups.Add(indexDdls);
            tableNames.Add(PalORM_Runtime.TableNames[type]);
        }

        ThrowIfMigrationBlockedByTransaction();

        var accumulator = new MigrationAccumulator();
        bool transactional = TProvider.Dialect is SqlDialect.Sqlite or SqlDialect.PostgreSql;

        MigrationResult Snapshot(bool rolledBack) => new(
            tableNames.ToArray(),
            accumulator.CreatedIndexes.ToArray(),
            accumulator.SkippedIndexes.ToArray(),
            accumulator.FailedIndexes.ToArray(),
            transactional,
            rolledBack);

        // 迁移锁（2026-12-10）：覆盖 DDL 与漂移检测，不覆盖 ANALYZE——统计刷新允许滞后，
        // 大表采样会无谓拉长持锁时间（EF Core 9+ 的锁覆盖 Migrate 全程，Flyway 覆盖 migrate 命令；
        // 这里取「schema 一致性所需的最小集合」）。获取失败（超时）时 DDL 未执行。
        MigrationResult result;
        // C08（2026-12-12 缺陷 14）：PG 迁移前取缺失表集合——锁内查询与随后 DDL 看到同一
        // schema 视图；迁移后只对新建表与新建索引所在表执行 ANALYZE（原实现无条件
        // ANALYZE; 全库采样，大表上每次幂等重迁都白付数十秒）。
        List<string> missingTables = [];
        await using (MigrationLockLease migrationLock = await AcquireMigrationLockAsync(ct).ConfigureAwait(false))
        {
            // M1-07（7.8.0）：版本化迁移工具链创建的版本表存在时拒绝实体 DDL 迁移——两套机制
            // 不允许在同一库混用（空库上两者均可启动）。检查在迁移锁内，与 MigrationRunner 同一把锁。
            // M03：SQLite 无独立迁移锁，检查必须移入承载 DDL 的同一写事务；PG/MySQL 保持锁内预检。
            if (TProvider.Dialect != SqlDialect.Sqlite)
                await ThrowIfMigrationVersionTableExistsAsync(ct).ConfigureAwait(false);
            if (TProvider.Dialect == SqlDialect.PostgreSql)
            {
                missingTables = await GetMissingTableNamesAsync(tableNames, ct).ConfigureAwait(false);
            }
            try
            {
                await ExecuteMigrationDdlAsync(
                    operation, tableDdls, indexDdlGroups, tableNames, accumulator, transactional, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                MigrationResult failedResult = Snapshot(rolledBack: transactional);
                _lastMigrationResult = failedResult;
                exception.Data["PalORM.MigrationResult"] = failedResult;
                throw;
            }

            result = Snapshot(rolledBack: false);
            _lastMigrationResult = result;

            // 漂移检测在锁内：列查询必须与本次 DDL 看到同一个 schema 视图；锁外执行会读到
            // 并发迁移的中间态（另一实例正在建表）并误报漂移 Warning。
            MigrationResult drifted = await ApplySchemaDriftAsync(result, ct).ConfigureAwait(false);
            if (!ReferenceEquals(drifted, result))
            {
                result = drifted;
                _lastMigrationResult = result;
            }
        }

        // schema 变更后刷新计划器统计（锁外，各服务端/引擎的官方建议动作）：
        //   SQLite（2026-09-26）：PRAGMA optimize——官方对 schema 变更的建议；本引擎无 STAT4，
        //     sqlite_stat1 是计划器唯一统计来源，直接影响 keyset/大 IN 查询计划。采样成本由
        //     连接初始化预设的 analysis_limit=400 约束。
        //   PostgreSQL（2026-09-26 平移；C08 2026-12-12 收紧）：ANALYZE 只在本次确有 DDL
        //     （新建表或新建索引）时执行，且只分析涉及的表——原实现无条件 ANALYZE; 全库采样，
        //     幂等重迁在大表上白付数十秒。放在锁外避免其他实例的迁移被统计刷新阻塞。
        //   MySQL：不自动执行——InnoDB ANALYZE TABLE 触发持久化统计重采样，大表上是显式运维
        //     操作而非迁移副作用；经 SessionSetupSql 按需手工执行（README 配方段载明）。
        // 方言静态判定（BATCH-002 同范式）。
        string? analyzeSql = TProvider.Dialect switch
        {
            SqlDialect.Sqlite => "PRAGMA optimize;",
            // C08：只分析本次新建的表与新建索引所在表；本批零 DDL（幂等重迁）时跳过
            SqlDialect.PostgreSql => BuildPostgresAnalyzeSql(missingTables, accumulator.AffectedTables),
            _ => null,
        };
        if (analyzeSql is not null)
            await AnalyzeAfterMigrationAsync(analyzeSql, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>F12（2026-12-04，P1-08）：MySQL 事务内迁移明确拒绝——MySQL DDL 隐式提交，
    /// 在调用方事务内执行迁移会静默提交该事务（后续 Rollback 无效、前置写入"消失"）。
    /// 本会话自身的迁移 DDL 本就放在事务外逐条执行（见 ExecuteMigrationDdlAsync），但外部
    /// 事务仍会被第一条 DDL 隐式提交；入口拒绝给出可定位的错误。</summary>
    private void ThrowIfMigrationBlockedByTransaction()
    {
        if (TProvider.Dialect == SqlDialect.MySql && _operationState.HasUsableTransaction)
        {
            throw new NotSupportedException(
                "MigrateAsync cannot run inside an active transaction on MySQL: MySQL DDL statements "
                + "cause implicit commits and would silently commit the caller's transaction. "
                + "Run the migration outside the transaction.");
        }
    }

    /// <summary>F12（2026-12-04，P2-19）：后置统计刷新失败不得改写迁移结果——DDL 已提交，
    /// 让 ANALYZE/optimize 的失败把 MigrateAsync 变成异常会让调用方以为迁移失败。
    /// 降级为警告（有 logger 才发声，与漂移检测同口径）。</summary>
    /// <summary>C08（2026-12-12 缺陷 14）：迁移前查询当前 schema 已有表，返回注册表中缺失
    ///（将被 CREATE TABLE 新建）的表。PG 专属——在迁移锁内、DDL 执行前调用，与随后 DDL
    /// 同一 schema 视图。</summary>
    private async ValueTask<List<string>> GetMissingTableNamesAsync(
        IReadOnlyList<string> tableNames, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (DbCommand catalog = CreateCommand())
        {
            catalog.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname = current_schema()";
            catalog.CommandTimeout = _commandTimeoutSeconds;
            await using DbDataReader reader = await catalog.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing.Add(reader.GetString(0));
            }
        }
        return [.. tableNames.Where(name => !existing.Contains(name))];
    }
    /// <summary>C08：PG 迁移后的 ANALYZE 目标 = 本次新建表 ∪ 新建索引所在表（去重保序）。
    /// 本批未新建任何表（幂等重迁）时返回 null——索引 DDL 对已存在索引是 IF NOT EXISTS
    /// 成功路径，无法区分"真新建"与"已存在"，故 DDL 触发条件以建表为准；纯索引新增迁移
    /// 不自动 ANALYZE（统计收益小，避免每索引一次存在性查询）。</summary>
    private static string? BuildPostgresAnalyzeSql(
        List<string> missingTables, List<string> affectedTables)
    {
        if (missingTables.Count == 0)
        {
            return null;
        }
        List<string> targets = [.. missingTables.Concat(affectedTables).Distinct(StringComparer.Ordinal)];
        if (targets.Count == 0)
        {
            return null;
        }
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            sb.Append("ANALYZE ");
            for (int i = 0; i < targets.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(TProvider.QuoteIdentifier(targets[i]));
            }
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    private async ValueTask AnalyzeAfterMigrationAsync(string analyzeSql, CancellationToken ct)
    {
        try
        {
            await using DbCommand analyzeCmd = CreateCommand();
            analyzeCmd.CommandTimeout = ProbeCommandTimeoutSeconds;
            analyzeCmd.CommandText = analyzeSql;
            // C08（2026-12-12）：统计刷新走统一内核（CommandKind.Setup + isInternal）——默认
            // 不进用户拦截器，打开 InterceptInternalCommands 时可见（本项的可测观测面）。
            _ = await ExecuteRowsWithPoisonAsync(
                analyzeCmd, CommandKind.Setup, ct, isInternal: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            and not OperationCanceledException)
        {
            _logger.LogWarning(
                exception, "Post-migration statistics refresh failed; the migration result is unaffected.");
        }
    }

    /// <summary>漂移检测的开关与结果合并（从 MigrateWithResultAsync 抽出，降 S3776）：
    /// 关闭时原样返回同一实例（调用方以引用相等判定未变），开启且检出漂移时返回带
    /// <see cref="MigrationResult.SchemaDrift"/> 的新实例。</summary>
    private async ValueTask<MigrationResult> ApplySchemaDriftAsync(MigrationResult result, CancellationToken ct)
    {
        if (!_options.ValidateMigrationDrift) return result;
        IReadOnlyList<string> drift = await CollectSchemaDriftAsync(ct).ConfigureAwait(false);
        if (drift.Count == 0) return result;
        // 默认会话的 _logger 是 NullLogger（零分配、静默）；配了 LoggerFactory 的部署在此拿到审计线索。
        // 有 logger 才有声音，是"默认开启"能真正生效的前提。
        _logger.LogWarning(
            "Schema drift detected after migration: {Count} issue(s). MigrateAsync only creates missing "
            + "tables and indexes; apply column changes with an external migration tool. First issue: {First}",
            drift.Count, drift[0]);
        return result with { SchemaDrift = drift };
    }

    /// <summary>迁移后漂移检测：逐表比对实体声明列与库内实际列。
    /// <para>复用 <see cref="IDbProvider.ConfigureSchemaCommand"/>（三方言各自的列查询），
    /// 不新增方言分支，也不引入表名拼接的注入面（MySQL/SQLite 走标识符转义，PG 走参数）。
    /// 成本为每表一次查询，故只在 <see cref="DbOptions.ValidateMigrationDrift"/> 开启时执行。</para></summary>
    private async ValueTask<IReadOnlyList<string>> CollectSchemaDriftAsync(CancellationToken ct)
    {
        List<string> drift = [];
        if (TProvider.Dialect == SqlDialect.Sqlite)
        {
            // SQLite 无法跨表聚合列信息，逐表 PRAGMA；本地库与内存库没有网络往返成本
            foreach ((Type type, string tableName) in PalORM_Runtime.TableNames)
            {
                if (!PalORM_Runtime.ColumnNames.TryGetValue(type, out IReadOnlyList<string>? expected))
                    continue;
                HashSet<string>? actual = await ReadSqliteColumnsAsync(tableName, ct).ConfigureAwait(false);
                if (actual is null)
                {
                    drift.Add($"Validation failed for table '{tableName}'");
                    continue;
                }
                AppendDrift(drift, tableName, expected, actual);
            }
            return drift;
        }

        // PostgreSQL / MySQL：一次查询取回当前 schema 全部表列，内存里按注册表筛选。
        // H1：读失败不得让已成功的迁移抛异常（ADR-W：迁移成功/失败语义不变）——
        // 记为 Validation failed，与 ValidateSchemaAsync / SQLite 分支口径一致。
        Dictionary<string, HashSet<string>> columnsByTable;
        try
        {
            columnsByTable = await ReadInformationSchemaColumnsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            drift.Add($"Validation failed: {ex.GetType().Name}");
            return drift;
        }
        foreach ((Type type, string tableName) in PalORM_Runtime.TableNames)
        {
            if (!PalORM_Runtime.ColumnNames.TryGetValue(type, out IReadOnlyList<string>? expected))
                continue;
            if (!columnsByTable.TryGetValue(tableName, out HashSet<string>? actual))
            {
                drift.Add($"Table '{tableName}' not found in database");
                continue;
            }
            AppendDrift(drift, tableName, expected, actual);
        }
        return drift;
    }

    /// <summary>逐表比对并把缺失项写入 <paramref name="drift"/>。表不存在与列缺失分开报：
    /// 后者是"实体已加列而迁移只建不改"的主信号。</summary>
    private static void AppendDrift(
        List<string> drift, string tableName, IReadOnlyList<string> expected, HashSet<string> actual)
    {
        if (actual.Count == 0)
        {
            drift.Add($"Table '{tableName}' not found in database");
            return;
        }
        foreach (string column in expected.Where(column => !actual.Contains(column)))
        {
            drift.Add($"Column '{column}' not found in table '{tableName}'");
        }
    }

    /// <summary>SQLite：逐表 <c>PRAGMA table_xinfo</c>（<c>table_info</c> 不返回 <c>[Computed]</c>
    /// 生成的 STORED 列）。表不存在时 PRAGMA 返回空结果集而非抛错。
    /// 读失败按 ValidateSchemaAsync 口径只记异常类型名，不把驱动消息里的拓扑信息带出。</summary>
    private async ValueTask<HashSet<string>?> ReadSqliteColumnsAsync(string tableName, CancellationToken ct)
    {
        HashSet<string> columns = new(SchemaNameComparer);
        await using DbCommand cmd = CreateCommand();
        // ITM-723 同口径：探活类命令在零超时配置下须有有限兜底
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        try
        {
            int ordinal = TProvider.ConfigureSchemaCommand(cmd, tableName);
            await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                columns.Add(reader.GetString(ordinal));
        }
        catch (DbException)
        {
            // M5：读失败与表缺失是两种信号，返回 null 由调用侧报 Validation failed
            return null;
        }
        return columns;
    }

    /// <summary>PostgreSQL / MySQL：一次查询取回 schema 的表列。
    /// 常量 SQL、零参数，表名在内存里与注册表比对，不拼接任何外部输入。</summary>
    /// <para>C07（2026-12-12 缺陷 14）：比较器由 <see cref="SchemaNameComparer"/> 单点提供；
    /// PG 按 search_path 顺序取每张表第一个命中的 schema——保留 B11 的 current_schemas(false)
    /// 覆盖（表在非首 schema 不误报），但同名表跨 schema 时只采用搜索路径优先者，不再合并
    /// 不同 schema 的列集（限定当前 schema 语义）。</para>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "单次读取循环内的方言索引适配（MySQL 两列 / PG 三列 + search_path 首 schema 过滤），拆分会把行读取状态分散到多个方法。")]
    private async ValueTask<Dictionary<string, HashSet<string>>> ReadInformationSchemaColumnsAsync(CancellationToken ct)
    {
        // B11（2026-12-04，P2-24）：PG 用 current_schemas(false) 覆盖 search_path 的**全部**
        // schema——原 current_schema() 只取首个，多 schema 搜索路径下其它 schema 的表被误报
        // "not found in database"。
        // MySQL 侧 DATABASE() 是当前库（单库语义正确，保持）。
        string sql = TProvider.Dialect == SqlDialect.MySql
            ? "SELECT TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE()"
            : "SELECT table_schema, table_name, column_name FROM information_schema.columns "
                + "WHERE table_schema = ANY(current_schemas(false)) "
                + "ORDER BY array_position(current_schemas(false), table_schema)";
        await using DbCommand cmd = CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        StringComparer comparer = SchemaNameComparer;
        Dictionary<string, HashSet<string>> byTable = new(comparer);
        // PG 多 schema：记录每张表首个命中的 schema，后续 schema 的同名表列丢弃。
        Dictionary<string, string>? firstSchemaByTable = TProvider.Dialect == SqlDialect.PostgreSql
            ? new Dictionary<string, string>(comparer)
            : null;
        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string table;
            string column;
            if (firstSchemaByTable is null)
            {
                table = reader.GetString(0);
                column = reader.GetString(1);
            }
            else
            {
                string schema = reader.GetString(0);
                table = reader.GetString(1);
                column = reader.GetString(2);
                if (firstSchemaByTable.TryGetValue(table, out string? firstSchema))
                {
                    // 同名表已按 search_path 的更高优先级 schema 采用——跳过其余 schema 的行
                    if (!string.Equals(firstSchema, schema, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                else
                {
                    firstSchemaByTable[table] = schema;
                }
            }
            if (!byTable.TryGetValue(table, out HashSet<string>? set))
                byTable[table] = set = new HashSet<string>(comparer);
            set.Add(column);
        }
        return byTable;
    }

    /// <summary>ITM-723：零超时配置（= ADO.NET 无限等待）下 DDL/探活的有限兜底上限。</summary>
    private int ProbeCommandTimeoutSeconds
        => _options.CommandTimeoutSeconds == 0 ? DefaultProbeTimeoutSeconds : _options.CommandTimeoutSeconds;

    /// <summary>迁移锁获取（2026-12-11）：开关关闭或 Provider 无原语时返回默认租约（no-op）。
    /// 锁必须落在迁移实际使用的连接上（PG advisory lock 与 MySQL GET_LOCK 均为连接级），
    /// 故先走判死重建再获取；超时抛 <see cref="MigrationLockTimeoutException"/>（DDL 未执行）。
    /// 等待超过 1 秒记 Information——生产多实例部署的「启动变慢」需要可归因信号。</summary>
    private async ValueTask<MigrationLockLease> AcquireMigrationLockAsync(CancellationToken ct)
    {
        if (!_options.EnableMigrationLock || !TProvider.SupportsMigrationLock)
            return default;

        await RebuildConnectionIfNeededAsync(ct).ConfigureAwait(false);
        string lockKey = TProvider.GetMigrationLockKey(_conn);
        // 调用方已开事务时必须把事务挂到锁命令上（Npgsql 拒绝事务内执行未挂事务的命令）；
        // advisory lock / GET_LOCK 本身不受事务回滚影响。
        DbTransaction? transaction = GetActiveTransaction();
        long started = Stopwatch.GetTimestamp();
        bool acquired = await TProvider.TryAcquireMigrationLockAsync(
            _conn, transaction, lockKey, _options.MigrationLockTimeout, ct).ConfigureAwait(false);
        TimeSpan waited = Stopwatch.GetElapsedTime(started);
        if (!acquired)
        {
            throw new MigrationLockTimeoutException(
                lockKey, _options.MigrationLockTimeout, TProvider.Name, waited);
        }
        if (waited.TotalMilliseconds >= SlowMigrationLockThresholdMs
            && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Acquired migration lock {LockKey} after {WaitedMs:0}ms; another session was migrating.",
                lockKey, waited.TotalMilliseconds);
        }
        return new MigrationLockLease(
            this, lockKey, transaction,
            transactionScoped: TProvider.Dialect == SqlDialect.PostgreSql && transaction is not null);
    }

    /// <summary>锁等待超过该毫秒数记 Information（const 避免泛型类型 static 字段按闭合类型分裂，S2743）。</summary>
    private const double SlowMigrationLockThresholdMs = 1000;

    /// <summary>迁移锁租约（2026-12-11）：Dispose 时在持有连接上释放。默认实例
    /// （开关关闭/Provider 不支持）为 no-op。释放不响应取消，失败不覆盖迁移异常：
    /// 连接级锁在物理连接断开时由服务端回收。
    /// <para><b>S07</b>：PG 在调用方事务内改用事务级 <c>pg_try_advisory_xact_lock</c>——
    /// 该锁随事务提交/回滚自动释放，无需（也无法）显式 unlock；其余形态（无事务的 PG、
    /// MySQL 的 <c>GET_LOCK</c>）仍为会话级，lease 负责显式释放。</para></summary>
    private readonly struct MigrationLockLease : IAsyncDisposable
    {
        private readonly DataSession<TProvider>? _owner;
        private readonly string? _lockKey;
        private readonly DbTransaction? _transaction;
        private readonly bool _transactionScoped;

        internal MigrationLockLease(
            DataSession<TProvider> owner, string lockKey, DbTransaction? transaction,
            bool transactionScoped = false)
        {
            _owner = owner;
            _lockKey = lockKey;
            _transaction = transaction;
            _transactionScoped = transactionScoped;
        }

        public ValueTask DisposeAsync()
            => _owner is null || _lockKey is null || _transactionScoped
                // S07：事务级锁随事务结束自动释放——显式 unlock 对 xact 锁无效
                //（pg_advisory_unlock 返回 false 会被当即告警）。
                ? ValueTask.CompletedTask
                : ReleaseAsync(_owner, _lockKey, _transaction);

        private static async ValueTask ReleaseAsync(
            DataSession<TProvider> owner, string lockKey, DbTransaction? transaction)
        {
            try
            {
                await TProvider.ReleaseMigrationLockAsync(
                    owner._conn, transaction, lockKey, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 连接已断开或驱动拒绝：锁随会话释放；记录 Warning 便于排查锁泄漏，
                // 但不覆盖迁移本身的异常/结果。
                owner._logger.LogWarning(
                    exception,
                    "Failed to release migration lock {LockKey}; the lock is released when the connection closes.",
                    lockKey);
            }
        }
    }

    /// <summary>迁移 DDL 执行编排（2026-10-31）：PG/SQLite 走单事务，MySQL 走逐条执行。
    /// 事务路径由 <see cref="RunInTransactionScopeAsync"/> 负责提交/回滚与登记还原。</summary>
    private async ValueTask ExecuteMigrationDdlAsync(
        SessionOperationState.SessionOperationLease operation,
        List<string> tableDdls,
        List<IReadOnlyList<string>> indexDdlGroups,
        List<string> tableNames,
        MigrationAccumulator accumulator,
        bool transactional,
        CancellationToken ct)
    {
        if (transactional)
        {
            // S11（2026-12-12 缺陷 22）：SQLite 迁移事务显式要求 Serializable——Microsoft.Data.Sqlite
            // 对非 deferred 事务把 Serializable 映射为 BEGIN IMMEDIATE（deferred 缺省 false），
            // 事务开始即取写锁，多进程/多连接并发迁移在 busy_timeout=5000 内等待而非在首条 DDL
            // 才升级锁（deferred 升级失败需整事务重试）。PG 传 null 保持会话隔离级别。
            await RunInTransactionScopeAsync(
                operation.Owner,
                async (transaction, token) =>
                {
                    if (TProvider.Dialect == SqlDialect.Sqlite)
                        await ThrowIfMigrationVersionTableExistsAsync(token, transaction).ConfigureAwait(false);
                    await ApplyTableDdlAsync(tableDdls, operation, transaction, token)
                        .ConfigureAwait(false);
                    await ApplyIndexDdlGroupsAsync(indexDdlGroups, tableNames, accumulator, transaction, token)
                        .ConfigureAwait(false);
                    return true;
                },
                ct,
                // 迁移 DDL 不翻译唯一冲突：并发建表的确认冲突由 IsDuplicateSchemaObject 兜底
                //（IF NOT EXISTS 家族），翻译成 PalORM 异常会让该 catch-when 失配、并发迁移报红。
                translateUniqueViolation: false,
                level: TProvider.Dialect == SqlDialect.Sqlite ? IsolationLevel.Serializable : null).ConfigureAwait(false);
            return;
        }

        await ApplyTableDdlAsync(tableDdls, operation, null, ct).ConfigureAwait(false);
        await ApplyIndexDdlGroupsAsync(indexDdlGroups, tableNames, accumulator, null, ct).ConfigureAwait(false);
    }

    private async ValueTask ThrowIfMigrationVersionTableExistsAsync(
        CancellationToken ct, DbTransaction? transaction = null)
    {
        if (!await MigrationVersionTableExistsAsync(ct, transaction).ConfigureAwait(false))
            return;
        throw new InvalidOperationException(
            "Cannot run MigrateAsync: the database contains the '__PalORM_Migrations' version table created by "
            + "MigrationRunner. The versioned migration toolchain and MigrateAsync must not be mixed on the same database. "
            + "Use MigrationRunner<...>.MigrateUpAsync/MigrateDownAsync instead, or remove the '__PalORM_Migrations' table "
            + "only if you intend to switch back to entity DDL migrations.");
    }

    /// <summary>迁移控制语句（SAVEPOINT / ROLLBACK TO SAVEPOINT / RELEASE SAVEPOINT）。
    /// 事务路径专用：PG 在事务内任一语句失败后整事务进入 aborted 态（25P02），
    /// 只有回滚到保存点才能继续执行后续 DDL。</summary>
    private async ValueTask ExecuteMigrationControlAsync(
        DbTransaction transaction, string sql, CancellationToken ct)
    {
        await using DbCommand command = CreateCommand(transaction);
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>逐组执行索引 DDL；组内逐条（MySQL 1061 幂等跳过需要逐条 catch）。</summary>
    private async ValueTask ApplyIndexDdlGroupsAsync(
        List<IReadOnlyList<string>> indexDdlGroups,
        List<string> tableNames,
        MigrationAccumulator accumulator,
        DbTransaction? transaction,
        CancellationToken ct)
    {
        for (int i = 0; i < indexDdlGroups.Count; i++)
        {
            await ApplyIndexDdlAsync(indexDdlGroups[i], tableNames[i], accumulator, transaction, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>迁移结果累加器（2026-10-31）：把三个可变列表收敛为单参数，避免 S107。</summary>
    private sealed class MigrationAccumulator
    {
        internal List<string> CreatedIndexes { get; } = [];

        internal List<string> SkippedIndexes { get; } = [];

        internal List<MigrationFailure> FailedIndexes { get; } = [];

        /// <summary>C08（2026-12-12）：本次迁移实际执行了 DDL 的表（新建索引所在表）——PG
        /// 迁移后只对这些表 ANALYZE。去重保序。</summary>
        internal List<string> AffectedTables { get; } = [];

        internal void NoteAffectedTable(string tableName)
        {
            if (!AffectedTables.Contains(tableName))
            {
                AffectedTables.Add(tableName);
            }
        }
    }

    /// <summary>建表 DDL 批执行（L4 单次往返）+ 并发建表竞态兜底。
    /// <para><b>竞态兜底（2026-09-28，PG 实证）</b>：CREATE TABLE IF NOT EXISTS 的存在性检查
    /// 与 pg_type 随行复合类型插入非原子——多会话并发 MigrateAsync 建同名表时，后到者撞
    /// <c>pg_type_typname_nsp_index</c>（由 <see cref="IDbProvider.IsDuplicateSchemaObject"/> 识别），
    /// 批内单条失败即整批报废。回退逐条执行：竞态过的表由 IF NOT EXISTS 自然跳过
    ///（MySQL 1061 索引兜底同族；慢路径仅在竞态异常发生时进入，正常路径保持批单往返）。</para>
    /// <para><b>事务内竞态恢复（2026-10-31）</b>：PG 在事务内任一语句失败后整事务进入 aborted
    /// 态，后续语句统一报 25P02。事务路径因此为批执行与每条回退 DDL 各套一个保存点：
    /// 重名异常只回滚到保存点，事务其余部分保持可用。</para></summary>
    private async ValueTask ApplyTableDdlAsync(
        List<string> tableDdls,
        SessionOperationState.SessionOperationLease operation,
        DbTransaction? transaction,
        CancellationToken ct)
    {
        if (transaction is not null && TProvider.Dialect is SqlDialect.Sqlite or SqlDialect.PostgreSql)
        {
            await ApplyTableDdlInTransactionAsync(tableDdls, operation, transaction, ct)
                .ConfigureAwait(false);
            return;
        }

        using SessionBatch<TProvider> batch = CreateBatch();
        // P1-5/T20：迁移建表 DDL 是框架内部命令——标 IsInternal 后默认不触发用户命令拦截器
        // （打开 InterceptInternalCommands 时以 CommandKind.Ddl 可见）。原实现按 Raw 非内部执行。
        batch.MarkInternalDdl();
        foreach (string ddl in tableDdls)
            _ = batch.AppendRaw(ddl);
        try
        {
            _ = await batch.ExecuteNonQueryAsync(operation.Owner, ct).ConfigureAwait(false);
        }
        catch (DbException exception) when (TProvider.IsDuplicateSchemaObject(exception))
        {
            foreach (string ddl in tableDdls)
            {
                await using DbCommand fallback = CreateCommand(transaction);
                fallback.CommandText = ddl;
                fallback.CommandTimeout = _options.CommandTimeoutSeconds;
                try
                {
                    await fallback.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                catch (DbException duplicate) when (TProvider.IsDuplicateSchemaObject(duplicate))
                {
                    // 已存在 = IF NOT EXISTS 的期望结果（并发对方已建成）
                }
            }
        }
    }

    /// <summary>事务内建表：批执行失败且判定为并发重名时回滚到保存点，再逐条带保存点执行。</summary>
    private async ValueTask ApplyTableDdlInTransactionAsync(
        List<string> tableDdls,
        SessionOperationState.SessionOperationLease operation,
        DbTransaction transaction,
        CancellationToken ct)
    {
        const string batchSavepoint = "palorm_migration_tables";
        await ExecuteMigrationControlAsync(transaction, $"SAVEPOINT {batchSavepoint}", ct)
            .ConfigureAwait(false);
        try
        {
            using SessionBatch<TProvider> batch = CreateBatch();
            // P1-5/T20：事务内建表同口径（内部 DDL，默认不进用户拦截器）。
            batch.MarkInternalDdl();
            foreach (string ddl in tableDdls)
                _ = batch.AppendRaw(ddl);
            _ = await batch.ExecuteNonQueryAsync(operation.Owner, ct).ConfigureAwait(false);
            await ExecuteMigrationControlAsync(
                transaction, $"RELEASE SAVEPOINT {batchSavepoint}", ct).ConfigureAwait(false);
            return;
        }
        catch (DbException exception) when (TProvider.IsDuplicateSchemaObject(exception))
        {
            await ExecuteMigrationControlAsync(
                transaction, $"ROLLBACK TO SAVEPOINT {batchSavepoint}", ct).ConfigureAwait(false);
            await ExecuteMigrationControlAsync(
                transaction, $"RELEASE SAVEPOINT {batchSavepoint}", ct).ConfigureAwait(false);
        }

        const string perTableSavepoint = "palorm_migration_table";
        foreach (string ddl in tableDdls)
        {
            await ExecuteMigrationControlAsync(
                transaction, $"SAVEPOINT {perTableSavepoint}", ct).ConfigureAwait(false);
            try
            {
                await using DbCommand fallback = CreateCommand(transaction);
                fallback.CommandText = ddl;
                fallback.CommandTimeout = _options.CommandTimeoutSeconds;
                await fallback.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await ExecuteMigrationControlAsync(
                    transaction, $"RELEASE SAVEPOINT {perTableSavepoint}", ct).ConfigureAwait(false);
            }
            catch (DbException duplicate) when (TProvider.IsDuplicateSchemaObject(duplicate))
            {
                await ExecuteMigrationControlAsync(
                    transaction, $"ROLLBACK TO SAVEPOINT {perTableSavepoint}", ct).ConfigureAwait(false);
                await ExecuteMigrationControlAsync(
                    transaction, $"RELEASE SAVEPOINT {perTableSavepoint}", ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>逐条执行索引 DDL，重名对象按幂等跳过（ITM-203）。
    /// <para><b>为什么跳过而非失败（ITM-528 既有裁决，r21 回退）</b>：MySQL 无
    /// <c>CREATE INDEX IF NOT EXISTS</c>，1061（索引名已存在）就是幂等信号——重复迁移是
    /// 正常运维场景（<c>ExternalDatabaseBulkTests</c> 有"二次迁移经 1061 兜底不抛"的既有断言）。
    /// 但 1061 无法区分"同名同构"（真幂等）与"同名异构"（实为冲突），且运行时无安全判别手段
    /// ——故 ITM-528 已裁决此处不改判定逻辑。</para>
    /// <para><b>可观察性契约</b>：跳过以 Warning 记录，需配置 <c>DbOptions.LoggerFactory</c>
    /// 才可见（默认会话是 NullLogger，IsEnabled 恒 false）。此处<b>不得</b>因日志不可见而改为
    /// 抛异常——那会把正常幂等升级为硬失败（r20 曾如此修复并引入回归，r21 撤销）。</para></summary>
    private async ValueTask ApplyIndexDdlAsync(
        IReadOnlyList<string> indexDdlStatements,
        string tableName,
        MigrationAccumulator accumulator,
        DbTransaction? transaction,
        CancellationToken ct)
    {
        bool useSavepoint = transaction is not null
            && TProvider.Dialect is SqlDialect.Sqlite or SqlDialect.PostgreSql;
        const string savepoint = "palorm_migration_index";
        foreach (string indexDdl in indexDdlStatements)
        {
            await ExecuteIndexSavepointAsync(
                transaction, useSavepoint, $"SAVEPOINT {savepoint}", ct).ConfigureAwait(false);

            await using DbCommand indexCmd = CreateCommand(transaction);
            indexCmd.CommandText = indexDdl;
            indexCmd.CommandTimeout = _options.CommandTimeoutSeconds;  // ITM-769：同建表命令
            try
            {
                // P1-5/T20：索引 DDL 改走统一内核（原直执行完全无事件）——CommandKind.Ddl +
                // IsInternal 使其默认不进用户拦截器，打开 InterceptInternalCommands 时可见。
                _ = await ExecuteRowsWithPoisonAsync(
                    indexCmd, CommandKind.Ddl, ct, isInternal: true).ConfigureAwait(false);
                await ExecuteIndexSavepointAsync(
                    transaction, useSavepoint, $"RELEASE SAVEPOINT {savepoint}", ct)
                    .ConfigureAwait(false);
                accumulator.CreatedIndexes.Add(indexDdl);
                // C08：记录本次实际建索引的表——PG 迁移后只对涉及表 ANALYZE
                accumulator.NoteAffectedTable(tableName);
            }
            catch (DbException exception) when (TProvider.IsDuplicateSchemaObject(exception))
            {
                await RollbackIndexSavepointAsync(transaction, useSavepoint, savepoint, ct)
                    .ConfigureAwait(false);
                // MySQL 重名索引（1061）= 已建过（幂等跳过）；同名异构也触发 1061，
                // 记录警告以便配置了 LoggerFactory 的会话审计（ITM-203）。
                // ITM-765(r21)：同时写入 LastMigrationSkippedIndexes——默认会话（NullLogger）
                // 下这是唯一的可观测通道。
                _logger.LogWarning(
                    "Index DDL skipped as duplicate object; verify no cross-entity index name collision: {IndexDdl}",
                    indexDdl);
                _lastMigrationSkippedIndexes.Add(indexDdl);
                accumulator.SkippedIndexes.Add(indexDdl);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                MarkConnectionPoisoned(exception);
                try
                {
                    await RollbackIndexSavepointAsync(transaction, useSavepoint, savepoint, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception rollbackEx)
                {
                    exception.Data["PalORM.SavepointRollbackException"] = rollbackEx;
                }
                // 失败项进入结构化结果；异常照常抛出，事务路径由上层回滚。
                accumulator.FailedIndexes.Add(new MigrationFailure(indexDdl, exception.GetType().Name));
                throw;
            }
        }
    }

    /// <summary>索引 DDL 的保存点控制（仅 PG/SQLite 事务路径启用；MySQL 无事务保持原行为）。</summary>
    private async ValueTask ExecuteIndexSavepointAsync(
        DbTransaction? transaction, bool enabled, string sql, CancellationToken ct)
    {
        if (!enabled)
            return;
        await ExecuteMigrationControlAsync(transaction!, sql, ct).ConfigureAwait(false);
    }

    private async ValueTask RollbackIndexSavepointAsync(
        DbTransaction? transaction, bool enabled, string savepoint, CancellationToken ct)
    {
        await ExecuteIndexSavepointAsync(
            transaction, enabled, $"ROLLBACK TO SAVEPOINT {savepoint}", ct).ConfigureAwait(false);
        await ExecuteIndexSavepointAsync(
            transaction, enabled, $"RELEASE SAVEPOINT {savepoint}", ct).ConfigureAwait(false);
    }

    // ─── 健康检查 ────────────────────────────────────────

    /// <summary>SELECT 1 探活——返回耗时与失败类型名（不含拓扑信息，ITM-542）。</summary>
    public async ValueTask<HealthResult> HealthCheckAsync(CancellationToken ct = default)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        var sw = Stopwatch.StartNew();
        try
        {
            await using DbCommand cmd = CreateCommand();
            cmd.CommandText = "SELECT 1";
            // ITM-557：健康检查最需快速失败——不设超时会按驱动默认（约 30s）挂起
            // ITM-723(r20)：CommandTimeout.Seconds==0 是 ADO.NET 的"无限等待"语义，与注释意图
            // 相反（服务端/网络挂起时探活永不返回）。Zero 配置下改用有限默认值兜底。
            cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
            // P1-5/T20：健康检查走统一内核（原直执行，HealthCheck 无生产者）——内部命令默认
            // 不进用户拦截器；失败经内核判死置位（健康检查失败 = 连接不可用，下次操作重建）。
            _ = await ExecuteScalarWithPoisonAsync(
                cmd, CommandKind.HealthCheck, ct, isInternal: true).ConfigureAwait(false);
            return new HealthResult(true, sw.Elapsed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // ITM-542: 只透出异常类型名，不透传 ex.Message（避免泄露主机/端口/库名等拓扑信息）。
            return new HealthResult(false, sw.Elapsed, ex.GetType().Name);
        }
    }

    /// <summary>⚠️ 逃生舱（escape hatch）—— 获取原生 <see cref="DbConnection"/>。
    /// <para><b>危险操作</b>：原生操作不受会话并发门禁保护——绕过 SessionOperationState 的
    /// 「同一 DataSession 同时只允许一个活动操作」契约，调用方完全负责并发安全与事务边界。</para>
    /// <para><b>第三方工具集成</b>场景（如 EF Core 迁移脚本、Dapper 共享连接）可用；普通 CRUD 场景应走
    /// From&lt;T&gt;/InsertAsync 等托管路径。返回的连接仍归 DataSession 持有，不应 Dispose。</para></summary>
    public DbConnection GetRawConnection()
    {
        _operationState.EnsureAvailable();
        // 逃生舱交出的是不受门禁约束的原生连接——连接态从此不可信，标脏交给下次初始化复位。
        MarkConnectionStateUnknownForRawSql();
        return _conn;
    }
}

