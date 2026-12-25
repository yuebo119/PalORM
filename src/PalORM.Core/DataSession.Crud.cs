using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace PalORM;

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    /// <summary>创建查询构建器——每次调用创建新的 struct QueryBuilder（值类型）。
    /// <para><b>为什么是 struct</b>: 避免每次查询的堆分配。高 QPS 场景(10K+)每秒省 ~2MB 堆分配。</para>
    /// <para><b>为什么每次新建</b>: GORM #7437——条件残留在构建器实例上导致数据错误。全新构建器保证条件隔离。</para>
    /// <para>自动附加: 租户过滤([TenantAware])、软删除过滤([SoftDelete])；会话事务在执行时解析。</para>
    /// <para>ITM-774(r21)：本 doc 原悬空在 DataSession.cs 的 IgnoreFilters 之上（孤儿注释，
    /// 编译产物把两个 summary 并列到 IgnoreFilters 节点）——已迁回方法本体。</para></summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "S2696",
        Justification = "G04：per-T 过滤条件文本缓存（SqlSlots<T> 静态槽），与既有 SqlSlots 缓存族同形态；"
            + "会话单活动操作契约下无并发写竞争。")]
    public QueryBuilder<T> From<T>() where T : class, new()
    {
        _operationState.EnsureAvailable();

        // v3.1：单次 Volatile.Read 复用——替代三次独立属性访问（每个属性各自触发 fence）。
        // 单查询固定开销下降 ~2 次内存屏障（与 state 快照合并方案一致）。
        // P1-2（2026-10-12 全量重读）：三查合一——合并视图 EntityInfo 一次取回工厂/表名/列名。
        // 刀1（2026-10-13）：命中每类型静态缓存后零字典查找（未注册首查不缓存，
        // 精确错误消息仍走 ThrowFromNotRegistered 兼容层）。
        EntityInfoCache.TypedEntityEntry<T> entry;
        if (EntityInfoCache.GetTyped<T>() is not { } cachedEntry)
        {
            PalORM_Runtime.RuntimeRegistryState state = PalORM_Runtime.CurrentState;
            if (!state._entityInfo.TryGetValue(typeof(T), out EntityRuntimeInfo? loaded))
                ThrowFromNotRegistered<T>(state);
            entry = EntityInfoCache.Store<T>(loaded);
        }
        else
        {
            entry = cachedEntry;
        }
        EntityRuntimeInfo info = entry.Info;
        Func<DbDataReader, T> typedFactory = entry.RowFactory ?? (Func<DbDataReader, T>)info.RowFactory;
        string tableName = info.TableName;
        IReadOnlyList<string> columnNames = info.ColumnNames;

        // v5.6：读连接提供者从实例字段取——会话级复用（含 ReadSessionSetupSql 与 Provider
        // 初始化钩子），且方法组不在此处新建闭包。
        // W1（深挖轮 2026-10-14）：惰性 ??=——主连接写操作（Insert/Update/Delete/事务族）
        // 不经 From<T>()，读路由委托不构造；首个 From<T>() 时初始化，此后每会话恰一份。
        _readConnProvider ??= AcquireReadConnectionAsync;
        _readConnReturner ??= ReleaseOrDiscardReadConnectionAsync;
        // A9：读查询命令复用槽——惰性创建（并行读作用域内并发 From<T>() 的竞态只会各建
        // 一个空槽：引用写原子、败者被 GC；槽在该作用域内禁用晋升、永无命令可漏）。
        _querySlot ??= new ReusableQuerySlot(TProvider.PrepareReusedCommands);
        var builder = new QueryBuilder<T>(new QueryBuilderContext<T>(
            _conn,
            new QueryBuilderServices<T>(
                TProvider.Dialect, typedFactory, _interceptors,
                TProvider.CreateParameter, TProvider.QuoteIdentifier,
                _operationState, null, _options.CommandTimeout,
                _isolationLevel,  // r5-S2：会话隔离级别透传（WithIsolationLevel 经门禁修改）
                TProvider.CreateArrayParameter,  // P0-2：WhereIn 的数组形态（Provider 无数组能力时接口默认 null → 占位符回退）
                Session: this,  // S3b：执行期懒取弹性执行器，From<T> 不再提前物化
                ResilienceGeneration: ResilienceGeneration,
                OptionsSnapshot: _options,
                IsTransient: ProviderDelegates.IsTransient,
                MarkConnectionStateUnknown: ProviderDelegates.MarkStateUnknown,
                SyncRowRead: PreferSynchronousRowRead,
                SyncIo: TProvider.PreferSynchronousIo,
                // D1（2026-12-03）：批分页 COUNT 参数拷贝走 Provider 特化（保留 NpgsqlDbType 等
                // 扩展类型）——默认三件套会把 PG 数组参数退化为 Unknown，COUNT 与页查询过滤不一致。
                CopyParameter: TProvider.CopyParameterValue,
                CreateTypedArrayParameter: TProvider.CreateTypedArrayParameter,
                ApplyTypeHint: TProvider.ApplyParameterTypeHint),
            tableName, columnNames, _readConnProvider,
            _options.ValidateQueryColumnOrder, _readConnInvalidator,
            _readConnReturner, _querySlot,
            MapQueryColumnsByName: _options.MapQueryColumnsByName));

        // ITM-866（r23）：租户值与过滤开关单次快照贯穿——原实现三次读 live 字段，
        // 并发 WithTenant 在读间穿插时过滤参数可能跨租户。引用读原子，快照后过滤与作用域
        // 由同一定型值构成，builder 局部永不漂移。
        object? tenantId = _tenantId;
        bool ignoreFilters = _ignoreFilters;

        // 自动附加默认过滤（软删/租户）——统一走 DefaultFilter 子句类别，
        // 与用户 WHERE 组恒 AND 组合，OrWhere 无法绕过（ITM-401）
        // P1-2：能力标志取合并视图（与上方元数据同一 state 快照，单快照纪律不破坏）
        EntityFeatures features = info.Features;
        // J01/J02（2026-12-12）：默认过滤从子句链迁到构建态字段（原 G3 共享链头节点已移除）——
        // WHERE 段按当前 FROM 源生成，存在 JOIN 时按主表名限定；Join 注入的租户过滤复用同一
        // 参数名（@__tenant0）。软删节点无法限定列名，是 ambiguous column 的结构根因。
        builder._sessionTenantId = tenantId;
        builder._sessionIgnoreFilters = ignoreFilters;
        if (!ignoreFilters && (features & EntityFeatures.SoftDelete) != 0)
            builder._softDeleteFilterCondition = SqlSlots<T>.SoftDeleteFilter ??=
                $"{TProvider.QuoteIdentifier(PalORM_Runtime.SoftDeleteColumnOrDefault(typeof(T)))} IS NULL";
        if (tenantId is not null && !ignoreFilters && (features & EntityFeatures.TenantAware) != 0)
        {
            // S5：条件文本静态、参数对象单次创建——原 FormattableStringFactory + 格式化
            // 缓存查找 + 参数表每次租户查询都白付一遍。
            // J01：条件由 WHERE 段生成（JOIN 下按主表限定）；参数计数增量与旧单参 DefaultFilter
            // 子句逐位一致——@__tenant0 占 1 位，用户 @pN 起始编号不变。
            // G04（2026-12-14）：条件文本按实体列名缓存在 SqlSlots<T>，不再用 Provider 级常量。
            builder._tenantFilterCondition = SqlSlots<T>.TenantFilter ??=
                $"{TProvider.QuoteIdentifier(PalORM_Runtime.TenantColumnOrDefault(typeof(T)))} = {_tenantParameterName}";
            builder._parameterCount += 1;
        }
        return builder;
    }

    /// <summary>P1-2：合并视图未命中时的冷路径——按旧三查次序复现原有精确错误消息
    ///（未注册类型报 "is not registered"、[Projection] 类型报 "has no [Table]"）。
    /// 热路径不经过本方法；消息兼容层，防既有调用方依赖异常文本。</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowFromNotRegistered<T>(PalORM_Runtime.RuntimeRegistryState state)
        where T : class, new()
    {
        if (!state._rowFactories.TryGetValue(typeof(T), out _))
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' is not registered. Add [Table] attribute.");
        if (!state._tableNames.TryGetValue(typeof(T), out _))
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no [Table] attribute.");
        throw new InvalidOperationException(
            $"Type '{typeof(T).Name}' has no generated column metadata.");
    }

    // ─── CRUD ────────────────────────────────────────────

    /// <summary>插入实体，返回带自增 ID 的实体；零可插入列在访问数据库前明确失败。
    /// <para><b>跨方言差异</b>: PG/SQLite 经 RETURNING 返回完整行——含 DB 默认值与 [Computed] 列；
    /// MySQL 无 RETURNING，仅回填自增 ID，其余属性保持传入值。需要 DB 计算列的最新值时请在插入后 GetAsync 重查。</para>
    /// <para><b>回填契约</b>: 三方言下传入实体的自增 ID 均被回填（可安全继续使用原引用）；
    /// 但 DB 默认值/[Computed] 列只存在于返回实例（PG/SQLite）——两者不是同一对象。</para>
    /// <para><b>PL-3 无读返回形态</b>: 显式主键（AutoIncrement=false）且全部列可插入、
    /// 无转换器/OwnedJson 的实体，插入值即行值——走纯 INSERT 不读返回（生成器静态判定
    /// InsertNoReturning），返回传入实体本身（同一引用）；此形态下没有任何属性被 DB 改写，
    /// 与读回恒等，仅省去读返回往返。</para>
    /// <para><b>租户契约</b>（ITM-599）：Insert/BulkInsert/BulkMerge 路径<b>不附加租户 WHERE</b>
    /// （写入路径不需要过滤——租户隔离在写入时由实体的 <c>tenant_id</c> 列值承载）。
    /// 调用方必须确保 [TenantAware] 实体的 <c>tenant_id</c> 属性已赋值——NOT NULL 列约束在
    /// DB 层兜底拒绝未赋值写入，但应用层应通过 WithTenant 设置会话上下文并在构造实体时填值。</para></summary>
    public ValueTask<T> InsertAsync<T>(T entity, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(entity);
        // step16-P1：非 async 入口预热操作归属标记（调用方 EC 持久，体内 Enter 守卫命中免写）；
        // 门禁见 PrewarmCurrentOperationOwner——仅本会话已完成过操作后预热，防 EC 链累积
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return InsertCoreAsync(entity, null, ct);
    }

    // ─── 单行 CRUD 命令与参数复用（PL-2，2026-09-24）────────────────────
    //
    // 动机：单行 Insert/Update 原先每次调用新建 DbCommand + 每列 CreateParameter。
    // 实测同产品内部的池化路径 1.41 µs/行，单行 API 路径 9.9 µs/行（7 倍）；
    // 落后于手写地板的 TxHundredInserts 4.40× / TxRollback 3.83× 就在这一层。
    //
    // 收益来自哪一半：三方交替 A/B（SQLite t2000）——
    //   只缓存参数、不缓存命令：TxHundredInserts 960 µs / 改前 969 µs（无收益），
    //   分配 223055 vs 254628 B（只回收 12%）
    //   命令 + 参数都缓存：TxHundredInserts 549 µs、分配 154666 B（回收 39%）
    // 即**命令的新建与释放才是大头**，只池化参数几乎白做。
    //
    // 为什么必须惰性晋升（第 3 次调用才缓存命令）：缓存命令意味着"命令只随会话释放"，
    // 而 DataSession 构造时接管所接收连接的所有权——"一条外部连接配多个一次性会话"的用法
    // （PerfHub 的每操作一会话正是如此）无法调用 DisposeAsync，那会把共享连接一起关掉。
    // 无条件缓存命令时该用法每次操作泄漏一个未释放的命令（原生语句句柄 + 终结器），
    // 实测并发混合负载慢 4.84×（40380 vs 8335 µs，三轮交替每臂 6 跑）。
    // 阈值 3 让"每操作一个抛弃式会话"永远不进缓存（既不泄漏也不退回原性能），
    // 而真正复用会话的用法（100/500 次连续写）从第 3 次起拿到全部收益。
    //
    // 为什么能复用：同 (实体类型, 操作) 的语句与参数名/序/类型逐位相同，变的只有值；
    // 会话写路径由 SessionOperationState 单活动操作门禁串行化，不存在并发复用同一命令。
    //
    // 为什么池由首次按原绑定路径摘出：名/类型/精度与逐行 BindInsert/BindUpdate 逐位
    // 一致，不为复用另写一套"参数长什么样"的规格（与 ExecuteBulkUpdatePooledAsync
    // 的 probe 取池同范式，且该路径早已用同一 SQL + BindUpdateValues(offset=0) 逐行执行）。
    //
    // 为什么 Update 排除租户实体：BindDefaultFilterParameters 每次调用新加一个租户参数，
    // 复用会让参数集合无界增长；且 _tenantId 可经 WithTenant 中途变更。租户实体走原路径。
    //
    // PL-2 扩展（2026-09-25）：GetByKey 单行读走同一惰性晋升模式（TryAcquireGetByKeyCommand）。
    // 读路径无 WAL 提交成本，命令新建/释放 + 驱动重编译在每操作里占比更高（GetAsync P/ADO
    // 1.19、分配 +90%，2026-09-24 批）；租户实体与防御性参数数 ≠ 1 的形态走新建路径。

    /// <summary>同一 (实体类型, 操作) 第几次调用才开始缓存命令——低于此次数走新建路径。</summary>
    private const int CommandReusePromotionThreshold = 3;

    /// <summary>F07（2026-12-04）：本会话的命令晋升次数（测试观测点）——交替实体负载下
    /// 应只随 (实体类型数 × 槽位首次) 增长，而非随调用次数增长。实例字段而非进程级静态：
    /// 晋升是每会话的槽状态，进程级计数会跨并行测试污染。写路径由单活动操作门禁串行化，
    /// 无需原子操作。</summary>
    private int _reusableCommandPromotions;

    /// <summary>F07 测试观测：本会话累计晋升次数。</summary>
    internal int ReusableCommandPromotionCount => _reusableCommandPromotions;

    /// <summary>P01 测试观测：全部 CRUD 复用槽是否已清空（WithTenant 失效断言）。</summary>
    internal bool CrudReuseSlotsEmptyForTests
        => !_reusableInsert.HasPromoted && !_reusableUpdate.HasPromoted
            && !_reusableGetByKey.HasPromoted && !_reusableDelete.HasPromoted
            && !_reusableUpsert.HasPromoted && !_reusableSoftDelete.HasPromoted;

    /// <summary>会话级单行 INSERT 的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableInsert = new();

    /// <summary>会话级单行 UPDATE 的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableUpdate = new();

    /// <summary>会话级单行按主键读（GetAsync）的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableGetByKey = new();

    /// <summary>会话级单行物理删除（DeleteAsync）的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableDelete = new();

    /// <summary>S5：单行 UPSERT（SaveAsync 非默认键）的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableUpsert = new();

    /// <summary>S5：软删除（DeleteAsync [SoftDelete]）的命令/参数复用槽（F07：双槽 LRU）。</summary>
    private readonly ReusableCrudCommandSlot _reusableSoftDelete = new();

    /// <summary>INSERT / UPDATE / GetByKey / Delete / UPSERT / SoftDelete 各自已服务过的同形态操作数（惰性晋升的判据）。</summary>
    private int _insertWriteOps;

    private int _updateWriteOps;

    private int _getByKeyReadOps;

    private int _deleteWriteOps;

    private int _upsertWriteOps;

    private int _softDeleteWriteOps;

    /// <summary>可复用写命令：命令本体 + 从首次绑定摘出的参数池（与命令参数集合持有同一批对象）。
    /// <para><see cref="KeyConverter"/> 仅 GetByKey 槽使用：生成器发射的单键转换委托
    /// （<c>ConvertDeleteKey</c>，与 BindDelete 的 @p0 值同一真源），命中时经它就地写键参数
    /// Value（C3，2026-10-11——原 keyProbe 探针命令形态退役，每调用省一次 CreateParameter）。</para></summary>
    private sealed record ReusableCrudCommand(
        Type EntityType,
        DbCommand Command,
        DbParameter[] Pool,
        Func<object, object?>? KeyConverter = null)
    {
        /// <summary>该命令当前已应用的事务/超时/文本。命中路径据此跳过驱动属性读取；
        /// 三者的唯一写入口是 <see cref="ApplyReusableCommandState(ReusableCrudCommand, DbTransaction?, string)"/>
        /// 与晋升初始化。</summary>
        internal DbTransaction? AppliedTransaction;
        internal int AppliedTimeoutSeconds = int.MinValue;
        internal string? AppliedCommandText;
        /// <summary>C5（2026-12-03）：主键编译期是否为无转换器的 long。</summary>
        internal bool IsIdentityLongKey;
        /// <summary>P01（2026-12-25）：槽键的租户过滤位——不同过滤开关状态不串槽
        ///（SQL 文本已按该位拼入 tenant_id = @__tenant0）。</summary>
        internal bool TenantFiltered;
        /// <summary>P01：Pool 中行/键参数的数量（不含末位租户参数）——命中时据此校验固定布局。</summary>
        internal int BaseParameterCount;
    }

    /// <summary>从已按原路径绑定的命令摘出参数对象池。</summary>
    private static DbParameter[] SnapshotParameterPool(DbCommand cmd)
    {
        int count = cmd.Parameters.Count;
        DbParameter[] pool = new DbParameter[count];
        for (int i = 0; i < count; i++)
            pool[i] = cmd.Parameters[i];
        return pool;
    }

    /// <summary>F07/A02（2026-12-04）：双槽 LRU 命令复用槽——形态键 = 实体类型。
    /// <para><b>为什么是两槽</b>：原单槽在 A/B 两实体交替的负载下每次都不匹配 →
    /// 每次调用都晋升重建命令并 Dispose 旧槽（"交替抖动"，每次重建含 CreateParameter ×N
    /// 与驱动侧语句缓存淘汰）。两槽覆盖最常见的双实体交替，第三个实体进入时淘汰
    /// 最久未命中的槽。槽只在会话的单活动操作门禁内访问，无需锁。</para>
    /// <para>形态键只取实体类型（与单槽同口径）：同实体的不同形态（软删护栏/租户过滤/
    /// RETURNING）由 <see cref="ApplyReusableCommandState(ReusableCrudCommand, DbTransaction?, string)"/> 在命中时按当前命令文本重设，
    /// 参数集合形态由生成物对同实体的绑定形态唯一决定。</para></summary>
    private sealed class ReusableCrudCommandSlot
    {
        private ReusableCrudCommand? _recent;
        private ReusableCrudCommand? _previous;

        /// <summary>按实体类型与租户过滤位取槽内命令；命中即提升为最近使用。</summary>
        internal ReusableCrudCommand? Acquire(Type entityType, bool tenantFiltered)
        {
            if (_recent is { } recent && Matches(recent, entityType, tenantFiltered))
                return recent;
            if (_previous is { } previous && Matches(previous, entityType, tenantFiltered))
            {
                _previous = _recent;
                _recent = previous;
                return previous;
            }
            return null;
        }

        private static bool Matches(ReusableCrudCommand command, Type entityType, bool tenantFiltered)
            => command.EntityType == entityType && command.TenantFiltered == tenantFiltered;

        /// <summary>P01 测试观测点：槽内是否存在已晋升命令。</summary>
        internal bool HasPromoted => _recent is not null || _previous is not null;

        /// <summary>发布新晋升的命令；返回被淘汰（最久未用）的旧槽——调用方负责释放。</summary>
        internal ReusableCrudCommand? Publish(ReusableCrudCommand command)
        {
            ReusableCrudCommand? evicted = _previous;
            _previous = _recent;
            _recent = command;
            return evicted;
        }

        /// <summary>清空两槽（不释放命令——调用方为退役路径：命令状态不可信，交 GC）。</summary>
        internal void Clear()
        {
            _recent = null;
            _previous = null;
        }

        /// <summary>取出全部槽并清空（会话释放/清空诊断路径）。</summary>
        internal void Drain(List<ReusableCrudCommand> target)
        {
            if (_recent is { } recent) target.Add(recent);
            if (_previous is { } previous) target.Add(previous);
            _recent = null;
            _previous = null;
        }
    }

    /// <summary>晋升命令首次执行前的服务端预编译（仅 <see cref="IDbProvider.PrepareReusedCommands"/>
    /// 为 true 的方言）。预编译是优化而非契约：失败后按未预编译形态执行，真正的连接/语句错误
    /// 由执行路径原样上报。</summary>
    private static ValueTask PreparePromotedCommandAsync(
        DbCommand command, bool needsPrepare, CancellationToken ct)
        => needsPrepare && !command.CommandText.AsSpan().Contains(';')
            ? PreparePromotedCommandCoreAsync(command, ct)
            : default;

    private static async ValueTask PreparePromotedCommandCoreAsync(DbCommand command, CancellationToken ct)
    {
        try
        {
            await command.PrepareAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _ = exception;
        }
    }

    /// <summary>B05：晋升入参包——收进单一值类型，避免 S107（方法参数上限 7）。</summary>
    private readonly record struct ReusablePromotionContext(
        ReusableCrudCommandSlot Slot,
        Type EntityType,
        string CommandText,
        DbTransaction? ActiveTransaction,
        Func<DbCommand> CreateCommand,
        Action<DbCommand> BindNew,
        Func<object, object?>? KeyConverter,
        bool IsIdentityLongKey,
        bool TenantFiltered = false);

    /// <summary>B05（2026-12-12 缺陷 S7）：六个 TryAcquire*Command 共用的晋升尾部——
    /// 「计数→阈值→新建+绑定→发布→淘汰释放→needsPrepare」同构段单点化（原六份逐字复制，
    /// 修一处漏一处的温床）。各入口保留 binder 门禁、Acquire 快路径与键转换差异，以委托
    /// 与槽引用注入；晋升为低频路径，每次一次委托分配可忽略。</summary>
    private DbCommand? PromoteReusableCrudCommand(
        ReusablePromotionContext context, ref int servedOps, out bool needsPrepare)
    {
        needsPrepare = false;
        servedOps++;
        if (servedOps < CommandReusePromotionThreshold)
            return null;

        DbCommand cmd = context.CreateCommand();
        cmd.CommandText = context.CommandText;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        try
        {
            context.BindNew(cmd);
        }
        catch
        {
            // ITM-867：晋升绑定器抛异常时新建命令未注册为会话所有，释放后再抛。
            cmd.Dispose();
            throw;
        }
        var promoted = new ReusableCrudCommand(
            context.EntityType, cmd, SnapshotParameterPool(cmd), context.KeyConverter)
        {
            AppliedTransaction = context.ActiveTransaction,
            AppliedTimeoutSeconds = _commandTimeoutSeconds,
            AppliedCommandText = context.CommandText,
            IsIdentityLongKey = context.IsIdentityLongKey,
            TenantFiltered = context.TenantFiltered,
            BaseParameterCount = cmd.Parameters.Count - (context.TenantFiltered ? 1 : 0),
        };
        ReusableCrudCommand? evicted = context.Slot.Publish(promoted);
        // F07：晋升计数 + 淘汰槽释放（只清本槽，F07 P1-05 修过槽位互换）。
        _reusableCommandPromotions++;
        try
        {
            evicted?.Command.Dispose();
        }
        catch
        {
            context.Slot.Clear();
            cmd.Dispose();
            throw;
        }
        needsPrepare = TProvider.PrepareReusedCommands;
        return cmd;
    }

    /// <summary>P01（2026-12-25）：租户参数固定布局校验与就地写值——命中复用槽时要求
    /// Pool 长度 == 行/键参数数 + (tenantFiltered ? 1 : 0)，不符返回 false（视为未命中走
    /// 新建/重建路径）；tenantFiltered 时末位 Pool[^1] 即 @__tenant0（object 引用赋值，
    /// 不新增参数对象、不触碰参数集合）。</summary>
    private bool TryPrepareTenantSlot(
        ReusableCrudCommand reusable, int baseParameterCount, bool tenantFiltered)
    {
        int expected = baseParameterCount + (tenantFiltered ? 1 : 0);
        if (reusable.Pool.Length != expected)
            return false;
        if (tenantFiltered)
            reusable.Pool[^1].Value = _tenantId;
        return true;
    }

    /// <summary>取可复用的单行 INSERT 命令并把实体绑到参数池。
    /// <para>前 <see cref="CommandReusePromotionThreshold"/>-1 次返回 null，调用方走新建路径
    /// （命令随操作释放，不泄漏）；第 <see cref="CommandReusePromotionThreshold"/> 次建池并晋升，
    /// 之后只走 <see cref="CrudBindings.BindInsertValues"/> 写 Value（零 CreateParameter）。</para>
    /// <para>B06 前程序集未发射 BindInsertValues 时恒返回 null，调用方回退逐行新建命令。</para>
    /// <para><paramref name="commandText"/> 由调用方按 PL-3/RETURNING 形态算好传入（单一真源，
    /// 与新建路径同文本）；本方法只负责复用判定与绑定。</para>
    /// <para>返回的命令归会话所有（会话释放时统一 Dispose），调用方不得释放。</para></summary>
    private DbCommand? TryAcquireInsertCommand<T>(
        string commandText, CrudPlan plan, T entity, ref int servedOps, DbTransaction? activeTransaction,
        out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        Action<DbParameter[], object, int> valuesBinder = plan.Bindings.BindInsertValues;

        if (_reusableInsert.Acquire(typeof(T), tenantFiltered: false) is { } reusable)
        {
            DbCommand reused = reusable.Command;
            // 事务与超时可随 WithTransaction/WithTimeout 中途变更，守卫式重设（刀3）
            ApplyReusableCommandState(reusable, activeTransaction, commandText);
            valuesBinder(reusable.Pool, entity, 0);
            return reused;
        }

        return PromoteReusableCrudCommand(
            new(_reusableInsert, typeof(T), commandText, activeTransaction,
                () => CreateCommand(), cmd => plan.Bindings.BindInsert(cmd, entity, 0), null, false),
            ref servedOps, out needsPrepare);
    }

    /// <summary>S5：取可复用的单行 UPSERT 命令并重绑实体（SaveAsync 非默认键路径）。
    /// P01（2026-12-25）：放行租户实体——固定布局「行参数 + 可选末位 @__tenant0」，
    /// 命中时就地写租户参数值（与 GetAllCoreAsync 的已验证先例同构），槽键含租户过滤位。
    /// 命令归会话所有，会话释放时统一 Dispose。</summary>
    private DbCommand? TryAcquireUpsertCommand<T>(
        string commandText, CrudPlan plan, T entity, ref int servedOps, EntityFeatures features,
        DbTransaction? activeTransaction, out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        bool tenantFiltered = HasTenantFilter(features);
        int baseParameterCount = plan.Columns.Upsert.Count;
        Action<DbParameter[], object, int> valuesBinder = plan.Bindings.BindUpsertValues;

        if (_reusableUpsert.Acquire(typeof(T), tenantFiltered) is { } reusable
            && TryPrepareTenantSlot(reusable, baseParameterCount, tenantFiltered))
        {
            ApplyReusableCommandState(reusable, activeTransaction, commandText);
            valuesBinder(reusable.Pool, entity, 0);
            return reusable.Command;
        }

        return PromoteReusableCrudCommand(
            new(_reusableUpsert, typeof(T), commandText, activeTransaction,
                () => CreateCommand(activeTransaction),
                cmd =>
                {
                    plan.Bindings.BindUpsert(cmd, entity);
                    if (tenantFiltered)
                        BindDefaultFilterParameters(cmd, features);
                }, null, false, tenantFiltered),
            ref servedOps, out needsPrepare);
    }

    /// <summary>取可复用的单行 UPDATE 命令并把实体绑到参数池。
    /// <para>F07（2026-12-04）：软删护栏形态放行复用——护栏只改变 SQL 文本（无额外参数），
    /// 文本切换由 <see cref="ApplyReusableCommandState(ReusableCrudCommand, DbTransaction?, string)"/>
    /// 在命中时重设。</para>
    /// <para>P01（2026-12-25）：放行租户实体——固定布局「行参数 + 可选末位 @__tenant0」
    ///（BaseParameterCount = SET 列 + 主键 + 可选并发令牌），槽键含租户过滤位。</para>
    /// <para>返回的命令归会话所有（会话释放时统一 Dispose），调用方不得释放。</para></summary>
    private DbCommand? TryAcquireUpdateCommand<T>(
        string updateSql, CrudPlan plan, T entity, ref int servedOps,
        DbTransaction? activeTransaction, bool tenantFiltered, out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        int baseParameterCount = plan.Columns.Update.Count + 1 + (plan.IncrementVersion is null ? 0 : 1);
        Action<DbParameter[], object, int> valuesBinder = plan.Bindings.BindUpdateValues;

        if (_reusableUpdate.Acquire(typeof(T), tenantFiltered) is { } reusable
            && TryPrepareTenantSlot(reusable, baseParameterCount, tenantFiltered))
        {
            DbCommand reused = reusable.Command;
            ApplyReusableCommandState(reusable, activeTransaction, updateSql);
            valuesBinder(reusable.Pool, entity, 0);
            return reused;
        }

        return PromoteReusableCrudCommand(
            new(_reusableUpdate, typeof(T), updateSql, activeTransaction,
                () => CreateCommand(),
                cmd =>
                {
                    plan.Bindings.BindUpdate(cmd, entity);
                    if (tenantFiltered)
                        BindDefaultFilterParameters<T>(cmd);
                }, null, false, tenantFiltered),
            ref servedOps, out needsPrepare);
    }

    /// <summary>取可复用的单行按主键读命令并重绑键参数（PL-2 扩展，2026-09-25）。
    /// <para>P01（2026-12-25）：放行租户实体——固定布局「键参数 + 可选末位 @__tenant0」，
    /// 槽键含租户过滤位；WithTenant 切换租户时统一失效全部 CRUD 槽（ReleaseReusableCrudSlots）。
    /// 复用分支经槽内持有的单键转换委托（<c>ConvertDeleteKey</c>，生成器与 BindDelete 的 @p0
    /// 同一真源发射）就地写键参数 Value——与新建路径同一键类型转换语义（KeyConversionTests
    /// 契约），参数集合结构零触碰。</para>
    /// <para>C3（2026-10-11）：原 keyProbe 探针命令形态退役——晋升门禁要求
    /// <see cref="CrudBindings.ConvertDeleteKey"/> 非空（复合主键 / B06 前的生成器程序集不晋升，
    /// 与 <see cref="CrudBindings.BindUpdateValues"/> 的旧程序集回退判定同模式），委托在晋升时
    /// 存入槽内、命中分支零注册表查找。</para>
    /// <para><paramref name="commandText"/> 与新建路径同源（GetGetByKeySql 缓存）；本方法只
    /// 负责复用判定与键值绑定。返回的命令归会话所有（会话释放时统一 Dispose），调用方不得释放；
    /// 读路径的 <see cref="DbDataReader"/> 由调用方 await using 释放——释放前不触碰本命令。</para></summary>
    private DbCommand? TryAcquireGetByKeyCommand<T>(
        string commandText, object key, CrudPlan plan, EntityRuntimeInfo info, DbTransaction? activeTransaction,
        out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        bool tenantFiltered = HasTenantFilter(info.Features);

        if (_reusableGetByKey.Acquire(typeof(T), tenantFiltered) is { } reusable
            && reusable.KeyConverter is { } convertKey
            && TryPrepareTenantSlot(reusable, baseParameterCount: 1, tenantFiltered))
        {
            DbCommand reused = reusable.Command;
            // 事务与超时可随 WithTransaction/WithTimeout 中途变更，守卫式重设（刀3）
            ApplyReusableCommandState(reusable, activeTransaction, commandText);
            // R-UNNESTB（2026-10-02）：**绝不触碰复用命令的参数集合**——PG 连接串的
            // auto-prepare 调优（v5.0 阶段 3.1 默认开启）下，「Clear 集合 + Add 新参数实例」
            // 会让驱动沿用 prepare 时的绑定值（探针 mergearray 变体 C 实测：语句卡在
            // prepare 时的键，就地写同一实例的 Value 则正常——变体 A/B）。
            // C3（2026-10-11）：键值换算不再经从不执行的探针命令中转——生成器发射的
            // ConvertDeleteKey 与 BindDelete 的 @p0 值同一真源（DeleteKeyValueExpression），
            // 就地写入 Pool[0]（与命令参数集合持有同一参数实例）。
            // C5（2026-12-03）：仅当生成器静态确认主键为无转换器的 long 时跳过 ConvertDeleteKey
            reusable.Pool[0].Value = reusable.IsIdentityLongKey && key is long ? key : convertKey(key);
            return reused;
        }

        // 晋升门禁：单键转换委托缺失（复合主键 / B06 前的生成器程序集）永不晋升。
        if (plan.Bindings.ConvertDeleteKey is not { } promotedConverter)
            return null;
        return PromoteReusableCrudCommand(
            new(_reusableGetByKey, typeof(T), commandText, activeTransaction,
                () => CreateCommand(),
                cmd =>
                {
                    BindGeneratedKeyParameter<T>(info, cmd, key);
                    BindDefaultFilterParameters(cmd, info.Features);
                },
                promotedConverter, plan.Bindings.IsIdentityLongKey, tenantFiltered),
            ref _getByKeyReadOps, out needsPrepare);
    }

    /// <summary>取可复用的单行物理 DELETE 命令（R3，2026-10-12）——GetByKey 槽的同型第四槽：
    /// 键值经 <see cref="CrudBindings.ConvertDeleteKey"/> 就地写池参数（与 BindDelete 的 @p0
    /// 同一真源）。P01（2026-12-25）：放行租户实体（固定布局「键参数 + 可选末位 @__tenant0」，
    /// 槽键含租户过滤位）；复合主键/B06 前的生成器程序集不晋升（与 GetByKey 槽同门禁）；
    /// 返回的命令归会话所有，调用方不得释放。</summary>
    private DbCommand? TryAcquireDeleteCommand<T>(
        string commandText, object key, CrudPlan plan, EntityRuntimeInfo info, DbTransaction? activeTransaction,
        out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        bool tenantFiltered = HasTenantFilter(info.Features);

        if (_reusableDelete.Acquire(typeof(T), tenantFiltered) is { } reusable
            && reusable.KeyConverter is { } convertKey
            && TryPrepareTenantSlot(reusable, baseParameterCount: 1, tenantFiltered))
        {
            DbCommand reused = reusable.Command;
            ApplyReusableCommandState(reusable, activeTransaction, commandText);
            // R-UNNESTB：不触碰参数集合，就地写同一实例的 Value
            // C5（2026-12-03）：仅当生成器静态确认主键为无转换器的 long 时跳过 ConvertDeleteKey
            reusable.Pool[0].Value = reusable.IsIdentityLongKey && key is long ? key : convertKey(key);
            return reused;
        }

        // P1-2：元数据经调用方传入（合并视图，同一 state 快照）
        if (plan.Bindings.ConvertDeleteKey is not { } promotedConverter)
            return null;
        return PromoteReusableCrudCommand(
            new(_reusableDelete, typeof(T), commandText, activeTransaction,
                () => CreateCommand(),
                cmd =>
                {
                    BindGeneratedKeyParameter<T>(info, cmd, key);
                    BindDefaultFilterParameters(cmd, info.Features);
                },
                promotedConverter, plan.Bindings.IsIdentityLongKey, tenantFiltered),
            ref _deleteWriteOps, out needsPrepare);
    }

    /// <summary>S5：取可复用的软删除命令（[SoftDelete] 的 UPDATE deleted_at）。P01（2026-12-25）：
    /// 放行租户实体（固定布局「键参数 + 可选末位 @__tenant0」；晋升绑定补 BindDefaultFilterParameters，
    /// 原实现未调导致租户参数缺失）；复合主键/B06 前的生成器不晋升；键值经 ConvertDeleteKey 就地写。</summary>
    private DbCommand? TryAcquireSoftDeleteCommand<T>(
        string commandText, object key, CrudPlan plan, EntityRuntimeInfo info, DbTransaction? activeTransaction,
        out bool needsPrepare)
        where T : class, new()
    {
        needsPrepare = false;
        bool tenantFiltered = HasTenantFilter(info.Features);

        if (_reusableSoftDelete.Acquire(typeof(T), tenantFiltered) is { } reusable
            && reusable.KeyConverter is { } convertKey
            && TryPrepareTenantSlot(reusable, baseParameterCount: 1, tenantFiltered))
        {
            ApplyReusableCommandState(reusable, activeTransaction, commandText);
            reusable.Pool[0].Value = reusable.IsIdentityLongKey && key is long ? key : convertKey(key);
            return reusable.Command;
        }

        if (plan.Bindings.ConvertDeleteKey is not { } promotedConverter)
            return null;
        return PromoteReusableCrudCommand(
            new(_reusableSoftDelete, typeof(T), commandText, activeTransaction,
                () => CreateCommand(activeTransaction),
                cmd =>
                {
                    BindGeneratedKeyParameter<T>(info, cmd, key);
                    BindDefaultFilterParameters(cmd, info.Features);
                },
                promotedConverter, plan.Bindings.IsIdentityLongKey, tenantFiltered),
            ref _softDeleteWriteOps, out needsPrepare);
    }

    /// <summary>单行 UPDATE 的结果校验与乐观锁 version 回填（复用与非复用路径共用，PL-2 抽出）。
    /// 语义与抽出前 UpdateCoreAsync 内联实现逐位一致；T3（2026-12-15）：自有事务内递增走
    /// 事务上下文的版本日志，确认回滚时还原（同对象连续更新仍拿新版本）。</summary>
    private int ApplyUpdateOutcome<T>(
        CrudPlan plan, T entity, int affectedRows, List<DeferredVersionIncrement>? deferredVersionIncrements)
        where T : class, new()
    {
        if (plan.IncrementVersion is null)
            return affectedRows;

        if (affectedRows == 0)
            throw new ConcurrencyConflictException(
                $"Entity '{typeof(T).Name}' was modified by another transaction.");
        if (affectedRows != 1)
            throw new InvalidOperationException(
                $"Concurrency update for '{typeof(T).Name}' affected {affectedRows} rows.");
        // ITM-556：批量路径下语句成功 ≠ 事务提交——立即抬内存 version 会在整批回滚后
        // 与 DB 失同步（重试假 ConcurrencyConflictException）。批量调用方传入暂存清单，
        // 提交成功后统一回放；单条/部分更新保持语句成功即回填，回滚由版本日志还原。
        if (deferredVersionIncrements is null)
        {
            if (!_operationState.TryIncrementVersionTracked(
                    entity, plan.ReadVersion, plan.WriteVersion, plan.IncrementVersion))
                plan.IncrementVersion(entity);
        }
        else
        {
            DeferVersionIncrement(plan.IncrementVersion, entity, deferredVersionIncrements);
        }
        return affectedRows;
    }

    /// <summary>step16（2026-10-04）：乐观锁暂存闭包独立成方法。原 <c>() => metadata.IncrementVersion(entity)</c>
    /// 内联在 <see cref="ApplyUpdateOutcome{T}"/> 时，Roslyn 对参数捕获 lambda 在方法入口
    /// 无条件分配 display class——且 CrudMetadata 是 ~230B 的 struct，
    /// 按值拷入闭包使每次 UpdateAsync 白付 ~250B（分配采样 248B/行实证，TxRollback SQLite
    /// 356B/行差额的主项），<c>IncrementVersion is null</c> 的早退挡不住入口分配。
    /// 拆出后：无并发令牌/单条路径零闭包；批量乐观锁路径的条目内联进列表背衬数组
    /// （M4.4，2026-10-31：原 lambda 每行一个 display class + 委托，现为零堆分配的只读结构体）。</summary>
    private static void DeferVersionIncrement<T>(
        Action<object> increment, T entity, List<DeferredVersionIncrement> deferred) where T : class, new()
        => deferred.Add(new DeferredVersionIncrement(increment, entity));

    /// <summary>延迟版本回填条目（M4.4）——只读结构体内联进 <see cref="List{T}"/> 背衬数组，
    /// 每行零 display class 与零委托分配；提交成功后 <see cref="Apply"/> 按登记序回放。</summary>
    private readonly struct DeferredVersionIncrement
    {
        private readonly Action<object> _increment;
        private readonly object _entity;

        internal DeferredVersionIncrement(Action<object> increment, object entity)
        {
            _increment = increment;
            _entity = entity;
        }

        /// <summary>T3：外层事务仍在进行时登记回滚日志（提交后由事务上下文丢弃）。</summary>
        internal void Apply(CrudMetadata metadata, SessionOperationState operationState)
        {
            if (!operationState.TryIncrementVersionTracked(
                    _entity, metadata.ReadVersion, metadata.WriteVersion, _increment))
                _increment(_entity);
        }
    }

    private async ValueTask<T> InsertCoreAsync<T>(
        T entity,
        object? operationOwner,
        CancellationToken ct) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation =
            EnterOperation(operationOwner);
        // 刀1 扩面（2026-10-14 深挖轮）：元数据改经 GetEntityInfo<T> 静态缓存（注册表条目
        // 单调不可变，ITM-758 同源论证；UpdateCoreAsync 的既定先例）——原每次插入一次
        // FrozenDictionary 查找，事务内逐条插入循环（TxHundred/EnumInserts）每行白付。
        // S1：回填委托与主键列名并入同一静态视图，Insert 路径不再读 CurrentState 快照。
        EntityRuntimeInfo info = GetEntityInfo<T>();
        CrudPlan plan = GetCrudPlan<T>(info);
        if (plan.Columns.Insert.Count == 0)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no generated insert metadata.");
        // 刀2：事务单次取用贯穿槽路径与执行（原槽内每次重取，长事务写循环每行多一次锁）
        DbTransaction? activeTransaction = GetActiveTransaction();

        CommandSqlSet sqls = GetCommandSqls<T>();

        // PL-3：InsertNoReturning 实体（显式主键 + 全列恒等，生成器静态判定）的插入值即行值，
        // 纯 INSERT 即完成语义——省 RETURNING/LAST_INSERT_ID 的读返回与物化
        //（拆账 .ai/perf-probe/TxPathDiag.cs：该段约占 InsertAsync 路径 3.1 µs/条）。
        // F07（2026-12-25）：MySQL（无 RETURNING）上是否需要读回数据库生成键的唯一判据 =
        // 存在 SetId 回填委托（注册表只在自增主键实体上登记 SetId；非自增主键实体恒为 null）。
        // 非自增主键实体（含带 [IgnoreOnInsert]/[Timestamp]/[Converter] 的实体）在 MySQL 上
        // 走纯 INSERT 并校验 1 行，不再误选 INSERT ...; SELECT LAST_INSERT_ID()（对非自增
        // INSERT 返回 0 或会话残留旧表自增值 → 抛 INSERT failed 或依赖前一条 SQL 误报成功）。
        // PG/SQLite 保持 RETURNING 整行物化契约（[IgnoreOnInsert]/DB 默认值列需按 DB 真源回读，
        // 不因缺少 SetId 而省读返回）。
        bool plainInsert = plan.Bindings.InsertNoReturning
            || (!TProvider.SupportsReturningClause && info.SetId is null);
        string commandText;
        if (plainInsert)
            commandText = sqls.Insert;
        else if (TProvider.SupportsReturningClause)
            commandText = sqls.InsertReturning;
        else
            commandText = sqls.InsertWithLastInsertId;

        // PL-2：命令/参数复用路径。未晋升（前两次或B06 前程序集）时返回 null，
        // 走下方新建路径——命令随操作释放，不泄漏。
        DbCommand? reusedInsert = TryAcquireInsertCommand(
            commandText, plan, entity, ref _insertWriteOps, activeTransaction, out bool prepareInsert);
        DbCommand cmd;
        bool ownsCommand;
        if (reusedInsert is not null)
        {
            await PreparePromotedCommandAsync(reusedInsert, prepareInsert, ct).ConfigureAwait(false);
            cmd = reusedInsert;
            ownsCommand = false;
        }
        else
        {
            cmd = CreateCommand();
            try
            {
                cmd.CommandText = commandText;
                cmd.CommandTimeout = _commandTimeoutSeconds;
                plan.Bindings.BindInsert(cmd, entity, 0);
                ownsCommand = true;
            }
            catch
            {
                await cmd.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // 深挖轮（2026-10-14）+ 2026-10-22：InsertNoReturning 分支与唯一冲突翻译内联到本方法——
        // 事务内逐条插入循环少一个 async 状态机帧/行（原 FinishInsertAsync 三层 async 链）。
        try
        {
            try
            {
                if (plainInsert)
                    return await ExecutePlainInsertAsync(cmd, entity, ct).ConfigureAwait(false);
                return TProvider.SupportsReturningClause
                    ? await InsertWithReturningAsync(info, cmd, plan, entity, ct).ConfigureAwait(false)
                    : await InsertWithLastInsertIdAsync(info, cmd, entity, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TProvider.IsUniqueViolation(ex))
            {
                throw new UniqueConstraintViolationException(ex);
            }
        }
        catch (Exception ex)
        {
            // FLT4-2 扩面（2026-11-09）：Insert 走 RETURNING/LAST_INSERT_ID/ExecuteRowsCoreAsync，
            // 不经 ExecuteWriteRowsAsync——判死标记在此缺失，外部关连接后 Insert 不自愈。
            // MarkConnectionPoisoned 内置 IsConnectionFailure 过滤，唯一冲突不会误置位。
            MarkConnectionPoisoned(ex);
            throw;
        }
        finally
        {
            if (ownsCommand)
                await cmd.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>F07（2026-12-25）：纯 INSERT 并校验恰 1 行——InsertNoReturning 实体与 MySQL
    /// 非自增主键实体共用（两者都不需要数据库生成键回读）。语句文本与参数绑定已由
    /// <see cref="InsertCoreAsync"/> 完成，本方法只负责执行与行数校验。</summary>
    private async ValueTask<T> ExecutePlainInsertAsync<T>(DbCommand cmd, T entity, CancellationToken ct)
        where T : class, new()
    {
        int affected = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Insert, ct).ConfigureAwait(false);
        if (affected != 1)
            throw new InvalidOperationException(
                $"INSERT failed for '{typeof(T).Name}' (affected {affected} rows).");
        return entity;
    }

    /// <summary>PG/SQLite 路径——INSERT ... RETURNING 单次往返物化完整行（含自增 ID）。
    /// ITM-325：调用方持有的传入实体引用同步回填自增 ID（DB 计算列仍以返回实例为准）。
    /// <para>PL-2：语句文本、超时与参数绑定已由 <see cref="InsertCoreAsync"/> 完成
    /// （参数池路径在那里只写 Value）——本方法只负责执行与回填，不得再绑定参数，
    /// 否则参数池的参数集合会逐次增长。</para></summary>
    private async ValueTask<T> InsertWithReturningAsync<T>(
        EntityRuntimeInfo info,
        DbCommand cmd, CrudPlan plan, T entity, CancellationToken ct)
        where T : class, new()
    {
        // v5.6.0 收窄路径：RETURNING 只回主键（生成器保守判定，见 CrudBindings.InsertReturningKeyOnly）。
        // 结果集与插入值恒等——整行物化等价于返回调用方实体 + 回填 ID；
        // 标量读取省去 reader 行缓冲与整行物化（宽表实体分配 −1 实体 −N 列读取）。
        if (plan.Bindings.InsertReturningKeyOnly)
        {
            long? narrowId = NormalizeGeneratedId(await ExecuteScalarWithPoisonAsync(cmd, CommandKind.Insert, ct).ConfigureAwait(false));
            if (narrowId is null)
                throw new InvalidOperationException($"INSERT failed for '{typeof(T).Name}'.");
            if (info.SetId is { } narrowBackfill)
                BackfillGeneratedId(narrowBackfill, entity, narrowId.Value);
            return entity;
        }
        // F05（2026-12-25）：物化与收尾迁入统一内核（物化异常时 OnFailed/观测收尾/判死由内核承担）。
        InsertWithReturningCrudResult<T> result = await ExecuteReaderMaterializeWithPoisonAsync<
            InsertWithReturningCrudMaterializer<T>, InsertWithReturningCrudState<T>, InsertWithReturningCrudResult<T>>(
            cmd, CommandKind.Insert,
            new InsertWithReturningCrudState<T>(
                (Func<DbDataReader, T>)plan.Bindings.RowFactory,
                info.SetId is not null, plan.PkOrdinal, info.PkColumn),
            ct).ConfigureAwait(false);
        // 回填对齐 MySQL 路径（ITM-325）；S1：回填委托与主键列名来自同一注册期静态视图；
        // 2026-10-20：ordinal 也在注册期算好（RowFactory 与 RETURNING 同列序），命中路径免名称查找。
        if (info.SetId is { } backfill && result.GeneratedId is { } id)
            BackfillGeneratedId(backfill, entity, id);
        return result.Row;
    }

    /// <summary>生成 ID 回填（TX-004，2026-09-23；T1 修订 2026-12-15：延迟队列挂在当前事务
    /// 上下文，嵌套事务被拒时不影响外层）：会话处于<b>自开事务</b>（提交权在 PalORM）时
    /// 延迟到提交成功后回放——中途回滚会让实体持有已不存在行的 ID，再 SaveAsync 因
    /// HasDefaultKey=false 改走 UPSERT/UPDATE 打向不存在主键（静默数据损坏）。
    /// 外部事务（提交权在调用方）与无事务路径保持立即回填：提交时点不可知，延迟会让回填永不发生。
    /// <para><b>version 不延迟</b>：单条 UpdateAsync 的内存 version 仍立即抬升，由 T3 的回滚
    /// 日志在确认回滚时还原（见 <see cref="ApplyUpdateOutcome{T}"/>）。</para></summary>
    private void BackfillGeneratedId<TEntity>(Action<object, long> backfill, TEntity entity, long id)
        where TEntity : class
    {
        // M2（2026-12-15）：范围校验先于排入延迟回填队列/立即赋值——自管事务下抛异常会回滚，
        // 自动提交已写入时报告数据库实际 ID 与处理指引（不自动重插）。
        EnsureGeneratedIdInRange(typeof(TEntity), id);
        if (!_operationState.TryAddPostCommitBackfill(backfill, entity, id))
            backfill(entity, id);
    }

    /// <summary>M2：生成主键 CLR 范围校验——上界来自生成元数据（int.MaxValue / long.MaxValue），
    /// 旧生成器未显式发射该键时按 long.MaxValue 放行（兼容）。</summary>
    private static void EnsureGeneratedIdInRange(Type entityType, long id)
    {
        if (!PalORM_Runtime.TryGetMaxGeneratedId(entityType, out long max))
            return;
        if (id <= max)
            return;
        throw new OverflowException(
            $"Generated key {id} for '{entityType.Name}' exceeds the CLR primary key range (maximum {max}). "
            + "The database assigned an out-of-range id; the row may have been written with that id. "
            + "Use a wider CLR key type (long) for long-lived tables, and re-query the actual row instead of "
            + "retrying the insert.");
    }

    /// <summary>MySQL 路径——INSERT + SELECT LAST_INSERT_ID() 合并为单次 ExecuteScalarAsync。
    /// 显式方言守卫：未来第三方 Provider 走到此处应明确失败，而非收到 LAST_INSERT_ID 专有 SQL。
    /// <para>PL-2：语句文本、超时与参数绑定已由 <see cref="InsertCoreAsync"/> 完成
    /// （参数池路径在那里只写 Value）——本方法只负责执行与回填。</para>
    /// <para><b>TX-004 的 MySQL 通道</b>（2026-11-24 补）：回填必须走
    /// <see cref="BackfillGeneratedId{TEntity}"/> 的延迟队列，与窄/整行 RETURNING 两路同口径；
    /// 自开事务回滚后直接 <c>setId</c> 会让实体持有已不存在行的 ID。拿不到 ID 时与窄 RETURNING
    /// 同样明确失败，不静默返回未回填实体。</para></summary>
    private async ValueTask<T> InsertWithLastInsertIdAsync<T>(
        EntityRuntimeInfo info,
        DbCommand cmd, T entity, CancellationToken ct)
        where T : class, new()
    {
        if (TProvider.Dialect != SqlDialect.MySql)
            throw new NotSupportedException(
                $"Provider '{TProvider.Name}' does not support RETURNING and has no insert-id strategy; " +
                "only the MySQL dialect fallback (LAST_INSERT_ID) is implemented.");

        // PL-2：语句文本、超时与参数绑定已由 TryAcquireInsertCommand 完成——本方法只执行
        long? generatedId = NormalizeGeneratedId(
            await ExecuteScalarWithPoisonAsync(cmd, CommandKind.Insert, ct).ConfigureAwait(false));
        if (generatedId is not { } id)
            throw new InvalidOperationException($"INSERT failed for '{typeof(T).Name}'.");
        if (info.SetId is { } setId)
            BackfillGeneratedId(setId, entity, id);
        return entity;
    }

    internal static long? NormalizeGeneratedId(object? value)
    {
        long id = value switch
        {
            long result => result,
            ulong result => checked((long)result),
            int result => result,
            uint result => result,
            short result => result,
            ushort result => result,
            byte result => result,
            sbyte result => result,
            null or DBNull => 0,
            // 驱动返回意外类型时明确失败，不静默丢弃自增 ID（ERR-05）。
            _ => throw new InvalidOperationException(
                $"Generated key has unexpected type '{value.GetType().Name}'; expected an integer type.")
        };
        return id > 0 ? id : null;
    }

    /// <summary>更新实体。WHERE 子句由源生成器从 [Key] 注解自动生成；无可更新列时在访问数据库前明确失败。
    /// <para>乐观锁: [ConcurrencyCheck] 注解的列自动加入 WHERE version=@old 条件, 防并发覆盖。</para>
    /// <para>[TenantAware]：tenant_id 不在 SET 内（租户列只由 Insert 承载），更新无法把行搬到
    /// 别的租户，部分实体未赋租户值也不会清空该列；确需迁移租户用原生 SQL。</para>
    /// <para>单次查找: 使用 CrudMetadatas 聚合字典, 一次 TryGetValue 替代三次独立查找。</para></summary>
    public ValueTask<int> UpdateAsync<T>(T entity, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(entity);
        // step16-P1：同 InsertAsync——预热使事务内循环 UpdateAsync（TxRollback 形态）每行免 EC COW
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return UpdateCoreAsync(entity, null, ct);
    }

    private async ValueTask<int> UpdateCoreAsync<T>(
        T entity,
        object? operationOwner,
        CancellationToken ct,
        List<DeferredVersionIncrement>? deferredVersionIncrements = null) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation =
            EnterOperation(operationOwner);
        // r19/ITM-703：单快照贯穿（与 InsertCoreAsync 同口径）
        // 刀1：元数据/features 走合并视图静态缓存（省 2 次字典查找）；刀2：事务单次取用。
        EntityRuntimeInfo info = GetEntityInfo<T>();
        CrudPlan plan = GetCrudPlan<T>(info);
        DbTransaction? activeTransaction = GetActiveTransaction();

        string updateSql = GetCommandSqls<T>().Update;
        if (updateSql.Length == 0)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no updatable columns.");
        // 生成的 UPDATE 以 "WHERE pk = @pN [AND version = @pM]" 结尾，可安全追加租户/软删过滤；
        // 跨租户主键或已软删行的更新命中 0 行（并发实体表现为 ConcurrencyConflictException，失败关闭）。
        // M15：软删护栏默认开启，DbOptions.IgnoreSoftDeleteOnUpdate=true 或 IgnoreFilters() 时关闭；
        // 两个布尔位一起决定 SQL 槽（bit0=租户、bit1=软删），会话态变化不会复用错误形状。
        bool tenantFiltered = HasTenantFilter(info.Features);
        bool softDeleteGuarded = HasSoftDeleteUpdateGuard(info.Features);
        if (tenantFiltered || softDeleteGuarded)
            updateSql = GetUpdateWithFiltersSqlFast<T>(updateSql, tenantFiltered, softDeleteGuarded);

        // PL-2：命令/参数复用路径。未晋升（前两次、租户实体或B06 前程序集）时返回 null，
        // 走下方新建路径——命令随操作释放，不泄漏。
        // F07（2026-12-04）：软删护栏形态放行复用——护栏只是 SQL 文本多一个
        // "AND deleted_at IS NULL"（无额外参数），文本切换由 ApplyReusableCommandState 处理；
        // 租户形态继续排除（BindDefaultFilterParameters 每次新增参数，集合无界增长）。
        DbCommand? reusedUpdate = TryAcquireUpdateCommand(
            updateSql, plan, entity, ref _updateWriteOps, activeTransaction,
            tenantFiltered, out bool prepareUpdate);
        if (reusedUpdate is not null)
        {
            await PreparePromotedCommandAsync(reusedUpdate, prepareUpdate, ct).ConfigureAwait(false);
            int reusedRows = await ExecuteWriteRowsAsync(reusedUpdate, activeTransaction, CommandKind.Update, ct).ConfigureAwait(false);
            return ApplyUpdateOutcome(plan, entity, reusedRows, deferredVersionIncrements);
        }

        await using DbCommand cmd = CreateCommand(activeTransaction);
        cmd.CommandText = updateSql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        plan.Bindings.BindUpdate(cmd, entity);
        BindDefaultFilterParameters(cmd, info.Features);

        // P2-1：直调重载——省掉 async lambda 的委托与 display class（实测约 208 B/行）
        int affectedRows = await ExecuteWriteRowsAsync(cmd, activeTransaction, CommandKind.Update, ct).ConfigureAwait(false);
        return ApplyUpdateOutcome(plan, entity, affectedRows, deferredVersionIncrements);
    }

    /// <summary>按主键删除。[SoftDelete] 实体执行 UPDATE deleted_at，否则物理 DELETE。</summary>
    public async ValueTask<int> DeleteAsync<T>(object key, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        // r19/ITM-703：单快照贯穿（Delete 侧同口径）；存在性检查与 Insert/Update/Save 对齐走
        // CrudMetadatas——legacy 无方言 CommandSqls 已从生成物移除，不再作存在性代理。
        // 刀1：features/表名走合并视图；刀2：事务单次取用贯穿软删/槽/执行三路径。
        EntityRuntimeInfo deleteInfo = GetEntityInfo<T>();
        CrudPlan deletePlan = GetCrudPlan<T>(deleteInfo);
        DbTransaction? deleteTransaction = GetActiveTransaction();
        CommandSqlSet sqls = GetCommandSqls<T>();

        // [SoftDelete]: 物理删除改为软删除 (UPDATE deleted_at)
        bool isSoftDelete = (deleteInfo.Features & EntityFeatures.SoftDelete) != 0;
        if (isSoftDelete)
        {
            // AND deleted_at IS NULL：与 BulkDeleteAsync 幂等语义对齐——重复删除不刷新时间戳且返回 0
            // G4（五轮微项包）：全句走 2 槽静态缓存（含租户两形态），见 GetSoftDeleteUpdateSqlFast
            string softDeleteSql = GetSoftDeleteUpdateSqlFast<T>(deleteInfo);
            if (TryAcquireSoftDeleteCommand<T>(
                    softDeleteSql, key, deletePlan, deleteInfo, deleteTransaction, out bool prepareSoftDelete) is { } reusedSoftDelete)
            {
                await PreparePromotedCommandAsync(reusedSoftDelete, prepareSoftDelete, ct).ConfigureAwait(false);
                return await ExecuteWriteRowsAsync(reusedSoftDelete, deleteTransaction, CommandKind.Delete, ct).ConfigureAwait(false);
            }
            await using DbCommand cmd = CreateCommand(deleteTransaction);
            cmd.CommandText = softDeleteSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindGeneratedKeyParameter<T>(deleteInfo, cmd, key);
            BindDefaultFilterParameters(cmd, deleteInfo.Features);
            return await ExecuteWriteRowsAsync(cmd, deleteTransaction, CommandKind.Delete, ct).ConfigureAwait(false);
        }

        return await DeletePhysicalAsync<T>(key, deleteInfo, deletePlan, sqls, deleteTransaction, ct)
            .ConfigureAwait(false);
    }

    /// <summary>物理删除单行（<see cref="DeleteAsync"/> 的非软删分支与 <see cref="HardDeleteAsync"/>
    /// 共用，单一定义点）。R3（2026-10-12）：接 PL-2 复用槽（GetByKey 同型）——租户形态不进槽。</summary>
    private async ValueTask<int> DeletePhysicalAsync<T>(
        object key, EntityRuntimeInfo info, CrudPlan plan, CommandSqlSet sqls,
        DbTransaction? activeTransaction, CancellationToken ct)
        where T : class, new()
    {
        bool hasTenant = HasTenantFilter(info.Features);
        string commandText = hasTenant
            ? GetDeleteWithTenantSqlFast<T>(sqls.Delete)
            : sqls.Delete;
        if (TryAcquireDeleteCommand<T>(
                commandText, key, plan, info, activeTransaction, out bool prepareDelete) is { } reusedDelete)
        {
            await PreparePromotedCommandAsync(reusedDelete, prepareDelete, ct).ConfigureAwait(false);
            return await ExecuteWriteRowsAsync(reusedDelete, activeTransaction, CommandKind.Delete, ct).ConfigureAwait(false);
        }

        await using DbCommand delCmd = CreateCommand(activeTransaction);
        // M1（v5.6.0）：带租户后缀的 DELETE per-(Type, Dialect) 缓存
        delCmd.CommandText = commandText;
        delCmd.CommandTimeout = _commandTimeoutSeconds;
        BindGeneratedKeyParameter<T>(info, delCmd, key);
        BindDefaultFilterParameters(delCmd, info.Features);
        return await ExecuteWriteRowsAsync(delCmd, activeTransaction, CommandKind.Delete, ct).ConfigureAwait(false);
    }

    /// <summary>物理删除单行，绕过 [SoftDelete] 的软删改写。
    /// <para><b>与 DeleteAsync 的分工</b>：DeleteAsync 对软删实体执行逻辑删除；本方法执行真实
    /// DELETE，用于数据清理与合规删除。不可恢复，故不设默认参数，调用即明示。</para>
    /// <para>租户实体会追加租户条件；<see cref="IgnoreFilters"/> 会话下该条件不追加
    /// （DEC-1/ADR-X 裁决 A：写路径同样放开，这是唯一跨租户运维出口）。性能与非软删实体的
    /// DeleteAsync 逐指令等价（同一条物理删除路径）。</para></summary>
    public async ValueTask<int> HardDeleteAsync<T>(object key, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        EntityRuntimeInfo info = GetEntityInfo<T>();
        return await DeletePhysicalAsync<T>(
            key, info, GetCrudPlan<T>(info), GetCommandSqls<T>(), GetActiveTransaction(), ct)
            .ConfigureAwait(false);
    }

    /// <summary>恢复软删行（UPDATE deleted_at = NULL）。
    /// <para>仅对 [SoftDelete] 实体有效，非软删实体没有 deleted_at 列。重复恢复返回 0 行
    /// （WHERE 要求 deleted_at IS NOT NULL），与软删 DeleteAsync 的幂等语义对称。</para>
    /// <para>租户实体追加租户条件；<see cref="IgnoreFilters"/> 会话下不追加（同 HardDeleteAsync，
    /// 裁决 A 的写侧放开）。稳态零托管分配：SQL 走 2 槽静态
    /// 缓存；低频操作不建命令复用槽（Lessons B98：摊销不掉槽检查成本）。</para></summary>
    public async ValueTask<int> RestoreAsync<T>(object key, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        using SessionOperationState.SessionOperationLease operation = EnterOperation();
        EntityRuntimeInfo info = GetEntityInfo<T>();
        if ((info.Features & EntityFeatures.SoftDelete) == 0)
            throw new NotSupportedException(
                $"RestoreAsync is only valid for [SoftDelete] entities; '{typeof(T).Name}' has no soft-delete column. "
                + "Use UpdateAsync to modify the row instead.");
        DbTransaction? activeTransaction = GetActiveTransaction();
        bool hasTenant = HasTenantFilter(info.Features);
        string sql = GetRestoreUpdateSqlFast<T>(info, hasTenant);
        await using DbCommand cmd = CreateCommand(activeTransaction);
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        BindGeneratedKeyParameter<T>(info, cmd, key);
        BindDefaultFilterParameters(cmd, info.Features);
        return await ExecuteWriteRowsAsync(cmd, activeTransaction, CommandKind.Update, ct).ConfigureAwait(false);
    }

    // v4.1 极致降内存：per-(Type, Dialect) 缓存 selectColumns，消除每次 Get/GetAll 的 N 次 QuoteIdentifier + string.Join
    // S2743：泛型类型中的 static 字段不跨 TProvider 共享，故用非泛型 DataSessionCache 持有
    /// <summary>取裸列清单（不带表名限定），走共享缓存。
    /// <b>v5.6</b>：命中走 <c>TryGetValue</c>——原 <c>GetOrAdd(key, 捕获 lambda)</c> 每次调用
    /// 分配显示类与委托（实测 96B/次）；未命中才构建并 <c>TryAdd</c>。</summary>
    private static string GetSelectColumns<T>(IReadOnlyList<string> columnNames)
    {
        (Type, SqlDialect) key = (typeof(T), TProvider.Dialect);
        if (DataSessionCache.SelectColumnsCache.TryGetValue(key, out string? cached))
            return cached;
        string built = string.Join(", ", columnNames.Select(TProvider.QuoteIdentifier));
        DataSessionCache.SelectColumnsCache.TryAdd(key, built);
        return built;
    }

    /// <summary>取 GetAsync 的完整 SQL（含表名/PK/过滤）。
    /// F6b（2026-10-13 全量重读微项包）：命中路径改走 <see cref="GetGetByKeySqlFast{T}"/> 的
    /// 4 槽静态缓存（零字典查找）；本方法退化为纯构建器，仅槽未命中时调用。</summary>
    private static string GetGetByKeySql<T>(IReadOnlyList<string> columnNames, string tableName,
        string filter)
        where T : class, new()
    {
        string selectColumns = GetSelectColumns<T>(columnNames);
        string pkColumn = GetPkColumn<T>();
        return $"SELECT {selectColumns} FROM {TProvider.QuoteIdentifier(tableName)} WHERE {TProvider.QuoteIdentifier(pkColumn)} = @p0{filter}";
    }

    /// <summary>F6b：GetByKey 完整 SQL 的 4 槽静态缓存取用。SQL 值由
    /// (T, TProvider.Dialect, hasTenant, ignoreFilters) 唯一决定——软删/租户特性是 T 的
    /// 编译期属性（ITM-758 单调不可变论证同源），方言由闭式泛型 TProvider 钉死，故每
    /// (TProvider, T) 恰 4 个可能值，按两 bit 索引。原先每读两次 ConcurrentDictionary
    /// 元组键查找（FilterForms + GetByKeySql），现命中路径零查找。
    /// <para><b>并发</b>：写入竞态良性（同输入恒同输出、引用写原子）；调用点都在操作租约内
    /// （WithTenant/IgnoreFilters 受 ITM-568 门禁保护，租约期间判别位恒定）。</para></summary>
    private string GetGetByKeySqlFast<T>(EntityRuntimeInfo info) where T : class, new()
    {
        SqlSlots<T>.EnsureSqlSlotsGeneration();   // B02：注册表代际切换后清空 SQL 槽
        bool hasTenant = HasTenantFilter(info.Features);
        int slot = (hasTenant ? 2 : 0) | (_ignoreFilters ? 1 : 0);
        if (SqlSlots<T>.GetByKey[slot] is { } cached)
            return cached;
        string built = GetGetByKeySql<T>(info.ColumnNames, info.TableName,
            GetDefaultFilterFragment<T>(info.Features));
        SqlSlots<T>.GetByKey[slot] = built;
        return built;
    }

    /// <summary>G4/G5（2026-10-13 五轮全量重读微项包）：读写路径语句缓存的闭式泛型静态槽载体——
    /// 刀1（EntityInfoCache.Per&lt;T&gt;）的扩面集合，替代原先的
    /// (Type, Dialect[, 过滤形态]) 元组键 ConcurrentDictionary 查找（每次调用 1~2 次哈希读）。
    /// F10（2026-12-25）：原独立嵌套类 GetByKeySqlSlot&lt;T&gt; 已并入本容器作为第 23 个槽
    ///（GetByKey 4 槽，bit1=hasTenant，bit0=ignoreFilters），消除双容器分裂。
    /// 嵌在 DataSession&lt;TProvider&gt; 内按 (TProvider, T) 分片：SQL 值由 (T, 方言, 过滤位)
    /// 唯一决定（方言被闭式 TProvider 钉死），分片即缓存目的（S2326/S2743 抑制理由同前）。
    /// 写入竞态良性（同输入恒同输出、引用写原子）；调用点都在操作租约内
    /// （WithTenant/IgnoreFilters 受 ITM-568 门禁保护，租约期间判别位恒定）。</summary>
    /// <summary>C6 修订（2026-12-04）：组合句槽值改为引用类型。原 <c>(string, string)?</c>
    /// 元组元素 24 字节，静态数组元素读写非原子；并发首建同槽时读者可能观察到
    /// <c>HasValue=true</c> 而任一字段仍为 null 的撕裂值，拼出 <c>… WHERE null</c> 或 NRE。
    /// 单引用发布后读者只可能看到「未写入」或「完整值」两态。</summary>
    private sealed record ComposedSql(string FilterOnlySql, string WherePrefix);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2326",
        Justification = "T 不出现在字段类型是刻意的：分片键是 (TProvider, T) 的闭合类型本身，各字段是该分片的可能 SQL 之一。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
        Justification = "静态槽按 (TProvider, T) 分片正是本缓存的目的（每闭合类型一份），非跨泛型实例共享事故。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
        Justification = "缓存槽字段必须可变（null → 构建值的单次写入；PostgreSqlProvider.QuotedTargetBuildCount 的计数器/槽位同型抑制先例）。仅缓存基础设施读写，无生产可写面。")]
    private static class SqlSlots<T> where T : class, new()
    {
        /// <summary>GetAllAsync 完整 SQL：bit1=hasSoftDelete，bit0=hasTenant（0 = 裸全表句）。</summary>
        public static readonly string?[] GetAll = new string?[4];

        /// <summary>F10（2026-12-25）：GetByKey 完整 SQL 4 槽：bit1=hasTenant，bit0=ignoreFilters
        ///（原独立 GetByKeySqlSlot&lt;T&gt; 并入本容器）。</summary>
        public static readonly string?[] GetByKey = new string?[4];

        /// <summary>软删 UPDATE 全句：bit0=hasTenant。</summary>
        public static readonly string?[] SoftDeleteUpdate = new string?[2];

        /// <summary>恢复软删行的 UPDATE 全句（SET deleted_at = NULL）：bit0=hasTenant。
        /// 与 <see cref="SoftDeleteUpdate"/> 同族骨架，方向相反。</summary>
        public static readonly string?[] RestoreUpdate = new string?[2];

        /// <summary>AnyAsync 基底句（SELECT 1 FROM …；不带 LIMIT，作 where 前缀）。</summary>
        public static string? AnyBase;

        /// <summary>AnyAsync 无 where 无过滤形态（基底 + LIMIT 1 的完整句）。</summary>
        public static string? AnyBareLimit;

        /// <summary>Any 组合句：bit1=hasSoftDelete，bit0=hasTenant（slot 0 不缓存，理由同
        /// <see cref="CountComposed"/>）。后缀含 LIMIT 1，让引擎在命中首行后短路。
        /// 值类型为引用类型 <see cref="ComposedSql"/>（P2 修订，2026-12-04）：原可空元组
        /// 元素 24 字节，数组元素读写不保证原子，并发首建可读到 HasValue=true 但字段为
        /// null 的撕裂值；改单引用发布后「引用写原子」论证成立。</summary>
        public static readonly ComposedSql?[] AnyComposed = new ComposedSql?[4];

        /// <summary>带租户/软删更新护栏后缀的 UPDATE 全句：bit0=hasTenant，bit1=hasSoftDeleteGuard
        /// （M15；slot 0 = 无护栏形态不缓存，直接用生成的全列 UPDATE）。单行 Update 与批量族
        /// 共用本槽族（批量面 2026-12-04 接入）。</summary>
        public static readonly string?[] UpdateWithFilters = new string?[4];

        /// <summary>带租户后缀的 DELETE 全句（单值）。</summary>
        public static string? DeleteWithTenant;

        /// <summary>G04（2026-12-14）：软删过滤条件文本（per-T；列名由模型发射）。</summary>
        public static string? SoftDeleteFilter;

        /// <summary>G04：租户过滤条件文本（per-T；列名由模型发射）。</summary>
        public static string? TenantFilter;

        /// <summary>CountAsync 基底句（SELECT COUNT(*) FROM …；无过滤形态）。</summary>
        public static string? CountBase;

        /// <summary>Count 组合句：bit1=hasSoftDelete，bit0=hasTenant（slot 0 = Empty 不缓存——
        /// 基底即 filter-only 全句，where 前缀是每次现拼的变长成分）。
        /// 引用类型槽值理由同 <see cref="AnyComposed"/>。</summary>
        public static readonly ComposedSql?[] CountComposed = new ComposedSql?[4];

        /// <summary>聚合后缀（无过滤形态）。</summary>
        public static string? AggregateSuffix;

        /// <summary>聚合后缀（有过滤形态）：bit1=hasSoftDelete，bit0=hasTenant。</summary>
        public static readonly string?[] AggregateFilteredSuffix = new string?[4];

        /// <summary>G5：方言 CRUD SQL 集的每 (TProvider, T) 静态缓存（刀1 同型——注册表条目
        /// 单调不可变，Register 拒绝重复注册，缓存后跨热重载版本恒同值）。</summary>
        public static CommandSqlSet? CommandSqls;

        /// <summary>S1：UNNEST/数组形态能力探测结果（每 (TProvider, T) 只探测一次）。
        /// 能力由生成物委托与 Provider 类型支持面决定，进程内恒定。</summary>
        public static bool? DeleteArraySupported;
        public static bool? UpdateArraySupported;
        public static bool? UpsertArraySupported;

        /// <summary>C10（2026-12-12 缺陷 10）：json_each 形态的测试强制位——夹具锁定 IN 池化
        /// 路径时置 true（原实现直接写能力位，与按连接串指纹键控的能力缓存语义冲突）。
        /// 生产路径无消费方；internal 不进公共 API 面。</summary>
        internal static bool ForceJsonEachInForm;

        /// <summary>C10：JSON_TABLE 形态的测试强制位（同 <see cref="ForceJsonEachInForm"/>）。</summary>
        internal static bool ForceJsonTableInForm;

        /// <summary>B02（2026-12-04，P2-05）：SQL 槽代际——所有由注册表（表名/列集/过滤位）
        /// 派生的静态 SQL 槽共享一个代际号；<c>DataSessionCache.ClearForTesting</c> 递增
        /// <see cref="QueryBuilderShared.QualifiedColumnVersion"/> 后，下一次取用先清空全部槽，
        /// 避免测试/重注册后复用按旧列集构建的语句（原实现只有限定列清单带代际）。
        /// 写入口唯一：<see cref="EnsureSqlSlotsGeneration"/>（S2696）。</summary>
        public static int SqlSlotGeneration = -1;

        /// <summary>B02：代际校验与失效（单点入口，见 <see cref="SqlSlotGeneration"/>）。
        /// P1-1（2026-12-14）：清理范围扩到全部 SQL 文本槽，清单唯一定义在
        /// <see cref="SlotClearers"/>；新增槽族必须登记，否则 SqlSlotsGenerationTests 红。
        /// F10（2026-12-25）：纳入 GetByKey 后共 23 个。</summary>
        public static void EnsureSqlSlotsGeneration()
        {
            int current = Volatile.Read(ref QueryBuilderShared.QualifiedColumnVersion);
            if (SqlSlotGeneration == current)
                return;
            for (int i = 0; i < SlotClearers.Length; i++)
                SlotClearers[i]();
            SqlSlotGeneration = current;
        }

        /// <summary>PT-3（2026-12-03）：多键点读 SQL 的 4 槽静态缓存（bit1=hasSoftDelete，
        /// bit0=hasTenant）——SQL 由 (T, 方言, 过滤位, 形态) 唯一决定，命中路径零
        /// QuoteIdentifier 与零字符串拼接（原每次调用构造语句成分并插值）。</summary>
        public static readonly string?[] GetByKeyManyJsonEach = new string?[4];

        /// <summary>PT-3：多键点读 SQL 的 <c>= ANY(数组)</c> 形态 4 槽（布局同 json_each 槽）。</summary>
        public static readonly string?[] GetByKeyManyArray = new string?[4];

        /// <summary>C01（2026-12-06）：多键点读 SQL 的 JSON_TABLE 形态 8 槽——4 个过滤位 ×
        /// 2 个 COLUMNS 键形态（bit2=string 用 TEXT；否则整型用 BIGINT）。键形态位防止同一
        /// 实体在 int/long 键混用时串用错误类型的语句。</summary>
        public static readonly string?[] GetByKeyManyJsonTable = new string?[8];

        /// <summary>S1：多行 INSERT ... RETURNING 的引用列清单（(TProvider, T) 恒定）。</summary>
        public static string? InsertReturningQuotedColumns;

        /// <summary>UPSERT 守卫后的完整 SQL：bit0=租户，bit1=软删（2026-12-04 软删面并入）。
        /// G01（2026-12-14）：slot 0（无守卫）也进槽——生成器改发切段描述
        /// （<see cref="UpsertSqlParts"/>）后必须经模板拼装，原「slot 0 直接返回生成串」
        /// 的零成本直取不再成立；拼装只在首次构建一次，之后命中零分配。</summary>
        public static readonly string?[] UpsertGuarded = new string?[4];

        /// <summary>UPSERT 守卫后的冲突子句片段（批量 UPSERT，无 RETURNING）：槽位布局同
        /// <see cref="UpsertGuarded"/>。</summary>
        public static readonly string?[] UpsertGuardedShape = new string?[4];

        /// <summary>2026-10-20 微项：引用后的表名按 (TProvider, T) 缓存一次——原调用点把
        /// <c>TProvider.QuoteIdentifier(info.TableName)</c> 作为槽 getter 的实参，槽命中时
        /// 实参仍先求值，Provider 实现每次返回新串（SQLite 无内嵌引号时走 string.Concat）。
        /// 表名在类型级恒定，缓存后命中路径零分配；标识符校验在首次构建时执行一次。</summary>
        public static string? QuotedTableName;

        /// <summary>槽清单单一真源：每项清一个 SQL 文本槽（共 23 个）。声明必须在全部槽字段
        /// 之后（静态初始化顺序：前置声明会让 nullable 分析判字段尚未赋值）。</summary>
        private static readonly Action[] SlotClearers =
        [
            static () => Array.Clear(GetAll),
            static () => Array.Clear(GetByKey),
            static () => Array.Clear(SoftDeleteUpdate),
            static () => Array.Clear(RestoreUpdate),
            static () => AnyBase = null,
            static () => AnyBareLimit = null,
            static () => Array.Clear(AnyComposed),
            static () => Array.Clear(UpdateWithFilters),
            static () => DeleteWithTenant = null,
            static () => SoftDeleteFilter = null,
            static () => TenantFilter = null,
            static () => CountBase = null,
            static () => Array.Clear(CountComposed),
            static () => AggregateSuffix = null,
            static () => Array.Clear(AggregateFilteredSuffix),
            static () => CommandSqls = null,
            static () => Array.Clear(GetByKeyManyJsonEach),
            static () => Array.Clear(GetByKeyManyArray),
            static () => Array.Clear(GetByKeyManyJsonTable),
            static () => InsertReturningQuotedColumns = null,
            static () => Array.Clear(UpsertGuarded),
            static () => Array.Clear(UpsertGuardedShape),
            static () => QuotedTableName = null,
        ];

        /// <summary>引用表名的静态取用器（首次构建后命中零分配）。</summary>
        public static string QuotedTableNameOrBuilt(string tableName)
            => QuotedTableName ??= TProvider.QuoteIdentifier(tableName);

        /// <summary>S2696 归位：静态槽的写入收敛到本类的静态取用器（构建入参由调用方传入，
        /// 命中路径零额外分配）——CountAsync 基底句。</summary>
        public static string CountBaseOrBuilt(string quotedTableName)
            => CountBase ??= $"SELECT COUNT(*) FROM {quotedTableName}";

        /// <summary>S2696 同型：AnyAsync 基底句（不带 LIMIT，供 where 前缀拼接）。</summary>
        public static string AnyBaseOrBuilt(string quotedTableName)
            => AnyBase ??= $"SELECT 1 FROM {quotedTableName}";

        /// <summary>S2696 同型：AnyAsync 无 where 无过滤形态（基底 + LIMIT 1）。</summary>
        public static string AnyBareLimitOrBuilt(string baseSql)
            => AnyBareLimit ??= baseSql + " LIMIT 1";

        /// <summary>S2696 归位：聚合后缀（无过滤形态）。</summary>
        public static string AggregateSuffixOrBuilt(string quotedTableName)
            => AggregateSuffix ??= $") FROM {quotedTableName}";

        /// <summary>S2696 归位：聚合后缀（有过滤形态，按判别位入槽）。</summary>
        public static string AggregateFilteredSuffixOrBuilt(int slot, string quotedTableName, string whereClause)
            => AggregateFilteredSuffix[slot] ??= $") FROM {quotedTableName}{whereClause}";

        /// <summary>S1：多行 INSERT ... RETURNING 引用列清单的静态构建。</summary>
        public static string InsertReturningQuotedColumnsOrBuild(IReadOnlyList<string> columns)
            => InsertReturningQuotedColumns ??= string.Join(", ", columns.Select(TProvider.QuoteIdentifier));

    }

    /// <summary>G4：默认过滤判别位——与 <see cref="GetDefaultFilterForms{T}"/> 的
    /// hasSoftDelete/hasTenant 计算逐位同源（值决定槽位；0 = Empty 形态）。</summary>
    private int FilterSlotBits(EntityFeatures features)
    {
        bool hasSoftDelete = !_ignoreFilters && (features & EntityFeatures.SoftDelete) != 0;
        bool hasTenant = HasTenantFilter(features);
        return (hasSoftDelete ? 2 : 0) | (hasTenant ? 1 : 0);
    }

    /// <summary>取 GetAllAsync 的完整 SQL（含表名/过滤）——G4（五轮微项包）起为纯构建器，
    /// 仅在 4 槽静态缓存未命中时调用（N5 原注释：过滤形态已编码 ignoreFilters/租户/软删的
    /// 全部有效组合，同值恒同 SQL）。</summary>
    private static string GetGetAllSql<T>(
        DefaultFilterForms forms, IReadOnlyList<string> columnNames, string tableName)
        where T : class, new()
    {
        string selectColumns = GetSelectColumns<T>(columnNames);
        // S2077 报备（M1-5，与原调用点同）：selectColumns 为 (Type,Dialect) 缓存的引用列清单、
        // 过滤子句为内部生成模板——租户值经 BindDefaultFilterParameters 参数绑定
#pragma warning disable S2077
        return $"SELECT {selectColumns} FROM {TProvider.QuoteIdentifier(tableName)}{forms.WhereClause}";
#pragma warning restore S2077
    }

    /// <summary>G4：GetAllAsync 完整 SQL 的 4 槽静态缓存取用（F6b 同型）——bit1=hasSoftDelete、
    /// bit0=hasTenant，命中路径零字典查找（原 per-(Type, Dialect, 过滤形态) 元组键）。</summary>
    private string GetGetAllSqlFast<T>(EntityRuntimeInfo info) where T : class, new()
    {
        int slot = FilterSlotBits(info.Features);
        if (SqlSlots<T>.GetAll[slot] is { } cached)
            return cached;
        string built = GetGetAllSql<T>(
            GetDefaultFilterForms<T>(info.Features), info.ColumnNames, info.TableName);
        SqlSlots<T>.GetAll[slot] = built;
        return built;
    }

    /// <summary>按主键查询。</summary>
    /// <remarks>step8 连接治理（2026-09-30）：并行读作用域内改走读连接池（原为响亮拒绝，
    /// 修复链：Enter 门禁必抛 → EnterReadOnly 放行 → 复用槽串扰 + 主连接并发 NRE 双缺陷
    /// 暴露 → 读池接入根治）。作用域内每次尝试从并行池取连接执行并归还（弹性重试时
    /// 重新获取，失败连接不回池）；复用槽仅服务作用域外主连接形态。事务与作用域互斥
    /// （ITM-798），故读池路径无事务绑定面。
    /// R4（2026-10-12）：非 async 入口预热操作归属标记（写路径 step16-P1 同型）——读路径的
    /// Enter 写 AsyncLocal 落在 async 体内不回流调用方，稳态每读重付一次 EC 拷贝（探针
    /// readprewarm A/B 裁决）。</remarks>
    public ValueTask<T?> GetAsync<T>(object key, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        // D4/D7 已内联进 GetByKeyEntryAsync 的状态机（2026-11-01），这里不再套包装层；
        // 起点在进入方法首行取，判定窗口覆盖连接获取与租约进入。
        return GetByKeyEntryAsync<T>(key, ct);
    }

    // ── G2 证伪回退（2026-10-14 并发塌方定位轮，勿重开此形态）──
    // 非 async 入口调用 EnterReadOnly 时，Enter 内的 AsyncLocal 写（_currentOperationOwner.Value = this）
    // 直接落在调用方活 ExecutionContext 上——async 方法体内的写会被 async method builder 在
    // 同步完成路径上还原（step16-P1 既有知识，"async 方法体内写 AsyncLocal 的值不跨该调用持久"），
    // 非 async 入口没有这层包含。每操作新会话 = 每次写入一个<b>全新的 AsyncLocal 实例键</b>
    //（SessionOperationState 每会话两个 AsyncLocal 字段），调用方 EC map 随操作数无界线性增长，
    // AsyncLocal.Value setter 的 O(N) map 拷贝使长循环总成本 O(N²)——PerfHub 并发臂（饱和循环）
    // 实测 20× 塌方（P50 6.6→133.7µs，8.65×于地板），短迭代批项不可见。入口回到 async 形态
    //（写落在 async 体内被包含），G2 的状态机盒收益（~72-96B，[推断]级）不构成重开理由。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3776",
        Justification = "超时解包作为独立 catch 分支叠加在既有「直调、重试」编排上；把异常翻译抽走会把同一段控制流的两个关注点拆到两处，可读性反而下降")]
    private async ValueTask<T?> GetByKeyEntryAsync<T>(object key, CancellationToken ct)
        where T : class, new()
    {
        // M1：D4/D7 判定已移入 GetByKeyCoreAsync 执行内核（每次尝试独立，不覆盖重试累计耗时）
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            // v4.0 优化 B：CurrentState 单次快照--与 From<T> 对齐，替代 3 次独立 Volatile.Read（每次省 ~2 次内存屏障）。
            // P1-2：三查合一（From<T> 同型）。刀1：静态缓存命中零查找；刀2：事务单次取用贯穿
            //（原 Entry 弹性检查与槽路径重设各取一次，各省一次 lock）。
            EntityRuntimeInfo info = GetEntityInfo<T>();
            DbTransaction? activeTransaction = GetActiveTransaction();

            // step8 连接治理：并行读作用域内走读池（每尝试独立获取/归还）；作用域外保持
            // 主连接形态（复用槽有效）。
            if (_operationState.ParallelReadsEnabled)
            {
                // R3（2026-10-12）：直通分支免闭包直调（主分支 C10 同型；作用域与事务互斥
                // ITM-798，无需事务判定）。原闭包捕获 6 变量 + this，直通时约 250-300B/op 纯浪费。
                ResilienceExecutor parallelExecutor = Resilience;
                if (parallelExecutor.IsPassThrough)
                {
                    return await ParallelGetByKeyCoreAsync<T>(info, key, ct).ConfigureAwait(false);
                }
                // R4-λ:static lambda + 值元组状态,闭包归零(static 委托按调用点缓存)
                return await parallelExecutor.ExecuteAsync(
                    static (state, token) => state.Session.ParallelGetByKeyCoreAsync<T>(state.Info, state.Key, token).AsTask(),
                    (Session: this, Info: info, Key: key),
                    ct).ConfigureAwait(false);
            }

            // B05：四处读入口的弹性编排合为 ExecuteReadWithResilienceAsync 单点
            //（首发直路 / IsPassThrough 直通 / 瞬时失败续跑语义逐位不变）。
            return await ExecuteReadWithResilienceAsync(
                static (state, token) => state.Session.GetByKeyCoreAsync<T>(
                    state.Info, state.Tx, state.Key, token).AsTask(),
                (Session: this, Info: info, Tx: activeTransaction, Key: key),
                activeTransaction, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // C2：reader 路径的连接异常同样要标记判死，否则下一个读操作不会重建连接
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>GetAsync 并行读作用域分支的执行核心（R3 抽出）：参数直传不捕获，
    /// 直通直调与弹性重试共用。失败时池连接丢弃（A1 语义），成功归还。
    /// 刀1：签名改携 EntityRuntimeInfo（features/工厂/列名/表名一次取全）。</summary>
    private async ValueTask<T?> ParallelGetByKeyCoreAsync<T>(
        EntityRuntimeInfo info, object key, CancellationToken token)
        where T : class, new()
    {
        string commandText = GetGetByKeySqlFast<T>(info);
        DbConnection connection = await AcquireReadConnectionAsync(token).ConfigureAwait(false);
        bool healthy = false;
        try
        {
            await using DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = commandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindGeneratedKeyParameter<T>(info, cmd, key);
            BindDefaultFilterParameters(cmd, info.Features);
            T? row = await ExecuteReaderMaterializeWithPoisonAsync<
                SingleRowCrudMaterializer<T>, SingleRowCrudState<T>, T?>(
                cmd, CommandKind.Select,
                new SingleRowCrudState<T>((Func<DbDataReader, T>)info.RowFactory, PreferSynchronousRowRead),
                token).ConfigureAwait(false);
            healthy = true;
            return row;
        }
        catch (Exception ex)
        {
            // F08（2026-12-25）：超时归一与判死由执行内核承担；此处只兜非内核异常（建命令/绑定）。
            MarkConnectionPoisoned(ex);
            throw;
        }
        finally
        {
            await ReleaseOrDiscardReadConnectionAsync(connection, healthy).ConfigureAwait(false);
        }
    }

    /// <summary>GetAsync 主连接分支的执行核心（C10 抽出）：参数直传不捕获，供直通直调与
    /// 弹性重试共用——语义与原内联闭包逐位一致（复用槽晋升/新建命令/单行物化）。
    /// P1-2：首参由注册表快照改为 CRUD 元数据（合并视图携带，晋升判定免二次查找）。
    /// 刀1：改携完整 EntityRuntimeInfo；刀2：事务由调用方单次取用传入；刀3：槽命中路径
    /// 守卫式重设（Transaction/CommandTimeout 同值不重设，省 SqliteCommand setter 重验证）。</summary>
    private async ValueTask<T?> GetByKeyCoreAsync<T>(
        EntityRuntimeInfo info, DbTransaction? activeTransaction, object key, CancellationToken token)
        where T : class, new()
    {
        try
        {
            // v4.6：缓存完整 GetAsync SQL（含表名/PK/过滤），消除每次插值 + QuoteIdentifier
            // F6b：4 槽静态缓存零字典查找（原 FilterForms + GetByKeySql 两次元组键哈希/读）
            string commandText = GetGetByKeySqlFast<T>(info);

            // PL-2 扩展（2026-09-25）：单行读命令惰性晋升——与写路径同一模式。
            // SQLite 本地 RTT≈0，读路径每操作成本即命令新建/释放 + prepare（驱动语句缓存
            // 按命令实例生效，换命令即重编译）。
            DbCommand? reused = TryAcquireGetByKeyCommand<T>(
                commandText, key, GetCrudPlan<T>(info), info, activeTransaction, out bool prepareGetByKey);
            if (reused is not null)
            {
                await PreparePromotedCommandAsync(reused, prepareGetByKey, token).ConfigureAwait(false);
                return await ExecuteReaderMaterializeWithPoisonAsync<
                    SingleRowCrudMaterializer<T>, SingleRowCrudState<T>, T?>(
                    reused, CommandKind.Select,
                    new SingleRowCrudState<T>((Func<DbDataReader, T>)info.RowFactory, PreferSynchronousRowRead),
                    token).ConfigureAwait(false);
            }

            await using DbCommand cmd = CreateCommand(activeTransaction);
            cmd.CommandText = commandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindGeneratedKeyParameter<T>(info, cmd, key);
            BindDefaultFilterParameters(cmd, info.Features);

            return await ExecuteReaderMaterializeWithPoisonAsync<
                SingleRowCrudMaterializer<T>, SingleRowCrudState<T>, T?>(
                cmd, CommandKind.Select,
                new SingleRowCrudState<T>((Func<DbDataReader, T>)info.RowFactory, PreferSynchronousRowRead),
                token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // F08（2026-12-25）：超时归一与判死由执行内核承担；此处只兜非内核异常。
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>查询全表。（R4 预热包装同 <see cref="GetAsync{T}"/>。）</summary>
    public ValueTask<List<T>> GetAllAsync<T>(CancellationToken ct = default)
        where T : class, new()
    {
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        // D4/D7 已内联进 GetAllEntryAsync 的状态机（2026-11-01），这里不再套包装层。
        return GetAllEntryAsync<T>(ct);
    }

    // G2 证伪回退（2026-10-14，勿重开非 async 租约入口）：理由见 GetByKeyEntryAsync 上方登记
    private async ValueTask<List<T>> GetAllEntryAsync<T>(CancellationToken ct)
        where T : class, new()
    {
        // M1：D4/D7 判定已移入 GetAllCoreAsync 执行内核（每次尝试独立，不覆盖重试累计耗时）
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            // v4.0 优化 B：CurrentState 单次快照--与 GetAsync 和 From<T> 对齐。
            // P1-2：三查合一（From<T>/GetByKey 同型，合并视图一次取全）。刀1：静态缓存零查找；
            // 刀2：事务单次取用（原弹性检查与 lease 内 CreateCommand 各取一次）。
            EntityRuntimeInfo info = GetEntityInfo<T>();
            DbTransaction? activeTransaction = GetActiveTransaction();

            // B05：与 GetByKey / GetByKeyMany / 聚合标量共用弹性编排单点。
            return await ExecuteReadWithResilienceAsync(
                static (state, token) => state.Session.GetAllCoreAsync<T>(
                    state.Info, state.Tx, token).AsTask(),
                (Session: this, Info: info, Tx: activeTransaction),
                activeTransaction, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // C2：reader 路径的连接异常同样要标记判死，否则下一个读操作不会重建连接
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>GetAllAsync 的执行核心（C10 抽出）：参数直传不捕获，直通直调与弹性重试共用。
    /// 刀1：改携 EntityRuntimeInfo（forms/绑定经 features 省查找）；刀2：事务传入。
    /// M4.1（2026-10-31 极致性能轮）：主连接形态接直查复用槽——SQL 文本经 4 槽静态缓存恒稳定，
    /// 晋升后每次全表查询省命令创建/释放与租户参数重建（P1-1 同型；实测 2000 行读省 ~300B/次）。</summary>
    private async ValueTask<List<T>> GetAllCoreAsync<T>(
        EntityRuntimeInfo info, DbTransaction? activeTransaction, CancellationToken token)
        where T : class, new()
    {
        try
        {
            string commandText = GetGetAllSqlFast<T>(info);
            int tenantSlots = HasTenantFilter(info.Features) ? 1 : 0;
            DbCommand? reused = TryAcquireReusableDirectCommand(commandText);
            if (reused is not null)
            {
                if (reused.Parameters.Count == 0)
                    BindDefaultFilterParameters(reused, info.Features);
                if (reused.Parameters.Count == tenantSlots)
                {
                    ApplyReusableCommandState(reused, activeTransaction, commandText);
                    if (_querySlot is { } getAllSlot)
                        await getAllSlot.EnsurePreparedAsync(token).ConfigureAwait(false);
                    if (tenantSlots > 0)
                        reused.Parameters[^1].Value = _tenantId;
                    List<T> reusedList = await ExecuteReaderMaterializeWithPoisonAsync<
                        ListCrudMaterializer<T>, ListCrudState<T>, List<T>>(
                        reused, CommandKind.Select,
                        new ListCrudState<T>(
                            (Func<DbDataReader, T>)info.RowFactory, GetMaterializedCapacity<T>(),
                            PreferSynchronousRowRead, LazyEmptyAllocation: false),
                        token).ConfigureAwait(false);
                    RecordMaterializedCount<T>(reusedList.Count);
                    return reusedList;
                }
                // 参数形态漂移（理论不可达：同 SQL 恒同参数集）——回退新建路径，槽保留其命令
            }

            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            // G4（五轮微项包）：完整 SQL 走 4 槽静态缓存（F6b 同型，原 per-(Type,Dialect,forms) 字典）。
            cmd.CommandText = commandText;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindDefaultFilterParameters(cmd, info.Features);

            // 初始容量取会话内上次行数（无记录 16）；超出部分池化收集后一次精确分配
            List<T> list = await ExecuteReaderMaterializeWithPoisonAsync<
                ListCrudMaterializer<T>, ListCrudState<T>, List<T>>(
                cmd, CommandKind.Select,
                new ListCrudState<T>(
                    (Func<DbDataReader, T>)info.RowFactory, GetMaterializedCapacity<T>(),
                    PreferSynchronousRowRead, LazyEmptyAllocation: false),
                token).ConfigureAwait(false);
            RecordMaterializedCount<T>(list.Count);
            lease.MarkHealthy();
            return list;
        }
        catch (Exception ex)
        {
            // F08（2026-12-25）：超时归一与判死由执行内核承担；此处只兜非内核异常。
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>物化容量启发（step8-T6/M3-2）：会话内记录 (实体类型 → 上次物化行数)，
    /// 全表/宽查询的 List 初始容量取它——重复查询同表（分页轮询/报表形态）零扩容拷贝；
    /// 首次查询无记录时 16（v4.0 优化 D 原值，行为兼容）。写路径不参与。
    /// <para>M4.6（2026-10-31）：记录宿主移到 <see cref="SessionOperationState"/>——LINQ 管线
    /// 经 <c>QueryExecutionState.OperationState</c> 共享同一份记录，直查族与 LINQ 路径的
    /// 容量启发从此同源。并发语义不变（作用域内读并发由 ConcurrentDictionary 兜住）。</para></summary>
    private int GetMaterializedCapacity<T>() where T : class
        => _operationState.GetMaterializedCapacity<T>();

    private void RecordMaterializedCount<T>(int count) where T : class
        => _operationState.RecordMaterializedCount<T>(count);

    // ─── 多键点读（GetByKeyManyAsync，2026-11-05 性能方案 Phase 1）──────

    /// <summary>多键点读的语句成分集合——(Type, 方言) 缓存的引用列清单与引用标识符，
    /// 加一次算好的过滤子句。打包为单参，避免各形态 SQL 构建器与执行器的参数列表超长（S107）。</summary>
    private readonly record struct ReadManyIdentifiers(
        string SelectColumns, string QuotedTable, string QuotedPk, string Filter);

    /// <summary>PT-3（2026-12-03）：多键点读语句成分的唯一构建点（静态槽取用器与 IN 回退共用）。
    /// 成分本身多数来自 (Type, 方言) 缓存；一次构建供两种形态与 IN 分批复用。</summary>
    private ReadManyIdentifiers BuildReadManyIdentifiers<T>(EntityRuntimeInfo info)
        where T : class, new()
        => new(
            GetSelectColumns<T>(info.ColumnNames),
            SqlSlots<T>.QuotedTableNameOrBuilt(info.TableName),
            TProvider.QuoteIdentifier(info.PkColumn!),
            GetDefaultFilterFragment<T>(info.Features));

    /// <summary>PT-3：多键点读 SQL 的 4 槽静态取用——<paramref name="jsonEachForm"/> 选
    /// json_each 或 <c>= ANY</c> 形态。SQL 由 (T, 方言, 过滤位, 形态) 唯一决定（语句文本与
    /// 键数无关，单参数名恒定），命中路径零 QuoteIdentifier 与零拼接；未命中构建一次，
    /// 并发重复构建同输入恒同输出（与 MigrateAsync 同族的良性竞态）。</summary>
    private string GetGetByKeyManySql<T>(EntityRuntimeInfo info, bool jsonEachForm)
        where T : class, new()
    {
        SqlSlots<T>.EnsureSqlSlotsGeneration();   // B02：注册表代际切换后清空 SQL 槽
        int slot = FilterSlotBits(info.Features);
        string?[] slots = jsonEachForm ? SqlSlots<T>.GetByKeyManyJsonEach : SqlSlots<T>.GetByKeyManyArray;
        if (slots[slot] is { } cached)
            return cached;
        ReadManyIdentifiers ids = BuildReadManyIdentifiers<T>(info);
        string built = jsonEachForm ? BuildJsonEachReadSql(ids) : BuildArrayReadSql(ids);
        slots[slot] = built;
        return built;
    }

    /// <summary>按主键集合批量读取（多键点读）。方言分流：SQLite 走单参数
    /// <c>json_each</c> 展开（ReadProbe 实测 0.85µs/键，对参数化 IN 快约 4.9 倍、
    /// 分配省约 2.5 倍）；PostgreSQL 走原生 <c>= ANY(数组)</c>；MySQL 与其余回退形态走
    /// 分批 <c>IN (…)</c>（方言感知，G31）。
    /// <para><b>返回顺序</b>：不承诺与 <paramref name="keys"/> 同序——SQL 未加 ORDER BY
    /// 时顺序由执行计划决定，调用方不得依赖输入序。</para>
    /// <para><b>缺键</b>：静默跳过，不返回 null 占位——结果行数可能少于键数
    ///（与 <see cref="GetAsync{T}"/> 单键缺键返回 null 的语义一致，批量形态以行数表达）。</para>
    /// <para><b>空集合</b>：返回空列表，不发 SQL、不抛。</para>
    /// <para><b>默认过滤</b>：<c>[SoftDelete]</c> / <c>[TenantAware]</c> 过滤照常适用
    ///（与 <see cref="GetAsync{T}"/> 同语义——否则批量形态会成为越权或读已软删数据的缺口）。</para>
    /// <para><b>复合主键</b>：不支持，抛 <see cref="InvalidOperationException"/>
    ///（批量键集合需单一主键列；复合主键请逐键 GetAsync）。</para></summary>
    /// <summary>OPT-7（2026-12-03）：多键点读的<b>类型化键重载</b>——在 SQLite <c>json_each</c>
    /// 与 PostgreSQL <c>= ANY(@ids)</c> 路径全程零装箱（消除 <c>IReadOnlyList&lt;object&gt;</c>
    /// 的每键装箱开销）；其余方言或带转换器主键自动回退对象重载。</summary>
    /// <typeparam name="T">实体类型（需有单列主键）。</typeparam>
    /// <typeparam name="TKey">主键 CLR 类型。</typeparam>
    /// <param name="keys">主键值集合（不得为 null，引用类型元素不得为 null）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>命中实体的列表，行数 ≤ <paramref name="keys"/> 的数量；顺序不承诺。</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "公共入口的守卫（null/空集/单主键/元素 null）+ 三条零装箱快路径门控"
            + "（SQLite json_each / PG 数组 / MySQL JSON_TABLE）是方言分流的必然复杂度；"
            + "抽分会重复元数据守卫或引入跨方法状态传递。")]
    public ValueTask<List<T>> GetByKeyManyAsync<T, TKey>(
        IReadOnlyList<TKey> keys, CancellationToken ct = default)
        where T : class, new()
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keys);
        // M9（2026-12-03）：空列表同样先校验元数据与单主键约束（与 BulkDeleteAsync 同口径）
        EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
        if (info.PkColumn is null)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no single primary key for GetByKeyManyAsync; "
                + "use GetAsync per key for composite primary keys.");
        if (keys.Count == 0)
            return new ValueTask<List<T>>(new List<T>());
        if (!typeof(TKey).IsValueType)
            KeyCollectionGuard.ThrowIfContainsNull(keys);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();

        // P-opt-2（2026-12-04）：弹性配置不再强制回退对象重载——类型化路径自带弹性编排
        // （Entry 层 ExecuteReadWithResilienceAsync），零装箱与重试正交。原
        // `!ResilienceConfigured` 门控使默认配置（MaxRetries=3）下 typed
        // 快路径整体失效，20K 键多付 640KB 装箱（实测 55% 分配）。
        // RequiresElapsedCheck 判据保留：其只对 MySQL 生效，而 typed 分支仅 SQLite/PG，
        // 恒不触发（防御形态，未来方言接入超时归一时即时生效）。
        bool typedFastPathAllowed = !CommandTimeoutNormalizer.RequiresElapsedCheck(
            TProvider.Dialect, _commandTimeoutSeconds);
        if (typedFastPathAllowed && TProvider.Dialect == SqlDialect.Sqlite && CanUseTypedJsonEach<T, TKey>(keys))
            return GetByKeyManyTypedJsonEachEntryAsync<T, TKey>(keys, ct);
        if (typedFastPathAllowed && TProvider.Dialect == SqlDialect.PostgreSql && CanUseTypedKeyArrayCopy<T, TKey>(keys))
            return GetByKeyManyTypedPgArrayEntryAsync<T, TKey>(keys, ct);
        // C01（2026-12-06）：MySQL JSON_TABLE 单参数键集（探针 0.48× vs IN 分批）。
        // 不经 typedFastPathAllowed 门控：MySQL 的 RequiresElapsedCheck 恒 true（默认超时 > 0），
        // 而 typed Entry/Core 自带 CommandTimeoutNormalizer 的 Begin/RunAsync 包装（与 SQLite
        // typed 同构），故超时归一与零装箱正交。
        if (TProvider.Dialect == SqlDialect.MySql && CanUseTypedJsonTable<T, TKey>(keys))
            return GetByKeyManyTypedJsonTableEntryAsync<T, TKey>(keys, ct);

        object[] boxed = new object[keys.Count];
        for (int i = 0; i < boxed.Length; i++)
            boxed[i] = keys[i];
        return GetByKeyManyEntryAsync<T>(boxed, ct);
    }

    /// <summary>按主键集合批量点读实体——SQLite 走 <c>json_each</c> 单参数，PostgreSQL 走
    /// <c>= ANY(@ids)</c> 数组，其余方言或能力不足回退分批 <c>IN</c>。</summary>
    /// <param name="keys">主键值集合（可装箱的整型/字符串等；<b>不得含 null</b>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>命中实体的列表，行数 ≤ <paramref name="keys"/> 的数量；顺序不承诺。</returns>
    public ValueTask<List<T>> GetByKeyManyAsync<T>(IReadOnlyList<object> keys, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(keys);
        // M9（2026-12-03）：空列表同样先校验元数据与单主键约束
        EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
        if (info.PkColumn is null)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no single primary key for GetByKeyManyAsync; "
                + "use GetAsync per key for composite primary keys.");
        if (keys.Count == 0)
        {
            return new ValueTask<List<T>>(new List<T>());
        }
        KeyCollectionGuard.ThrowIfContainsNull(keys);
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return GetByKeyManyEntryAsync<T>(keys, ct);
    }

    private async ValueTask<List<T>> GetByKeyManyTypedJsonEachEntryAsync<T, TKey>(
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
            if (!await EnsureJsonEachEngineSupportedAsync<T>(ct).ConfigureAwait(false))
            {
                // 引擎无 json_each：装箱回退对象路径（该形态 typed 无收益，与改前一致）
                object[] boxed = new object[keys.Count];
                for (int i = 0; i < boxed.Length; i++) boxed[i] = keys[i];
                return await ExecuteReadWithResilienceAsync(
                    static (state, token) => state.Session.GetByKeyManyCoreAsync<T>(
                        state.Info, state.Tx, state.Keys, token).AsTask(),
                    (Session: this, Info: info, Tx: activeTransaction, Keys: (IReadOnlyList<object>)boxed),
                    activeTransaction, ct).ConfigureAwait(false);
            }
            // PT-3（2026-12-03）：语句文本走 (T, 方言, 过滤位) 静态槽——命中路径零 QuoteIdentifier 与零拼接
            string jsonEachSql = GetGetByKeyManySql<T>(info, jsonEachForm: true);
            // P-opt-2（2026-12-04）：弹性编排在 Entry、零装箱执行体在 Core——两者正交，
            // 配置弹性后不再整段回退对象重载（原 `!ResilienceConfigured` 门控的默认失效缺口）。
            // F08（2026-12-25）：超时归一由执行内核在单次尝试内完成，本入口不再包 RunAsync。
            return await ExecuteReadWithResilienceAsync(
                static (state, token) => state.Session.GetByKeyManyTypedJsonEachCoreAsync<T, TKey>(
                    state.Info, state.Sql, state.Tx, state.Keys, token),
                (Session: this, Info: info, Sql: jsonEachSql, Tx: activeTransaction, Keys: keys),
                activeTransaction, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>多键点读 SQLite json_each 类型化执行内核（P-opt-2 从 Entry 抽出）：单批/分批执行，
    /// 每次尝试重建命令与连接（幂等读，可被弹性重试重放）；元素经
    /// <c>BuildJsonKeyArrayTextTyped</c> 零装箱序列化。</summary>
    private async Task<List<T>> GetByKeyManyTypedJsonEachCoreAsync<T, TKey>(
        EntityRuntimeInfo info, string jsonEachSql, DbTransaction? activeTransaction,
        IReadOnlyList<TKey> keys, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        // M9（2026-12-03）：超大键集按 KeySetBatchMaxRows 分批（M3：独立于 UNNEST 数组形态批宽），
        // 避免单条 JSON/数组参数过大
        const int maxPerBatch = SqlLimits.KeySetBatchMaxRows;
        if (keys.Count <= maxPerBatch)
        {
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonEachSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayTextTyped(keys, 0, keys.Count)));
            BindDefaultFilterParameters(cmd, info.Features);
            List<T> rows = await ReadManyRowsAsync<T>(info, cmd, keys.Count, ct).ConfigureAwait(false);
            lease.MarkHealthy();
            return rows;
        }
        var combined = new List<T>();
        // K1（2026-12-15）：多批按数据库返回的实际主键去重——集合语义不随批宽变化。
        var seen = new HashSet<object>();
        for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
        {
            int count = Math.Min(maxPerBatch, keys.Count - offset);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = jsonEachSql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            cmd.Parameters.Add(TProvider.CreateParameter(
                ArrayParameterName, BuildJsonKeyArrayTextTyped(keys, offset, count)));
            BindDefaultFilterParameters(cmd, info.Features);
            _ = await AppendRowsAsync<T>(info, cmd, combined, seen, ct).ConfigureAwait(false);
            lease.MarkHealthy();
        }
        return combined;
    }

    private async ValueTask<List<T>> GetByKeyManyTypedPgArrayEntryAsync<T, TKey>(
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
            // PT-3（2026-12-03）：语句文本走 (T, 方言, 过滤位) 静态槽——命中路径零 QuoteIdentifier 与零拼接
            string pgArraySql = GetGetByKeyManySql<T>(info, jsonEachForm: false);
            // P-opt-2（2026-12-04）：弹性编排在 Entry、零装箱执行体在 Core（与 SQLite 侧同构）。
            // F08（2026-12-25）：超时归一由执行内核在单次尝试内完成，本入口不再包 RunAsync。
            return await ExecuteReadWithResilienceAsync(
                static (state, token) => state.Session.GetByKeyManyTypedPgArrayCoreAsync<T, TKey>(
                    state.Info, state.Sql, state.Tx, state.Keys, token),
                (Session: this, Info: info, Sql: pgArraySql, Tx: activeTransaction, Keys: keys),
                activeTransaction, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>多键点读 PostgreSQL <c>= ANY(@ids)</c> 类型化执行内核（P-opt-2 从 Entry 抽出）：
    /// 单批/分批执行，每次尝试重建命令与连接（幂等读，可被弹性重试重放）；键数组由调用方
    /// <c>TKey[]</c> 直接承载，零装箱。</summary>
    private async Task<List<T>> GetByKeyManyTypedPgArrayCoreAsync<T, TKey>(
        EntityRuntimeInfo info, string pgArraySql, DbTransaction? activeTransaction,
        IReadOnlyList<TKey> keys, CancellationToken ct)
        where T : class, new()
        where TKey : notnull
    {
        const int maxPerBatch = SqlLimits.KeySetBatchMaxRows;
        if (keys.Count <= maxPerBatch)
        {
            TKey[] keyArray = keys is TKey[] direct ? direct : [.. keys];
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = pgArraySql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            DbParameter idsParameter = TProvider.CreateArrayParameter(ArrayParameterName, keyArray)
                ?? throw new InvalidOperationException(
                    $"Provider '{TProvider.Name}' rejected the primary-key array for GetByKeyManyAsync.");
            cmd.Parameters.Add(idsParameter);
            BindDefaultFilterParameters(cmd, info.Features);
            List<T> rows = await ReadManyRowsAsync<T>(info, cmd, keys.Count, ct).ConfigureAwait(false);
            lease.MarkHealthy();
            return rows;
        }
        var combined = new List<T>();
        var seen = new HashSet<object>();
        for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
        {
            int count = Math.Min(maxPerBatch, keys.Count - offset);
            var slice = new TKey[count];
            for (int i = 0; i < count; i++) slice[i] = keys[offset + i];
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, ct).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = pgArraySql;
            cmd.CommandTimeout = _commandTimeoutSeconds;
            DbParameter idsParameter = TProvider.CreateArrayParameter(ArrayParameterName, slice)
                ?? throw new InvalidOperationException(
                    $"Provider '{TProvider.Name}' rejected the primary-key array for GetByKeyManyAsync.");
            cmd.Parameters.Add(idsParameter);
            BindDefaultFilterParameters(cmd, info.Features);
            _ = await AppendRowsAsync<T>(info, cmd, combined, seen, ct).ConfigureAwait(false);
            lease.MarkHealthy();
        }
        return combined;
    }

    /// <summary>读路径弹性编排单点（B05，2026-12-12 缺陷 S7）：GetByKey / GetAll /
    /// GetByKeyMany（对象与类型化两族）/ 聚合标量四处同构的「无事务直调 → 首发直路 +
    /// 瞬时失败续跑 → 执行器」收敛为本泛型执行体；core 为静态 lambda + 值元组状态，零闭包。
    /// <para>编排语义与既有内联实现逐位一致（含 <see cref="DirectFirstReadAllowed"/> 首发直路、
    /// <c>IsPassThrough</c> 直通与 <c>ExecuteAfterFirstFailureAsync</c> 续跑）。</para>
    /// <para>F08（2026-12-25）：超时归一（D4 解包 / D7 越线）已下沉到执行内核的单次尝试边界，
    /// 本编排不再接收 <c>unwrapTimeout</c> 或重复解包。</para>
    /// <para>core 必须可重放（只读、每次尝试重建命令/连接），与弹性执行器的幂等契约一致。</para></summary>
    private async ValueTask<TResult> ExecuteReadWithResilienceAsync<TState, TResult>(
        Func<TState, CancellationToken, Task<TResult>> core, TState state,
        DbTransaction? activeTransaction, CancellationToken ct)
    {
        if (activeTransaction is not null || !ResilienceConfigured)
            return await core(state, ct).ConfigureAwait(false);
        if (DirectFirstReadAllowed)
        {
            try
            {
                return await core(state, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && TProvider.IsTransient(ex))
            {
                ResilienceExecutor executor = Resilience;
                if (_options.MaxRetries > 0)
                    return await executor.ExecuteAfterFirstFailureAsync(core, state, ct).ConfigureAwait(false);
                throw;
            }
        }
        ResilienceExecutor fallback = Resilience;
        if (fallback.IsPassThrough)
            return await core(state, ct).ConfigureAwait(false);
        return await fallback.ExecuteAsync(core, state, ct).ConfigureAwait(false);
    }

    /// <summary>多键点读入口（GetAllEntryAsync 同型：租约 + 成功路径零弹性的弹性编排）。</summary>
    private async ValueTask<List<T>> GetByKeyManyEntryAsync<T>(IReadOnlyList<object> keys, CancellationToken ct)
        where T : class, new()
    {
        // M1：D4/D7 判定已移入 GetByKeyManyCoreAsync 执行内核（每次尝试独立，不覆盖重试累计耗时）
        try
        {
            using SessionOperationState.SessionOperationLease operation = EnterReadOnly();
            EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
            DbTransaction? activeTransaction = GetActiveTransaction();
            // P-opt-2：编排抽到 ExecuteReadWithResilienceAsync——与类型化（零装箱）路径共用
            // 同一份弹性语义（首发直路/直通/重试续跑逐位同原内联实现）。
            return await ExecuteReadWithResilienceAsync(
                static (state, token) => state.Session.GetByKeyManyCoreAsync<T>(
                    state.Info, state.Tx, state.Keys, token).AsTask(),
                (Session: this, Info: info, Tx: activeTransaction, Keys: keys),
                activeTransaction, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // C2：reader 路径的连接异常同样要标记判死，否则下一个读操作不会重建连接
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>多键点读执行核心：四条方言形态分流（json_each / JSON_TABLE / = ANY / 分批 IN）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "四种键集形态（json_each / MySQL JSON_TABLE / PG 数组 / IN 回退）与单批/分批"
            + "两层循环是方言分流的必然复杂度；抽分会引入跨方法状态传递，损害可读性"
            + "（BulkDeleteAsync 的同款抑制先例）。")]
    private async ValueTask<List<T>> GetByKeyManyCoreAsync<T>(
        EntityRuntimeInfo info, DbTransaction? activeTransaction, IReadOnlyList<object> keys, CancellationToken token)
        where T : class, new()
    {
        try
        {
            if (info.PkColumn is null)
            {
                throw new InvalidOperationException(
                    $"Type '{typeof(T).Name}' has no single primary key for GetByKeyManyAsync; "
                    + "use GetAsync per key for composite primary keys.");
            }

            // PT-3（2026-12-03）：json_each / = ANY 两条单语句形态的文本走 (T, 方言, 过滤位)
            // 静态槽，命中路径零 QuoteIdentifier 与零拼接；IN 回退的语句成分在进入回退前构建，
            // 单语句形态不再为回退面白付一次成分构造。
            Func<object, object?>? convertKey = info.Crud.Bindings.ConvertDeleteKey;

            // ① SQLite：json_each 单参数（键形态与引擎能力双门控，见 UseJsonEachReadForm）
            const int maxPerBatch = SqlLimits.KeySetBatchMaxRows;
            if (await UseJsonEachReadForm<T>(info, keys, token).ConfigureAwait(false))
            {
                string jsonEachSql = GetGetByKeyManySql<T>(info, jsonEachForm: true);
                if (keys.Count <= maxPerBatch)
                {
                    await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                        readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
                    DbCommand cmd = lease.Command;
                    cmd.CommandText = jsonEachSql;
                    cmd.CommandTimeout = _commandTimeoutSeconds;
                    cmd.Parameters.Add(TProvider.CreateParameter(
                        ArrayParameterName, BuildJsonKeyArrayText(keys, 0, keys.Count, convertKey, typeof(T).Name)));
                    BindDefaultFilterParameters(cmd, info.Features);
                    List<T> rows = await ReadManyRowsAsync<T>(info, cmd, keys.Count, token).ConfigureAwait(false);
                    lease.MarkHealthy();
                    return rows;
                }
                var combinedJson = new List<T>();
                var seenJson = new HashSet<object>();
                for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
                {
                    int count = Math.Min(maxPerBatch, keys.Count - offset);
                    await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                        readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
                    DbCommand cmd = lease.Command;
                    cmd.CommandText = jsonEachSql;
                    cmd.CommandTimeout = _commandTimeoutSeconds;
                    cmd.Parameters.Add(TProvider.CreateParameter(
                        ArrayParameterName, BuildJsonKeyArrayText(keys, offset, count, convertKey, typeof(T).Name)));
                    BindDefaultFilterParameters(cmd, info.Features);
                    _ = await AppendRowsAsync<T>(info, cmd, combinedJson, seenJson, token).ConfigureAwait(false);
                    lease.MarkHealthy();
                }
                return combinedJson;
            }

            // ①b MySQL：JSON_TABLE 单参数键集（C01，2026-12-06；探针 0.48× vs IN 分批）
            if (await ResolveJsonTableKeySetAsync<T>(info, keys, token).ConfigureAwait(false) is { } jsonTableColumn)
            {
                return await ExecuteJsonTableReadAsync<T>(
                    info, activeTransaction, keys, convertKey, jsonTableColumn, token).ConfigureAwait(false);
            }

            // ② PostgreSQL：原生数组 pk = ANY(@ids)（生成物提供主键数组构造器且 Provider 接受该元素类型）
            if (TProvider.Dialect == SqlDialect.PostgreSql
                && IsArrayFormSupported<T>(out Func<IReadOnlyList<object>, int, int, Array?>? buildKeyArray)
                && buildKeyArray is { } builder)
            {
                string pgArraySql = GetGetByKeyManySql<T>(info, jsonEachForm: false);
                if (keys.Count <= maxPerBatch)
                {
                    Array values = builder(keys, 0, keys.Count)
                        ?? throw new InvalidOperationException(
                            $"Type '{typeof(T).Name}' generated a null primary-key array for GetByKeyManyAsync.");
                    await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                        readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
                    DbCommand cmd = lease.Command;
                    cmd.CommandText = pgArraySql;
                    cmd.CommandTimeout = _commandTimeoutSeconds;
                    DbParameter idsParameter = TProvider.CreateArrayParameter(ArrayParameterName, values)
                        ?? throw new InvalidOperationException(
                            $"Provider '{TProvider.Name}' rejected the primary-key array for GetByKeyManyAsync.");
                    cmd.Parameters.Add(idsParameter);
                    BindDefaultFilterParameters(cmd, info.Features);
                    List<T> rows = await ReadManyRowsAsync<T>(info, cmd, keys.Count, token).ConfigureAwait(false);
                    lease.MarkHealthy();
                    return rows;
                }
                var combinedPg = new List<T>();
                var seenPg = new HashSet<object>();
                for (int offset = 0; offset < keys.Count; offset += maxPerBatch)
                {
                    int count = Math.Min(maxPerBatch, keys.Count - offset);
                    Array values = builder(keys, offset, count)
                        ?? throw new InvalidOperationException(
                            $"Type '{typeof(T).Name}' generated a null primary-key array for GetByKeyManyAsync.");
                    await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                        readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
                    DbCommand cmd = lease.Command;
                    cmd.CommandText = pgArraySql;
                    cmd.CommandTimeout = _commandTimeoutSeconds;
                    DbParameter idsParameter = TProvider.CreateArrayParameter(ArrayParameterName, values)
                        ?? throw new InvalidOperationException(
                            $"Provider '{TProvider.Name}' rejected the primary-key array for GetByKeyManyAsync.");
                    cmd.Parameters.Add(idsParameter);
                    BindDefaultFilterParameters(cmd, info.Features);
                    _ = await AppendRowsAsync<T>(info, cmd, combinedPg, seenPg, token).ConfigureAwait(false);
                    lease.MarkHealthy();
                }
                return combinedPg;
            }

            // ③ 回退：分批 IN 占位符（MySQL 与 SQLite/PG 的能力不足形态）
            return await ExecuteInFormReadAsync<T>(
                    info, activeTransaction, keys, convertKey, BuildReadManyIdentifiers<T>(info), token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // F08（2026-12-25）：超时归一与判死由执行内核承担；此处只兜非内核异常。
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>P4（2026-12-15）：多键读的单批物化初始容量预算——稀疏结果不按全部输入键数
    /// 预留背衬数组；配合 ResultListReader 的池化溢出策略，高命中时仍只分配一次精确容量。</summary>
    private const int MultiKeyReadInitialCapacity = 16;

    /// <summary>读取并物化为列表（复用 ResultListReader 的池化内核）。
    /// P4（2026-12-15）：初始容量限制在统一预算内且空结果不分配背衬数组——结果容量随命中
    /// 规模增长；高命中由池化溢出路径最终精确分配。
    /// F05（2026-12-25）：物化迁入统一内核（物化异常 OnFailed/观测收尾/判死）。</summary>
    private ValueTask<List<T>> ReadManyRowsAsync<T>(
        EntityRuntimeInfo info, DbCommand cmd, int capacityHint, CancellationToken token)
        where T : class, new()
    {
        int cap = Math.Clamp(capacityHint, 1, MultiKeyReadInitialCapacity);
        return ExecuteReaderMaterializeWithPoisonAsync<
            ListCrudMaterializer<T>, ListCrudState<T>, List<T>>(
            cmd, CommandKind.Select,
            new ListCrudState<T>(
                (Func<DbDataReader, T>)info.RowFactory, cap,
                SyncRead: PreferSynchronousRowRead, LazyEmptyAllocation: true),
            token);
    }

    /// <summary>P4/K1（2026-12-15）：多批场景的单一结果收集器——直接向同一个 List 追加本批
    /// 物化行（不再为每批建子列表再 AddRange）；<paramref name="seen"/> 非空时按数据库返回的
    /// 实际主键跨批去重（集合语义与批宽无关）。空结果不分配背衬数组。
    /// F05（2026-12-25）：物化迁入统一内核（物化异常 OnFailed/观测收尾/判死）。</summary>
    private ValueTask<int> AppendRowsAsync<T>(
        EntityRuntimeInfo info, DbCommand cmd, List<T> target, HashSet<object>? seen,
        CancellationToken token)
        where T : class, new()
    {
        int pkOrdinal = seen is null ? -1 : ResolveManyReadPkOrdinal(info);
        return ExecuteReaderMaterializeWithPoisonAsync<
            AppendRowsCrudMaterializer<T>, AppendRowsCrudState<T>, int>(
            cmd, CommandKind.Select,
            new AppendRowsCrudState<T>(
                (Func<DbDataReader, T>)info.RowFactory, target, seen, pkOrdinal, PreferSynchronousRowRead),
            token);
    }

    // ─── F05（2026-12-25）：CRUD 物化策略（private readonly struct，供统一内核静态分派）───

    /// <summary>F05：单行读共用首行读取叶子——按 <see cref="PreferSynchronousRowRead"/> 分流。</summary>
    private static ValueTask<bool> ReadRowWithModeAsync(DbDataReader reader, bool syncRead, CancellationToken ct)
        => syncRead ? new ValueTask<bool>(ReadSync(reader, ct)) : ReadAsync(reader, ct);

    /// <summary>P05（2026-12-25）：单行 NULL 检查叶子——与 <see cref="ReadRowWithModeAsync"/> 同口径分流。</summary>
    private static ValueTask<bool> IsNullWithModeAsync(
        DbDataReader reader, int ordinal, bool syncRead, CancellationToken ct)
        => syncRead
            ? new ValueTask<bool>(IsNullSync(reader, ordinal, ct))
            : new ValueTask<bool>(reader.IsDBNullAsync(ordinal, ct));

    private static bool IsNullSync(DbDataReader reader, int ordinal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reader.IsDBNull(ordinal);
    }

    /// <summary>F05：单行 CRUD 物化状态（行工厂 + 同步读开关）。</summary>
    private readonly record struct SingleRowCrudState<T>(Func<DbDataReader, T> RowFactory, bool SyncRead);

    /// <summary>F05：单行 CRUD 物化策略——GetByKey / ParallelGetByKey 的「首行存在则物化」。</summary>
    private readonly struct SingleRowCrudMaterializer<T> :
        IReaderMaterializer<SingleRowCrudState<T>, T?>
        where T : class
    {
        public static async ValueTask<T?> MaterializeAsync(
            DbDataReader reader, SingleRowCrudState<T> state, CancellationToken ct)
        {
            bool found = await ReadRowWithModeAsync(reader, state.SyncRead, ct).ConfigureAwait(false);
            return found ? state.RowFactory(reader) : default;
        }

        public static int RowCount(T? result) => result is null ? 0 : 1;
    }

    /// <summary>F05：列表 CRUD 物化状态（行工厂 + 初始容量 + 同步读 + 空结果惰性分配）。</summary>
    private readonly record struct ListCrudState<T>(
        Func<DbDataReader, T> RowFactory, int Capacity, bool SyncRead, bool LazyEmptyAllocation);

    /// <summary>F05：列表 CRUD 物化策略——GetAll / ReadManyRows 的整表读取。</summary>
    private readonly struct ListCrudMaterializer<T> :
        IReaderMaterializer<ListCrudState<T>, List<T>>
        where T : class
    {
        public static ValueTask<List<T>> MaterializeAsync(
            DbDataReader reader, ListCrudState<T> state, CancellationToken ct)
            => ResultListReader.ReadAllAsync(
                reader, state.RowFactory, state.Capacity, ct,
                syncRead: state.SyncRead, lazyEmptyAllocation: state.LazyEmptyAllocation);

        public static int RowCount(List<T> result) => result.Count;
    }

    /// <summary>F05：多批追加物化状态（行工厂 + 目标列表 + 跨批去重集合 + 主键 ordinal）。
    /// P05（2026-12-25）：SyncRead——按 <see cref="PreferSynchronousRowRead"/> 分流同步/异步逐行读。</summary>
    private readonly record struct AppendRowsCrudState<T>(
        Func<DbDataReader, T> RowFactory, List<T> Target, HashSet<object>? Seen, int PkOrdinal, bool SyncRead);

    /// <summary>F05：多批追加物化策略——按数据库实际主键跨批去重后追加到同一列表，返回本批追加数。
    /// P05：逐行 Read/IsDBNull 按 SyncRead 分流（两条路径共用同一去重+物化逻辑，不复制规则）。</summary>
    private readonly struct AppendRowsCrudMaterializer<T> :
        IReaderMaterializer<AppendRowsCrudState<T>, int>
        where T : class
    {
        public static async ValueTask<int> MaterializeAsync(
            DbDataReader reader, AppendRowsCrudState<T> state, CancellationToken ct)
        {
            int added = 0;
            while (await ReadRowWithModeAsync(reader, state.SyncRead, ct).ConfigureAwait(false))
            {
                if (state.Seen is not null)
                {
                    object pkKey = DBNull.Value;
                    if (state.PkOrdinal >= 0
                        && !await IsNullWithModeAsync(reader, state.PkOrdinal, state.SyncRead, ct).ConfigureAwait(false))
                    {
                        pkKey = NormalizeDedupKey(reader.GetValue(state.PkOrdinal));
                    }
                    if (!state.Seen.Add(pkKey))
                        continue;
                }
                state.Target.Add(state.RowFactory(reader));
                added++;
            }
            return added;
        }

        public static int RowCount(int result) => result;
    }

    /// <summary>F05：INSERT ... RETURNING 物化状态（行工厂 + 主键回填解析参数）。</summary>
    private readonly record struct InsertWithReturningCrudState<T>(
        Func<DbDataReader, T> RowFactory, bool HasSetId, int PkOrdinal, string? PkColumn);

    /// <summary>F05：INSERT ... RETURNING 物化结果（物化行 + 解析出的自增主键）。</summary>
    private readonly record struct InsertWithReturningCrudResult<T>(T Row, long? GeneratedId);

    /// <summary>F05：INSERT ... RETURNING 物化策略——首行缺失抛「INSERT failed」，先读原始主键并做
    /// CLR 范围校验（M2：越界 int 在任何窄化之前拒绝），再物化整行。</summary>
    private readonly struct InsertWithReturningCrudMaterializer<T> :
        IReaderMaterializer<InsertWithReturningCrudState<T>, InsertWithReturningCrudResult<T>>
        where T : class
    {
        public static async ValueTask<InsertWithReturningCrudResult<T>> MaterializeAsync(
            DbDataReader reader, InsertWithReturningCrudState<T> state, CancellationToken ct)
        {
            if (!await ReadAsync(reader, ct).ConfigureAwait(false))
                throw new InvalidOperationException($"INSERT failed for '{typeof(T).Name}'.");
            long? generatedId = null;
            if (state.HasSetId && state.PkColumn is { } pkColumn)
            {
                int pkOrdinal = state.PkOrdinal >= 0 ? state.PkOrdinal : reader.GetOrdinal(pkColumn);
                if (!await reader.IsDBNullAsync(pkOrdinal, ct).ConfigureAwait(false)
                    && NormalizeGeneratedId(reader.GetValue(pkOrdinal)) is { } rawId)
                {
                    EnsureGeneratedIdInRange(typeof(T), rawId);
                    generatedId = rawId;
                }
            }
            T materialized = state.RowFactory(reader);
            return new InsertWithReturningCrudResult<T>(materialized, generatedId);
        }

        public static int RowCount(InsertWithReturningCrudResult<T> result) => 1;
    }

    /// <summary>F05：UPSERT ... RETURNING 物化状态（行工厂 + 空结果回显实体 + 同步读开关）。</summary>
    private readonly record struct UpsertReturningCrudState<T>(
        Func<DbDataReader, T> RowFactory, T Entity, bool SyncRead);

    /// <summary>F05：UPSERT ... RETURNING 物化策略——空结果（守卫未命中）返回入参实体且行数按 0；
    /// 物化在 Complete 之前完成（原实现先记成功再物化，物化抛异常时观测结果与实际相反）。</summary>
    private readonly struct UpsertReturningCrudMaterializer<T> :
        IReaderMaterializer<UpsertReturningCrudState<T>, (T Entity, bool HasRow)>
        where T : class
    {
        public static async ValueTask<(T Entity, bool HasRow)> MaterializeAsync(
            DbDataReader reader, UpsertReturningCrudState<T> state, CancellationToken ct)
        {
            bool hasRow = await ReadRowWithModeAsync(reader, state.SyncRead, ct).ConfigureAwait(false);
            return (hasRow ? state.RowFactory(reader) : state.Entity, hasRow);
        }

        public static int RowCount((T Entity, bool HasRow) result) => result.HasRow ? 1 : 0;
    }

    private static int ResolveManyReadPkOrdinal(EntityRuntimeInfo info)
    {
        if (info.Plan is { PkOrdinal: >= 0 } plan)
            return plan.PkOrdinal;
        if (info.PkColumn is { } pkColumn)
        {
            for (int i = 0; i < info.ColumnNames.Count; i++)
            {
                if (string.Equals(info.ColumnNames[i], pkColumn, StringComparison.Ordinal))
                    return i;
            }
        }
        return -1;
    }

    private static object NormalizeDedupKey(object value)
        => value switch
        {
            byte[] bytes => Convert.ToHexString(bytes),
            _ => value,
        };

    /// <summary>分批 IN 形态的多键读（MySQL 与能力不足回退）。每批一条命令、独立参数集合
    /// ——牺牲少量命令创建，换取 PG auto-prepare 参数对象缓存窗口在源头不存在（R-UNNESTB 教训）。</summary>
    private async ValueTask<List<T>> ExecuteInFormReadAsync<T>(
        EntityRuntimeInfo info, DbTransaction? activeTransaction, IReadOnlyList<object> keys,
        Func<object, object?>? convertKey, ReadManyIdentifiers ids, CancellationToken token)
        where T : class, new()
    {
        int tenantParamCount = HasTenantFilter(info.Features) ? 1 : 0;
        // 批宽经单一真源（BatchPlan）：每键 1 个参数，行数上限取 MaxRowsPerBatch
        int batchSize = BatchPlan.RowsPerStatement(
            TProvider.Dialect, tenantParamCount, parametersPerRow: 1, rowCap: SqlLimits.MaxRowsPerBatch);

        if (keys.Count <= batchSize)
        {
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = BuildInFormReadSql(keys.Count, ids);
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindInFormReadKeys(cmd, keys, 0, keys.Count, convertKey);
            BindDefaultFilterParameters(cmd, info.Features);
            List<T> rows = await ReadManyRowsAsync<T>(info, cmd, keys.Count, token).ConfigureAwait(false);
            lease.MarkHealthy();
            return rows;
        }

        var results = new List<T>();
        var seen = new HashSet<object>();
        for (int start = 0; start < keys.Count; start += batchSize)
        {
            int batchLen = Math.Min(batchSize, keys.Count - start);
            await using ReadCommandLease lease = await CreateReadRoutedCommandAsync(
                readFromReplica: false, activeTransaction, token).ConfigureAwait(false);
            DbCommand cmd = lease.Command;
            cmd.CommandText = BuildInFormReadSql(batchLen, ids);
            cmd.CommandTimeout = _commandTimeoutSeconds;
            BindInFormReadKeys(cmd, keys, start, batchLen, convertKey);
            BindDefaultFilterParameters(cmd, info.Features);
            _ = await AppendRowsAsync<T>(info, cmd, results, seen, token).ConfigureAwait(false);
            lease.MarkHealthy();
        }
        return results;
    }

    /// <summary>IN 形态的键参数绑定——键值经生成物单键转换器归一（与 BindDelete 的 @p0 同真源）。</summary>
    private static void BindInFormReadKeys(
        DbCommand cmd, IReadOnlyList<object> keys, int start, int length, Func<object, object?>? convertKey)
    {
        for (int i = 0; i < length; i++)
        {
            object key = keys[start + i]
                ?? throw new ArgumentNullException(nameof(keys), "Key collection must not contain null entries.");
            cmd.Parameters.Add(TProvider.CreateParameter(
                TProvider.GetParameterPlaceholder(i), convertKey?.Invoke(key) ?? key));
        }
    }

    /// <summary>json_each 形态的多键读 SQL——单参数名与键数无关，语句文本恒定。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "列清单与标识符是引用后的 (Type, 方言) 缓存，Filter 是内部生成模板，"
            + "键值经单参数 @ids 绑定——无用户值拼入文本（与 GetGetAllSql 同口径）。")]
    private static string BuildJsonEachReadSql(in ReadManyIdentifiers ids)
        => $"SELECT {ids.SelectColumns} FROM {ids.QuotedTable} WHERE {ids.QuotedPk} "
            + $"IN (SELECT value FROM json_each({ArrayParameterName})){ids.Filter}";

    /// <summary>PostgreSQL <c>= ANY</c> 形态的多键读 SQL——单数组参数。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "同 BuildJsonEachReadSql：列清单与标识符为引用缓存、Filter 为内部模板，键值走数组参数绑定。")]
    private static string BuildArrayReadSql(in ReadManyIdentifiers ids)
        => $"SELECT {ids.SelectColumns} FROM {ids.QuotedTable} WHERE {ids.QuotedPk} "
            + $"= ANY({ArrayParameterName}){ids.Filter}";

    /// <summary>分批 IN 形态的多键读 SQL——占位符按下标命名，主键列名与过滤子句为内部模板，
    /// SelectColumns 为 (Type, 方言) 缓存的引用列清单（无用户值进入文本）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
        Justification = "同 BuildJsonEachReadSql：列清单与标识符为引用缓存、Filter 为内部模板，键值一律经 @pN 参数绑定。")]
    private static string BuildInFormReadSql(int batchLen, in ReadManyIdentifiers ids)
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
            for (int i = 0; i < batchLen; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(TProvider.GetParameterPlaceholder(i));
            }
            sb.Append(')');
            sb.Append(ids.Filter);
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    /// <summary>多键读的 json_each 形态门控（读侧）：SQLite 方言 + 首键（经生成物转换器归一后）
    /// 为整型或字符串 + 引擎支持 json_each。与删侧 <c>UseJsonEachDeleteForm</c> 共用同一引擎
    /// 能力缓存；键形态不适用时回退 IN，不写能力缓存（键类型与引擎能力无关）。</summary>
    private async ValueTask<bool> UseJsonEachReadForm<T>(
        EntityRuntimeInfo info, IReadOnlyList<object> keys, CancellationToken ct)
        where T : class, new()
    {
        if (TProvider.Dialect != SqlDialect.Sqlite || SqlSlots<T>.ForceJsonEachInForm)
        {
            return false;
        }
        if (!JsonEachKeyTypeMatches(info.Crud, keys[0]))
        {
            // F03（2026-12-04，P0-03）：键类型与主键不匹配（如 long 主键 + string 键）时
            // json_each 的 JSON 值永远匹配不到列值（存储类不同），多键读会静默返回 0 行。
            // 回退 IN 形态交给 BindDelete 的生成物转换恢复正确语义。不写能力缓存位。
            return false;
        }
        return await EnsureJsonEachEngineSupportedAsync<T>(ct).ConfigureAwait(false);
    }

    /// <summary>InsertOrUpdate —— 单次往返 UPSERT；key-only 实体使用幂等冲突分支，不生成空 SET。
    /// <para>[TenantAware]：冲突更新 SET 不包含 tenant_id（Insert 仍按实体值写入），
    /// UPSERT 不能把已有行搬到别的租户。</para></summary>
    public ValueTask<T> SaveAsync<T>(T entity, CancellationToken ct = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(entity);
        // step16-P1：同 InsertAsync——非 async 入口预热操作归属标记
        if (_operationState.CompletedOps >= SessionOperationState.PrewarmThreshold)
            _operationState.PrewarmCurrentOperationOwner();
        return SaveCoreAsync(entity, null, ct);
    }

    private async ValueTask<T> SaveCoreAsync<T>(
        T entity,
        object? operationOwner,
        CancellationToken ct) where T : class, new()
        => (await SaveCoreWithCountAsync(entity, operationOwner, ct).ConfigureAwait(false)).Entity;

    /// <summary>F14（2026-12-09，P1-12）：带受影响行数的 Save（批量逐条回退路径用）。
    /// 行数口径与集合化路径对齐：默认键插入恒 1 行；非默认键 UPSERT 在 PG/SQLite 上以
    /// RETURNING 是否返回行判定（租户/软删守卫未命中 = 0 行）。MySQL ODKU 无 WHERE 可判，
    /// 恒计 1 行（该形态仅租户/软删守卫 + 逐条回退同时出现时偏差，登记于 CHANGELOG）。</summary>
    private async ValueTask<(T Entity, int Rows)> SaveCoreWithCountAsync<T>(
        T entity,
        object? operationOwner,
        CancellationToken ct) where T : class, new()
    {
        using SessionOperationState.SessionOperationLease operation =
            EnterOperation(operationOwner);
        object? effectiveOperationOwner = operationOwner ?? operation.Owner;
        // v4.0 优化 B 对齐：元数据走每类型静态视图（注册期单调不可变，ITM-758 同源论证）。
        EntityRuntimeInfo info = GetEntityInfoForCrud<T>();
        CrudPlan plan = GetCrudPlan<T>(info);

        if (plan.HasDefaultKey(entity))
        {
            return (await InsertCoreAsync(
                entity, effectiveOperationOwner, ct).ConfigureAwait(false), 1);
        }

        // UPSERT 与乐观锁语义冲突（ITM-503）：ON CONFLICT DO UPDATE 无条件覆盖，
        // 无法表达 "仅当 version 匹配才更新"。带 [ConcurrencyCheck] 的实体若走 UPSERT
        // 会静默 last-write-wins，绕过 UpdateAsync 强制的并发保护——明确失败，引导用
        // InsertAsync（新增）或 UpdateAsync（带乐观锁的更新）。
        if (plan.IncrementVersion is not null)
            throw new NotSupportedException(
                $"SaveAsync (UPSERT) cannot honor [ConcurrencyCheck] on '{typeof(T).Name}'; " +
                "UPSERT overwrites unconditionally and would bypass optimistic locking. " +
                "Use InsertAsync for new rows or UpdateAsync (which enforces the version check) for updates.");

        // v4.1 性能优化：Upsert SQL 预构建为编译期 const，消除运行时 LINQ + string.Join 拼接。
        CommandSqlSet sqls = GetCommandSqls<T>();
        DbTransaction? upsertTransaction = GetActiveTransaction();
        // 租户护栏（2026-10-06）：带租户会话的冲突更新只改本租户行——守卫 SQL 与 @__tenant0
        // 绑定在此收口（UpdateCoreAsync 租户包装的对称面，10-05 审计 P2）。
        bool tenantGuarded = HasTenantFilter(info.Features);
        // M15 补口（2026-12-04）：UPSERT 冲突更新同受软删护栏约束——PG/SQLite 在冲突子句后
        // 追加 WHERE deleted_at IS NULL，MySQL 逐赋值项包 IF（与租户守卫同一机制）。
        bool softDeleteGuarded = HasSoftDeleteUpdateGuard(info.Features);
        string commandText = UpsertGuardedSql<T>(
            TProvider.SupportsReturningClause ? sqls.UpsertReturning : sqls.UpsertMySql,
            tenantGuarded, softDeleteGuarded);

        // S5/P01：无软删守卫形态接命令/参数复用槽（P01 起含租户守卫形态——固定布局写末位租户参数）。
        if (!softDeleteGuarded
            && TryAcquireUpsertCommand(
                commandText, plan, entity, ref _upsertWriteOps, info.Features, upsertTransaction,
                out bool prepareUpsert) is { } reusedUpsert)
        {
            await PreparePromotedCommandAsync(reusedUpsert, prepareUpsert, ct).ConfigureAwait(false);
            return await ExecuteUpsertCommandAsync(
                reusedUpsert, sqls, plan, entity, tenantGuarded: false, softDeleteGuarded: false, ct)
                .ConfigureAwait(false);
        }

        await using DbCommand cmd = CreateCommand(upsertTransaction);
        cmd.CommandTimeout = _commandTimeoutSeconds;
        plan.Bindings.BindUpsert(cmd, entity);
        if (plan.Columns.Upsert.Count != cmd.Parameters.Count)
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' generated {plan.Columns.Upsert.Count} upsert columns but " +
                $"{cmd.Parameters.Count} parameters.");
        if (tenantGuarded)
            BindDefaultFilterParameters<T>(cmd);

        return await ExecuteUpsertCommandAsync(cmd, sqls, plan, entity, tenantGuarded, softDeleteGuarded, ct)
            .ConfigureAwait(false);
    }

    private async ValueTask<(T Entity, int Rows)> ExecuteUpsertCommandAsync<T>(
        DbCommand cmd, CommandSqlSet sqls, CrudPlan plan, T entity,
        bool tenantGuarded, bool softDeleteGuarded, CancellationToken ct)
        where T : class, new()
    {
        try
        {
            (T saved, bool hasRow) = TProvider.SupportsReturningClause
                ? await UpsertWithReturningAsync(cmd, sqls, plan, entity, tenantGuarded, softDeleteGuarded, ct).ConfigureAwait(false)
                : await UpsertWithMySqlAsync(cmd, sqls, entity, tenantGuarded, softDeleteGuarded, ct).ConfigureAwait(false);
            return (saved, hasRow ? 1 : 0);
        }
        catch (Exception ex) when (TProvider.IsUniqueViolation(ex))
        {
            throw new UniqueConstraintViolationException(ex);
        }
        catch (Exception ex)
        {
            // H10（2026-12-03）：SaveCoreAsync 非默认键 UPSERT 路径补齐连接判死
            MarkConnectionPoisoned(ex);
            throw;
        }
    }

    /// <summary>PG/SQLite UPSERT--ON CONFLICT ... DO UPDATE/NOTHING + RETURNING 物化完整行。
    /// v4.1：SQL 改用编译期预构建的 const（sqls.UpsertReturning），消除运行时拼接。
    /// 守卫（2026-10-06 租户 + 2026-12-04 软删）：任一位开启时经
    /// <see cref="DataSession{TProvider}.UpsertGuardedSql"/> 在 RETURNING 前插 WHERE 谓词
    /// （冲突不命中=0 行=静默跳过，返回实体回显）。</summary>
    private async ValueTask<(T Entity, bool HasRow)> UpsertWithReturningAsync<T>(
        DbCommand cmd, CommandSqlSet sqls, CrudPlan plan, T entity,
        bool tenantGuarded, bool softDeleteGuarded, CancellationToken ct)
        where T : class, new()
    {
        cmd.CommandText = UpsertGuardedSql<T>(sqls.UpsertReturning, tenantGuarded, softDeleteGuarded);
        // B08（2026-12-04，P2-12）：首行走同步分流叶子——与 GetAsync/GetAllAsync 同口径
        //（进程内引擎 PreferSynchronousIo 时免除驱动异步外壳的每行 Task 分配）。
        // F05（2026-12-25）：物化先于 Complete（原实现先 Complete 后 RowFactory，物化异常时
        // 行数与观测被记为成功）；物化异常收尾由统一内核承担。
        return await ExecuteReaderMaterializeWithPoisonAsync<
            UpsertReturningCrudMaterializer<T>, UpsertReturningCrudState<T>, (T Entity, bool HasRow)>(
            cmd, CommandKind.Upsert,
            new UpsertReturningCrudState<T>(
                (Func<DbDataReader, T>)plan.Bindings.RowFactory, entity, PreferSynchronousRowRead),
            ct).ConfigureAwait(false);
    }

    /// <summary>MySQL UPSERT--ON DUPLICATE KEY UPDATE。非默认键路径不回填主键：
    /// 主键由入参显式携带，实体键已是权威值；租户护栏 IF 假分支不执行 LAST_INSERT_ID(expr)，
    /// SELECT 会返回会话上一自增值（2026-10-22 终审 P0-2，回填会把实体键改成无关行，
    /// 并让后续 SaveAsync 覆盖该行）。
    /// v4.1：SQL 改用编译期预构建的 const（sqls.UpsertMySql）。
    /// 租户护栏（2026-10-06）：tenantGuarded 时逐赋值项包 IF(tenant_id = @p, …)（ODKU 无 WHERE）。</summary>
    private async ValueTask<(T Entity, bool HasRow)> UpsertWithMySqlAsync<T>(
        DbCommand cmd, CommandSqlSet sqls,
        T entity, bool tenantGuarded, bool softDeleteGuarded, CancellationToken ct)
        where T : class, new()
    {
        if (TProvider.Dialect != SqlDialect.MySql)
            throw new NotSupportedException(
                $"Provider '{TProvider.Name}' does not support RETURNING and has no upsert strategy; " +
                "only the MySQL dialect fallback (ON DUPLICATE KEY UPDATE) is implemented.");

        cmd.CommandText = UpsertGuardedSql<T>(sqls.UpsertMySql, tenantGuarded, softDeleteGuarded);

        // B04（2026-12-12）：生成器不再追加 "; SELECT LAST_INSERT_ID()" 后缀——非默认键
        // UPSERT 的实体键由入参确定（2026-10-22 终审 P0-2：租户护栏假分支下 LAST_INSERT_ID
        // 是会话陈旧值，不能回填）。语句为纯 DML，走 ExecuteNonQuery（每行少一个空结果集）。
        _ = await ExecuteRowsWithPoisonAsync(cmd, CommandKind.Upsert, ct).ConfigureAwait(false);
        // F14：ODKU 无 WHERE 可判，恒计 1 行（守卫假分支的偏差登记于 CHANGELOG）。
        return (entity, true);
    }

    /// <summary>快路径：静态槽命中时零注册表读取。未命中才取 CurrentState 快照走冷路径
    ///（与 <see cref="GetCommandSqls{T}(PalORM_Runtime.RuntimeRegistryState)"/> 同一异常消息）。</summary>
    private static CommandSqlSet GetCommandSqls<T>()
        where T : class, new()
    {
        if (SqlSlots<T>.CommandSqls is { } cached)
            return cached;
        return GetCommandSqls<T>(PalORM_Runtime.CurrentState);
    }

    private static CommandSqlSet GetCommandSqls<T>(
        PalORM_Runtime.RuntimeRegistryState state)
        where T : class, new()
    {
        // G5（2026-10-13 五轮微项包）：刀1 同型静态缓存——Register 拒绝对已注册类型重复注册，
        // 类型级注册表条目单调不可变（ITM-758 live 读安全性论证同源），首次成功查找后按
        // (TProvider, T) 钉死，后续每操作零字典查找。未命中走既有快照路径（异常消息逐位保留），
        // B06 前的生成器程序集缺方言键的抛出发生在缓存写入之前，失败不缓存。
        if (SqlSlots<T>.CommandSqls is { } cached)
            return cached;
        // r19/ITM-703：读调用方传入的同一注册表快照——不再直读 live 注册表
        // （热重载/Register 窗口内避免同一操作跨版本混用元数据）。
        // 评审 2026-09-02 收敛：legacy 无方言 SQL 已从生成物移除（运行时此前即拒绝消费，
        // 见 ITM-684），方言 SQL 是唯一真源。B06 前的生成器模型程序集缺方言键时明确拒绝——
        // 其 legacy 标识符未经引用转义，回退即错误语句。
        if (!state._commandSqlsByDialect.TryGetValue(
                typeof(T), out CommandSqlByDialect sqls))
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no dialect-specific generated SQL. " +
                "The model assembly was compiled with an older PalORM source generator; recompile it against the current version.");
        }
        CommandSqlSet set = sqls.Get(TProvider.Dialect);
        SqlSlots<T>.CommandSqls = set;
        return set;
    }

    // v5.4 精炼：BuildMySqlUpsertSql 运行时死代码已删（原注释自认"运行时不再调用"，
    // 仅 ResilienceTests 作参照物）。UPSERT SQL 唯一真源是 CommandFactoryEmitter 生成的
    // UpsertMySql 编译期常量，形态锁定见 SourceGen.Tests/SnapshotTests（LAST_INSERT_ID
    // 仅自增键双分支）与 DialectSymmetryTests；运行时消费点 UpsertWithMySqlAsync。
}
