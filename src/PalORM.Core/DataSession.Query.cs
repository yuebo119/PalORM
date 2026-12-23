using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace PalORM;

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    /// <summary>见 DataSession 主文档。（R4 预热包装同 GetAsync。）</summary>
    public ValueTask<long> CountAsync<T>(FormattableString? where = null, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return CountEntryAsync<T>(where, ct);
    }

    private async ValueTask<long> CountEntryAsync<T>(FormattableString? where, CancellationToken ct) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
        // 刀1（2026-10-13 二轮）：表名/features 走合并视图静态缓存（原 TableNames + EntityFeatures
        // + FilterForms 三次查找）；刀2：事务单次取用贯穿复用分支与 lease 路径。
        EntityRuntimeInfo info = GetEntityInfo<T>();
        DbTransaction? activeTransaction = GetActiveTransaction();
        FormattableCommandSql formattedWhereCommand = where is not null ? FormatSqlWithParameters(where) : default;
        // G4（2026-10-13 五轮微项包）：基底与组合句走闭式泛型静态槽（F6b 同型，原
        // CountBaseSqlCache/CountComposedSqlCache 元组键字典）；wherePrefix 保持惰性
        //（既有修正语义：无 where 的 Empty 形态直出基底，不付 " WHERE (" 拼接）。
        int filterSlot = FilterSlotBits(info.Features);
        string baseSql = SqlSlots<T>.CountBaseOrBuilt(SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName));
        string sql;
        if (where is null)
        {
            sql = filterSlot == 0
                ? baseSql
                : (SqlSlots<T>.CountComposed[filterSlot] ??= BuildCountComposed<T>(info, baseSql)).FilterOnlySql;
        }
        else
        {
            // 用户条件必须整体括号包裹：含 OR 时 AND 优先级会使默认过滤对 OR 分支失效
            string prefix = filterSlot == 0
                ? baseSql + " WHERE ("
                : (SqlSlots<T>.CountComposed[filterSlot] ??= BuildCountComposed<T>(info, baseSql)).WherePrefix;
            string formattedWhereText = formattedWhereCommand.Sql;
            sql = prefix + formattedWhereText + QueryBuilder<T>.CloseParenthesisSuffix(formattedWhereText, TProvider.Dialect);
        }
        // P1-1（2026-10-12 全量重读）：直查族命令复用（A9 同型，主连接 + 非并行读形态）——
        // 满批 COUNT 的 SQL 文本经组合句缓存恒稳定，晋升后每次调用省命令创建/释放与参数
        // 集合重建。租户槽值随 WithTenant 刷新；就地写失败（形状/类型漂移）回退下方新建路径。
        (bool countHandled, long reusedCountValue) = await TryCountViaReusableCommandAsync(sql, formattedWhereCommand, info, activeTransaction, ct)
            .ConfigureAwait(false);
        if (countHandled)
            return reusedCountValue;

        await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
        DbCommand cmd = lease.Command;
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        if (formattedWhereCommand.Source is not null) BindFormattableParameters(cmd, formattedWhereCommand);
        BindDefaultFilterParameters(cmd, info.Features);
        // v5.4 弹性接入：COUNT 为无事务只读路径时经会话弹性策略。
        // A2（2026-10-01 全 API 逐项轮）：直调重载消调用点 async lambda 的闭包与状态机
        // （与 P2-1 ExecuteWriteRowsAsync 同型口径）。
        object? scalar = await ExecuteReadScalarAsync(cmd, ct).ConfigureAwait(false);
        lease.MarkHealthy();
        // ITM-637 同型面：COUNT null 静默 0 掩蔽驱动异常——与 ToPageAsync 同口径显式报错
        if (scalar is null)
            throw new InvalidOperationException(
                "COUNT query returned null scalar — the ADO.NET driver behaved unexpectedly.");
        return scalar is long l ? l : Convert.ToInt64(scalar);
    }

    /// <summary>P1-1：CountAsync 的复用分支（从 CountEntryAsync 抽出，降 S3776）——
    /// 槽命中且就地绑定成功时执行并返回 (true, 计数)；未命中/绑定失败返回 default，
    /// 调用方回退新建命令路径。租户槽（@__tenant0）随命令持久存在，值每次就地刷新。
    /// 刀1：features 经合并视图传入；刀2：事务传入（守卫式重设）。</summary>
    private async ValueTask<(bool Handled, long Count)> TryCountViaReusableCommandAsync(
        string sql, FormattableCommandSql formattedWhere, EntityRuntimeInfo info,
        DbTransaction? activeTransaction, CancellationToken ct)
    {
        int tenantSlots = HasTenantFilter(info.Features) ? 1 : 0;
        DbCommand? reused = TryAcquireReusableDirectCommand(sql, formattedWhere);
        if (reused is null)
            return default;
        EnsureReusableDirectParameters(reused, formattedWhere, info.Features);
        if (!TryBindFormattableValuesInPlace(reused, formattedWhere, tenantSlots))
            return default;
        ApplyReusableCommandState(reused, activeTransaction, sql);
        if (_querySlot is { } countSlot)
            await countSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
        if (tenantSlots > 0)
            reused.Parameters[^1].Value = _tenantId;
        object? scalar = await ExecuteReadScalarAsync(reused, activeTransaction, ct).ConfigureAwait(false);
        // ITM-637 同型面：COUNT null 静默 0 掩蔽驱动异常——与新建路径同口径显式报错
        if (scalar is null)
            throw new InvalidOperationException(
                "COUNT query returned null scalar — the ADO.NET driver behaved unexpectedly.");
        return (true, scalar is long l ? l : Convert.ToInt64(scalar));
    }

    /// <summary>G4（五轮微项包）：Count 组合句的纯构建器（仅槽未命中时调用）——条件文本经
    /// <see cref="GetDefaultFilterForms{T}"/> 单一真源派生（(filter-only 全句, where 前缀片段)，
    /// 原值形态与 T4/PG-5 逐位一致），不另立第二真源。</summary>
    private ComposedSql BuildCountComposed<T>(
        EntityRuntimeInfo info, string baseSql)
        where T : class, new()
    {
        string filter = GetDefaultFilterForms<T>(info.Features).Condition;
        return new ComposedSql(
            baseSql + " WHERE " + filter,
            baseSql + " WHERE " + filter + " AND (");
    }

    /// <summary>存在性判断：满足过滤条件的行是否存在。
    /// <para><b>与 CountAsync 的分工</b>：过滤语义完全同源，但 SQL 为 <c>SELECT 1 … LIMIT 1</c>，
    /// 引擎命中首行即短路，不做聚合计数与结果集读取。相比 <c>CountAsync(...) &gt; 0</c> 省一次
    /// 聚合，相比 <c>FirstOrDefaultAsync</c> 不物化整行。</para>
    /// <para><b>标量为 null 是合法结果</b>（无匹配行），与 COUNT 的 null 视为驱动异常相反。</para></summary>
    public ValueTask<bool> AnyAsync<T>(FormattableString? where = null, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return AnyEntryAsync<T>(where, ct);
    }

    private async ValueTask<bool> AnyEntryAsync<T>(FormattableString? where, CancellationToken ct) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
        EntityRuntimeInfo info = GetEntityInfo<T>();
        DbTransaction? activeTransaction = GetActiveTransaction();
        FormattableCommandSql formattedWhereCommand = where is not null ? FormatSqlWithParameters(where) : default;
        int filterSlot = FilterSlotBits(info.Features);
        string baseSql = SqlSlots<T>.AnyBaseOrBuilt(SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName));
        string sql;
        if (where is null)
        {
            sql = filterSlot == 0
                ? SqlSlots<T>.AnyBareLimitOrBuilt(baseSql)
                : (SqlSlots<T>.AnyComposed[filterSlot] ??= BuildAnyComposed<T>(info, baseSql)).FilterOnlySql;
        }
        else
        {
            // 用户条件整体括号包裹：含 OR 时 AND 优先级会使默认过滤对 OR 分支失效（与 Count 同源）
            string prefix = filterSlot == 0
                ? baseSql + " WHERE ("
                : (SqlSlots<T>.AnyComposed[filterSlot] ??= BuildAnyComposed<T>(info, baseSql)).WherePrefix;
            string formattedWhereText = formattedWhereCommand.Sql;
            sql = prefix + formattedWhereText + QueryBuilder<T>.CloseParenthesisSuffix(formattedWhereText, TProvider.Dialect) + " LIMIT 1";
        }
        (bool anyHandled, bool reusedAny) = await TryAnyViaReusableCommandAsync(
            sql, formattedWhereCommand, info, activeTransaction, ct).ConfigureAwait(false);
        if (anyHandled)
            return reusedAny;

        await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
            readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
        DbCommand cmd = lease.Command;
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        if (formattedWhereCommand.Source is not null) BindFormattableParameters(cmd, formattedWhereCommand);
        BindDefaultFilterParameters(cmd, info.Features);
        object? scalar = await ExecuteReadScalarAsync(cmd, ct).ConfigureAwait(false);
        lease.MarkHealthy();
        return scalar is not null;
    }

    /// <summary>AnyAsync 的复用分支（与 <see cref="TryCountViaReusableCommandAsync"/> 同构）——
    /// 槽命中且就地绑定成功时执行并返回 (true, 是否存在)；未命中或绑定失败返回 default，
    /// 调用方回退新建命令路径。租户槽值随 WithTenant 刷新。</summary>
    private async ValueTask<(bool Handled, bool Exists)> TryAnyViaReusableCommandAsync(
        string sql, FormattableCommandSql formattedWhere, EntityRuntimeInfo info,
        DbTransaction? activeTransaction, CancellationToken ct)
    {
        int tenantSlots = HasTenantFilter(info.Features) ? 1 : 0;
        DbCommand? reused = TryAcquireReusableDirectCommand(sql, formattedWhere);
        if (reused is null)
            return default;
        EnsureReusableDirectParameters(reused, formattedWhere, info.Features);
        if (!TryBindFormattableValuesInPlace(reused, formattedWhere, tenantSlots))
            return default;
        ApplyReusableCommandState(reused, activeTransaction, sql);
        if (_querySlot is { } anySlot)
            await anySlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
        if (tenantSlots > 0)
            reused.Parameters[^1].Value = _tenantId;
        object? scalar = await ExecuteReadScalarAsync(reused, activeTransaction, ct).ConfigureAwait(false);
        return (true, scalar is not null);
    }

    /// <summary>Any 组合句的纯构建器（仅槽未命中时调用）——过滤文本经
    /// <see cref="GetDefaultFilterForms{T}"/> 单一真源派生。FilterOnly 形态自带 LIMIT 1；
    /// where 形态由 WherePrefix 拼用户条件后再补 LIMIT 1。</summary>
    private ComposedSql BuildAnyComposed<T>(
        EntityRuntimeInfo info, string baseSql)
        where T : class, new()
    {
        string filter = GetDefaultFilterForms<T>(info.Features).Condition;
        return new ComposedSql(
            baseSql + " WHERE " + filter + " LIMIT 1",
            baseSql + " WHERE " + filter + " AND (");
    }

    /// <summary>聚合标量内核（Sum/Max/Min/Avg 共享，v5.4 精炼 L3）。
    /// ITM-613 门禁次序保持：先 EnterOperation 再拼 SQL——门禁外读过滤状态 + 门禁内
    /// 二次求值的窗口内，并发 IgnoreFilters()/WithTenant() 可致 SQL 片段与参数集错配。</summary>
    // G2 证伪回退（2026-10-14，勿重开非 async 租约入口）：理由见 DataSession.Crud 的
    // GetByKeyEntryAsync 上方登记——非 async 入口的 Enter AsyncLocal 写逃逸调用方 EC，
    // 每操作新会话 = 新 AsyncLocal 实例键 → EC map 无界增长 → O(N²)。
    private async ValueTask<object?> ExecuteAggregateScalarAsync<T>(
        string function, FormattableString expression, CancellationToken ct)
        where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
        // 刀1：表名/features 走合并视图；刀2：事务单次取用。
        EntityRuntimeInfo info = GetEntityInfo<T>();
        DbTransaction? activeTransaction = GetActiveTransaction();
        // G4（五轮微项包）：") FROM {table}{whereClause}" 后缀走闭式泛型静态槽（F6b 同型，原
        // AggregateSuffixCache/AggregateFilteredSuffixCache 元组键字典）——只剩 "SELECT {fn}("
        // 前缀与表达式文本每次拼（1 次 concat）。R3（2026-10-12）原纪律保持：过滤判别单次求值。
        int aggregateSlot = FilterSlotBits(info.Features);
        string quotedTable = SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName);
        string suffix = aggregateSlot == 0
            ? SqlSlots<T>.AggregateSuffixOrBuilt(quotedTable)
            : SqlSlots<T>.AggregateFilteredSuffixOrBuilt(
                aggregateSlot, quotedTable,
                GetDefaultFilterForms<T>(info.Features).WhereClause);
        FormattableCommandSql formattedExpression = FormatSqlWithParameters(expression);
        return await ExecuteScalarAsync(
            $"SELECT {function}(" + formattedExpression.Sql + suffix,
            formattedExpression, info, activeTransaction, ct).ConfigureAwait(false);
    }

    /// <summary>SUM 聚合。空表/全过滤时 SUM 返回 NULL——与 Max/Min 一致返回 0（ITM-408）。</summary>
    public ValueTask<decimal> SumAsync<T>(FormattableString expression, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        return SumEntryAsync<T>(expression, ct);
    }

    private async ValueTask<decimal> SumEntryAsync<T>(FormattableString expression, CancellationToken ct) where T : class, new()
    {
        object? r = await ExecuteAggregateScalarAsync<T>("SUM", expression, ct).ConfigureAwait(false);
        return r is null or DBNull ? 0m : Convert.ToDecimal(r, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>MAX 聚合。TValue 限 IConvertible 基元类型（数值/字符串/DateTime）；
    /// Guid/DateOnly/枚举等经 Convert.ChangeType 会抛 InvalidCastException。
    /// TValue 可为可空值类型（如 int?）——底层类型解包见 <see cref="ConvertScalar{T}"/>（ITM-711）。</summary>
    public ValueTask<TValue?> MaxAsync<T, TValue>(FormattableString expression, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        return MaxEntryAsync<T, TValue>(expression, ct);
    }

    private async ValueTask<TValue?> MaxEntryAsync<T, TValue>(FormattableString expression, CancellationToken ct) where T : class, new()
    {
        object? r = await ExecuteAggregateScalarAsync<T>("MAX", expression, ct).ConfigureAwait(false);
        return r is null or DBNull ? default : ConvertScalar<TValue>(r);
    }

    /// <summary>MIN 聚合。TValue 限制同 MaxAsync。</summary>
    public ValueTask<TValue?> MinAsync<T, TValue>(FormattableString expression, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        return MinEntryAsync<T, TValue>(expression, ct);
    }

    private async ValueTask<TValue?> MinEntryAsync<T, TValue>(FormattableString expression, CancellationToken ct) where T : class, new()
    {
        object? r = await ExecuteAggregateScalarAsync<T>("MIN", expression, ct).ConfigureAwait(false);
        return r is null or DBNull ? default : ConvertScalar<TValue>(r);
    }

    /// <summary>AVG 聚合。空表/全过滤时 AVG 返回 NULL——与 Max/Min 一致返回 0（ITM-408）。</summary>
    public ValueTask<double> AvgAsync<T>(FormattableString expression, CancellationToken ct = default) where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        return AvgEntryAsync<T>(expression, ct);
    }

    private async ValueTask<double> AvgEntryAsync<T>(FormattableString expression, CancellationToken ct) where T : class, new()
    {
        object? r = await ExecuteAggregateScalarAsync<T>("AVG", expression, ct).ConfigureAwait(false);
        return r is null or DBNull ? 0d : Convert.ToDouble(r, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>聚合执行内核（不带操作门禁）——门禁由四个聚合入口持有（ITM-613：
    /// 先入门禁再拼 SQL）。Enter 不可重入，此处再 Enter 会抛
    /// "already has an active database operation"（SoftDelete 聚合测试实证）。
    /// v5.4 弹性接入：无事务只读标量经会话弹性策略（重试/超时）。
    /// 刀1：features 经合并视图；刀2：事务传入。</summary>
    private async ValueTask<object?> ExecuteScalarAsync(string sql, FormattableCommandSql formattedExpression,
        EntityRuntimeInfo info, DbTransaction? activeTransaction, CancellationToken ct)
    {
        // P1-1：直查族命令复用（A9 同型）——聚合全句由缓存片段拼接恒稳定（值相等）；
        // 租户槽随命令持久，值就地刷新。就地写失败回退下方新建路径。
        int aggregateTenantSlots = HasTenantFilter(info.Features) ? 1 : 0;
        DbCommand? reusedAggregate = TryAcquireReusableDirectCommand(sql, formattedExpression);
        if (reusedAggregate is not null)
            EnsureReusableDirectParameters(reusedAggregate, formattedExpression, info.Features);
        if (reusedAggregate is not null
            && TryBindFormattableValuesInPlace(reusedAggregate, formattedExpression, aggregateTenantSlots))
        {
            ApplyReusableCommandState(reusedAggregate, activeTransaction, sql);
            if (_querySlot is { } aggregateSlot)
                await aggregateSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
            if (aggregateTenantSlots > 0)
                reusedAggregate.Parameters[^1].Value = _tenantId;
            return await ExecuteReadScalarAsync(reusedAggregate, activeTransaction, ct).ConfigureAwait(false);
        }

        await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
        DbCommand cmd = lease.Command;
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        BindFormattableParameters(cmd, formattedExpression);
        BindDefaultFilterParameters(cmd, info.Features);
        // A2（2026-10-01 全 API 逐项轮）：直调重载覆盖 Sum/Max/Min/Avg 四个聚合入口
        // （CountAsync 同点改）。
        object? result = await ExecuteReadScalarAsync(cmd, ct).ConfigureAwait(false);
        lease.MarkHealthy();
        return result;
    }

    /// <summary>A2（2026-10-01 全 API 逐项轮）：只读标量直调重载——省调用点 async lambda
    /// 的闭包与状态机（与 P2-1 <see cref="ExecuteWriteRowsAsync"/> 同型；该注释实测
    /// 包装层约 208B/次）。语义与委托版逐位一致：直通（策略直通或事务内）直接执行并返回；
    /// 非直通分支才包执行器（重试与超时包装要求，此时包装成本本就少见且必要）。
    /// <para>Core 内核用 <c>new ValueTask&lt;T&gt;(task)</c> 直包而非 async 方法——连状态机
    /// 一并省去；ConfigureAwait 由消费端 <c>await ... .ConfigureAwait(false)</c> 覆盖
    /// （ValueTask 包装 Task 的 awaiter 即 Task 的 awaiter）。</para></summary>
    private ValueTask<object?> ExecuteReadScalarAsync(DbCommand command, CancellationToken ct)
        => ExecuteReadScalarAsync(command, GetActiveTransaction(), ct);

    /// <summary>刀2：事务由调用方单次取用后传入的重载。S3：首次尝试直接执行，失败后才
    /// 物化执行器续跑剩余重试（成功路径零 CTS/零委托/零执行器）。</summary>
    private async ValueTask<object?> ExecuteReadScalarAsync(DbCommand command, DbTransaction? activeTransaction, CancellationToken ct)
    {
        // M7：Count/Any/聚合标量路径接入 D7 耗时判定——MySQL 驱动超时后可能返回部分结果而不抛，
        // 不判定会让 Count/Any 静默返回错误值。
        long startTimestamp = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, _commandTimeoutSeconds));
        try
        {
            object? result = await ExecuteReadScalarCoreAsync(command, activeTransaction, ct).ConfigureAwait(false);
            return CommandTimeoutNormalizer.Complete(result, startTimestamp, _commandTimeoutSeconds);
        }
        catch (Exception ex) when (CommandTimeoutNormalizer.NormalizeOnce(ex, startTimestamp, _commandTimeoutSeconds) is { } mapped)
        {
            MarkConnectionPoisoned(ex);
            throw mapped;
        }
        catch (Exception ex)
        {
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    private async ValueTask<object?> ExecuteReadScalarCoreAsync(
        DbCommand command, DbTransaction? activeTransaction, CancellationToken ct)
        // B05：与 GetByKey / GetAll / GetByKeyMany 共用弹性编排单点；直调路径的驱动超时
        // 解包（D4/Q04）由 unwrapTimeout 注入，执行器路径仍由执行器出口解包。
        => await ExecuteReadWithResilienceAsync(
            static (state, token) => state.Session.ExecuteScalarWithPoisonAsync(
                state.Command, CommandKind.Aggregate, token).AsTask(),
            (Session: this, Command: command),
            activeTransaction, ct, unwrapTimeout: true).ConfigureAwait(false);

    /// <summary>标量值到 CLR 类型的归一转换——解包可空泛型后统一走 Convert.ChangeType。
    /// ITM-533：InvariantCulture 避免线程区域性影响数值/日期解析。
    /// ITM-711：T 为可空值类型（如 int?）时直接转换会抛 InvalidCastException（已实测
    /// Convert.ChangeType(5L, typeof(int?))）；须先取底层类型。ScalarAsync/MaxAsync/MinAsync 共用本助手。
    /// 底层类型取用 Nullable.GetUnderlyingType 静态方法（net10 分支；Type.GetNullableUnderlyingType
    /// 实例方法在 net10.0 不可用，二者语义等价）。</summary>
    private static T ConvertScalar<T>(object value)
        => (T)Convert.ChangeType(
            value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T),
            System.Globalization.CultureInfo.InvariantCulture);

    // 说明：保存点入口在 DataSession.Transactions.cs（SavepointAsync/RollbackToAsync）——
    // 此处原空"保存点"节头为拆分残留，v5.4 移除。

    // ─── 存储过程 ──────────────────────────────────────

    /// <summary>存储过程入口。SQLite 无存储过程——该方言调用即抛 <see cref="NotSupportedException"/>（API-24）。
    /// 名称校验先于方言检查：输入非法（ArgumentException）优先于能力不支持。</summary>
    public StoredProcBuilder StoredProc(string name)
    {
        // 单一真源：名称白名单与 builder ctor 共用 ValidateProcedureName。
        _ = StoredProcBuilder.ValidateProcedureName(name);
        // API-24（2026-12-05）：SQLite 没有存储过程/可执行过程对象，入口即拒绝——原形态让
        // 调用方在构建 CALL 语句并由驱动报语法错时才发现，错误定位远离调用点。
        if (TProvider.Dialect == SqlDialect.Sqlite)
            throw new NotSupportedException(
                "SQLite has no stored procedures; StoredProc is not supported on this dialect. "
                + "Use QueryAsync/ExecuteAsync with plain SQL instead.");
        // 存储过程可任意改写连接态（会话设置/临时表）——入口即标脏，下次会话初始化统一复位。
        MarkConnectionStateUnknownForRawSql();
        return new StoredProcBuilder(
            _conn, name, _options.CommandTimeout, TProvider.CreateParameter,
            _operationState, _options.ValidateQueryColumnOrder,
            syncIo: TProvider.PreferSynchronousIo, syncRowRead: PreferSynchronousRowRead,
            mapQueryColumnsByName: _options.MapQueryColumnsByName,
            connectionFailureHandler: MarkConnectionPoisoned,
            // FLT-5 同族（E9-01）：builder 构造与执行可跨操作，其间会话若判死重建会整体换 _conn；
            // 取现值避免对已释放快照建命令。与 LINQ 栈同源。
            connectionProvider: () => ((IQuerySessionResilience)this).GetPrimaryConnectionForExecution(),
            rowsExecutor: ExecuteStoredProcRowsAsync,
            readerExecutor: ExecuteStoredProcReaderAsync,
            sessionRentEpoch: RentEpoch,
            rentEpochProvider: () => RentEpoch);
    }

    private ValueTask<int> ExecuteStoredProcRowsAsync(DbCommand command, CancellationToken ct)
        => ExecuteRowsWithPoisonAsync(command, CommandKind.StoredProcedure, ct);

    private ValueTask<CommandReader> ExecuteStoredProcReaderAsync(DbCommand command, CancellationToken ct)
        => ExecuteReaderWithPoisonAsync(command, CommandKind.StoredProcedure, ct);

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：流式查询，IAsyncEnumerable 恒定内存；租户会话可读到全部租户与已软删数据。
    /// <para><b>ITM-572/677 警告</b>：SQL 逐字执行，<b>默认过滤（[SoftDelete]/[TenantAware]）不适用</b>——
    /// 租户会话经此入口可读到全部租户与已软删数据（与 QueryMultipleAsync 同契约）。
    /// 多租户场景必须在 SQL 中自行携带 tenant_id/deleted_at 条件，或改用受过滤保护的常规查询入口。</para>
    /// <para><b>枚举器必须释放（ITM-508）</b>：操作租约在枚举期间持有，到枚举器 DisposeAsync 才归还。
    /// 用 <c>await foreach</c> 消费（自动释放）；手写 <c>GetAsyncEnumerator</c> 时必须 <c>await using</c>
    /// 或在 break/异常路径显式 DisposeAsync——否则租约永不归还，会话后续操作被门禁拒绝，
    /// 且 DataSession.DisposeAsync 会挂起至 DisposeWaitTimeout 后抛诊断异常。</para></summary>
    public IAsyncEnumerable<T> QueryAsyncEnumerable<T>(
        FormattableString sql,
        bool readFromReplica = false,
        CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(sql);
        return QueryAsyncEnumerableCore<T>(sql, readFromReplica, ct);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "异步枚举器状态机：yield 不能进带 catch 的 try，逐步捕获 + finally 唯一终态"
            + "收口的结构性复杂度；拆分需把 reader/lease/completion 跨局部函数传递，状态面更大。")]
    private async IAsyncEnumerable<T> QueryAsyncEnumerableCore<T>(
        FormattableString sql,
        bool readFromReplica,
        [EnumeratorCancellation] CancellationToken ct)
        where T : class
    {
        using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
        // 原生 SQL 可能改写连接态（PRAGMA/会话设置）——通知 Provider 标脏，池化/下一会话复位。
        // S04：明确只读的语句不置脏（sql.Format 是模板，首关键字判定不受插值洞影响）。
        MarkConnectionStateUnknownForRawSql(sql: sql.Format);
        // 刀1：工厂走每类型静态缓存（[Projection] 兼容——同 QueryEntryAsync）；刀2：事务单次取用。
        Func<DbDataReader, T> streamOrdinalFactory = GetRowFactory<T>();
        DbTransaction? streamTransaction = GetActiveTransaction();

        // P1-1（2026-10-12 全量重读）：直查族命令复用（A9 同型，主连接 + 非读路由形态）。
        // 流式枚举下 reader 在枚举期间持有，命令归槽所有不释放；单活动操作门禁保证槽命令
        // 不被并发使用。就地写失败回退下方新建路径。
        FormattableCommandSql streamFormatted = FormatSqlWithParameters(sql);
        string streamCommandText = streamFormatted.Sql;
        DbCommand? reusedStream = readFromReplica ? null : TryAcquireReusableDirectCommand(streamCommandText, streamFormatted);
        if (reusedStream is not null)
            EnsureReusableDirectParameters(reusedStream, streamFormatted);
        bool streamInPlace = reusedStream is not null && TryBindFormattableValuesInPlace(reusedStream, streamFormatted);
        // F7：租约改 struct——default 形态（复用命令分支）的 MarkHealthy/MarkFailed/DisposeAsync
        // 均为空安全空操作，调用点保持无分支形态（Nullable<T>.Value 是只读属性，经它调用
        // 变异方法会作用在临时拷贝上，故不用 Nullable 形态）。
        ReadCommandLease lease = default;
        DbDataReader? reader = null;
        CommandCompletion completion = default;
        int streamed = 0;
        Exception? failure = null;
        bool bodyFailed = false;
        try
        {
            DbCommand cmd;
            if (streamInPlace)
            {
                cmd = reusedStream!;
                ApplyReusableCommandState(cmd, streamTransaction, streamCommandText);
                if (_querySlot is { } streamSlot)
                    await streamSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
            }
            else
            {
                lease = await CreateReadRoutedCommandAsync(readFromReplica, streamTransaction, ct).ConfigureAwait(false);
                cmd = lease.Command;
                cmd.CommandText = streamCommandText;
                cmd.CommandTimeout = _commandTimeoutSeconds;
                BindFormattableParameters(cmd, streamFormatted);
            }

            // FLT-5 同族（2026-11-24 补）：打开阶段的异常原先直接从 generator 穿出——
            // 既不置判死，也不经下一轮重建。yield 不能进带 catch 的 try，故只把
            // ExecuteReaderAsync 包进局部 try/catch，reader 的消费放到 catch 之外。
            CommandReader execution;
            try
            {
                execution = await ExecuteReaderWithPoisonAsync(cmd, CommandKind.Select, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lease.MarkFailed();
                MarkConnectionPoisoned(ex);
                throw;
            }

            // R2（2026-12-15）：一个打开成功的读取器只产生一个终态——读取/列序校验/转换/取消
            // 失败走 Fail；正常读完与提前 break（枚举器 DisposeAsync）按已交付行数走 Complete。
            // yield 不能进带 catch 的 try：逐步捕获记录 failure，finally 统一收口并释放清理。
            reader = execution.Reader;
            completion = execution.Completion;
            try
            {
                // A1：reader 成功打开即证明连接本轮可用——先标记健康（早终止消费如 First/Single 族
                // 在首行后 break 属正常路径，池连接照常归还）；读取阶段异常时撤销标记并丢弃。
                lease.MarkHealthy();
                Func<DbDataReader, T> tf = streamOrdinalFactory;
                bool firstRow = true;
                while (true)
                {
                    bool hasRow;
                    try
                    {
                        hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        lease.MarkFailed();
                        // C2：reader 读取阶段的连接异常同样要标记判死
                        MarkConnectionPoisoned(ex);
                        failure = ex;
                        bodyFailed = true;
                        throw;
                    }
                    if (!hasRow) break;
                    if (firstRow)
                    {
                        try
                        {
                            if (_options.MapQueryColumnsByName)
                                tf = NameBoundRowReader<T>.Resolve(reader, streamOrdinalFactory);
                            else
                                ValidateColumnOrder<T>(reader);
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                            bodyFailed = true;
                            throw;
                        }
                        firstRow = false;
                    }
                    T row;
                    try
                    {
                        row = tf(reader);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        bodyFailed = true;
                        throw;
                    }
                    streamed++;
                    yield return row;
                }
            }
            finally
            {
                try
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ExceptionBag.Attach(failure, ex, "PalORM.ReaderCleanupException");
                }
                try
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ExceptionBag.Attach(failure, ex, "PalORM.LeaseCleanupException");
                }
                if (failure is null)
                {
                    completion.Complete(streamed);
                }
                else
                {
                    completion.Fail(failure, cancelled: IsCancelled(failure, ct));
                    // 主异常来自正文捕获时由它继续向上传播；仅清理失败时在此抛出。
                    if (!bodyFailed)
                        ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
        }
        finally
        {
            // 仅在 reader 尚未接管（命令创建/打开失败）时释放租约；进入读取阶段后由内层收口。
            if (reader is null)
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ─── 主键绑定辅助 ────────────────────────────────────

    /// <summary>键绑定直达入口——调用方已持有会话级合并视图（<see cref="EntityRuntimeInfo"/>），
    /// 原实现每次操作再走一次 <see cref="GetEntityInfo{T}"/> 静态槽读取；热路径（GetByKey/Delete
    /// 的复用槽晋升与新建路径）全部改经本重载，省一次泛型静态访问。</summary>
    private static void BindGeneratedKeyParameter<T>(EntityRuntimeInfo info, DbCommand cmd, object key)
        where T : class, new()
    {
        if (info.BindDelete is { } binder)
        {
            binder(cmd, key);
            return;
        }

        throw new InvalidOperationException(
            $"Type '{typeof(T).Name}' has no generated key binder.");
    }

    private static string GetPkColumn<T>() where T : class, new()
    {
        if (PalORM_Runtime.PkColumns.TryGetValue(typeof(T), out string? pk))
            return pk;
        throw new InvalidOperationException($"No primary key for '{typeof(T).Name}'.");
    }
    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：
    /// 多结果集查询，SQL 逐字执行，租户会话可读到全部租户与已软删数据。
    /// <para><b>宿主是会话</b>（API-10，2026-12-05）：多结果集不使用任何 builder 子句，
    /// 因此入口从 <c>QueryBuilder&lt;T&gt;</c> 扩展方法迁到会话；旧 builder 版已于 7.2.0 删除。
    /// <c>readFromReplica</c> 与原 builder 的 <c>ForRead()</c> 同义（读路由）。
    /// 列映射与流式读取语义见 <see cref="GridReader"/>；命令级拦截器经 GridReader 收尾：
    /// OnExecuting 在读取器打开时触发一次，Dispose 成功发 OnExecuted（Rows = 各结果集累计行数），
    /// 任一读取/清理失败只发一次 OnFailed（R2，2026-12-15 订正旧注释「流式结果集不触发拦截器」）。</para>
    /// <para><b>观测开关（B3，7.2.0）</b>：builder 旧宿主删除后，多结果集的自定义观测入口随之
    /// 收归会话——<paramref name="enableTracing"/> 与 <paramref name="metricsName"/> 与 builder 的
    /// <c>WithTracing()</c>/<c>WithMetrics(name)</c> 同义（观测随 <see cref="GridReader"/> 的
    /// <c>DisposeAsync</c> 收尾）。<paramref name="metricsName"/> 需为静态业务名（低基数契约）。</para></summary>
    public ValueTask<GridReader> QueryMultipleAsync<T>(
        FormattableString sql,
        bool readFromReplica = false,
        bool enableTracing = false,
        string? metricsName = null,
        CancellationToken ct = default)
        where T : class, new()
    {
        QueryBuilder<T> builder = From<T>();
        if (readFromReplica) builder = builder.ForRead();
        if (enableTracing) builder = builder.WithTracing();
        if (metricsName is not null) builder = builder.WithMetrics(metricsName);
        return builder.QueryMultipleCoreAsync(sql, ct);
    }

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：直查实体列表（绕过 QueryBuilder），租户会话可读到全部租户与已软删数据。
    /// <para><b>ITM-572/677/700 警告</b>：SQL 逐字执行，<b>默认过滤（[SoftDelete]/[TenantAware]）不适用</b>——
    /// 租户会话经此入口可读到全部租户与已软删数据（与 QueryAsyncEnumerable/QueryMultipleAsync 同契约）。
    /// 多租户场景必须在 SQL 中自行携带 tenant_id/deleted_at 条件，或改用受过滤保护的常规查询入口。</para>
    /// <para><b>列序契约（重要）</b>: 结果按序号（ordinal）映射到实体，第 n 列写入实体声明序第 n 个映射属性。
    /// SELECT 列序必须与实体列声明序一致；同类型列错位会静默交换数据。
    /// 避免 <c>SELECT *</c>（依赖物理表列序）——请显式 <c>SELECT col1, col2, ...</c> 按实体声明序列出，
    /// 或使用列序由编译期保证的 <c>From&lt;T&gt;()</c> 查询。见 ADR-A。</para></summary>
    public ValueTask<List<T>> QueryAsync<T>(FormattableString sql, bool readFromReplica = false, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        return QueryEntryAsync<T>(sql, readFromReplica, ct);
    }

    private async ValueTask<List<T>> QueryEntryAsync<T>(FormattableString sql, bool readFromReplica, CancellationToken ct)
        where T : class
    {
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            // 原生 SQL 可能改写连接态——标脏由 Provider 在下次初始化时复位。
            // S04：只读形态不置脏。
            MarkConnectionStateUnknownForRawSql(sql: sql.Format);
            // 刀1：工厂走每类型静态缓存（直查族允许 [Projection] 类型——走 RowFactories 视图，
            // 不走 EntityRuntimeInfo 实体视图）；刀2：事务单次取用。按名映射在每个实际 reader
            // 首行到达时解析，不能把结果缓存到行循环外跨执行复用。
            Func<DbDataReader, T> ordinalFactory = GetRowFactory<T>();
            DbTransaction? activeTransaction = GetActiveTransaction();

            // P1-1：直查族命令复用（A9 同型，主连接 + 非读路由形态）——reader 由 using 释放，
            // 命令归槽所有不释放（下一次同形状查询的就地写值前提）；就地写失败回退新建路径。
            FormattableCommandSql queryFormatted = FormatSqlWithParameters(sql);
            string queryCommandText = queryFormatted.Sql;
            DbCommand? reusedQuery = readFromReplica ? null : TryAcquireReusableDirectCommand(queryCommandText, queryFormatted);
            if (reusedQuery is not null)
                EnsureReusableDirectParameters(reusedQuery, queryFormatted);
            if (reusedQuery is not null && TryBindFormattableValuesInPlace(reusedQuery, queryFormatted))
            {
                ApplyReusableCommandState(reusedQuery, activeTransaction, queryCommandText);
                if (_querySlot is { } querySlot)
                    await querySlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
                CommandReader reusedExecution = await ExecuteReaderWithPoisonAsync(reusedQuery, CommandKind.Select, ct).ConfigureAwait(false);
                List<T> reusedList;
                await using (DbDataReader reusedReader = reusedExecution.Reader)
                {
                    try
                    {
                        Func<DbDataReader, T> rowFactory = PrepareRowFactory(ordinalFactory, _options.MapQueryColumnsByName);
                        reusedList = await ResultListReader.ReadAllAsync(
                            reusedReader, rowFactory, GetMaterializedCapacity<T>(), ct,
                            ValidateQueryColumnOrderEnabled ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                            PreferSynchronousRowRead)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // R2（2026-12-15）：物化/列序校验失败回填 Fail（一个读取器唯一终态）。
                        reusedExecution.Completion.Fail(ex, cancelled: IsCancelled(ex, ct));
                        throw;
                    }
                }
                reusedExecution.Completion.Complete(reusedList.Count);
                RecordMaterializedCount<T>(reusedList.Count);
                return reusedList;
            }

            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(readFromReplica, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = queryCommandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindFormattableParameters(cmd, queryFormatted);

            CommandReader execution = await ExecuteReaderWithPoisonAsync(cmd, CommandKind.Select, ct).ConfigureAwait(false);
            // ADR-A 首行列序校验经 onFirstRow 保持"仅在有首行时执行一次"；关闭校验时传 null
            //（Validate 关闭即空操作，省掉每次调用的委托判断）。static lambda 按泛型实例缓存，零分配。
            List<T> list;
            await using (DbDataReader reader = execution.Reader)
            {
                try
                {
                    Func<DbDataReader, T> rowFactory = PrepareRowFactory(
                        ordinalFactory, _options.MapQueryColumnsByName);
                    list = await ResultListReader.ReadAllAsync(
                        reader, rowFactory, GetMaterializedCapacity<T>(), ct,
                        ValidateQueryColumnOrderEnabled ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                        PreferSynchronousRowRead)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    execution.Completion.Fail(ex, cancelled: IsCancelled(ex, ct));
                    throw;
                }
            }
            execution.Completion.Complete(list.Count);
            RecordMaterializedCount<T>(list.Count);
            lease.MarkHealthy();
            return list;
        }
        catch (Exception ex)
        {
            // C2：reader 路径的连接异常同样要标记判死，否则下一个读操作不会重建连接
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：直查结构体投影——把结果行物化为 <c>[Projection] struct</c>（每行零堆对象，
    /// <see cref="List{T}"/> 背衬为连续结构体数组），适合报表/聚合大结果集。
    /// <para><b>契约</b>：SQL 逐字执行，默认过滤（软删/租户）不适用（与 <see cref="QueryAsync{T}"/>
    /// 同口径）；结果按序号映射到结构体属性声明序，列序由调用方保证。结构体投影只进
    /// <c>RowFactories</c>、不进表/CRUD 元数据，因此不参与迁移与写路径。</para></summary>
    public ValueTask<List<T>> QueryStructsAsync<T>(
        FormattableString sql, bool readFromReplica = false, CancellationToken ct = default)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return QueryStructsEntryAsync<T>(sql, readFromReplica, ct);
    }

    private async ValueTask<List<T>> QueryStructsEntryAsync<T>(
        FormattableString sql, bool readFromReplica, CancellationToken ct)
        where T : struct
    {
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            // S04：只读形态不置脏（首关键字按模板判定）。
            MarkConnectionStateUnknownForRawSql(sql: sql.Format);
            Func<DbDataReader, T> ordinalFactory = GetRowFactory<T>();
            DbTransaction? activeTransaction = GetActiveTransaction();
            FormattableCommandSql structFormatted = FormatSqlWithParameters(sql);
            string commandText = structFormatted.Sql;

            DbCommand? reused = readFromReplica ? null : TryAcquireReusableDirectCommand(commandText, structFormatted);
            if (reused is not null)
                EnsureReusableDirectParameters(reused, structFormatted);
            if (reused is not null && TryBindFormattableValuesInPlace(reused, structFormatted))
            {
                ApplyReusableCommandState(reused, activeTransaction, commandText);
                if (_querySlot is { } structSlot)
                    await structSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
                CommandReader reusedExecution = await ExecuteReaderWithPoisonAsync(reused, CommandKind.Select, ct).ConfigureAwait(false);
                List<T> structRows;
                await using (DbDataReader reusedReader = reusedExecution.Reader)
                {
                    try
                    {
                        Func<DbDataReader, T> rowFactory = PrepareRowFactory(ordinalFactory, _options.MapQueryColumnsByName);
                        structRows = await ResultListReader.ReadAllAsync(
                            reusedReader, rowFactory, 16, ct,
                            ValidateQueryColumnOrderEnabled ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                            PreferSynchronousRowRead).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        reusedExecution.Completion.Fail(ex, cancelled: IsCancelled(ex, ct));
                        throw;
                    }
                }
                reusedExecution.Completion.Complete(structRows.Count);
                return structRows;
            }

            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = commandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindFormattableParameters(cmd, structFormatted);
            CommandReader execution = await ExecuteReaderWithPoisonAsync(cmd, CommandKind.Select, ct).ConfigureAwait(false);
            List<T> list;
            await using (DbDataReader reader = execution.Reader)
            {
                try
                {
                    Func<DbDataReader, T> rowFactory = PrepareRowFactory(
                        ordinalFactory, _options.MapQueryColumnsByName);
                    list = await ResultListReader.ReadAllAsync(
                        reader, rowFactory, 16, ct,
                        ValidateQueryColumnOrderEnabled ? static r => ColumnOrderValidator.Validate<T>(r, true) : null,
                        PreferSynchronousRowRead).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    execution.Completion.Fail(ex, cancelled: IsCancelled(ex, ct));
                    throw;
                }
            }
            execution.Completion.Complete(list.Count);
            lease.MarkHealthy();
            return list;
        }
        catch (Exception ex)
        {
            // C2：reader 路径的连接异常同样要标记判死，否则下一个读操作不会重建连接
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>ADR-A 首行列名校验：结果列名与实体声明序列名不匹配即抛异常，
    /// 把"同型列静默交换数据"变为明确失败。仅首行执行，热路径零开销。</summary>
    private void ValidateColumnOrder<T>(DbDataReader reader) where T : class
        => ColumnOrderValidator.Validate<T>(reader, ValidateQueryColumnOrderEnabled);

    /// <summary>R2：失败归类——仅当调用方取消令牌已置位才记 cancelled（与内核 CommandOutcome 同口径）。</summary>
    private static bool IsCancelled(Exception exception, CancellationToken ct)
        => exception is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：直查首行，无结果抛 InvalidOperationException。
    /// <para>review R4：流式读取首行后立即释放 reader，不物化全表（大结果集场景省分配）。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Bugprone", "S1751",
        Justification = "「循环内 return」是有意为之的流式首行模式——取首行后立即跳出并释放 reader。")]
    public async ValueTask<T> QueryFirstAsync<T>(FormattableString sql, bool readFromReplica = false, CancellationToken ct = default)
        where T : class
    {
        await foreach (T row in QueryAsyncEnumerable<T>(sql, readFromReplica, ct).ConfigureAwait(false))
            return row;
        throw new InvalidOperationException($"QueryFirstAsync: no rows for '{typeof(T).Name}'.");
    }

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：直查精确单行，0 或 >1 行均抛异常。
    /// <para>评审 2026-09-02：流式精确单行——读到第 2 行立即失败并释放 reader，
    /// 不再经 <see cref="QueryAsync{T}"/> 物化全表（大表上的隐式全读）。因流式提前终止，
    /// 多于 1 行时报告 "at least 2" 而非精确总数。</para>
    /// <para><b>ITM-700 警告</b>：原始 SQL 入口，默认过滤（[SoftDelete]/[TenantAware]）不适用（同 QueryAsync 契约）。</para></summary>
    public async ValueTask<T> QuerySingleAsync<T>(FormattableString sql, bool readFromReplica = false, CancellationToken ct = default)
        where T : class
    {
        int count = 0;
        T single = default!;
        await foreach (T row in QueryAsyncEnumerable<T>(sql, readFromReplica, ct).ConfigureAwait(false))
        {
            count++;
            if (count > 1)
                throw new InvalidOperationException(
                    "QuerySingleAsync: expected 1 row, got at least 2.");
            single = row;
        }
        return count == 1 ? single
            : throw new InvalidOperationException($"QuerySingleAsync: expected 1 row, got {count}.");
    }

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：直查标量。数据库返回类型与 <typeparamref name="T"/> 不同时按 Convert.ChangeType 转换
    /// （PG COUNT 返回 long、MySQL SUM 返回 decimal 等常见情形）；无法转换时抛 InvalidCastException 而非静默返回 default。
    /// <para><b>ITM-700 警告</b>：原始 SQL 入口，默认过滤（[SoftDelete]/[TenantAware]）不适用（同 QueryAsync 契约）。</para>
    /// <para><b>类型支持范围</b>（与 MaxAsync/MinAsync 一致）：<typeparamref name="T"/> 限 IConvertible 基元类型
    /// （数值/bool/string/DateTime）及其 Nullable；Guid/枚举/DateOnly 等非 IConvertible 目标在类型不完全匹配时
    /// 抛 InvalidCastException——此类值请以 string 取回后自行 Parse。</para></summary>
    public ValueTask<T?> ScalarAsync<T>(FormattableString sql, bool readFromReplica = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold) _operationState.PrewarmCurrentOperationOwner();
        // D4/D7 已内联进 ScalarEntryAsync 的状态机（2026-11-01），这里不再套包装层。
        return ScalarEntryAsync<T>(sql, readFromReplica, ct);
    }

    private async ValueTask<T?> ScalarEntryAsync<T>(FormattableString sql, bool readFromReplica, CancellationToken ct)
    {
        // D4/D7 内联（2026-11-01）：起点早于 EnterReadOnly，判定覆盖连接获取与执行全程。
        long startTimestamp = CommandTimeoutNormalizer.Begin(
            CommandTimeoutNormalizer.RequiresElapsedCheck(TProvider.Dialect, _commandTimeoutSeconds));
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            // S04：只读形态不置脏（标量读数不改写连接态）。
            MarkConnectionStateUnknownForRawSql(sql: sql.Format);
            // 刀2：事务单次取用（刀1 不适用：Scalar 的 T 是标量类型而非实体，无注册表查找）。
            DbTransaction? scalarTransaction = GetActiveTransaction();
            // P1-1：直查族命令复用（A9 同型，主连接 + 非读路由形态）——就地写失败回退下方新建路径
            FormattableCommandSql scalarFormatted = FormatSqlWithParameters(sql);
            string scalarCommandText = scalarFormatted.Sql;
            DbCommand? reusedScalar = readFromReplica ? null : TryAcquireReusableDirectCommand(scalarCommandText, scalarFormatted);
            if (reusedScalar is not null)
                EnsureReusableDirectParameters(reusedScalar, scalarFormatted);
            if (reusedScalar is not null && TryBindFormattableValuesInPlace(reusedScalar, scalarFormatted))
            {
                ApplyReusableCommandState(reusedScalar, scalarTransaction, scalarCommandText);
                if (_querySlot is { } scalarSlot)
                    await scalarSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
                object? reusedResult = await ExecuteScalarWithPoisonAsync(reusedScalar, CommandKind.Select, ct).ConfigureAwait(false);
                return CommandTimeoutNormalizer.Complete(
                    NormalizeScalarResult<T>(reusedResult), startTimestamp, _commandTimeoutSeconds);
            }

            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(readFromReplica, scalarTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = scalarCommandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindFormattableParameters(cmd, scalarFormatted);
            object? result = await ExecuteScalarWithPoisonAsync(cmd, CommandKind.Select, ct).ConfigureAwait(false);
            lease.MarkHealthy();
            return CommandTimeoutNormalizer.Complete(
                NormalizeScalarResult<T>(result), startTimestamp, _commandTimeoutSeconds);
        }
        catch (Exception ex) when (CommandTimeoutNormalizer.NormalizeOnce(ex, startTimestamp, _commandTimeoutSeconds) is { } mapped)
        {
            // H18②（2026-12-03）：超时分支同样须检查连接判死
            MarkConnectionPoisoned(ex);
            throw mapped;
        }
        catch (Exception ex)
        {
            // 连接判死（FLT-4）：ScalarEntryAsync 直接调 ExecuteScalarCoreAsync，不经
            // ExecuteReadScalarAsync 包装，所以在这里补一次判定
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>B（7.9.0）：ExecuteAsync 的新建命令路径——建命令并绑定参数；绑定失败（包装类型
    /// 守卫/Provider 提示拒绝）时释放命令后再抛出，避免命令泄漏。</summary>
    private async ValueTask<DbCommand> CreateExecuteCommandAsync(
        string commandText, DbTransaction? transaction, FormattableCommandSql formatted)
    {
        DbCommand command = CreateCommand(transaction);
        command.CommandText = commandText;
        command.CommandTimeout = _commandTimeoutSeconds;
        try
        {
            BindFormattableParameters(command, formatted);
            return command;
        }
        catch
        {
            await command.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>P1-1：ScalarEntryAsync 两分支共用的结果归一（原内联尾段逐位提取）。</summary>
    private static T? NormalizeScalarResult<T>(object? result)
    {
        if (result is null or DBNull) return default;
        if (result is T typed) return typed;
        return ConvertScalar<T>(result);
    }

    /// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：执行任意 DDL/DML。
    /// <para><b>ITM-700 警告</b>：原始 SQL 入口，默认过滤（[SoftDelete]/[TenantAware]）不适用（同 QueryAsync 契约）。</para>
    /// <para><b>R3（v5.6.0）</b>：拦截器三段式接入（此前为覆盖面缺口）——OnBefore/OnAfter/OnError
    /// 与 ToListAsync 同语义；参数表仅在拦截器非空时物化，默认会话零开销。</para></summary>
    public async ValueTask<int> ExecuteAsync(FormattableString sql, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sql);
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        // S04：原始 SQL 按语句首关键字分类——只读形态不置脏（写入/DDL/无法判定仍置脏）。
        MarkConnectionStateUnknownForRawSql(sql: sql.Format);
        // P1-1（2026-10-12 全量重读）：直查族命令复用（A9 同型，主连接形态）——重复执行的
        // DDL/DML（建表迁移循环、分批 DELETE 等同文本形态）省命令创建/释放；就地写失败回退
        // 新建路径。复用命令归槽所有（ownsCommand=false，不得释放），事务/超时每次重设。
        // 刀2：事务单次取用。
        DbTransaction? executeTransaction = GetActiveTransaction();
        FormattableCommandSql executeFormatted = FormatSqlWithParameters(sql);
        string executeCommandText = executeFormatted.Sql;
        DbCommand? reusedExecute = TryAcquireReusableDirectCommand(executeCommandText, executeFormatted);
        DbCommand cmd;
        bool ownsCommand;
        if (reusedExecute is not null)
            EnsureReusableDirectParameters(reusedExecute, executeFormatted);
        if (reusedExecute is not null && TryBindFormattableValuesInPlace(reusedExecute, executeFormatted))
        {
            ApplyReusableCommandState(reusedExecute, executeTransaction, executeCommandText);
            if (_querySlot is { } executeSlot)
                await executeSlot.EnsurePreparedAsync(ct).ConfigureAwait(false);
            cmd = reusedExecute;
            ownsCommand = false;
        }
        else
        {
            cmd = await CreateExecuteCommandAsync(executeCommandText, executeTransaction, executeFormatted)
                .ConfigureAwait(false);
            ownsCommand = true;
        }
        try
        {
            // R3（v5.6.0）：拦截器非空才物化参数表与计时——与 SELECT 管线"空列表跳过"同口径。
            // A7（2026-10-01 全 API 逐项轮）：计时改起始时间戳（与 QueryBuilderExtensions 管线同型）。
            QueryContext context = default;
            long? swStart = null;
            if (_interceptors.Count > 0)
            {
                var parameters = new List<System.Data.Common.DbParameter>(cmd.Parameters.Count);
                foreach (System.Data.Common.DbParameter parameter in cmd.Parameters) parameters.Add(parameter);
                context = new QueryContext(cmd.CommandText, parameters);
                swStart = System.Diagnostics.Stopwatch.GetTimestamp();
                QueryBuilderExtensions.NotifyInterceptorsOnBefore(_interceptors, context);
            }
            int affected;
            try
            {
                affected = await ExecuteWriteRowsAsync(cmd, executeTransaction, CommandKind.Raw, ct).ConfigureAwait(false);
                // ITM-865（r23）：OnAfter 移入 try——拦截器 OnAfter 抛异常时同样经 OnError 通知
                // 后上抛（与 ExecuteNonQueryAsync/ExecuteQueryAsync 口径一致；原形态在 try 外
                // 直接逃逸，调用方会误判"执行失败"而实际 DML 已成功）。
                if (swStart is not null)
                {
                    QueryBuilderExtensions.NotifyInterceptorsOnAfter(_interceptors, context, swStart, affected);
                }
            }
            catch (Exception exception)
            {
                if (swStart is not null)
                    QueryBuilderExtensions.NotifyInterceptorsOnError(_interceptors, context, exception);
                throw;
            }
            return affected;
        }
        finally
        {
            if (ownsCommand)
                await cmd.DisposeAsync().ConfigureAwait(false);
        }
    }
}
