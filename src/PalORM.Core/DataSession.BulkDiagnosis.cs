using System.Data.Common;
using System.Globalization;

namespace PalORM;

/// <content>
/// <para><b>ADR-P v2（行级冲突诊断，2026-12-06）</b>：v1 的 <c>BulkUpdateAsync</c> 保持计数级
/// 契约（冲突只抛 <see cref="ConcurrencyConflictException"/>）；v2 以显式诊断入口提供行级归属，
/// 不在更新热路径上增加任何往返或分配。</para>
/// <para><b>为什么不走 RETURNING / FOR UPDATE</b>（ADR-P 被否方案）：PG <c>RETURNING</c> 只有
/// PG 有，MySQL 无等价物；<c>SELECT ... FOR UPDATE</c> 在热路径多一次往返并扩大锁面。
/// 诊断只在冲突失败路径调用，一条带默认过滤的读查询即可同视角定位「缺失」与「版本不匹配」，
/// 两方言对称、零锁。</para>
/// <para><b>与更新的同视角</b>：查询沿用会话默认过滤（软删 + 租户），与 <c>BulkUpdateAsync</c>
/// 的 WHERE 语义逐条对应——更新会 0 行命中的键必为 <see cref="BulkUpdateConflictKind.Missing"/>。</para>
/// </content>
public sealed partial class DataSession<TProvider>
{
    /// <summary>版本化批量更新的行级冲突诊断（ADR-P v2）。对每个输入键返回一条冲突记录：
    /// 行不可见（删除 / 已软删 / 跨租户）为 <see cref="BulkUpdateConflictKind.Missing"/>；
    /// 行可见但库内版本不等于期望版本为 <see cref="BulkUpdateConflictKind.VersionMismatch"/>。
    /// 版本一致且可见的键不出现在结果中（空列表 = 无冲突）。
    /// <para><b>调用时机</b>：捕获 <see cref="ConcurrencyConflictException"/> 之后，或提交前主动
    /// 预检。它<b>不修改任何数据</b>，也不替代更新时的乐观锁判定——正确性仍由
    /// <c>BulkUpdateAsync</c> 的受影响行数校验保证（诊断与随后的更新之间仍可能发生并发写）。</para>
    /// <para><b>顺序与重复</b>：结果按输入顺序排列；同一键在输入中重复出现时按每个位置各返回一条
    /// （调用方传实体列表时主键本应唯一，重复键在更新侧按冲突处理）。</para>
    /// <para><b>连接</b>：固定读主连接（副本延迟会把已提交的版本读成旧值，制造假冲突）；
    /// 与默认过滤同视角，因此不受读路由影响。</para>
    /// <para><b>键类型</b>：整型族与字符串；其余主键类型抛 <see cref="NotSupportedException"/>
    /// （与 SQLite <c>json_each</c> / MySQL <c>JSON_TABLE</c> 的键形态白名单同源）。</para></summary>
    /// <typeparam name="T">实体类型（需单列主键与 <c>[ConcurrencyCheck]</c> 版本列）。</typeparam>
    /// <typeparam name="TKey">主键类型。</typeparam>
    /// <param name="keys">主键集合。</param>
    /// <param name="expectedVersions">与 <paramref name="keys"/> 等长的期望版本集合（调用方实体的
    /// 当前内存版本）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>冲突条目列表，按输入顺序；无冲突时为空列表。</returns>
    public async ValueTask<IReadOnlyList<BulkUpdateConflict<TKey>>> DiagnoseBulkUpdateConflictsAsync<T, TKey>(
        IReadOnlyList<TKey> keys, IReadOnlyList<long> expectedVersions, CancellationToken ct = default)
        where T : class, new()
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(expectedVersions);
        if (keys.Count != expectedVersions.Count)
        {
            throw new ArgumentException(
                "keys and expectedVersions must have the same length.", nameof(expectedVersions));
        }
        if (keys.Count == 0)
            return Array.Empty<BulkUpdateConflict<TKey>>();
        if (!IsSupportedJsonEachKeyType<TKey>())
        {
            throw new NotSupportedException(
                $"DiagnoseBulkUpdateConflictsAsync supports integer and string primary keys; "
                + $"'{typeof(TKey).Name}' is not supported.");
        }

        EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
        if (info.PkColumn is not { } pkCol)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no single primary key for DiagnoseBulkUpdateConflictsAsync.");
        }
        if (info.ConcurrencyColumn is not { } versionCol)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no [ConcurrencyCheck] version column; "
                + "version conflict diagnosis requires an optimistic-lock entity.");
        }
        KeyCollectionGuard.ThrowIfContainsNull(keys);

        using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
        DbTransaction? activeTransaction = GetActiveTransaction();
        // K2（2026-12-15）：字符串/转换器键的数据库相等规则可能与 .NET 默认比较不同（如
        // SQLite NOCASE 主键）——按输入序号查库（DB 按目标列规则判定相等），按序号映射结果；
        // 整数直接路径保持原实现。
        if (typeof(TKey) == typeof(string) || info.Crud.Bindings.ConvertDeleteKey is not null)
        {
            long?[] versionsByPosition = await ReadCurrentVersionsByOrdinalAsync<T, TKey>(
                info, pkCol, versionCol, keys, activeTransaction, ct).ConfigureAwait(false);
            return BuildOrdinalConflicts(keys, expectedVersions, versionsByPosition);
        }

        Dictionary<TKey, long> current = await ReadCurrentVersionsAsync<T, TKey>(
            info, pkCol, versionCol, keys, activeTransaction, ct).ConfigureAwait(false);
        return BuildConflicts(keys, expectedVersions, current);
    }

    private static List<BulkUpdateConflict<TKey>> BuildOrdinalConflicts<TKey>(
        IReadOnlyList<TKey> keys, IReadOnlyList<long> expectedVersions, long?[] versionsByPosition)
        where TKey : notnull
    {
        var conflicts = new List<BulkUpdateConflict<TKey>>();
        for (int i = 0; i < keys.Count; i++)
        {
            if (versionsByPosition[i] is not { } version)
                conflicts.Add(new BulkUpdateConflict<TKey>(keys[i], BulkUpdateConflictKind.Missing, null));
            else if (version != expectedVersions[i])
                conflicts.Add(new BulkUpdateConflict<TKey>(keys[i], BulkUpdateConflictKind.VersionMismatch, version));
        }
        return conflicts;
    }

    private static List<BulkUpdateConflict<TKey>> BuildConflicts<TKey>(
        IReadOnlyList<TKey> keys, IReadOnlyList<long> expectedVersions, Dictionary<TKey, long> current)
        where TKey : notnull
    {
        var conflicts = new List<BulkUpdateConflict<TKey>>();
        for (int i = 0; i < keys.Count; i++)
        {
            TKey key = keys[i];
            if (!current.TryGetValue(key, out long version))
                conflicts.Add(new BulkUpdateConflict<TKey>(key, BulkUpdateConflictKind.Missing, null));
            else if (version != expectedVersions[i])
                conflicts.Add(new BulkUpdateConflict<TKey>(key, BulkUpdateConflictKind.VersionMismatch, version));
        }
        return conflicts;
    }

    /// <summary>K2：按输入序号查询版本——每条输入键一条 UNION ALL 分支，由数据库按主键列
    /// 自身的相等/排序规则匹配（不假定数据库排序规则等价于 .NET 忽略大小写），结果按 pos 映射回
    /// 原输入位置；缺失位置保留 null。</summary>
    private async ValueTask<long?[]> ReadCurrentVersionsByOrdinalAsync<T, TKey>(
        EntityRuntimeInfo info, string pkCol, string versionCol, IReadOnlyList<TKey> keys,
        DbTransaction? activeTransaction, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        string quotedTable = SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName);
        string quotedPk = TProvider.QuoteIdentifier(pkCol);
        string quotedVersion = TProvider.QuoteIdentifier(versionCol);
        string filter = GetDefaultFilterFragment<T>(info.Features);
        int tenantParamCount = HasTenantFilter(info.Features) ? 1 : 0;
        // UNION ALL 分支数受 SQLite 复合查询上限约束（默认 500），诊断失败路径取 200 安全值。
        int batchSize = Math.Min(BatchPlan.RowsPerStatement(
            TProvider.Dialect, tenantParamCount, parametersPerRow: 1, rowCap: SqlLimits.MaxRowsPerBatch), 200);
        Func<object, object?>? convertKey = info.Crud.Bindings.ConvertDeleteKey;

        var versions = new long?[keys.Count];
        for (int start = 0; start < keys.Count; start += batchSize)
        {
            int batchLen = Math.Min(batchSize, keys.Count - start);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = BuildOrdinalDiagnosisSql(quotedTable, quotedPk, quotedVersion, batchLen, filter);
            cmd.CommandTimeout = _commandTimeoutSeconds;
            for (int i = 0; i < batchLen; i++)
            {
                TKey key = keys[start + i];
                cmd.Parameters.Add(TProvider.CreateParameter(
                    TProvider.GetParameterPlaceholder(i), convertKey?.Invoke(key) ?? key));
            }
            BindDefaultFilterParameters(cmd, info.Features);

            // F05（2026-12-25）：物化与收尾迁入统一内核（物化异常 OnFailed/观测收尾/判死）。
            _ = await ExecuteReaderMaterializeWithPoisonAsync<
                OrdinalVersionMaterializer, OrdinalVersionState, int>(
                cmd, CommandKind.Select,
                new OrdinalVersionState(versions, start, batchLen), ct).ConfigureAwait(false);
            lease.MarkHealthy();
        }
        return versions;
    }

    /// <summary>K2：有序号映射的诊断 SQL——按输入位置逐条等值比较，`t.pk = @pN` 由数据库按
    /// 目标列的类型与排序规则判定相等；同一参数（租户）在分支间重复引用，绑定一次。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "标识符是引用后的缓存，Filter 是内部生成模板；键值一律经 @pN 参数绑定。")]
    private static string BuildOrdinalDiagnosisSql(
        string quotedTable, string quotedPk, string quotedVersion, int batchLen, string filter)
    {
        var sb = new ValueStringBuilder(stackalloc char[512]);
        try
        {
            for (int i = 0; i < batchLen; i++)
            {
                if (i > 0) sb.Append(" UNION ALL ");
                sb.Append("SELECT ");
                sb.Append(i);
                sb.Append(" AS pos, ");
                sb.Append(quotedVersion);
                sb.Append(" FROM ");
                sb.Append(quotedTable);
                sb.Append(" WHERE ");
                sb.Append(quotedPk);
                sb.Append(" = ");
                sb.Append(TProvider.GetParameterPlaceholder(i));
                sb.Append(filter);
            }
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    /// <summary>诊断查询内核：分批 <c>SELECT pk, version FROM t WHERE pk IN (...) + 默认过滤</c>。
    /// 只读、幂等，可被弹性重试重放（命令每批重建，参数每批新建——与 R-UNNESTB 的
    /// 参数对象纪律同源，诊断路径无复用必要性）。</summary>
    private async ValueTask<Dictionary<TKey, long>> ReadCurrentVersionsAsync<T, TKey>(
        EntityRuntimeInfo info, string pkCol, string versionCol, IReadOnlyList<TKey> keys,
        DbTransaction? activeTransaction, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        string quotedTable = SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName);
        string quotedPk = TProvider.QuoteIdentifier(pkCol);
        string quotedVersion = TProvider.QuoteIdentifier(versionCol);
        string filter = GetDefaultFilterFragment<T>(info.Features);
        int tenantParamCount = HasTenantFilter(info.Features) ? 1 : 0;
        int batchSize = BatchPlan.RowsPerStatement(
            TProvider.Dialect, tenantParamCount, parametersPerRow: 1, rowCap: SqlLimits.MaxRowsPerBatch);
        Func<object, object?>? convertKey = info.Crud.Bindings.ConvertDeleteKey;

        var current = new Dictionary<TKey, long>(keys.Count);
        for (int start = 0; start < keys.Count; start += batchSize)
        {
            int batchLen = Math.Min(batchSize, keys.Count - start);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = BuildDiagnosisSql(quotedTable, quotedPk, quotedVersion, batchLen, filter);
            cmd.CommandTimeout = _commandTimeoutSeconds;
            for (int i = 0; i < batchLen; i++)
            {
                TKey key = keys[start + i];
                cmd.Parameters.Add(TProvider.CreateParameter(
                    TProvider.GetParameterPlaceholder(i), convertKey?.Invoke(key) ?? key));
            }
            BindDefaultFilterParameters(cmd, info.Features);

            // F05（2026-12-25）：物化与收尾迁入统一内核（物化异常 OnFailed/观测收尾/判死）。
            _ = await ExecuteReaderMaterializeWithPoisonAsync<
                KeyedVersionMaterializer<TKey>, Dictionary<TKey, long>, int>(
                cmd, CommandKind.Select, current, ct).ConfigureAwait(false);
            lease.MarkHealthy();
        }
        return current;
    }

    /// <summary>诊断查询文本（占位符按批长度展开；标识符为引用缓存、过滤为内部模板）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "标识符是引用后的 (Type, 方言) 缓存，Filter 是内部生成模板；键值一律经 @pN 参数绑定。")]
    private static string BuildDiagnosisSql(
        string quotedTable, string quotedPk, string quotedVersion, int batchLen, string filter)
    {
        var sb = new ValueStringBuilder(stackalloc char[256]);
        try
        {
            sb.Append("SELECT ");
            sb.Append(quotedPk);
            sb.Append(", ");
            sb.Append(quotedVersion);
            sb.Append(" FROM ");
            sb.Append(quotedTable);
            sb.Append(" WHERE ");
            sb.Append(quotedPk);
            sb.Append(" IN (");
            for (int i = 0; i < batchLen; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(TProvider.GetParameterPlaceholder(i));
            }
            sb.Append(')');
            sb.Append(filter);
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    /// <summary>诊断结果的主键读取——受控类型分支（无 <c>Convert.ChangeType</c> 反射路径，
    /// I6 AOT 约束）：驱动的数值列可能统一返回 long/int，按 <typeparamref name="TKey"/> 收窄；
    /// 字符串列原样返回。入口已做键类型白名单，未知类型不可达。</summary>
    private static TKey ReadDiagnosisKey<TKey>(object raw) where TKey : notnull
    {
        if (raw is TKey typed)
            return typed;
        if (typeof(TKey) == typeof(long))
            return (TKey)(object)Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(int))
            return (TKey)(object)Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(short))
            return (TKey)(object)Convert.ToInt16(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(byte))
            return (TKey)(object)Convert.ToByte(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(sbyte))
            return (TKey)(object)Convert.ToSByte(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(ushort))
            return (TKey)(object)Convert.ToUInt16(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(uint))
            return (TKey)(object)Convert.ToUInt32(raw, CultureInfo.InvariantCulture);
        if (typeof(TKey) == typeof(string))
            return (TKey)(object)Convert.ToString(raw, CultureInfo.InvariantCulture)!;
        throw new NotSupportedException(
            $"Primary key type '{typeof(TKey).Name}' is not supported by bulk update diagnosis.");
    }

    /// <summary>F05：序号映射版诊断物化状态（目标版本数组 + 批内起始下标 + 批长）。</summary>
    private readonly record struct OrdinalVersionState(long?[] Versions, int Start, int BatchLen);

    /// <summary>F05：序号映射版诊断物化策略——按 pos 把库内版本写回输入位置，返回读取行数。</summary>
    private readonly struct OrdinalVersionMaterializer :
        IReaderMaterializer<OrdinalVersionState, int>
    {
        public static async ValueTask<int> MaterializeAsync(
            DbDataReader reader, OrdinalVersionState state, CancellationToken ct)
        {
            int read = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                int pos = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                long version = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                if ((uint)pos < (uint)state.BatchLen)
                    state.Versions[state.Start + pos] = version;
                read++;
            }
            return read;
        }

        public static int RowCount(int result) => result;
    }

    /// <summary>F05：按键诊断物化策略——读 key/version 写入字典，返回读取行数。</summary>
    private readonly struct KeyedVersionMaterializer<TKey> :
        IReaderMaterializer<Dictionary<TKey, long>, int>
        where TKey : notnull
    {
        public static async ValueTask<int> MaterializeAsync(
            DbDataReader reader, Dictionary<TKey, long> state, CancellationToken ct)
        {
            int read = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                TKey key = ReadDiagnosisKey<TKey>(reader.GetValue(0));
                long version = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                state[key] = version;
                read++;
            }
            return read;
        }

        public static int RowCount(int result) => result;
    }
}
