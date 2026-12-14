using System.Collections.Concurrent;

namespace PalORM;

/// <summary>非泛型共享缓存--避免泛型 DataSession&lt;TProvider&gt; 中的 static 字段
/// 不跨 TProvider 共享（Sonar S2743）。v4.1 极致降内存优化。</summary>
internal static class DataSessionCache
{
    /// <summary>R3（2026-10-12）：per-(Type, Dialect) 缓存 Upsert 列清单与冲突子句——
    /// BuildUpsertSqlShape 原每次调用 1 LINQ 迭代器 + 2 string.Join + 插值（与
    /// QuotedColumnsCache 同纪律；值由编译期注册表元数据唯一决定）。空 updateColumns 的
    /// 不支持形态不缓存（异常逐次抛出，语义不变）。
    /// <para>G01（2026-12-14）：条目增带拼装原料（<see cref="UpsertShapeCacheEntry"/>）——
    /// 守卫形态改由结构字段经 <see cref="UpsertSqlTemplate.Build"/> 拼装，不再对
    /// <see cref="UpsertShapeCacheEntry.ConflictClause"/> 做文本手术。</para></summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect), UpsertShapeCacheEntry> UpsertShapeCache = new();

    /// <summary>R3（2026-10-12）：per-(Type, Dialect) 缓存逐条 UPDATE 池化路径的每行参数数
    ///（原每次调用建 probe 命令数参；哨兵语义随 B9 先例转为每进程一次）。</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect), int> UpdateRowParamsCache = new();

    /// <summary>M4.4（2026-10-31）：per-(Type, Dialect) 缓存引用后的表名——批量 UPSERT 形状
    /// 缓存命中路径原每次调用一次 QuoteIdentifier（标识符校验 + 新串分配）。表名由注册表
    /// 唯一决定，同 (Type, Dialect) 恒定。</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect), string> QuotedTableNameCache = new();

    /// <summary>per-(Type, Dialect) 缓存 selectColumns 字符串，消除每次 QuoteIdentifier + string.Join。
    /// <para><b>注意形态</b>：本缓存存的是<b>不带表名限定</b>的裸列清单（<c>"id", "status"</c>），
    /// 供 GetAllAsync/GetAsync 的 FROM 单表查询使用。需要表名限定的调用点（QueryBuilder 的
    /// SELECT 列表，JOIN 下防 ambiguous column）走 <see cref="QualifiedColumnSlots{T}"/>（F2a
    /// 已从本类的 (Type, Dialect) 字典迁为闭式泛型静态槽），两者值不同，混用会静默丢掉限定名。</para></summary>
    internal static readonly ConcurrentDictionary<(Type, SqlDialect), string> SelectColumnsCache = new();

    /// <summary>per-(Type, Dialect, softDelete, tenant) 缓存默认过滤的三种拼接形态，消除每次
    /// QuoteIdentifier + 插值。<b>v5.6</b>：值由「条件文本」升级为
    /// <see cref="DefaultFilterForms"/>——三个调用点（COUNT 的裸条件、拼在既有 WHERE 之后的
    /// 追加片段、独立 WHERE 子句）原本各自再做一次插值，现在一次查找同时拿到三种形态。
    ///（G4，2026-10-13 五轮微项包：GetAll/Count 组合句/聚合后缀的<b>语句级</b>缓存已迁
    /// DataSession&lt;TProvider&gt;.SqlSlots&lt;T&gt; 闭式泛型静态槽，本字典仍服务过滤形态的
    /// 构建期真源。）</summary>
    internal static readonly ConcurrentDictionary<(Type, SqlDialect, bool, bool), DefaultFilterForms> FilterFormsCache = new();

    /// <summary>G04（2026-12-14）：缓存键并入列名——软删/租户列名由模型发射后，不同实体可映射
    /// 不同列名（[Column("CustomTenant")] 等），per-Dialect 单键会串实体。片段只含方言标识符
    /// 与 const 参数名，同 (方言, 列名) 内恒定。供 BulkDeleteAsync（语句随批次占位符变化，
    /// 仅后缀可缓存）及 SqlSlots 的 UPDATE/DELETE 租户/软删全句构建期复用。</summary>
    internal static readonly ConcurrentDictionary<(SqlDialect Dialect, string Column), string> TenantAppendFragmentCache = new();

    /// <summary>G04：同上，软删更新护栏追加片段键并入列名。</summary>
    internal static readonly ConcurrentDictionary<(SqlDialect Dialect, string Column), string> SoftDeleteAppendFragmentCache = new();

    /// <summary>B9（2026-10-01 全 API 逐项轮）：批量 UPDATE 上下文（SET 列集 + 引用表名/主键）
    /// 按 (Type, Dialect) 缓存——生成器三处（SQL/Bind/元数据）一致性是编译期事实，probe 验证
    /// 每进程每类型一次即可；原实现每次调用建 1 个 probe 命令 + BindUpdate 约 setColumnCount 个
    /// 参数对象 + LINQ 引用列构建。租户位不缓存（会话态），由 PrepareBatchUpdateContext 每次现算。
    /// 键空间有限（实体类型 × 3 方言）。</summary>
    internal static readonly ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect),
        (string[] SetColumns, string QuotedTable, string QuotedPk)> BatchUpdateContextCache = new();

    /// <summary>F2（2026-10-13 全量重读）：BulkDeleteAsync 类型化重载的等同性探针结果缓存——
    /// 键 = (实体类型, 键 CLR 类型)，值 = "生成物 BuildDeleteKeyArray 对该键类型的产出与
    /// 类型化直拷逐位等价"（双值探针，以生成物自身为真源）。键空间有限（实体 × 键类型组合），
    /// 每组合每进程探测一次后定态。</summary>
    internal static readonly ConcurrentDictionary<(Type EntityType, Type KeyType), bool> TypedKeyIdentityCache = new();

    /// <summary>OPT-11（2026-12-03）：≤64 列实体的位掩码级 PartialUpdate SQL 缓存，
    /// 彻底消除 SortedSet 与 string.Join 键分配。M15：末位 = 软删更新护栏位（与租户位同键，
    /// 会话态变化不会复用另一形状的 SQL）。</summary>
    internal static readonly ConcurrentDictionary<(Type, SqlDialect, ulong, bool, bool), string> PartialUpdateMaskSqlCache = new();

    /// <summary>PT-5（2026-12-03）：掩码缓存的近似计数——与相邻 <see cref="PartialUpdateSqlCache"/>
    /// 同一容量纪律（满员拒写，被拒形状逐次重建）。原实现满员整体清空，临界状态下两条
    /// PartialUpdate 入口（≤64 列走掩码、更宽走列名键）行为不一致且掩码路径反复抖动。</summary>
    private static int _partialUpdateMaskSqlCacheCount;

    internal static void TryAddPartialUpdateMaskSql((Type, SqlDialect, ulong, bool, bool) key, string sql)
    {
        if (Volatile.Read(ref _partialUpdateMaskSqlCacheCount) >= PartialUpdateSqlCacheMaxEntries)
            return;
        if (PartialUpdateMaskSqlCache.TryAdd(key, sql))
            Interlocked.Increment(ref _partialUpdateMaskSqlCacheCount);
    }

    /// <summary>实体级列子集更新的 SQL 缓存——键 = (实体, 方言, 选中列索引串, 是否租户, 是否软删护栏)。
    /// <para><b>容量纪律（PERF-3.2，2026-11-05）</b>：总量上限 <see cref="PartialUpdateSqlCacheMaxEntries"/>，
    /// 满则拒写（与 <c>SqlShapeCache</c> 同纪律）。原注释只按"宽表也通常只有少数几种更新形状"
    /// 推断，但键的列子集位是 <b>2^N</b>（N = 可更新列数）——宽表 + 程序化列选择下形状空间是
    /// 指数级，无上界。被拒的形状此后逐次重建，正确性不受影响。</para></summary>
    internal static readonly ConcurrentDictionary<
        (Type EntityType, SqlDialect Dialect, string Columns, bool Tenant, bool SoftDeleteGuard), string> PartialUpdateSqlCache = new();

    /// <summary>列子集更新 SQL 缓存上限（1024，对齐 <c>SqlShapeCache.MaxEntries</c>）。</summary>
    internal const int PartialUpdateSqlCacheMaxEntries = 1024;

    private static int _partialUpdateSqlCacheCount;

    /// <summary>满员拒写式写入：未满才登记并计数（并发窗口下可略超，偏差量 = 并发 Add 数，无害）。</summary>
    internal static void TryAddPartialUpdateSql(
        (Type EntityType, SqlDialect Dialect, string Columns, bool Tenant, bool SoftDeleteGuard) key, string sql)
    {
        if (Volatile.Read(ref _partialUpdateSqlCacheCount) >= PartialUpdateSqlCacheMaxEntries) return;
        if (PartialUpdateSqlCache.TryAdd(key, sql)) Interlocked.Increment(ref _partialUpdateSqlCacheCount);
    }

    /// <summary>测试隔离（2026-10-31）：注册表恢复到测试前快照时清空全部跨类型缓存。
    /// 键含实体类型，恢复后同一类型可能换表名/列集，旧条目会让热路径读到陈旧 SQL。
    /// <c>DataSession&lt;TProvider&gt;.SqlSlots&lt;T&gt;</c> 的闭式泛型静态槽当前不在此清理范围内
    ///（测试登记见 PoolResetCompletenessTests 与评审报告 P2-1 残余项）。</summary>
    internal static void ClearForTesting()
    {
        UpsertShapeCache.Clear();
        UpdateRowParamsCache.Clear();
        QuotedTableNameCache.Clear();
        SelectColumnsCache.Clear();
        // F2a：限定列清单已迁闭式泛型静态槽，用代际版本号作废旧槽（无法静态枚举全部闭合 T）。
        QueryBuilderShared.ClearQualifiedColumnSlots();
        FilterFormsCache.Clear();
        TenantAppendFragmentCache.Clear();
        SoftDeleteAppendFragmentCache.Clear();
        BatchUpdateContextCache.Clear();
        TypedKeyIdentityCache.Clear();
        PartialUpdateSqlCache.Clear();
        Interlocked.Exchange(ref _partialUpdateSqlCacheCount, 0);
        PartialUpdateMaskSqlCache.Clear();
        Interlocked.Exchange(ref _partialUpdateMaskSqlCacheCount, 0);
        QueryBuilderShared.ClearOrderByClauseText();
    }
}

/// <summary>默认过滤（软删/租户）的三种拼接形态。空过滤时为 <see cref="Empty"/>（三项全空串），
/// 而非 default——后者三项为 null，调用点拼接前取 Length 会 NRE。</summary>
internal readonly record struct DefaultFilterForms(string Condition, string AndFragment, string WhereClause)
{
    /// <summary>无默认过滤（实体既非 [SoftDelete] 也无租户会话）。</summary>
    internal static readonly DefaultFilterForms Empty = new("", "", "");

    /// <summary>由条件文本派生三种形态；空条件映射为 <see cref="Empty"/>。</summary>
    internal static DefaultFilterForms FromCondition(string condition)
        => condition.Length == 0
            ? Empty
            : new DefaultFilterForms(condition, " AND " + condition, " WHERE " + condition);
}

/// <summary>R3/G01：批量 UPSERT 形状的 per-(Type, Dialect) 缓存条目。
/// <para><see cref="ConflictClause"/> 是无守卫形态的最终文本（构建期由
/// <see cref="UpsertSqlTemplate.Build"/> 从本条目其余字段拼出并缓存）；
/// <see cref="ConflictHead"/>/<see cref="AssignmentColumns"/>/<see cref="LastAssignmentIsLastInsertId"/>
/// 是守卫形态的拼装原料——G01 起守卫子句由结构字段现场拼装，不再对
/// <see cref="ConflictClause"/> 做正则 / <c>LastIndexOf</c> 文本手术。</para></summary>
internal readonly record struct UpsertShapeCacheEntry(
    string QuotedColumns,
    string ConflictClause,
    string ConflictHead,
    string[] AssignmentColumns,
    bool LastAssignmentIsLastInsertId);
