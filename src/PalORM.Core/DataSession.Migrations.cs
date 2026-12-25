using System.Data;
using System.Data.Common;
using System.Globalization;

namespace PalORM;

/// <summary>F09（2026-12-25）：迁移版本字符串的自然序比较器——ASCII 数字段按数值比较
/// （<c>1_init</c> &lt; <c>2_add</c> &lt; <c>10_idx</c>），非数字段按 Ordinal；数字段数值相等时
/// 按原长度稳定排序（<c>1</c> 先于 <c>01</c>）。仅用于版本排序与 target 过滤；版本表已应用
/// 记录仍按版本名 Ordinal 精确匹配，未补零历史库的已应用行不受影响。</summary>
internal sealed class MigrationVersionComparer : IComparer<string>
{
    internal static readonly MigrationVersionComparer Instance = new();

    private MigrationVersionComparer() { }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int i = 0;
        int j = 0;
        while (i < x.Length && j < y.Length)
        {
            int cmp = CompareNextSegment(x, ref i, y, ref j);
            if (cmp != 0) return cmp;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }

    /// <summary>比较当前位置的下一段（数字段或非数字段）并推进索引；段相等返回 0。</summary>
    private static int CompareNextSegment(string x, ref int i, string y, ref int j)
    {
        bool xDigit = IsAsciiDigit(x[i]);
        bool yDigit = IsAsciiDigit(y[j]);
        if (xDigit != yDigit)
            return x[i] < y[j] ? -1 : 1;
        return xDigit
            ? CompareNumericSegment(x, ref i, y, ref j)
            : CompareNonDigitSegment(x, ref i, y, ref j);
    }

    private static int CompareNumericSegment(string x, ref int i, string y, ref int j)
    {
        int xEnd = EndOfDigitRun(x, i);
        int yEnd = EndOfDigitRun(y, j);
        int cmp = CompareNumericRuns(x.AsSpan(i, xEnd - i), y.AsSpan(j, yEnd - j));
        i = xEnd;
        j = yEnd;
        return cmp;
    }

    private static int CompareNonDigitSegment(string x, ref int i, string y, ref int j)
    {
        int xStart = i;
        int yStart = j;
        i = EndOfNonDigitRun(x, i);
        j = EndOfNonDigitRun(y, j);
        int segment = x.AsSpan(xStart, i - xStart).SequenceCompareTo(y.AsSpan(yStart, j - yStart));
        if (segment == 0) return 0;
        return segment > 0 ? 1 : -1;
    }

    private static int EndOfDigitRun(string s, int start)
    {
        int end = start;
        while (end < s.Length && IsAsciiDigit(s[end])) end++;
        return end;
    }

    private static int EndOfNonDigitRun(string s, int start)
    {
        int end = start;
        while (end < s.Length && !IsAsciiDigit(s[end])) end++;
        return end;
    }

    private static int CompareNumericRuns(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        ReadOnlySpan<char> aTrim = TrimLeadingZeros(a);
        ReadOnlySpan<char> bTrim = TrimLeadingZeros(b);
        if (aTrim.Length != bTrim.Length)
            return aTrim.Length.CompareTo(bTrim.Length);
        if (aTrim.Length > 0)
        {
            int cmp = aTrim.SequenceCompareTo(bTrim);
            if (cmp != 0) return cmp > 0 ? 1 : -1;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static ReadOnlySpan<char> TrimLeadingZeros(ReadOnlySpan<char> digits)
    {
        int start = 0;
        while (start < digits.Length && digits[start] == '0') start++;
        return digits[start..];
    }

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
}

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    // ─── M1 迁移工具链（7.8.0，ADR-AA 同版。设计见 docs/M1-迁移工具链-设计说明-2026-12-17.md）───

    /// <summary>版本表名——MigrateAsync 互斥检测与 MigrationRunner 自举共用单一常量。</summary>
    internal const string MigrationVersionTableName = "__PalORM_Migrations";

    /// <summary>版本表三方言 DDL（执行器自举，不进入版本列表）。列与类型：
    /// version VARCHAR(64) PK / name VARCHAR(200) / checksum CHAR(64) / applied_at
    /// （PG TIMESTAMP、MySQL DATETIME、SQLite TEXT——避开 MySQL TIMESTAMP 范围限制与 SQLite 亲和）。</summary>
    private static string MigrationVersionTableCreateSql(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
            "CREATE TABLE IF NOT EXISTS \"__PalORM_Migrations\" ("
            + "\"version\" VARCHAR(64) NOT NULL PRIMARY KEY, "
            + "\"name\" VARCHAR(200) NOT NULL, "
            + "\"checksum\" CHAR(64) NOT NULL, "
            + "\"applied_at\" TEXT NOT NULL)",
        SqlDialect.PostgreSql =>
            "CREATE TABLE IF NOT EXISTS \"__PalORM_Migrations\" ("
            + "\"version\" VARCHAR(64) NOT NULL PRIMARY KEY, "
            + "\"name\" VARCHAR(200) NOT NULL, "
            + "\"checksum\" CHAR(64) NOT NULL, "
            + "\"applied_at\" TIMESTAMP NOT NULL)",
        SqlDialect.MySql =>
            "CREATE TABLE IF NOT EXISTS `__PalORM_Migrations` ("
            + "`version` VARCHAR(64) NOT NULL PRIMARY KEY, "
            + "`name` VARCHAR(200) NOT NULL, "
            + "`checksum` CHAR(64) NOT NULL, "
            + "`applied_at` DATETIME NOT NULL)",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    private static string MigrationVersionTableSelectSql(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite or SqlDialect.PostgreSql =>
            "SELECT \"version\", \"checksum\" FROM \"__PalORM_Migrations\"",
        SqlDialect.MySql =>
            "SELECT `version`, `checksum` FROM `__PalORM_Migrations`",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    private static string MigrationVersionTableInsertSql(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite or SqlDialect.PostgreSql =>
            "INSERT INTO \"__PalORM_Migrations\" (\"version\", \"name\", \"checksum\", \"applied_at\") "
            + "VALUES (@version, @name, @checksum, CURRENT_TIMESTAMP)",
        SqlDialect.MySql =>
            "INSERT INTO `__PalORM_Migrations` (`version`, `name`, `checksum`, `applied_at`) "
            + "VALUES (@version, @name, @checksum, CURRENT_TIMESTAMP)",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    private static string MigrationVersionTableDeleteSql(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite or SqlDialect.PostgreSql =>
            "DELETE FROM \"__PalORM_Migrations\" WHERE \"version\" = @version",
        SqlDialect.MySql =>
            "DELETE FROM `__PalORM_Migrations` WHERE `version` = @version",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    private static string MigrationVersionTableExistsSql(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__PalORM_Migrations'",
        SqlDialect.PostgreSql =>
            "SELECT COUNT(*) FROM information_schema.tables "
            + "WHERE table_schema = current_schema() AND table_name = '__PalORM_Migrations'",
        SqlDialect.MySql =>
            "SELECT COUNT(*) FROM information_schema.tables "
            + "WHERE table_schema = DATABASE() AND table_name = '__PalORM_Migrations'",
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect."),
    };

    /// <summary>M1-07：检测版本表是否存在——MigrateAsync 互斥检测与 MigrationRunner 共用。
    /// 查询走统一内核（内部 Setup 命令，默认不触发用户命令拦截器）。</summary>
    private async ValueTask<bool> MigrationVersionTableExistsAsync(
        CancellationToken ct, DbTransaction? transaction = null)
    {
        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        cmd.CommandText = MigrationVersionTableExistsSql(TProvider.Dialect);
        object? result = await ExecuteScalarWithPoisonAsync(
            cmd, CommandKind.Setup, ct, isInternal: true).ConfigureAwait(false);
        return result is not null and not DBNull
            && Convert.ToInt64(result, CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>M1-03：按当前方言与方向收集迁移脚本清单（来自生成器的 MigrationRegistry 注册，
    /// 零反射）。同一版本同时存在方言专属与通用条目时方言专属优先；同优先级内容冲突抛明确异常。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "清单选择是单遍顺序逻辑：方向过滤/方言过滤/方言专属优先/同版本冲突检测四分支"
            + "共同决定选中的脚本；拆分会把冲突判定与选择状态分散到多处。")]
    private static Dictionary<string, MigrationRegistry.MigrationScript> CollectMigrationScripts(
        SqlDialect dialect, bool isDown)
    {
        string? dialectKey = dialect switch
        {
            SqlDialect.PostgreSql => "pg",
            SqlDialect.MySql => "mysql",
            SqlDialect.Sqlite => "sqlite",
            _ => null,
        };
        var selected = new Dictionary<string, MigrationRegistry.MigrationScript>(StringComparer.Ordinal);
        foreach (MigrationRegistry.MigrationScript script in MigrationRegistry.GetScripts())
        {
            if (script.IsDown != isDown)
                continue;
            if (script.Provider is not null
                && !string.Equals(script.Provider, dialectKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!selected.TryGetValue(script.Version, out MigrationRegistry.MigrationScript? existing))
            {
                selected[script.Version] = script;
                continue;
            }
            bool newSpecific = script.Provider is not null;
            bool oldSpecific = existing.Provider is not null;
            if (newSpecific != oldSpecific)
            {
                if (newSpecific)
                    selected[script.Version] = script;
                continue;
            }
            if (!string.Equals(existing.Checksum, script.Checksum, StringComparison.Ordinal)
                || !string.Equals(existing.Sql, script.Sql, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Duplicate migration script version '{script.Version}' with conflicting definitions "
                    + $"('{existing.Name}' vs '{script.Name}').");
            }
        }
        // F09（2026-12-25）：仅大小写不同的版本名（如 V1_a 与 v1_a）在 MySQL 版本表（默认不区分
        // 大小写 collation 主键）必然撞主键，且与 PG/SQLite 行为分裂——执行任何脚本前统一拒绝
        //（不按方言分支，保证迁移脚本跨方言可移植）。
        foreach (IGrouping<string, string> group in selected.Keys
            .GroupBy(static version => version, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() <= 1) continue;
            throw new InvalidOperationException(
                $"Migration versions conflict case-insensitively: {string.Join(", ", group)}. "
                + "Version names differing only by letter case cannot coexist (the migration version table "
                + "primary key is case-insensitive on MySQL); rename one of them.");
        }
        return selected;
    }

    /// <summary>执行单条迁移脚本（up/down 同一路径）：经统一内核作为内部 DDL 命令执行
    ///（默认不进用户拦截器，打开 InterceptInternalCommands 时可见）。</summary>
    private async ValueTask ExecuteMigrationScriptSqlAsync(
        string sql, DbTransaction? transaction, CancellationToken ct)
    {
        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandTimeout = _commandTimeoutSeconds;
        cmd.CommandText = sql;
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Ddl, ct, isInternal: true)
            .ConfigureAwait(false);
    }

    private async ValueTask<Dictionary<string, string>> ReadAppliedMigrationsAsync(
        DbTransaction? transaction, CancellationToken ct)
    {
        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        cmd.CommandText = MigrationVersionTableSelectSql(TProvider.Dialect);
        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            applied[reader.GetString(0)] = reader.GetString(1);
        return applied;
    }

    private async ValueTask RecordAppliedMigrationAsync(
        MigrationRegistry.MigrationScript script, DbTransaction? transaction, CancellationToken ct)
    {
        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandTimeout = _commandTimeoutSeconds;
        cmd.CommandText = MigrationVersionTableInsertSql(TProvider.Dialect);
        cmd.Parameters.Add(TProvider.CreateParameter("@version", script.Version));
        cmd.Parameters.Add(TProvider.CreateParameter("@name", script.Name));
        cmd.Parameters.Add(TProvider.CreateParameter("@checksum", script.Checksum));
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Ddl, ct, isInternal: true)
            .ConfigureAwait(false);
    }

    private async ValueTask DeleteAppliedMigrationAsync(
        string version, DbTransaction? transaction, CancellationToken ct)
    {
        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandTimeout = _commandTimeoutSeconds;
        cmd.CommandText = MigrationVersionTableDeleteSql(TProvider.Dialect);
        cmd.Parameters.Add(TProvider.CreateParameter("@version", version));
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Ddl, ct, isInternal: true)
            .ConfigureAwait(false);
    }

    /// <summary>迁移工作事务包装：SQLite/PG 走单事务（SQLite 显式 Serializable → BEGIN IMMEDIATE
    /// 取写锁，多连接并发迁移在 busy_timeout 内等待由写锁串行化；PG 复用会话隔离级别）；
    /// MySQL DDL 隐式提交无法事务化，保持逐条执行。事务失败回滚脚本与版本行写入。</summary>
    private async ValueTask<TResult> RunMigrationWorkAsync<TResult>(
        SessionOperationState.SessionOperationLease operation,
        Func<DbTransaction?, CancellationToken, Task<TResult>> work,
        CancellationToken ct)
    {
        if (TProvider.Dialect == SqlDialect.MySql)
            return await work(null, ct).ConfigureAwait(false);
        return await RunInTransactionScopeAsync(
            operation.Owner,
            (transaction, token) => work(transaction, token),
            ct,
            translateUniqueViolation: false,
            level: TProvider.Dialect == SqlDialect.Sqlite ? IsolationLevel.Serializable : null)
            .ConfigureAwait(false);
    }

    /// <summary>M1-04：按版本升序执行 up 脚本（可选截至 <paramref name="targetVersion"/> 含）；
    /// 已执行版本校验 checksum（不一致拒绝并报版本号），未执行版本执行后写入版本行；全程持迁移锁
    ///（与 MigrateAsync 同一把）。返回本次新应用的版本。</summary>
    internal async ValueTask<IReadOnlyList<string>> MigrateScriptsUpAsync(
        string? targetVersion, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        ThrowIfMigrationBlockedByTransaction();
        MarkConnectionStateUnknownForRawSql();
        Dictionary<string, MigrationRegistry.MigrationScript> up =
            CollectMigrationScripts(TProvider.Dialect, isDown: false);
        if (!string.IsNullOrEmpty(targetVersion))
        {
            string target = targetVersion;
            // F09：target 过滤用自然序（未补零数字前缀 1 < 2 < 10，Ordinal 会把 10 错判为 <= 2）。
            up = up
                .Where(pair => MigrationVersionComparer.Instance.Compare(pair.Key, target) <= 0)
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        }
        if (up.Count == 0)
            return [];
        await using (MigrationLockLease migrationLock = await AcquireMigrationLockAsync(ct).ConfigureAwait(false))
        {
            return await RunMigrationWorkAsync(operation, async (transaction, token) =>
            {
                await ExecuteMigrationScriptSqlAsync(
                    MigrationVersionTableCreateSql(TProvider.Dialect), transaction, token).ConfigureAwait(false);
                Dictionary<string, string> applied =
                    await ReadAppliedMigrationsAsync(transaction, token).ConfigureAwait(false);
                List<string> appliedNow = [];
                // F09：执行次序用自然序（1_init < 2_add < 10_idx）。
                foreach (string version in up.Keys.OrderBy(static v => v, MigrationVersionComparer.Instance))
                {
                    MigrationRegistry.MigrationScript script = up[version];
                    if (applied.TryGetValue(version, out string? recordedChecksum))
                    {
                        if (!string.Equals(recordedChecksum, script.Checksum, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Migration script '{version}' has changed after being applied "
                                + $"(recorded checksum '{recordedChecksum}', current '{script.Checksum}'). "
                                + "An applied migration script must not be modified; restore the original script "
                                + "or add a new migration version.");
                        }
                        continue;
                    }
                    await ExecuteMigrationScriptSqlAsync(script.Sql, transaction, token).ConfigureAwait(false);
                    await RecordAppliedMigrationAsync(script, transaction, token).ConfigureAwait(false);
                    appliedNow.Add(version);
                }
                return appliedNow;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>M1-05：按版本降序回退所有已执行且 version &gt; <paramref name="targetVersion"/> 的版本
    ///（target 为 null/空 = 回退全部）。先预检所有待回退版本的 down 脚本存在，缺失即拒绝并列出
    /// 缺失版本号；全程持迁移锁。返回本次回退的版本。</summary>
    internal async ValueTask<IReadOnlyList<string>> MigrateScriptsDownAsync(
        string? targetVersion, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        ThrowIfMigrationBlockedByTransaction();
        MarkConnectionStateUnknownForRawSql();
        string target = targetVersion ?? "";
        Dictionary<string, MigrationRegistry.MigrationScript> down =
            CollectMigrationScripts(TProvider.Dialect, isDown: true);
        await using (MigrationLockLease migrationLock = await AcquireMigrationLockAsync(ct).ConfigureAwait(false))
        {
            return await RunMigrationWorkAsync(operation, async (transaction, token) =>
            {
                List<string> reverted = [];
                if (!await MigrationVersionTableExistsAsync(token, transaction).ConfigureAwait(false))
                    return reverted;
                Dictionary<string, string> applied =
                    await ReadAppliedMigrationsAsync(transaction, token).ConfigureAwait(false);
                // F09：回退过滤与倒序用自然序（与 up 对称）。
                List<string> toRevert = [.. applied.Keys
                    .Where(version => MigrationVersionComparer.Instance.Compare(version, target) > 0)
                    .OrderByDescending(static version => version, MigrationVersionComparer.Instance)];
                if (toRevert.Count == 0)
                    return reverted;
                List<string> missing = [.. toRevert.Where(version => !down.ContainsKey(version))];
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot migrate down: no down script (.down.sql) found for applied version(s): "
                        + $"{string.Join(", ", missing)}. Provide the missing down script(s) before rolling back.");
                }
                foreach (string version in toRevert)
                {
                    MigrationRegistry.MigrationScript script = down[version];
                    await ExecuteMigrationScriptSqlAsync(script.Sql, transaction, token).ConfigureAwait(false);
                    await DeleteAppliedMigrationAsync(version, transaction, token).ConfigureAwait(false);
                    reverted.Add(version);
                }
                return reverted;
            }, ct).ConfigureAwait(false);
        }
    }

    // ─── M1-06：SchemaScriptGenerator 的会话侧实现（读库内列/索引 + 解析生成 DDL）───

    /// <summary>M1-06：生成单实体的差异脚本（建表 / ADD COLUMN / CREATE INDEX / CREATE UNIQUE INDEX）。
    /// 只产出文本、不执行（调用方审核后落入 Migrations/*.sql 脚本）。</summary>
    internal async ValueTask<IReadOnlyList<string>> GenerateSchemaScriptsForEntityAsync(
        Type entityType, CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        return await GenerateSchemaScriptsForEntityCoreAsync(entityType, ct).ConfigureAwait(false);
    }

    /// <summary>全量差异生成：一次独占操作租约覆盖全部实体的元数据读取，内部不重入公开入口。</summary>
    internal async ValueTask<IReadOnlyList<string>> GenerateAllSchemaScriptsAsync(CancellationToken ct)
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        List<string> scripts = [];
        foreach (Type entityType in PalORM_Runtime.TableNames.Keys
            .OrderBy(static type => PalORM_Runtime.TableNames[type], StringComparer.Ordinal))
        {
            IReadOnlyList<string> entityScripts =
                await GenerateSchemaScriptsForEntityCoreAsync(entityType, ct).ConfigureAwait(false);
            scripts.AddRange(entityScripts);
        }
        return scripts;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "差异生成是顺序四段（元数据校验 / 建表缺失 / 加列 / 加索引），每段的"
            + "条件与输出顺序即契约；拆分会把脚本顺序与元数据取用分散到多处。")]
    private async ValueTask<IReadOnlyList<string>> GenerateSchemaScriptsForEntityCoreAsync(
        Type entityType, CancellationToken ct)
    {
        if (!PalORM_Runtime.TableNames.TryGetValue(entityType, out string? tableName))
            throw new InvalidOperationException($"Type '{entityType.Name}' is not registered. Add [Table] attribute.");
        if (!PalORM_Runtime.ColumnNames.TryGetValue(entityType, out IReadOnlyList<string>? expectedColumns))
            throw new InvalidOperationException($"Type '{entityType.Name}' has no generated column metadata.");
        if (!PalORM_Runtime.CreateTableSqlByDialect.TryGetValue(entityType, out CreateTableSqlSet tableSqlSet)
            || !PalORM_Runtime.CreateIndexSqlByDialect.TryGetValue(entityType, out CreateIndexSqlSet indexSqlSet))
        {
            throw new InvalidOperationException(
                $"Type '{entityType.Name}' has no dialect-specific generated DDL. "
                + "Recompile the model assembly against the current source generator.");
        }
        List<string> scripts = [];
        string createTableSql = tableSqlSet.Get(TProvider.Dialect);
        IReadOnlyList<string> indexDdls = indexSqlSet.Get(TProvider.Dialect);
        HashSet<string> actualColumns = await ReadTableColumnsForSchemaScriptAsync(tableName, ct)
            .ConfigureAwait(false);
        if (actualColumns.Count == 0)
        {
            // 表尚不存在：产出完整建表 + 全部索引 DDL（与 MigrateAsync 同形态）。
            scripts.Add(createTableSql);
            scripts.AddRange(indexDdls);
            return scripts;
        }
        string quotedTable = TProvider.QuoteIdentifier(tableName);
        foreach (string columnDef in ExtractColumnDefinitions(createTableSql))
        {
            string? columnName = ExtractLeadingQuotedIdentifier(columnDef);
            if (columnName is null)
                continue;
            if (!actualColumns.Contains(columnName) && expectedColumns.Contains(columnName, SchemaNameComparer))
            {
#pragma warning disable S2077 // 表/列定义为生成器发射的编译期 DDL 片段的解析结果（标识符面，无外部值拼接）
                scripts.Add($"ALTER TABLE {quotedTable} ADD COLUMN {columnDef}");
#pragma warning restore S2077
            }
        }
        if (indexDdls.Count > 0)
        {
            HashSet<string> existingIndexes = await ReadExistingIndexNamesAsync(tableName, ct)
                .ConfigureAwait(false);
            foreach (string indexDdl in indexDdls)
            {
                string? indexName = ExtractIndexNameFromDdl(indexDdl);
                if (indexName is null || !existingIndexes.Contains(indexName))
                    scripts.Add(indexDdl);
            }
        }
        return scripts;
    }

    /// <summary>M1-06：按 <see cref="IDbProvider.ConfigureSchemaCommand"/> 读取单张表现有列集
    ///（与 ValidateSchemaAsync 同口径、同比较器）。表不存在返回空集。</summary>
    private async ValueTask<HashSet<string>> ReadTableColumnsForSchemaScriptAsync(
        string tableName, CancellationToken ct)
    {
        HashSet<string> columns = new(SchemaNameComparer);
        await using DbCommand cmd = CreateCommand();
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        int ordinal = TProvider.ConfigureSchemaCommand(cmd, tableName);
        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            columns.Add(reader.GetString(ordinal));
        return columns;
    }

    /// <summary>M1-06：读取表上现有索引名（SQLite sqlite_master / PG pg_indexes / MySQL
    /// information_schema.STATISTICS）。参数化表名，无值拼接。</summary>
    private async ValueTask<HashSet<string>> ReadExistingIndexNamesAsync(
        string tableName, CancellationToken ct)
    {
        SqlDialect dialect = TProvider.Dialect;
        string sql = dialect switch
        {
            SqlDialect.Sqlite =>
                "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = @table",
            SqlDialect.PostgreSql =>
                "SELECT indexname FROM pg_indexes WHERE schemaname = current_schema() AND tablename = @table",
            SqlDialect.MySql =>
                "SELECT DISTINCT INDEX_NAME FROM information_schema.STATISTICS "
                + "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table",
            _ => throw new NotSupportedException($"Unsupported dialect '{dialect}'."),
        };
        HashSet<string> names = new(SchemaNameComparer);
        await using DbCommand cmd = CreateCommand();
        cmd.CommandTimeout = ProbeCommandTimeoutSeconds;
        cmd.CommandText = sql;
        cmd.Parameters.Add(TProvider.CreateParameter("@table", tableName));
        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>从生成器 CREATE TABLE DDL 中提取列定义片段（顶层逗号切分，跳过表级约束）。
    /// 生成器发射格式确定：每列一行 "    &lt;quotedName&gt; &lt;type&gt; ..."。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "单遍词法扫描（引号转义/括号深度/顶层逗号切分）是 DDL 列定义解析的最小状态机；"
            + "拆分会把扫描态跨方法传递。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Critical Code Smell", "S127:DoNotUpdateLoopVariable",
        Justification = "引号双写转义的成对跳过是扫描器固有形态（一次前进两字符），非循环边界错误。")]
    private static List<string> ExtractColumnDefinitions(string createTableSql)
    {
        List<string> columns = [];
        int open = createTableSql.IndexOf('(');
        int close = createTableSql.LastIndexOf(')');
        if (open < 0 || close <= open)
            return columns;
        string body = createTableSql.Substring(open + 1, close - open - 1);
        int start = 0;
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i <= body.Length; i++)
        {
            bool atEnd = i == body.Length;
            char c = atEnd ? ',' : body[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (i + 1 < body.Length && body[i + 1] == quote)
                        i++;
                    else
                        quote = '\0';
                }
                continue;
            }
            if (c is '"' or '`' or '\'')
            {
                quote = c;
                continue;
            }
            if (c == '(') { depth++; continue; }
            if (c == ')') { depth--; continue; }
            if (c == ',' && depth == 0)
            {
                string part = body.Substring(start, i - start).Trim();
                start = i + 1;
                if (part.Length == 0 || part[0] is not ('"' or '`'))
                    continue; // 表级约束（FOREIGN KEY 等）不是列定义
                columns.Add(part);
            }
        }
        return columns;
    }

    /// <summary>解析字符串开头的引号标识符（支持双引号/反引号与双写转义），返回去引号名称。</summary>
    private static string? ExtractLeadingQuotedIdentifier(string text)
    {
        int pos = 0;
        return TryReadQuotedIdentifier(text, ref pos);
    }

    private static string? TryReadQuotedIdentifier(string text, ref int pos)
    {
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;
        if (pos >= text.Length || text[pos] is not ('"' or '`'))
            return null;
        char quote = text[pos++];
        var sb = new System.Text.StringBuilder();
        while (pos < text.Length)
        {
            char c = text[pos++];
            if (c == quote)
            {
                if (pos < text.Length && text[pos] == quote)
                {
                    sb.Append(quote);
                    pos++;
                    continue;
                }
                return sb.ToString();
            }
            sb.Append(c);
        }
        return null;
    }

    /// <summary>从生成器索引 DDL 中解析索引名：
    /// <c>CREATE [UNIQUE] INDEX [IF NOT EXISTS] &lt;quotedName&gt; ON ...</c>。</summary>
    private static string? ExtractIndexNameFromDdl(string ddl)
    {
        int pos = 0;
        if (!TryConsumeWord(ddl, ref pos, "CREATE"))
            return null;
        _ = TryConsumeWord(ddl, ref pos, "UNIQUE");
        if (!TryConsumeWord(ddl, ref pos, "INDEX"))
            return null;
        if (TryConsumeWord(ddl, ref pos, "IF")
            && (!TryConsumeWord(ddl, ref pos, "NOT") || !TryConsumeWord(ddl, ref pos, "EXISTS")))
            return null;
        return TryReadQuotedIdentifier(ddl, ref pos);
    }

    private static bool TryConsumeWord(string text, ref int pos, string word)
    {
        int start = pos;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;
        if (start + word.Length > text.Length
            || !string.Equals(text.Substring(start, word.Length), word, StringComparison.OrdinalIgnoreCase))
            return false;
        int end = start + word.Length;
        if (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('"' or '`'))
            return false;
        pos = end;
        return true;
    }
}
