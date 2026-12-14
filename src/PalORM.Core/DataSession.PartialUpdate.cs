using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

namespace PalORM;

public sealed partial class DataSession<TProvider>
{
    /// <summary>按列子集更新实体——只把指定属性写入 SET，未选中的列保持数据库当前值。
    /// <para><b>为什么需要</b>：默认 <see cref="UpdateAsync{T}"/> 固定 SET 全部可更新列；
    /// 宽表（几十列、含大文本/二进制）只改一两列时，整行 SET 会放大网络负载与服务端写放大。
    /// 本 API 复用生成器的 <c>BindUpdate</c> 完成值转换（转换器/OwnedJson/枚举存储形态均同源），
    /// 再裁掉未选中的 SET 参数并重编号——SQL 只引用被改列，未选参数不会发送。</para>
    /// <para><b>语义</b>：主键与并发令牌（<c>[ConcurrencyCheck]</c>）恒进 WHERE；版本列照常
    /// <c>version = version + 1</c>，受影响 0/非 1 行抛 <see cref="ConcurrencyConflictException"/>，
    /// 成功后回填内存 version；租户会话自动追加 <c>tenant_id = @__tenant0</c>；活动事务照常绑定。
    /// 选择主键、并发令牌、租户列、计算列或非映射属性会在访问数据库前明确失败。</para>
    /// <para><b>性能</b>：新生成器为选中列 + 主键/版本逐列建参，客户端参数分配随子集下降
    /// （10 列 SQLite 每操作 A/B：4104 → 3216 B/op，约 −22%）；B06 前的生成器程序集回退“整行建参后
    /// 裁剪”的兼容路径。SQL 文本与服务端 SET 列数同样只含选中列。</para></summary>
    /// <typeparam name="T">实体类型。</typeparam>
    /// <param name="entity">携带新值与主键/版本值的实体。</param>
    /// <param name="columns">要更新的属性表达式（集合表达式，如 <c>[x =&gt; x.Name, x =&gt; x.Score]</c>），
    /// 至少一个；重复项自动去重。</param>
    /// <param name="ct">取消令牌（可选）。</param>
    /// <returns>受影响行数（带并发令牌时恒为 1，0/非 1 抛并发冲突）。</returns>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public ValueTask<int> UpdateColumnsAsync<T>(
        T entity, ReadOnlySpan<Expression<Func<T, object?>>> columns, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (columns.IsEmpty)
            throw new ArgumentException("At least one updatable column must be specified.", nameof(columns));
        EntityRuntimeInfo info = GetEntityInfo<T>();
        CrudPlan plan = GetCrudPlan<T>(info);
        EnsureUpdatablePlan<T>(plan);
        // OPT-11（2026-12-03）：≤64 列实体在同步入口消费 Span 生成 ulong 位掩码，
        // 零 ToArray()、零 SortedSet<int>、零 string.Join 分配。
        if (plan.Columns.Update.Count <= 64)
        {
            ulong mask = ResolveUpdateColumnMask<T>(plan, columns);
            return UpdateColumnsMaskEntryAsync(entity, info, plan, mask, ct);
        }
        return UpdateColumnsEntryAsync(entity, info, plan, ResolveUpdateColumnSelection<T>(plan, columns), ct);
    }

    /// <summary>OPT-11（2026-12-03）：按属性名或列名子集更新实体——跳过调用点表达式树构造，
    /// ≤64 列实体全程零额外堆分配。</summary>
    /// <typeparam name="T">实体类型。</typeparam>
    /// <param name="entity">携带新值与主键/版本值的实体。</param>
    /// <param name="columnOrPropertyNames">要更新的 C# 属性名或数据库列名（至少一个；重复项自动去重）。</param>
    /// <param name="ct">取消令牌（可选）。</param>
    /// <returns>受影响行数。</returns>
    public ValueTask<int> UpdateColumnsAsync<T>(
        T entity, ReadOnlySpan<string> columnOrPropertyNames, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (columnOrPropertyNames.IsEmpty)
            throw new ArgumentException("At least one updatable column must be specified.", nameof(columnOrPropertyNames));
        EntityRuntimeInfo info = GetEntityInfo<T>();
        CrudPlan plan = GetCrudPlan<T>(info);
        EnsureUpdatablePlan<T>(plan);
        if (plan.Columns.Update.Count <= 64)
        {
            ulong mask = ResolveUpdateColumnMaskByName<T>(plan, columnOrPropertyNames);
            return UpdateColumnsMaskEntryAsync(entity, info, plan, mask, ct);
        }
        return UpdateColumnsEntryAsync(entity, info, plan, ResolveUpdateColumnSelectionByName<T>(plan, columnOrPropertyNames), ct);
    }

    /// <summary>单列快捷重载——等价于 <see cref="UpdateColumnsAsync{T}(T, ReadOnlySpan{Expression{Func{T, object?}}}, CancellationToken)"/>
    /// 传入单元素集合。</summary>
    /// <typeparam name="T">实体类型。</typeparam>
    /// <param name="entity">携带新值与主键/版本值的实体。</param>
    /// <param name="column">要更新的属性表达式。</param>
    /// <param name="ct">取消令牌（可选）。</param>
    /// <returns>受影响行数。</returns>
    public ValueTask<int> UpdateColumnsAsync<T>(
        T entity, Expression<Func<T, object?>> column, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(column);
        return UpdateColumnsAsync(entity, [column], ct);
    }

    private static void EnsureUpdatablePlan<T>(CrudPlan plan)
        where T : class, new()
    {
        if (plan.Bindings.BindUpdate is null)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no generated update binder; recompile the model assembly against the current PalORM version.");
        if (plan.Columns.Update.Count == 0)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no updatable columns.");
    }

    private static int FindUpdateColumnIndex<T>(CrudPlan plan, string columnName, string paramName)
        where T : class, new()
    {
        for (int i = 0; i < plan.Columns.Update.Count; i++)
        {
            if (string.Equals(plan.Columns.Update[i], columnName, StringComparison.Ordinal))
                return i;
        }
        throw new ArgumentException(
            $"Column '{columnName}' of '{typeof(T).Name}' is not updatable (primary key, concurrency token, tenant, computed or non-mapped columns cannot be selected).",
            paramName);
    }

    private static int ResolveNameToUpdateColumnIndex<T>(CrudPlan plan, string name, string paramName)
        where T : class, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
        // 先按列名直匹配，再按 C# 属性名映射（支持传 nameof(Entity.Prop) 或 DB 列名）
        for (int i = 0; i < plan.Columns.Update.Count; i++)
        {
            if (string.Equals(plan.Columns.Update[i], name, StringComparison.Ordinal))
                return i;
        }
        string mapped = MemberResolver.GetColumnName<T>(name);
        return FindUpdateColumnIndex<T>(plan, mapped, paramName);
    }

    private static ulong ResolveUpdateColumnMask<T>(
        CrudPlan plan, ReadOnlySpan<Expression<Func<T, object?>>> columns)
        where T : class, new()
    {
        ulong mask = 0;
        for (int i = 0; i < columns.Length; i++)
        {
            Expression<Func<T, object?>> column = columns[i];
            ArgumentNullException.ThrowIfNull(column, nameof(columns));
            int index = FindUpdateColumnIndex<T>(plan, MemberResolver.GetColumnName(column), nameof(columns));
            mask |= 1UL << index;
        }
        return mask;
    }

    private static ulong ResolveUpdateColumnMaskByName<T>(
        CrudPlan plan, ReadOnlySpan<string> names)
        where T : class, new()
    {
        ulong mask = 0;
        for (int i = 0; i < names.Length; i++)
        {
            int index = ResolveNameToUpdateColumnIndex<T>(plan, names[i], nameof(names));
            mask |= 1UL << index;
        }
        return mask;
    }

    private async ValueTask<int> UpdateColumnsMaskEntryAsync<T>(
        T entity, EntityRuntimeInfo info, CrudPlan plan, ulong mask, CancellationToken ct)
        where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        bool tenantFiltered = HasTenantFilter(info.Features);
        bool softDeleteGuarded = HasSoftDeleteUpdateGuard(info.Features);
        DbTransaction? transaction = GetActiveTransaction();
        string sql = GetPartialUpdateSqlByMask<T>(info, plan, mask, tenantFiltered, softDeleteGuarded);

        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        if (plan.Bindings.BindUpdateColumn is { } bindColumn && plan.Bindings.BindUpdateWhere is { } bindWhere)
        {
            int parameterIndex = 0;
            ulong remaining = mask;
            while (remaining != 0)
            {
                int oldIndex = System.Numerics.BitOperations.TrailingZeroCount(remaining);
                remaining &= remaining - 1;
                DbParameter parameter = TProvider.CreateParameter(
                    ParameterNameCache.GetName(parameterIndex), DBNull.Value);
                bindColumn(entity, parameter, oldIndex);
                cmd.Parameters.Add(parameter);
                parameterIndex++;
            }
            bindWhere(entity, cmd, parameterIndex);
        }
        else
        {
            plan.Bindings.BindUpdate(cmd, entity);
            // PARAM-REUSE-OK[fresh] 本命令每次操作新建，参数集合仅本次绑定后裁剪一次，不跨执行复用
            for (int index = plan.Columns.Update.Count - 1; index >= 0; index--)
            {
                if ((mask & (1UL << index)) == 0)
                    cmd.Parameters.RemoveAt(index);
            }
            for (int index = 0; index < cmd.Parameters.Count; index++)
                cmd.Parameters[index].ParameterName = ParameterNameCache.GetName(index);
        }
        if (tenantFiltered)
            BindDefaultFilterParameters(cmd, info.Features);

        int affectedRows = await ExecuteWriteRowsAsync(cmd, transaction, CommandKind.Update, ct).ConfigureAwait(false);
        return ApplyUpdateOutcome(plan, entity, affectedRows, deferredVersionIncrements: null);
    }

    private static string GetPartialUpdateSqlByMask<T>(
        EntityRuntimeInfo info, CrudPlan plan, ulong mask,
        bool tenantFiltered, bool softDeleteGuarded)
        where T : class, new()
    {
        (Type, SqlDialect, ulong, bool, bool) cacheKey =
            (typeof(T), TProvider.Dialect, mask, tenantFiltered, softDeleteGuarded);
        if (DataSessionCache.PartialUpdateMaskSqlCache.TryGetValue(cacheKey, out string? cached))
            return cached;

        var selected = new SortedSet<int>();
        ulong remaining = mask;
        while (remaining != 0)
        {
            int bit = System.Numerics.BitOperations.TrailingZeroCount(remaining);
            remaining &= remaining - 1;
            selected.Add(bit);
        }
        string built = TryBuildStructuredPartialUpdate(
                typeof(T), info, plan, selected, tenantFiltered, softDeleteGuarded, out string structured)
            ? structured
            : BuildLegacyPartialUpdateSql<T>(info, plan, selected, tenantFiltered, softDeleteGuarded);
        DataSessionCache.TryAddPartialUpdateMaskSql(cacheKey, built);
        return built;
    }

    private async ValueTask<int> UpdateColumnsEntryAsync<T>(
        T entity, EntityRuntimeInfo info, CrudPlan plan, SortedSet<int> selected, CancellationToken ct)
        where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        bool tenantFiltered = HasTenantFilter(info.Features);
        bool softDeleteGuarded = HasSoftDeleteUpdateGuard(info.Features);
        DbTransaction? transaction = GetActiveTransaction();
        string sql = GetPartialUpdateSql<T>(info, plan, selected, tenantFiltered, softDeleteGuarded);

        await using DbCommand cmd = CreateCommand(transaction);
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        if (plan.Bindings.BindUpdateColumn is { } bindColumn && plan.Bindings.BindUpdateWhere is { } bindWhere)
        {
            int parameterIndex = 0;
            foreach (int oldIndex in selected)
            {
                DbParameter parameter = TProvider.CreateParameter(
                    ParameterNameCache.GetName(parameterIndex), DBNull.Value);
                bindColumn(entity, parameter, oldIndex);
                cmd.Parameters.Add(parameter);
                parameterIndex++;
            }
            bindWhere(entity, cmd, parameterIndex);
        }
        else
        {
            plan.Bindings.BindUpdate(cmd, entity);
            // PARAM-REUSE-OK[fresh] 本命令每次操作新建，参数集合仅本次绑定后裁剪一次，不跨执行复用
            for (int index = plan.Columns.Update.Count - 1; index >= 0; index--)
            {
                if (!selected.Contains(index))
                    cmd.Parameters.RemoveAt(index);
            }
            for (int index = 0; index < cmd.Parameters.Count; index++)
                cmd.Parameters[index].ParameterName = ParameterNameCache.GetName(index);
        }
        if (tenantFiltered)
            BindDefaultFilterParameters(cmd, info.Features);

        int affectedRows = await ExecuteWriteRowsAsync(cmd, transaction, CommandKind.Update, ct).ConfigureAwait(false);
        return ApplyUpdateOutcome(plan, entity, affectedRows, deferredVersionIncrements: null);
    }

    /// <summary>WHERE 参数重编号的正则（GeneratedRegex，AOT 安全）。</summary>
    [GeneratedRegex(@"@p(\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PartialUpdateParameterRegex();

    /// <summary>解析列选择：属性表达式 → 列名 → <see cref="CrudColumns.Update"/> 索引；
    /// 去重后按原列序返回（参数顺序 = SET 子句顺序）。</summary>
    private static SortedSet<int> ResolveUpdateColumnSelection<T>(
        CrudPlan plan, ReadOnlySpan<Expression<Func<T, object?>>> columns)
        where T : class, new()
    {
        var selected = new SortedSet<int>();
        for (int i = 0; i < columns.Length; i++)
        {
            Expression<Func<T, object?>> column = columns[i];
            ArgumentNullException.ThrowIfNull(column, nameof(columns));
            selected.Add(FindUpdateColumnIndex<T>(plan, MemberResolver.GetColumnName(column), nameof(columns)));
        }
        return selected;
    }

    private static SortedSet<int> ResolveUpdateColumnSelectionByName<T>(
        CrudPlan plan, ReadOnlySpan<string> names)
        where T : class, new()
    {
        var selected = new SortedSet<int>();
        for (int i = 0; i < names.Length; i++)
            selected.Add(ResolveNameToUpdateColumnIndex<T>(plan, names[i], nameof(names)));
        return selected;
    }

    /// <summary>构建列子集 UPDATE 全句——按 (T, 方言, 选中列集, 租户位, 软删护栏位) 缓存。
    /// <para><b>结构化优先（2026-11-23，D2）</b>：主键与并发令牌列取自注册表元数据
    /// （<see cref="EntityRuntimeInfo.PkColumn"/> / <see cref="EntityRuntimeInfo.ConcurrencyColumn"/>），
    /// WHERE 参数序与生成物的 <c>BindUpdateWhere</c> 绑定序一致（先主键、后并发令牌，
    /// 见 <c>CommandFactoryEmitter.GenerateBindUpdateWhereBody</c>）。不再从全列 UPDATE 文本里
    /// 反解 WHERE 与版本列：那依赖生成器文本形态，形态一变即抛，且与 ITM-642 在批量侧已废弃的
    /// 反模式同型。</para>
    /// <para><b>M15</b>：软删护栏位与租户位同进缓存键——<see cref="DbOptions.IgnoreSoftDeleteOnUpdate"/>
    /// 或 <c>IgnoreFilters()</c> 的取值变化不会复用另一形状的 SQL。</para>
    /// <para><b>回退面</b>：无单一主键（复合主键）或「有版本绑定但无列名」时退回文本反解
    /// <see cref="BuildLegacyPartialUpdateSql{T}"/>，覆盖边缘实体形态与B06 前的生成器程序集。</para></summary>
    private static string GetPartialUpdateSql<T>(
        EntityRuntimeInfo info, CrudPlan plan, SortedSet<int> selected,
        bool tenantFiltered, bool softDeleteGuarded)
        where T : class, new()
    {
        string columnKey = string.Join(",", selected);
        (Type, SqlDialect, string, bool, bool) cacheKey =
            (typeof(T), TProvider.Dialect, columnKey, tenantFiltered, softDeleteGuarded);
        if (DataSessionCache.PartialUpdateSqlCache.TryGetValue(cacheKey, out string? cached))
            return cached;

        string built = TryBuildStructuredPartialUpdate(
                typeof(T), info, plan, selected, tenantFiltered, softDeleteGuarded, out string structured)
            ? structured
            : BuildLegacyPartialUpdateSql<T>(info, plan, selected, tenantFiltered, softDeleteGuarded);
        DataSessionCache.TryAddPartialUpdateSql(cacheKey, built);
        return built;
    }

    /// <summary>结构化构造：SET 列按选中序重编号，WHERE = 主键（+ 并发令牌）谓词，参数编号从
    /// 「选中 SET 列数」起连续——与 <c>UpdateColumnsEntryAsync</c> 的 <c>bindWhere(entity, cmd, parameterIndex)</c>
    /// 逐位对应。租户/软删护栏都是无参字面量谓词，追加在 WHERE 末尾。</summary>
    private static bool TryBuildStructuredPartialUpdate(
        Type entityType, EntityRuntimeInfo info, CrudPlan plan, SortedSet<int> selected,
        bool tenantFiltered, bool softDeleteGuarded, out string sql)
    {
        sql = "";
        if (info.PkColumn is not { Length: > 0 } pkColumn)
            return false;
        bool hasVersion = plan.IncrementVersion is not null;
        if (hasVersion && info.ConcurrencyColumn is not { Length: > 0 })
            return false;

        int newIndex = 0;
        var setItems = new string[selected.Count];
        foreach (int oldIndex in selected)
        {
            setItems[newIndex] =
                $"{TProvider.QuoteIdentifier(plan.Columns.Update[oldIndex])} = {ParameterNameCache.GetName(newIndex)}";
            newIndex++;
        }

        string where = $" WHERE {TProvider.QuoteIdentifier(pkColumn)} = {ParameterNameCache.GetName(selected.Count)}";
        string versionSet = "";
        if (hasVersion)
        {
            string quotedVersion = TProvider.QuoteIdentifier(info.ConcurrencyColumn!);
            where += $" AND {quotedVersion} = {ParameterNameCache.GetName(selected.Count + 1)}";
            versionSet = $", {quotedVersion} = {quotedVersion} + 1";
        }
        string tenantSuffix = tenantFiltered
            ? $" AND {TProvider.QuoteIdentifier(PalORM_Runtime.TenantColumnOrDefault(entityType))} = {_tenantParameterName}"
            : "";
        string softDeleteSuffix = softDeleteGuarded
            ? $" AND {TProvider.QuoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(entityType))} IS NULL"
            : "";
        sql = $"UPDATE {TProvider.QuoteIdentifier(info.TableName)} SET {string.Join(", ", setItems)}"
            + $"{versionSet}{where}{tenantSuffix}{softDeleteSuffix}";
        return true;
    }

    /// <summary>旧路径：从生成的全列 UPDATE 文本反解 WHERE 与版本列（复合主键与B06 前的生成器程序集回退）。
    /// <para><b>格式依赖</b>：生成器的 UPDATE 恒为 <c>UPDATE … SET … WHERE …</c>，并发令牌
    /// 谓词是 WHERE 的最后一个 <c>AND</c> 分支。列子集不同只改 SET 段，WHERE 文本结构稳定。</para></summary>
    private static string BuildLegacyPartialUpdateSql<T>(
        EntityRuntimeInfo info, CrudPlan plan, SortedSet<int> selected,
        bool tenantFiltered, bool softDeleteGuarded)
        where T : class, new()
    {
        CommandSqlSet sqls = GetCommandSqls<T>();
        string fullSql = sqls.Update;
        if (fullSql.Length == 0)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no updatable columns.");
        int whereIndex = fullSql.LastIndexOf(" WHERE ", StringComparison.Ordinal);
        if (whereIndex < 0)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' generated UPDATE SQL has no WHERE clause.");
        string whereClause = fullSql[whereIndex..];

        string versionSet = "";
        if (plan.IncrementVersion is not null)
        {
            // 并发令牌谓词 = WHERE 的最后一个 AND 分支（生成器保证）；左端即版本列引用。
            int andIndex = whereClause.LastIndexOf(" AND ", StringComparison.Ordinal);
            int equalsIndex = whereClause.LastIndexOf(" = @p", StringComparison.Ordinal);
            if (andIndex < 0 || equalsIndex <= andIndex)
                throw new InvalidOperationException(
                    $"Type '{typeof(T).Name}' generated UPDATE SQL is missing the concurrency predicate.");
            string versionColumn = whereClause[(andIndex + " AND ".Length)..equalsIndex].Trim();
            versionSet = $", {versionColumn} = {versionColumn} + 1";
        }

        int setColumnCount = plan.Columns.Update.Count;
        var setItems = new string[selected.Count];
        int newIndex = 0;
        foreach (int oldIndex in selected)
        {
            setItems[newIndex] = $"{TProvider.QuoteIdentifier(plan.Columns.Update[oldIndex])} = {ParameterNameCache.GetName(newIndex)}";
            newIndex++;
        }

        // WHERE 只引用主键/并发参数（旧编号 >= SET 列数）；保留参数中的新编号 =
        // 选中 SET 数 + (旧编号 - SET 列数)。
        string rewrittenWhere = PartialUpdateParameterRegex().Replace(
            whereClause,
            match =>
            {
                int oldIndex = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                return oldIndex >= setColumnCount
                    ? ParameterNameCache.GetName(selected.Count + (oldIndex - setColumnCount))
                    : match.Value;
            });
        string tenantSuffix = tenantFiltered
            ? $" AND {TProvider.QuoteIdentifier(PalORM_Runtime.TenantColumnOrDefault(typeof(T)))} = {_tenantParameterName}"
            : "";
        string softDeleteSuffix = softDeleteGuarded
            ? $" AND {TProvider.QuoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(typeof(T)))} IS NULL"
            : "";
        return $"UPDATE {TProvider.QuoteIdentifier(info.TableName)} SET {string.Join(", ", setItems)}" +
            $"{versionSet}{rewrittenWhere}{tenantSuffix}{softDeleteSuffix}";
    }
}
