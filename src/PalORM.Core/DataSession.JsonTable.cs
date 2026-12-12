using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace PalORM;

/// <content>
/// <para><b>MySQL JSON_TABLE 键集合形态（C01，2026-12-06）</b>：多键点读与批量删除的
/// MySQL 单参数键集实现，与 SQLite <c>json_each</c>、PostgreSQL 原生数组同族。</para>
/// <para><b>立项依据</b>：<c>tmp/probe-json-table</c>（MySQL 8.4 真库、20K 键、7 轮交替、
/// 行数校验 20000/20000）——<c>JSON_TABLE</c> 单条 23.34 ms vs <c>IN</c> 分批 1000 键
/// 48.90 ms，<b>0.48×（快 2.1 倍）</b>，驱动侧分配 0.8 KB → 0。结论已登记
/// <c>perf-budgets.md</c> 与 <c>.ai/perf-ledger.md</c>。</para>
/// <para><b>单一定义点</b>：键集子查询由 <see cref="AppendJsonTableKeySetClause"/> 唯一构造，
/// 读/删/类型化三族共用；<c>@ids</c> 参数名与键数无关，语句文本跨批恒定。</para>
/// </content>
public sealed partial class DataSession<TProvider>
{
    /// <summary>JSON_TABLE COLUMNS 的列类型单点（与键形态绑定）：整型族统一 <c>BIGINT</c>
    ///（JSON 数值无宽度，<c>1</c> 与 <c>1L</c> 序列化逐字节相同，数值比较必然成立）；
    /// 字符串用 <c>TEXT</c>（免 <c>VARCHAR(n)</c> 截断导致漏匹配；MySQL 8.4 实测
    /// <c>utf8mb4_bin</c> / <c>utf8mb4_0900_ai_ci</c> 主键列比较均正确且大小写语义随列）。
    /// 子查询列名恒 <c>v</c>、别名恒 <c>jt</c>——语句文本与键数和键值均无关。</summary>
    private const string JsonTableIntegerColumnType = "BIGINT";

    /// <inheritdoc cref="JsonTableIntegerColumnType"/>
    private const string JsonTableStringColumnType = "TEXT";

    /// <summary>JSON_TABLE 键形态白名单：整型族 + 字符串。Guid/byte[]/char/枚举与
    /// <c>ulong</c>（超 BIGINT 域）回退 <c>IN</c>——与 json_each 的键形态门控同源，
    /// 差异只在引擎表达式（<c>JSON_TABLE</c> 是 MySQL 8.0.4+ 的 SQL 标准表函数）。</summary>
    private static bool IsJsonTableKeyType(Type type)
        => IsJsonIntegerType(type) || type == typeof(string);

    /// <summary>对象路径的键形态判定与 COLUMNS 类型解析：转换器产出必须与键 JSON 等价
    ///（与 <see cref="JsonEachKeyTypeMatches"/> 同判据——主键 long 而调用方传 string 时，
    /// <c>["1"]</c> 与数值列比较恒不等，会静默删 0 行/读 0 行）。转换器为 null（旧生成物/
    /// 复合主键）或抛异常时保守回退 <c>IN</c>：异常由 IN 路径以同一转换器同源抛出。</summary>
    private static bool TryResolveJsonTableColumnType(
        CrudMetadata crud, object sampleKey, [NotNullWhen(true)] out string? columnType)
    {
        columnType = null;
        if (!IsJsonTableKeyType(sampleKey.GetType()))
            return false;
        if (crud.ConvertDeleteKey is not { } convert)
            return false;
        object? converted;
        try
        {
            converted = convert(sampleKey);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
        if (converted is null)
            return false;
        Type keyType = sampleKey.GetType();
        Type convertedType = converted.GetType();
        if (IsJsonIntegerType(keyType) && IsJsonIntegerType(convertedType))
        {
            columnType = JsonTableIntegerColumnType;
            return true;
        }
        if (keyType == typeof(string) && convertedType == typeof(string))
        {
            columnType = JsonTableStringColumnType;
            return true;
        }
        return false;
    }

    /// <summary>类型化路径的键形态判定与 COLUMNS 类型解析：<typeparamref name="TKey"/> 在
    /// 白名单内且与主键转换器产出等价（<see cref="JsonEachKeyTypeMatches"/> 单点判据）。</summary>
    private static bool TryResolveTypedJsonTableColumnType<TKey>(
        CrudMetadata crud, TKey sampleKey, [NotNullWhen(true)] out string? columnType)
        where TKey : notnull
    {
        columnType = null;
        if (!IsSupportedJsonEachKeyType<TKey>())
            return false;
        if (!JsonEachKeyTypeMatches(crud, sampleKey))
            return false;
        columnType = typeof(TKey) == typeof(string)
            ? JsonTableStringColumnType
            : JsonTableIntegerColumnType;
        return true;
    }

    /// <summary>JSON_TABLE 键集子查询的唯一构造点（读/删/类型化三族共用）：
    /// <c>SELECT jt.v FROM JSON_TABLE(@ids, '$[*]' COLUMNS(v BIGINT|TEXT PATH '$')) jt</c>。
    /// 单参数承载全部键，语句文本与键数和键值无关。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "只有 COLUMNS 类型常量（BIGINT/TEXT 两个编译期字面量）进入文本；键值一律经 "
            + "@ids 单参数绑定，JSON_TABLE 在服务端展开——无用户值拼入 SQL。")]
    private static void AppendJsonTableKeySetClause(ref ValueStringBuilder sb, string columnType)
    {
        sb.Append("SELECT jt.v FROM JSON_TABLE(");
        sb.Append(ArrayParameterName);
        sb.Append(", '$[*]' COLUMNS(v ");
        sb.Append(columnType);
        sb.Append(" PATH '$')) jt");
    }

    /// <summary>JSON_TABLE 形态的多键读 SQL（单参数，文本与键数无关）。</summary>
    private static string BuildJsonTableReadSql(in ReadManyIdentifiers ids, string columnType)
    {
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            sb.Append("SELECT ");
            sb.Append(ids.SelectColumns);
            sb.Append(" FROM ");
            sb.Append(ids.QuotedTable);
            sb.Append(" WHERE ");
            sb.Append(ids.QuotedPk);
            sb.Append(" IN (");
            AppendJsonTableKeySetClause(ref sb, columnType);
            sb.Append(')');
            sb.Append(ids.Filter);
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    /// <summary>JSON_TABLE 形态的 DELETE / 软删 UPDATE 语句——WHERE 语义（主键集合 ∩
    /// 可选租户过滤 ∩ 软删的 <c>deleted_at IS NULL</c>）与
    /// <see cref="BuildBulkDeleteJsonEachSql"/>、<see cref="BuildBulkDeleteArraySql"/> 逐条等价，
    /// 只有主键谓词的表达方式不同。</summary>
    private static string BuildBulkDeleteJsonTableSql(
        in DeleteIdentifiers identifiers, bool isSoftDelete, string columnType)
    {
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            if (isSoftDelete)
            {
                sb.Append("UPDATE ");
                sb.Append(identifiers.QuotedTable);
                sb.Append(" SET ");
                sb.Append(identifiers.QuotedDeletedAt);
                sb.Append(" = ");
                sb.Append(identifiers.TimestampExpression);
                sb.Append(" WHERE ");
            }
            else
            {
                sb.Append("DELETE FROM ");
                sb.Append(identifiers.QuotedTable);
                sb.Append(" WHERE ");
            }

            sb.Append(identifiers.QuotedPrimaryKey);
            sb.Append(" IN (");
            AppendJsonTableKeySetClause(ref sb, columnType);
            sb.Append(')');
            if (isSoftDelete)
            {
                sb.Append(" AND ");
                sb.Append(identifiers.QuotedDeletedAt);
                sb.Append(" IS NULL");
            }

            sb.Append(identifiers.TenantFilter);
            sb.TrimEnd();
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    /// <summary>JSON_TABLE 引擎能力探测（MySQL 8.0.4+ 才提供表函数）。C10（2026-12-12）：
    /// 能力位按连接串指纹键控（<see cref="CapabilityProbes"/>，同一进程连不同 MySQL 服务器
    /// 不串结论）；连接级失败进负窗口并计数，TTL 后重试；独立临时连接（不占主连接/读租约）。</summary>
    private ValueTask<bool> EnsureJsonTableEngineSupportedAsync<T>(CancellationToken ct)
        where T : class, new()
    {
        if (TProvider.Dialect != SqlDialect.MySql || SqlSlots<T>.ForceJsonTableInForm)
        {
            return ValueTask.FromResult(false);
        }
        // 探测委托只捕获值参数，不持有会话实例。
        string connectionString = _readConnectionString ?? _options.ResolveConnectionString();
        DbOptions options = _options;
        int commandTimeoutSeconds = _commandTimeoutSeconds;
        return CapabilityProbes.ProbeAsync<JsonTableProbeResult>(
            connectionString,
            token => ProbeJsonTableEngineAsync(connectionString, options, commandTimeoutSeconds, token),
            static result => result.Supported,
            ct);
    }

    /// <summary>C10：独立连接上的 JSON_TABLE 引擎探测（静态函数，参数全传值）。连接级失败
    /// 抛异常 → 统一入口记负窗口并计数；MySQL &lt; 8.0.4 / MariaDB（DbException）返回
    /// Supported=false 作为正常结论（正 TTL 缓存）。</summary>
    private static async ValueTask<JsonTableProbeResult> ProbeJsonTableEngineAsync(
        string connectionString, DbOptions options, int commandTimeoutSeconds, CancellationToken ct)
    {
        await using DbConnection probeConnection = TProvider.CreateConnection(connectionString, options);
        await probeConnection.OpenAsync(ct).ConfigureAwait(false);
        await using DbCommand engineProbe = probeConnection.CreateCommand();
        engineProbe.CommandTimeout = commandTimeoutSeconds;
        engineProbe.CommandText =
            "SELECT 1 WHERE 1 IN (SELECT jt.v FROM JSON_TABLE('[1]', '$[*]' COLUMNS(v BIGINT PATH '$')) jt)";
        try
        {
            await engineProbe.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return new JsonTableProbeResult(true);
        }
        catch (DbException)
        {
            // MySQL < 8.0.4 / MariaDB 无 JSON_TABLE：能力位 false（引擎版本恒定，正 TTL 足够）。
            return new JsonTableProbeResult(false);
        }
    }

    /// <summary>多键读 SQL 的 8 槽静态缓存：4 个过滤位 × 2 个键形态（整型/字符串）。
    /// 键形态位使同一实体在 int/long 键混用时不会串用错误 COLUMNS 类型的语句。</summary>
    private string GetGetByKeyManyJsonTableSql<T>(EntityRuntimeInfo info, string columnType)
        where T : class, new()
    {
        SqlSlots<T>.EnsureSqlSlotsGeneration();
        int slot = FilterSlotBits(info.Features) + (columnType == JsonTableStringColumnType ? 4 : 0);
        string?[] slots = SqlSlots<T>.GetByKeyManyJsonTable;
        if (slots[slot] is { } cached)
            return cached;
        ReadManyIdentifiers ids = BuildReadManyIdentifiers<T>(info);
        string built = BuildJsonTableReadSql(ids, columnType);
        slots[slot] = built;
        return built;
    }

    /// <summary>JSON_TABLE 形态门控（读写共用，单一判据）：MySQL 方言 + 键形态可用 +
    /// 引擎支持。返回 COLUMNS 类型（<c>BIGINT</c>/<c>TEXT</c>）；<c>null</c> 表示本次调用
    /// 不适用（回退 json_each/数组/IN）。键形态不适用是本次调用的事，不写能力缓存位
    ///（与 json_each 的 F03 补救同口径，避免毒化后续调用）。读写方向共用同一引擎能力位。</summary>
    private async ValueTask<string?> ResolveJsonTableKeySetAsync<T>(
        EntityRuntimeInfo info, IReadOnlyList<object> keys, CancellationToken ct)
        where T : class, new()
    {
        if (TProvider.Dialect != SqlDialect.MySql || SqlSlots<T>.ForceJsonTableInForm)
            return null;
        if (!TryResolveJsonTableColumnType(info.Crud, keys[0], out string? columnType))
            return null;
        if (!await EnsureJsonTableEngineSupportedAsync<T>(ct).ConfigureAwait(false))
            return null;
        return columnType;
    }

    /// <summary>类型化路径门控（同步）：MySQL + 键类型白名单 + 单列自增主键 + 与转换器
    /// 产出等价 + 引擎能力未被否定。引擎尚未探测时返回 true，Entry 内探测失败再装箱回退
    /// 对象路径（对象路径读能力缓存后走 IN）。</summary>
    private static bool CanUseTypedJsonTable<T, TKey>(IReadOnlyList<TKey> keys)
        where T : class, new()
        where TKey : notnull
        => TProvider.Dialect == SqlDialect.MySql
            && !SqlSlots<T>.ForceJsonTableInForm
            && IsSupportedJsonEachKeyType<TKey>()
            && keys.Count > 0
            && GetEntityInfoForCrud<T>().Crud is { IsIdentityPrimaryKey: true } crud
            && JsonEachKeyTypeMatches(crud, keys[0]);

    // ─── 读：对象路径 ────────────────────────────────────────────────

    /// <summary>JSON_TABLE 形态的多键读执行体（对象路径）：单批上限 20000 键（与
    /// json_each/数组形态同档），超出按同一批宽分段；每段单参数、单语句。</summary>
    private async ValueTask<List<T>> ExecuteJsonTableReadAsync<T>(
        EntityRuntimeInfo info, DbTransaction? activeTransaction, IReadOnlyList<object> keys,
        Func<object, object?>? convertKey, string columnType, CancellationToken token)
        where T : class, new()
    {
        string jsonTableSql = GetGetByKeyManyJsonTableSql<T>(info, columnType);
        const int maxPerBatch = SqlLimits.KeySetBatchMaxRows;
        if (keys.Count <= maxPerBatch)
        {
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonTableSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayText(keys, 0, keys.Count, convertKey, typeof(T).Name)));
            BindDefaultFilterParameters(cmd, info.Features);
            return await ReadManyRowsAsync<T>(info, cmd, keys.Count, lease, token).ConfigureAwait(false);
        }

        var combined = new List<T>(Math.Min(keys.Count, SqlLimits.MaxMaterializedCapacityHint));
        for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
        {
            int count = Math.Min(maxPerBatch, keys.Count - offset);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonTableSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayText(keys, offset, count, convertKey, typeof(T).Name)));
            BindDefaultFilterParameters(cmd, info.Features);
            List<T> chunk = await ReadManyRowsAsync<T>(info, cmd, count, lease, token).ConfigureAwait(false);
            combined.AddRange(chunk);
        }
        return combined;
    }

    // ─── 读：类型化路径（零装箱）────────────────────────────────────

    private async ValueTask<List<T>> GetByKeyManyTypedJsonTableEntryAsync<T, TKey>(
        IReadOnlyList<TKey> keys, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
            if (info.PkColumn is null)
                throw new InvalidOperationException(
                    $"Type '{typeof(T).Name}' has no single primary key for GetByKeyManyAsync; "
                    + "use GetAsync per key for composite primary keys.");
            DbTransaction? activeTransaction = GetActiveTransaction();
            if (!TryResolveTypedJsonTableColumnType(info.Crud, keys[0], out string? columnType)
                || !await EnsureJsonTableEngineSupportedAsync<T>(ct).ConfigureAwait(false))
            {
                // 键形态或引擎能力不满足：装箱回退对象路径（能力位已缓存 false，对象路径走 IN）。
                // 回退必须走不持租约的执行内核——此处已持 EnterReadOnly 租约，再调
                // GetByKeyManyEntryAsync 会二次 EnterReadOnly 并抛
                // "DataSession already has an active database operation"（2026-12-06 CrossBench
                // MySQL 档实测：会话由外部连接构造、连接串被驱动脱敏致引擎探测失败，回退路径必现）。
                object[] boxed = new object[keys.Count];
                for (int i = 0; i < boxed.Length; i++) boxed[i] = keys[i];
                return await ExecuteReadWithResilienceAsync(
                    static (state, token) => state.Session.GetByKeyManyCoreAsync<T>(
                        state.Info, state.Tx, state.Keys, token).AsTask(),
                    (Session: this, Info: info, Tx: activeTransaction, Keys: (IReadOnlyList<object>)boxed),
                    activeTransaction, ct).ConfigureAwait(false);
            }

            string jsonTableSql = GetGetByKeyManyJsonTableSql<T>(info, columnType);
            long startTimestamp = CommandTimeoutNormalizer.Begin(
                CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, _commandTimeoutSeconds));
            return await CommandTimeoutNormalizer.RunAsync(
                ExecuteReadWithResilienceAsync(
                    static (state, token) => state.Session.GetByKeyManyTypedJsonTableCoreAsync<T, TKey>(
                        state.Info, state.Sql, state.Tx, state.Keys, token).AsTask(),
                    (Session: this, Info: info, Sql: jsonTableSql, Tx: activeTransaction, Keys: keys),
                    activeTransaction, ct),
                startTimestamp, _commandTimeoutSeconds).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    private async ValueTask<List<T>> GetByKeyManyTypedJsonTableCoreAsync<T, TKey>(
        EntityRuntimeInfo info, string jsonTableSql, DbTransaction? activeTransaction,
        IReadOnlyList<TKey> keys, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        const int maxPerBatch = SqlLimits.KeySetBatchMaxRows;
        if (keys.Count <= maxPerBatch)
        {
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonTableSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayTextTyped(keys, 0, keys.Count)));
            BindDefaultFilterParameters(cmd, info.Features);
            return await ReadManyRowsAsync<T>(info, cmd, keys.Count, lease, ct).ConfigureAwait(false);
        }

        var combined = new List<T>(Math.Min(keys.Count, SqlLimits.MaxMaterializedCapacityHint));
        for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
        {
            int count = Math.Min(maxPerBatch, keys.Count - offset);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonTableSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayTextTyped(keys, offset, count)));
            BindDefaultFilterParameters(cmd, info.Features);
            List<T> chunk = await ReadManyRowsAsync<T>(info, cmd, count, lease, ct).ConfigureAwait(false);
            combined.AddRange(chunk);
        }
        return combined;
    }

    // ─── 删除：对象路径 / 类型化路径 ─────────────────────────────────

    /// <summary>JSON_TABLE 形态的批量删除/软删执行体（对象路径）：命令与参数对象建一次，
    /// 批间只换 <c>@ids</c> 的 Value（R-UNNESTB 纪律同 json_each/数组形态）。</summary>
    private async Task<long> ExecuteJsonTableDeleteAsync<T>(
        DbTransaction? tran, Func<object, object?>? convertKey, IReadOnlyList<object> keys,
        DeleteIdentifiers identifiers, bool isSoftDelete, string columnType, CancellationToken ct)
        where T : class, new()
    {
        await using DbCommand cmd = CreateCommand();
        cmd.Transaction = tran;
        cmd.CommandText = BuildBulkDeleteJsonTableSql(identifiers, isSoftDelete, columnType);
        DbParameter idsParameter = TProvider.CreateParameter(ArrayParameterName, DBNull.Value);
        cmd.Parameters.Add(idsParameter);
        BindDefaultFilterParameters<T>(cmd);

        long total = 0;
        for (int start = 0; start < keys.Count; start += UnnestArraysMaxRowsPerBatch)
        {
            int batchLen = Math.Min(UnnestArraysMaxRowsPerBatch, keys.Count - start);
            idsParameter.Value = BuildJsonKeyArrayText(keys, start, batchLen, convertKey, typeof(T).Name);
            total += await ExecuteRowsWithPoisonAsync(cmd, CommandKind.BulkDelete, ct).ConfigureAwait(false);
        }
        return total;
    }

    /// <summary>JSON_TABLE 形态的批量删除/软删执行体（类型化键，零装箱序列化）。</summary>
    private async Task<long> ExecuteTypedJsonTableDeleteCoreAsync<T, TKey>(
        DbTransaction? tran, IReadOnlyList<TKey> keys, DeleteIdentifiers identifiers,
        bool isSoftDelete, string columnType, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        await using DbCommand cmd = CreateCommand();
        cmd.Transaction = tran;
        cmd.CommandText = BuildBulkDeleteJsonTableSql(identifiers, isSoftDelete, columnType);
        DbParameter idsParameter = TProvider.CreateParameter(ArrayParameterName, DBNull.Value);
        cmd.Parameters.Add(idsParameter);
        BindDefaultFilterParameters<T>(cmd);

        long total = 0;
        for (int start = 0; start < keys.Count; start += UnnestArraysMaxRowsPerBatch)
        {
            int batchLen = Math.Min(UnnestArraysMaxRowsPerBatch, keys.Count - start);
            idsParameter.Value = BuildJsonKeyArrayTextTyped(keys, start, batchLen);
            total += await ExecuteRowsWithPoisonAsync(cmd, CommandKind.BulkDelete, ct).ConfigureAwait(false);
        }
        return total;
    }

    /// <summary>C01：测试钩子——强制 (TProvider, T) 的键集合操作回退 IN 形态（JSON_TABLE
    /// 的对照夹具用，先例 <c>ForceInFormDeleteForTests</c>）。internal 不进公共 API 面；
    /// 生产路径无消费方。C10（2026-12-12）：改为设置专用强制位（原实现写能力位本身）。</summary>
    internal static void ForceInFormJsonTableForTests<T>() where T : class, new()
        => SqlSlots<T>.ForceJsonTableInForm = true;

    /// <summary>类型化键的 JSON_TABLE 批量删除入口（与 SQLite 的
    /// <c>BulkDeleteTypedJsonEachAsync</c> 同构）：入口门控已判键形态，这里只补引擎探测；
    /// 探测失败经同一 operation 租约回退 IN 形态，不重复进入公共入口。</summary>
    private async ValueTask<long> BulkDeleteTypedJsonTableAsync<T, TKey>(
        IReadOnlyList<TKey> keys, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        if (!typeof(TKey).IsValueType)
            KeyCollectionGuard.ThrowIfContainsNull(keys);

        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
        if (info.PkColumn is not { } pkCol)
            throw new InvalidOperationException($"Type '{typeof(T).Name}' has no generated CRUD.");
        if (!TryResolveTypedJsonTableColumnType(info.Crud, keys[0], out string? columnType)
            || !await EnsureJsonTableEngineSupportedAsync<T>(ct).ConfigureAwait(false))
        {
            object[] boxed = new object[keys.Count];
            for (int i = 0; i < boxed.Length; i++)
                boxed[i] = keys[i];
            return await ExecuteInFormDeleteScopeAsync<T>(
                operation.Owner, info, boxed, ct).ConfigureAwait(false);
        }

        bool isSoftDelete = (info.Features & EntityFeatures.SoftDelete) != 0;
        DeleteIdentifiers identifiers = new(
            TProvider.QuoteIdentifier(info.TableName), TProvider.QuoteIdentifier(pkCol),
            TProvider.QuoteIdentifier("deleted_at"), TProvider.CurrentTimestampExpression,
            HasTenantFilter(info.Features) ? GetTenantAppendFragment() : "");
        return await RunInTransactionScopeAsync(
            operation.Owner,
            (tran, token) => ExecuteTypedJsonTableDeleteCoreAsync<T, TKey>(
                tran, keys, identifiers, isSoftDelete, columnType, token),
            ct).ConfigureAwait(false);
    }
}
