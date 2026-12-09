using System.ComponentModel;
using System.Data.Common;

namespace PalORM;

/// <summary>Internal contract: not a public API. 多值 INSERT 批量骨架——SQLite/MySQL Provider 共享（ITM-304：两份逐字复制已发生
/// 参数钳制漂移，收敛为单一实现）。PG 的 Binary COPY 是真实方言差异，不并入此骨架。
/// <para>职责：binder 参数数 probe 校验 → 按单语句参数上限钳制批次 →
/// 多值 INSERT 分批执行 → 事务生命周期与异常保留清理。</para>
/// <para>命令、回滚或事务释放失败附加到主异常，不替换原始执行失败。</para>
/// <para><b>可见性</b>：Provider 内部 API。当前 public 仅为跨程序集访问；7.0 改 internal，
/// 消费方不要依赖本类型。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MultiValueBulkInsert
{
    /// <summary>B13（2026-10-01 全 API 逐项轮）：(实体类型, quotedTable, 注册代际) → 引用列清单串缓存——
    /// 同类型同方言下值恒定（列集来自编译期注册表、引用符由 Provider 决定）。
    /// quotedTable 作为方言代理键；S03（2026-12-10）：并入 <see cref="PalORM_Runtime.RegistryGeneration"/>——
    /// 热重载（重新 Register）后列集可能变化，旧代际条目不再命中（键空间仍有限，旧条目按容量自然淘汰）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, string QuotedTable, int Generation), string> QuotedColumnsCache = new();

    /// <summary>多值 INSERT 分批写入实体列表，返回受影响总行数。批次大小取
    /// <paramref name="ctx"/>.<see cref="BulkContext.BatchSize"/> 与参数上限
    /// <see cref="BulkContext.MaxParametersPerStatement"/>/列数的较小者；
    /// <paramref name="transaction"/> 为 null 时自建事务并在全部批次成功后提交，
    /// 传入外部事务时提交/回滚由调用方负责。
    /// <see cref="BulkContext.CommandTimeoutSeconds"/> 应用到每个批量命令（ITM-557）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "表名/列名来自源生成器")]
    public static async Task<long> ExecuteAsync<T>(
        DbConnection conn,
        DbTransaction? transaction,
        IReadOnlyList<T> entities,
        BulkContext ctx,
        CancellationToken ct)
        where T : class, new()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ctx.BatchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ctx.MaxParametersPerStatement);
        // ITM-668：占位符下标写缓冲 5 位上限（WriteIndexDigits stackalloc char[5]）——
        // 超限在入口显式拒绝，而非第 100000 个参数处越界 IndexOutOfRangeException。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ctx.MaxParametersPerStatement, 99_999);
        ArgumentOutOfRangeException.ThrowIfNegative(ctx.CommandTimeoutSeconds);
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(ctx.QuoteIdentifier);
        ArgumentNullException.ThrowIfNull(ctx.CreateParameter);
        int batchSize = ctx.BatchSize;
        int maxParametersPerStatement = ctx.MaxParametersPerStatement;
        Func<string, string> quoteIdentifier = ctx.QuoteIdentifier;
        int commandTimeoutSeconds = ctx.CommandTimeoutSeconds;
        // ITM-637：元数据检查先于空列表短路——未注册类型 + 空列表与 + 非空列表应一致抛
        //（PROV-010：守卫收敛至 BulkOperationFramework.EnsureInsertMetadata 单一实现点）
        (CrudMetadata metadata, string tableName) = BulkOperationFramework.EnsureInsertMetadata(typeof(T));
        if (entities.Count == 0) return 0;

        // v4.1：BindInsertToBatch 直绑--binder 支持 paramOffset，消除 rowCommand scratch
        Action<DbCommand, object, int> binder = metadata.BindInsert;
        // v4.6：参数复用路径 -- 仅改 Value 不 CreateParameter（满批跨批复用）
        Action<DbParameter[], object, int>? valuesBinder = metadata.BindInsertValues;
        int columnCount = metadata.InsertColumns.Count;
        // v4.3：源生成器保证 binder 参数数 == 列数，probe 只需首次验证（InsertBinderValidated=true 时跳过）
        if (!metadata.InsertBinderValidated)
        {
            await BulkOperationFramework.ProbeBinderAsync(
                conn, binder, entities[0], columnCount, typeof(T).Name,
                "PalORM.ProbeCommandCleanupException", ct).ConfigureAwait(false);
        }

        if (columnCount > maxParametersPerStatement)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has {columnCount} insert columns, exceeding the " +
                $"{maxParametersPerStatement}-parameter statement limit.");

        // ITM-846（r23 实修）：columnCount 零守卫——EnsureInsertMetadata 在会话入口拒空列集，
        // 此处是独立防御位（上方“超上限”守卫不拦 0）；清晰错误优于 DivideByZeroException。
        if (columnCount == 0)
            throw new NotSupportedException(
                $"Type '{typeof(T).Name}' has no insertable columns; multi-value insert requires at least one.");
        int effectiveBatchSize = Math.Min(batchSize, maxParametersPerStatement / columnCount);
        string quotedTable = quoteIdentifier(tableName);
        // B13（2026-10-01 全 API 逐项轮）：列清单串按 (Type, quotedTable) 缓存——原实现每次
        // 调用 1 次 LINQ Select 迭代器 + 委托 + string[N] + 结果串；键空间有限、值恒定。
        string quotedColumns;
        var columnsCacheKey = (typeof(T), quotedTable, PalORM_Runtime.RegistryGeneration);   // S03：代际入键
        if (QuotedColumnsCache.TryGetValue(columnsCacheKey, out string? cachedColumns))
        {
            quotedColumns = cachedColumns;
        }
        else
        {
            quotedColumns = string.Join(", ", metadata.InsertColumns.Select(quoteIdentifier));
            QuotedColumnsCache.TryAdd(columnsCacheKey, quotedColumns);
        }
        long total = 0;

        // r7-S1：自开事务遵从会话隔离级别——原裸调致 MySQL local_infile=OFF 回退路径
        // 丢弃 isolationLevel（与 BulkCopy 分支同族，r6 只修了前者）
        DbTransaction tran = transaction
            ?? await conn.BeginTransactionAsync(ctx.IsolationLevel, ct).ConfigureAwait(false);
        bool ownsTransaction = transaction is null;
        Exception? primaryException = null;
        // R1：提交尝试标志——只有 CommitAsync 自身失败才做"跳过回滚"裁决；
        // 批执行失败时提交从未发生，必须照常回滚（旧代码把两种异常混在一起，
        // 会把执行失败误判为"服务端已终止事务"而跳过回滚）
        bool commitAttempted = false;
        try
        {
            // v4.1：BindInsertToBatch 直接写入 batchCmd，不再需要 rowCommand scratch
            total = await ExecuteBatchesAsync(
                conn, tran, entities, effectiveBatchSize, columnCount,
                quotedTable, quotedColumns, binder, valuesBinder, metadata.InitInsertParameters,
                commandTimeoutSeconds, typeof(T).Name, ct).ConfigureAwait(false);
            if (ownsTransaction)
            {
                commitAttempted = true;
                await TransactionCleanup.CommitWithTimeoutAsync(tran, commandTimeoutSeconds, ct: ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            primaryException = exception;
            // R1/T3：裁决只针对提交失败；批执行失败一律回滚。回滚本身有界
            // （TransactionCleanup.DefaultRollbackTimeoutSeconds）。
            // A3（2026-11-24）：方言必须显式声明——无方言版已删除。本骨架当前唯一调用方是
            // MySqlProvider（PG 走 Binary COPY，SQLite 走 RowPreparedBulkInsert）。若未来新增
            // 网络方言复用点，在此显式传该方言；SQLite 绝不可走本路径（BUSY 的 COMMIT 失败
            // 保留活动事务，跳过回滚会让写锁持有到连接释放）。
            if (ownsTransaction
                && (!commitAttempted
                    || !TransactionCleanup.TrySkipRollbackAfterCommitFailure(
                        SqlDialect.MySql, exception)))
            {
                // D3（2026-12-03）：回滚传 CancellationToken.None——与 DataSession 事务路径的
                // H1 修复同口径。原传调用方 ct，取消触发的批失败会让回滚自身被取消（记
                // RollbackCancelledException 后即弃），服务端事务悬置到连接归还并持续持锁。
                // 回滚只受秒级超时约束，不受调用方取消影响。
                await TransactionCleanup.RollbackPreservingAsync(
                    tran, exception, commandTimeoutSeconds, ct: CancellationToken.None).ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (ownsTransaction)
                await TransactionCleanup.DisposeTransactionPreservingAsync(tran, primaryException,
                    "PalORM.TransactionCleanupException").ConfigureAwait(false);
        }
        return total;
    }

    /// <summary>单批 INSERT 语句的同步构建入口（2026-10-07 修复拆出）——stackalloc 缓冲
    /// 生命周期收到本方法调用帧内。<see cref="ExecuteBatchesAsync{T}"/> 是 async 方法，
    /// span 不能跨 await 存活（多批场景第二批构建发生在首批 await 后，状态机恢复后栈缓冲
    /// 失效，Release 下 Memmove NRE）；本方法同步执行完毕即产出字符串，缓冲不外泄。
    /// <para>PERF-004 语义不变：VSB 起始于 512 字符栈缓冲，超出由 ArrayPool 兜底，
    /// 单 VSB 顺序写后只产出一份最终字符串。</para></summary>
    private static string BuildBatchSql(
        string quotedTable, string quotedColumns, int batchLength, int columnCount)
    {
        Span<char> sqlBuffer = stackalloc char[512];
        var sb = new ValueStringBuilder(sqlBuffer);
        try
        {
            AppendInsertStatement(ref sb, quotedTable, quotedColumns, batchLength, columnCount);
            return sb.ToString();
        }
        finally { sb.Dispose(); }
    }

    /// <summary>把完整 INSERT 语句（前缀 + VALUES 段）写入 <paramref name="sb"/>（PERF-004，2026-09-23）。
    /// <para>原实现四层分配：<c>string[batchLength]</c> + 每行小串 + <c>string.Join</c> 大串 +
    /// 插值再一份大串（20 列 1000 行瞬时约 830KB，其中约一半落 LOH）。单 VSB 顺序写后只产出一份
    /// 最终字符串。占位符形态与旧实现逐字一致（行内 <c>(@p0, @p1)</c>、行间 <c>, </c>）。</para>
    /// <para>占位符恒为 <c>@pN</c>（多值路径三方言共用，与 ParameterNameCache 的预建名对齐）；
    /// 下标 5 位上限由入口守卫（ITM-668）。</para>
    /// <para>B6 落地（2026-10-12）：internal 化——BulkMerge 默认键批量化复用同一 VALUES
    /// 构造器（追加 RETURNING 后缀），避免第三份逐字拷贝。</para></summary>
    internal static void AppendInsertStatement(
        ref ValueStringBuilder sb, string quotedTable, string quotedColumns,
        int batchLength, int columnCount)
    {
        sb.Append("INSERT INTO ");
        sb.Append(quotedTable);
        sb.Append(" (");
        sb.Append(quotedColumns);
        sb.Append(") VALUES ");
        for (int row = 0; row < batchLength; row++)
        {
            if (row > 0) sb.Append(", ");
            sb.Append('(');
            int parameterOffset = row * columnCount;
            for (int column = 0; column < columnCount; column++)
            {
                if (column > 0) sb.Append(", ");
                sb.Append('@');
                sb.Append('p');
                sb.Append(parameterOffset + column);
            }
            sb.Append(')');
        }
    }

    /// <summary>分批执行 INSERT——批大小受 effectiveBatchSize 与参数上限钳制。
    /// 行参数暂存命令在批间复用（原实现每行新建一个 DbCommand，1 万行即 1 万次分配）。
    /// v4.0 性能优化：DbCommand 跨批次复用（Parameters.Clear + CommandText 更新），
    /// 避免 N 批次 × 1 次 CreateCommand 分配。占位符预构建改用 ValueStringBuilder。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:MethodsShouldNotHaveTooManyParameters",
        Justification = "批量执行参数多但全是必要--连接/事务/命令/实体集合/binder/quoter/cancellationToken "
            + "都是 ADO.NET 批量骨架的必然组件，聚合成对象会引入跨方法状态传递。已抽出 ProbeBinderAsync "
            + "+ AppendInsertStatement 减少方法主体复杂度。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "v4.6 参数复用增加满批/末批分支，逻辑紧凑不宜拆分。")]
    private static async Task<long> ExecuteBatchesAsync<T>(
        DbConnection conn, DbTransaction tran,
        IReadOnlyList<T> entities, int effectiveBatchSize, int columnCount,
        string quotedTable, string quotedColumns,
        Action<DbCommand, object, int> binder,
        Action<DbParameter[], object, int>? valuesBinder,
        Action<DbParameter[], int>? initInsertParameters,
        int commandTimeoutSeconds, string typeName, CancellationToken ct,
        Action<DbCommand>? normalizeParameters = null) where T : class, new()
    {
        long total = 0;
        DbCommand batchCmd = conn.CreateCommand();
        string? lastBatchSql = null;
        int lastBatchLength = -1;
        // v4.6：满批参数池 -- 首次分配后跨批复用，只改 Value 不 CreateParameter
        DbParameter[]? paramPool = null;
        Exception? batchCommandException = null;
        try
        {
            batchCmd.Transaction = tran;
            batchCmd.CommandTimeout = commandTimeoutSeconds;

            for (int start = 0; start < entities.Count; start += effectiveBatchSize)
            {
                int end = Math.Min(start + effectiveBatchSize, entities.Count);
                int batchLength = end - start;
                // B12（2026-10-01 全 API 逐项轮）：池可用（已建）时所有批走池前缀路径——
                // 末批不再 Clear 后逐行重建 R×cols 个参数；池未建时仅满批建池
                // （首批即非满批的单批小数据保持老路径，避免小批白建满批规格池）。
                bool poolUsable = valuesBinder is not null
                    && (paramPool is not null || batchLength == effectiveBatchSize);

                // CommandText 仅在批大小变化时重建（首批 + 末尾不满批时）。
                // 2026-10-07 修复：构建缓冲的 stackalloc 原声明在 async 方法体内（PERF-004
                // 提到批循环外），多批场景下第二批的构建发生在首批 await 之后——状态机恢复后
                // 栈缓冲已失效，Release 下 Memmove NRE（ITM-883 满批用例在 CI 实锤；Debug
                // 不炸纯属栈布局运气，单批场景构建全在首个 await 前故一直潜伏）。修复＝构建
                // 收进同步静态方法，缓冲生命周期收到单次调用帧，天然不跨 await。
                if (batchLength != lastBatchLength)
                {
                    lastBatchSql = BuildBatchSql(quotedTable, quotedColumns, batchLength, columnCount);
                    lastBatchLength = batchLength;
                }
                batchCmd.CommandText = lastBatchSql;

                if (poolUsable)
                {
                    // v4.6：满批参数复用路径
                    if (paramPool is null)
                    {
                        // 首次满批：预分配 + Add 到 batchCmd
                        int poolSize = effectiveBatchSize * columnCount;
                        paramPool = new DbParameter[poolSize];
                        for (int i = 0; i < poolSize; i++)
                        {
                            var p = batchCmd.CreateParameter();
                            p.ParameterName = ParameterNameCache.GetName(i);
                            batchCmd.Parameters.Add(p);
                            paramPool[i] = p;
                        }
                        // B21（2026-10-01）+ C1（2026-12-03）：按行步长一次性初始化整池所有行的 DbType；
                        // null（旧生成器程序集）时其 BindInsertValues 自写 DbType 的旧形态。
                        InitializeParameterPoolRows(initInsertParameters, paramPool, effectiveBatchSize, columnCount);
                    }
                    // B12（2026-10-01 全 API 逐项轮）：末批复用池前缀——集合裁剪到本批需要数
                    // （池前缀位序恒与 @pN 对齐，池容量 ≥ 本批需要数；ITM-785：短批恒为末次
                    // 迭代，裁剪后不会再回满批）。原实现末批 Clear + 逐行 binder 重建 R×cols 个
                    // 参数对象。满批间 needed == Count，循环零进入。
                    int neededParameters = batchLength * columnCount;
                    // PARAM-REUSE-OK[pool:paramPool] 裁剪只移除池尾实例，保留的前缀实例不变（valuesBinder 只改其 Value）
                    for (int i = batchCmd.Parameters.Count - 1; i >= neededParameters; i--)
                        batchCmd.Parameters.RemoveAt(i);
                    // valuesBinder 只改 Value，不 Clear/Add
                    for (int row = 0; row < batchLength; row++)
                        valuesBinder!(paramPool, entities[start + row], row * columnCount);
                }
                else
                {
                    // 无 valuesBinder（旧模型程序集）或首批即非满批（单批小数据）：走老路径
                    // PARAM-REUSE-OK[noautoprep] 该路径可达方言均无语句准备缓存：PG 走 Binary COPY、
                    // MySQL 走 ODku/BulkCopy、SQLite 无 auto-prepare；新程序集仅单批时进入（无复用）
                    batchCmd.Parameters.Clear();
                    for (int row = 0; row < batchLength; row++)
                    {
                        int parameterOffset = row * columnCount;
                        binder(batchCmd, entities[start + row], parameterOffset);
                    }
                }

                // 列数校验
                if (batchCmd.Parameters.Count != batchLength * columnCount)
                    throw new InvalidOperationException(
                        $"Type '{typeName}' generated {columnCount} insert columns but " +
                        $"{batchCmd.Parameters.Count} parameters after binding {batchLength} rows.");

                // F20：批量骨架执行前补齐方言归一（PG COPY 回退路径的 DateTime 归一在此）
                normalizeParameters?.Invoke(batchCmd);
                total += await batchCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            batchCommandException = exception;
            throw;
        }
        finally
        {
            await BulkOperationFramework.DisposePreservingAsync(batchCmd, batchCommandException,
                "PalORM.CommandCleanupException").ConfigureAwait(false);
        }
        return total;
    }

    /// <summary>C1（2026-12-03）：按行步长初始化多行参数池全部行的 DbType 提示。</summary>
    internal static void InitializeParameterPoolRows(
        Action<DbParameter[], int>? initRow, DbParameter[] pool, int rowCount, int paramsPerRow)
    {
        if (initRow is null) return;
        for (int r = 0; r < rowCount; r++)
            initRow(pool, r * paramsPerRow);
    }
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>多值 INSERT 批量骨架的 provider 能力 + 批次配置聚合——消除 9 参参数列表（S107）。
/// 每次调用 new 一个；批量内部多次复用。</para>
/// <para><b>ITM-785(r21) 说明</b>：<see cref="CreateParameter"/> 执行内核当前不消费
/// （v4.6 参数复用路径改用 batchCmd.CreateParameter）——保留是公共契约（第三方
/// Provider 传递参数工厂的既有形态），构造点仍要求非 null。</para>
/// <para><b>可见性</b>：Provider 内部 API；7.0 改 internal，消费方不要依赖。</para></summary>
/// <param name="BatchSize">每批行数（调用方按 Provider 上限钳制后的值）。</param>
/// <param name="MaxParametersPerStatement">单条语句参数上限（每行参数数 × 行数不得超过）。</param>
/// <param name="QuoteIdentifier">标识符引用函数（方言相关）。</param>
/// <param name="CreateParameter">参数工厂（历史契约；执行内核当前不消费，构造点仍要求非 null）。</param>
/// <param name="CommandTimeoutSeconds">批量命令超时（秒，0 = 无限等待）。</param>
/// <param name="IsolationLevel">自开事务的隔离级别（SQLite 单一隔离模型传默认无语义差异）。</param>
/// <param name="NormalizeParameters">批量命令执行前的方言参数归一回调（null = 无需归一）。</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct BulkContext(
    int BatchSize,
    int MaxParametersPerStatement,
    Func<string, string> QuoteIdentifier,
    Func<string, object?, DbParameter> CreateParameter,
    int CommandTimeoutSeconds,
    System.Data.IsolationLevel IsolationLevel = System.Data.IsolationLevel.ReadCommitted,
    // F20（2026-12-04，P1-16）：批量命令执行前的方言参数归一回调
    // （IDbProvider.NormalizeCommandParameters）。单条 CRUD 的执行叶子一直调用它，批量骨架
    // 原先不调用——PG 的日期时间归一在 COPY 回退路径（本骨架）被绕过。
    // null 表示该 Provider 无需归一（接口默认无操作）。
    Action<DbCommand>? NormalizeParameters = null);  // r7-S1：自开事务隔离级别透传（SQLite 单一隔离模型传默认无语义差异）
