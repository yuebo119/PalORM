using System.Collections.Frozen;
using System.ComponentModel;
using System.Data.Common;

namespace PalORM;

/// <summary>M1（2026-12-15）：列值转换种类——决定成员型查询的转换语义与 Max/Min 可用性。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ColumnValueConversionKind : byte
{
    /// <summary>枚举按字符串存储（StoreAs.AsString）——数据库排序为存储字符串顺序，Max/Min 拒绝。</summary>
    EnumString = 1,
    /// <summary>枚举按 int/long 存储（StoreAs.AsInt32/AsInt64）。</summary>
    EnumNumeric = 2,
    /// <summary>[Converter] 自定义双向转换。</summary>
    CustomConverter = 3,
}

/// <summary>M1（2026-12-15）：单列的 CLR ↔ 存储值双向转换器（生成器按列模型发射）。
/// <para>供成员型查询（Set / In / 游标 / Max / Min）复用与 CRUD 写路径同一份持久化映射——
/// 普通同型列不注册，走直接传值零开销。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct ColumnValueConverter
{
    private readonly Func<object?, object?> _toProvider;
    private readonly Func<object?, object?> _fromProvider;
    private readonly Func<IReadOnlyList<object?>, Array>? _toProviderArray;

    /// <summary>构造列值转换器（生成器发射）。</summary>
    public ColumnValueConverter(
        ColumnValueConversionKind kind,
        Func<object?, object?> toProvider,
        Func<object?, object?> fromProvider,
        Func<IReadOnlyList<object?>, Array>? toProviderArray)
    {
        ArgumentNullException.ThrowIfNull(toProvider);
        ArgumentNullException.ThrowIfNull(fromProvider);
        Kind = kind;
        _toProvider = toProvider;
        _fromProvider = fromProvider;
        _toProviderArray = toProviderArray;
    }

    /// <summary>转换种类。</summary>
    public ColumnValueConversionKind Kind { get; }

    /// <summary>CLR 值 → 数据库存储值（null 原样返回 null）。</summary>
    public object? ToProvider(object? value) => value is null ? null : _toProvider(value);

    /// <summary>数据库存储值 → CLR 值（调用方先处理 null/DBNull）。</summary>
    public object? FromProvider(object? value) => value is null ? null : _fromProvider(value);

    /// <summary>批量构造 Provider 侧类型化数组（PG 数组绑定用）；生成物恒发射。</summary>
    public Array? ToProviderArray(IReadOnlyList<object?> values) => _toProviderArray?.Invoke(values);
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>一个模型程序集在编译期生成的实体元数据片段。</para></summary>
/// <remarks>片段仅包含显式构造的类型键和委托，不执行反射或程序集扫描。</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RegistryFragment
{
    /// <summary>生成器与运行时的契约协议版本（P1-8/D9，2026-12-06）。0 = B06 前的生成器未赋值
    /// （兼容路径，跳过校验）；非 0 且与运行时支持版本不符时 <see cref="PalORM_Runtime.Register"/>
    /// 抛带迁移指引的异常。生成物由 <c>PalORM.SourceGen</c> 在用户程序集编译，Core 与 SourceGen
    /// 是两个独立 NuGet 包——本字段是两者唯一的版本握手点。</summary>
    public int ApiVersion { get; init; }

    /// <summary>类型 → 行读取工厂委托（装箱为 object，调用方按实体类型还原泛型）。</summary>
    public required IReadOnlyDictionary<Type, object> RowFactories { get; init; }

    /// <summary>A-03（7.9.0）：类型 → name-bound 行工厂委托（<c>Func&lt;DbDataReader, int[], T&gt;</c> 装箱）。
    /// 可选键集：与 <see cref="RowFactories"/> 同键集（实体 + 投影）；旧生成器片段缺省为空，
    /// 仅开启 <c>DbOptions.MapQueryColumnsByName</c> 时按需读取。</summary>
    public IReadOnlyDictionary<Type, object> NameBoundRowFactories { get; init; }
        = FrozenDictionary<Type, object>.Empty;

    /// <summary>类型 → 数据库表名。其键集是片段的实体全集，其余字典的键以此校验。</summary>
    public required IReadOnlyDictionary<Type, string> TableNames { get; init; }

    /// <summary>类型 → CRUD SQL 集。<b>legacy 兼容载荷（评审 2026-09-02 收敛）</b>：运行时从不消费——
    /// 方言 SQL 走 <see cref="CommandSqlsByDialect"/>（唯一真源），缺方言键时 GetCommandSqls 明确拒绝。
    /// 保留可缺省仅为旧版本生成器模型程序集的注册兼容；当前生成器不再发射此字典。</summary>
    public IReadOnlyDictionary<Type, CommandSqlSet> CommandSqls { get; init; }
        = FrozenDictionary<Type, CommandSqlSet>.Empty;

    /// <summary>类型 → 按数据库方言生成的 CRUD SQL。可选，旧片段可缺省。</summary>
    public IReadOnlyDictionary<Type, CommandSqlByDialect> CommandSqlsByDialect { get; init; }
        = FrozenDictionary<Type, CommandSqlByDialect>.Empty;

    /// <summary>类型 → Insert 参数绑定委托。</summary>
    public required IReadOnlyDictionary<Type, Action<DbCommand, object, int>> BindInsert { get; init; }

    /// <summary>类型 → Update 参数绑定委托。</summary>
    public required IReadOnlyDictionary<Type, Action<DbCommand, object>> BindUpdate { get; init; }

    /// <summary>类型 → Delete 参数绑定委托（接收主键值 object）。</summary>
    public required IReadOnlyDictionary<Type, Action<DbCommand, object>> BindDelete { get; init; }

    /// <summary>类型 → 主键列名。</summary>
    public required IReadOnlyDictionary<Type, string> PkColumns { get; init; }

    /// <summary>类型 → 并发令牌列名。可选键：仅生成器判定可走版本化单语句批量更新时存在
    /// （[ConcurrencyCheck] 列、非空、无转换器、CLR 类型 int/long）。旧片段缺省为空集。</summary>
    public IReadOnlyDictionary<Type, string> ConcurrencyColumns { get; init; }
        = FrozenDictionary<Type, string>.Empty;

    /// <summary>类型 → 版本值参数绑定委托（<c>(parameters, entity, index)</c> 只写 Value）。
    /// 可选键，语义同 <see cref="ConcurrencyColumns"/>。</summary>
    public IReadOnlyDictionary<Type, Action<DbParameter[], object, int>> BindVersionValues { get; init; }
        = FrozenDictionary<Type, Action<DbParameter[], object, int>>.Empty;

    /// <summary>类型 → 版本数组元素类型（PG UNNEST 形态用）。可选键。</summary>
    public IReadOnlyDictionary<Type, Type> VersionArrayElementTypes { get; init; }
        = FrozenDictionary<Type, Type>.Empty;

    /// <summary>类型 → 版本数组分配器（PG UNNEST 形态用，AOT 安全）。可选键。</summary>
    public IReadOnlyDictionary<Type, Func<int, Array>> CreateVersionArrays { get; init; }
        = FrozenDictionary<Type, Func<int, Array>>.Empty;

    /// <summary>类型 → 版本数组填充器（PG UNNEST 形态用）。可选键。</summary>
    public IReadOnlyDictionary<Type, Action<IReadOnlyList<object>, int, int, Array>> FillVersionArrays { get; init; }
        = FrozenDictionary<Type, Action<IReadOnlyList<object>, int, int, Array>>.Empty;

    /// <summary>类型 → 列名数组。注册时做只读快照，片段可安全复用生成代码的静态数组。</summary>
    public required IReadOnlyDictionary<Type, string[]> ColumnNames { get; init; }

    /// <summary>G09（2026-12-09，P1-23）：[Projection] 类型的列序注册（<b>可选键集</b>——
    /// 投影不进 TableNames，不参与 required 键集校验）。注册时合并进
    /// <see cref="PalORM_Runtime.ColumnNames"/>，使 <c>ColumnOrderValidator</c> 对投影类型
    /// 的列序错位同样拦截（ADR-A 防线补齐；旧片段缺省 = 该防线对投影不生效）。</summary>
    public IReadOnlyDictionary<Type, string[]> ProjectionColumnNames { get; init; }
        = FrozenDictionary<Type, string[]>.Empty;

    /// <summary>类型 → (属性名→列名) 映射（用于 Include JOIN ON 子句翻译）。</summary>
    public required IReadOnlyDictionary<Type, IReadOnlyDictionary<string, string>> PropertyToColumn { get; init; }

    /// <summary>M1（2026-12-15）：类型 → (列名 → CLR↔存储值转换器)。可选键集——仅含枚举/
    /// 转换器等特殊列，普通同型列实体不发射条目（缺省 = 该实体无特殊列）。</summary>
    public IReadOnlyDictionary<Type, IReadOnlyDictionary<string, ColumnValueConverter>> ColumnConverters { get; init; }
        = FrozenDictionary<Type, IReadOnlyDictionary<string, ColumnValueConverter>>.Empty;

    /// <summary>Q1（2026-12-15）：类型 → 可空列名清单（稳定键集分页拒绝可空排序列）。
    /// 可选键集——无可空列实体缺省。</summary>
    public IReadOnlyDictionary<Type, string[]> NullableColumns { get; init; }
        = FrozenDictionary<Type, string[]>.Empty;

    /// <summary>类型 → CREATE TABLE DDL。<b>legacy 兼容载荷（评审 2026-09-02 第二批，ADR-J）</b>：
    /// 运行时从不执行——方言 DDL 走 <see cref="CreateTableSqlByDialect"/>（唯一真源），缺方言键时
    /// MigrateAsync 明确拒绝。保留可缺省仅为旧版本生成器模型程序集的注册兼容；当前生成器不再发射。</summary>
    public IReadOnlyDictionary<Type, string> CreateTableSql { get; init; }
        = FrozenDictionary<Type, string>.Empty;

    /// <summary>类型 → 按数据库方言生成的 CREATE TABLE DDL。可选，旧片段可缺省。</summary>
    public IReadOnlyDictionary<Type, CreateTableSqlSet> CreateTableSqlByDialect { get; init; }
        = FrozenDictionary<Type, CreateTableSqlSet>.Empty;

    /// <summary>类型 → 三方言索引 DDL（ADR-B）。可选，无索引注解的片段可缺省。</summary>
    public IReadOnlyDictionary<Type, CreateIndexSqlSet> CreateIndexSqlByDialect { get; init; }
        = FrozenDictionary<Type, CreateIndexSqlSet>.Empty;

    /// <summary>类型 → 设置自增主键委托（MySQL LAST_INSERT_ID 回填用）。键集允许为实体子集。</summary>
    public required IReadOnlyDictionary<Type, Action<object, long>> SetIdDelegates { get; init; }

    /// <summary>M2（2026-12-15）：类型 → 自增主键 CLR 可表示上界（int.MaxValue/long.MaxValue）。
    /// 可选键集——无自增键或旧生成器片段缺省（回填按 long.MaxValue 不拦截）。</summary>
    public IReadOnlyDictionary<Type, long> MaxGeneratedIds { get; init; }
        = FrozenDictionary<Type, long>.Empty;

    /// <summary>类型 → 聚合 CRUD 元数据。</summary>
    public required IReadOnlyDictionary<Type, CrudMetadata> CrudMetadatas { get; init; }

    /// <summary>类型 → 编译期实体能力标志。</summary>
    public required IReadOnlyDictionary<Type, EntityFeatures> EntityFeatures { get; init; }

    /// <summary>类型 → (敏感列名 → 掩码)。ITM-763/764(r21)：[SensitiveData] 的运行时载体——
    /// 审计拦截器经 <see cref="QueryContext.SensitiveParameterMasks"/> 消费（Set 路径在
    /// <c>QueryBuilder.Set</c> 查本表记录参数名→掩码）。可选键：无敏感列的片段可缺省。</summary>
    public IReadOnlyDictionary<Type, IReadOnlyDictionary<string, string>> SensitiveColumnMasks { get; init; }
        = FrozenDictionary<Type, IReadOnlyDictionary<string, string>>.Empty;

    /// <summary>G04（2026-12-14）：类型 → 软删列名（[SoftDelete] 实体）。运行时据此构造
    /// `deleted_at IS NULL` 与软删 UPDATE，不再硬编码列名。可选键：非软删实体缺省。</summary>
    public IReadOnlyDictionary<Type, string> SoftDeleteColumns { get; init; }
        = FrozenDictionary<Type, string>.Empty;

    /// <summary>G04：类型 → 租户列名（[TenantAware] 实体）。可选键：非租户实体缺省。</summary>
    public IReadOnlyDictionary<Type, string> TenantColumns { get; init; }
        = FrozenDictionary<Type, string>.Empty;

    /// <summary>建表拓扑序（ADR-B 限制④）：实体类型数组，被 FK 引用的表排在引用表之前，
    /// 保证空库首迁时前向 FK 引用可建（MigrateAsync 按此序排建表 DDL）。
    /// <para>可选：旧版本生成器片段缺省——缺省实体由 MigrateAsync 按注册字典枚举序兜底。
    /// 多片段合并按注册序拼接（每片段内部已生成期拓扑排序；跨程序集 FK 引用不在
    /// PALORM003 的单程序集扫描面内，不构成拓扑约束）。</para></summary>
    public IReadOnlyList<Type>? TableMigrationOrder { get; init; }
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>P1-2（2026-10-12 全量重读）：实体热路径元数据的合并视图——把
/// <c>From&lt;T&gt;</c>/GetAsync/GetAllAsync 原先的三次独立字典查找
///（RowFactories/TableNames/ColumnNames）收敛为一次；CRUD 元数据与能力标志一并携带，
/// 供 GetByKey 晋升判定与过滤判定免二次查找。Register 时由既有字典构建（键集 = TableNames，
/// 三个源字典经 Register 的键集校验对实体类型恒同时存在），读取零额外开销。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class EntityRuntimeInfo
{
    /// <summary>行读取工厂委托（装箱为 object，调用方按实体类型还原泛型）。</summary>
    public required object RowFactory { get; init; }

    /// <summary>数据库表名。</summary>
    public required string TableName { get; init; }

    /// <summary>列名只读快照。</summary>
    public required IReadOnlyList<string> ColumnNames { get; init; }

    /// <summary>编译期能力标志（软删/租户）。</summary>
    public required EntityFeatures Features { get; init; }

    /// <summary>聚合 CRUD 元数据（值拷贝，注册期一次）。</summary>
    public required CrudMetadata Crud { get; init; }

    /// <summary>S1：CRUD 热路径的引用型视图（注册期由 <see cref="Crud"/> 投影一次）。
    /// 异步方法只持有本引用，避免把 230B 级值类型复制进每个操作的状态机。</summary>
    internal CrudPlan? Plan { get; init; }

    /// <summary>主键绑定委托（注册期快照）——GetByKey/Delete 热路径经静态视图直接取用，
    /// 免去每操作一次 FrozenDictionary 查找。可选：投影类型缺省为 null，消费方按缺失报错。</summary>
    public Action<System.Data.Common.DbCommand, object>? BindDelete { get; init; }

    /// <summary>自增主键回填委托（注册期快照）——INSERT/LAST_INSERT_ID 路径免字典查找。
    /// 无自增主键的实体为 null。</summary>
    public Action<object, long>? SetId { get; init; }

    /// <summary>M2（2026-12-15）：自增主键 CLR 可表示上界（int.MaxValue / long.MaxValue）。</summary>
    public long MaxGeneratedId { get; init; } = long.MaxValue;

    /// <summary>主键列名（注册期快照）——INSERT ... RETURNING 回填与批量删除免字典查找。</summary>
    public string? PkColumn { get; init; }

    /// <summary>并发令牌列名（注册期快照）——版本化单语句批量更新用；不可走该形态的实体为 null。</summary>
    public string? ConcurrencyColumn { get; init; }

    /// <summary>版本值参数绑定委托（MySQL VALUES ROW 形态用）；B06 前的生成器或不可用形态为 null。</summary>
    public Action<DbParameter[], object, int>? BindVersionValue { get; init; }

    /// <summary>版本数组元素类型（PG UNNEST 形态用）；不可用形态为 null。</summary>
    public Type? VersionArrayElementType { get; init; }

    /// <summary>版本数组分配器（PG UNNEST 形态用）；不可用形态为 null。</summary>
    public Func<int, Array>? CreateVersionArray { get; init; }

    /// <summary>版本数组填充器（PG UNNEST 形态用）；不可用形态为 null。</summary>
    public Action<IReadOnlyList<object>, int, int, Array>? FillVersionArray { get; init; }
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>编译时注册表。各模型程序集的 ModuleInitializer 通过 <see cref="Register"/> 合并片段。</para></summary>
/// <remarks>
/// 注册在锁内构造完整不可变状态，并通过一次引用交换发布；外部调用方只能读取快照。
/// <para><b>触达时机契约（评审 2026-09-02 补记）</b>：ModuleInitializer 在其所在模块
/// <b>首次被触达</b>（任一成员被调用/类型被实例化/静态字段被访问等）时执行——引用了
/// 库程序集但从未触达其中任何类型时，该程序集的实体不会注册，运行期表现为
/// "not registered"。跨程序集消费方请确保实体类型被真实引用（或触达该程序集的
/// 任意 PalORM 生成类型）后再使用 <see cref="DataSession{TProvider}"/>。</para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PalORM_Runtime
{
    private static readonly Lock _registrationLock = new();
    private static RuntimeRegistryState _state = RuntimeRegistryState.Empty;
    private static int _registryGeneration;

    /// <summary>注册代际（2026-10-31）：每次 Register 或测试状态恢复递增。
    /// 每类型静态缓存（<see cref="EntityInfoCache"/>、<see cref="MemberResolver"/>）据此判定
    /// 条目是否仍属于当前注册表，避免恢复/热重载后读到陈旧元数据。</summary>
    internal static int RegistryGeneration => Volatile.Read(ref _registryGeneration);

    /// <summary>v3.1 性能优化：单次 Volatile.Read 取回完整不可变状态快照。
    /// <para>调用方在多个字典查找（RowFactories/TableNames/ColumnNames 等）场景应一次取快照复用，
    /// 避免每个属性各自触发 Volatile.Read 与 fence 开销（每次查询省 ~2 次内存屏障）。</para></summary>
    internal static RuntimeRegistryState CurrentState => Volatile.Read(ref _state);

    /// <summary>测试专用状态恢复：全局注册表在进程内只增不减，测试注册合成实体后必须
    /// 恢复到注册前快照，否则随后调用 <c>MigrateAsync</c> 的测试会看到无 DDL 的合成实体。
    /// 仅 Core.Tests 经 IVT 使用；不构成产品契约。</summary>
    internal static void RestoreStateForTesting(RuntimeRegistryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Volatile.Write(ref _state, state);
        // M3'：读-改-写改原子自增，防并发 Register/RestoreState 丢失自增
        Interlocked.Increment(ref _registryGeneration);
        DataSessionCache.ClearForTesting();
    }

    /// <summary>类型 → 行读取工厂委托（装箱为 object，调用方按实体类型还原泛型）。</summary>
    public static FrozenDictionary<Type, object> RowFactories => Volatile.Read(ref _state)._rowFactories;

    /// <summary>A-03（7.9.0）：类型 → name-bound 行工厂委托（<c>Func&lt;DbDataReader, int[], T&gt;</c> 装箱）。</summary>
    public static FrozenDictionary<Type, object> NameBoundRowFactories
        => Volatile.Read(ref _state)._nameBoundRowFactories;

    /// <summary>类型 → 数据库表名。</summary>
    public static FrozenDictionary<Type, string> TableNames => Volatile.Read(ref _state)._tableNames;

    /// <summary>类型 → 按数据库方言生成的 CRUD SQL。</summary>
    public static FrozenDictionary<Type, CommandSqlByDialect> CommandSqlsByDialect
        => Volatile.Read(ref _state)._commandSqlsByDialect;

    /// <summary>类型到 Insert 绑定委托。</summary>
    public static FrozenDictionary<Type, Action<DbCommand, object, int>> BindInsert => Volatile.Read(ref _state)._bindInsert;

    /// <summary>类型 → Update 绑定委托。</summary>
    public static FrozenDictionary<Type, Action<DbCommand, object>> BindUpdate => Volatile.Read(ref _state)._bindUpdate;

    /// <summary>类型 → Delete 绑定委托（接收主键值 object）。</summary>
    public static FrozenDictionary<Type, Action<DbCommand, object>> BindDelete => Volatile.Read(ref _state)._bindDelete;

    /// <summary>类型 → 主键列名。</summary>
    public static FrozenDictionary<Type, string> PkColumns => Volatile.Read(ref _state)._pkColumns;

    /// <summary>类型 → 只读列名列表（编译时确定，零反射）。</summary>
    public static FrozenDictionary<Type, IReadOnlyList<string>> ColumnNames => Volatile.Read(ref _state)._columnNames;

    /// <summary>类型 → (属性名→列名) 映射 (用于 Include JOIN ON 子句翻译)。</summary>
    public static FrozenDictionary<Type, FrozenDictionary<string, string>> PropertyToColumn => Volatile.Read(ref _state)._propertyToColumn;

    /// <summary>M1（2026-12-15）：查列值转换器——无特殊列的实体（绝大多数）一次未命中即返回 false。</summary>
    internal static bool TryGetColumnConverter(Type entityType, string columnName, out ColumnValueConverter converter)
    {
        if (Volatile.Read(ref _state)._columnConverters.TryGetValue(entityType, out var map)
            && map.TryGetValue(columnName, out converter))
        {
            return true;
        }
        converter = default;
        return false;
    }

    /// <summary>Q1（2026-12-15）：列是否可空（生成元数据登记；旧片段/未知列按不可空处理）。</summary>
    internal static bool IsColumnNullable(Type entityType, string columnName)
        => Volatile.Read(ref _state)._nullableColumns.TryGetValue(entityType, out FrozenSet<string>? set)
            && set.Contains(columnName);

    /// <summary>类型 → 按数据库方言生成的 CREATE TABLE DDL。</summary>
    public static FrozenDictionary<Type, CreateTableSqlSet> CreateTableSqlByDialect
        => Volatile.Read(ref _state)._createTableSqlByDialect;

    /// <summary>类型 → 三方言索引 DDL（ADR-B）。</summary>
    public static FrozenDictionary<Type, CreateIndexSqlSet> CreateIndexSqlByDialect
        => Volatile.Read(ref _state)._createIndexSqlByDialect;

    /// <summary>类型 → 设置自增主键委托（MySQL LAST_INSERT_ID 用，零反射）。</summary>
    public static FrozenDictionary<Type, Action<object, long>> SetIdDelegates => Volatile.Read(ref _state)._setIdDelegates;

    /// <summary>M2（2026-12-15）：自增主键上界查询（缺省 long.MaxValue）。</summary>
    internal static bool TryGetMaxGeneratedId(Type entityType, out long max)
        => Volatile.Read(ref _state)._maxGeneratedIds.TryGetValue(entityType, out max);

    /// <summary>类型 → 聚合 CRUD 元数据——单次查找替代四次独立查找。</summary>
    public static FrozenDictionary<Type, CrudMetadata> CrudMetadatas => Volatile.Read(ref _state)._crudMetadatas;

    /// <summary>类型 → 编译期实体能力标志。</summary>
    public static FrozenDictionary<Type, EntityFeatures> EntityFeatures => Volatile.Read(ref _state)._entityFeatures;

    /// <summary>类型 → (敏感列名 → 掩码)。ITM-763(r21)：[SensitiveData] 的运行时载体——
    /// 供 QueryBuilder.Set 在创建参数时记录掩码，审计拦截器据 QueryContext 输出脱敏值。</summary>
    public static FrozenDictionary<Type, IReadOnlyDictionary<string, string>> SensitiveColumnMasks
        => Volatile.Read(ref _state)._sensitiveColumnMasks;

    /// <summary>建表拓扑序（ADR-B 限制④）：被 FK 引用的表排前；旧片段缺省时为 null
    /// （MigrateAsync 按注册字典枚举序兜底）。全实体或 null，无部分序列。</summary>
    public static IReadOnlyList<Type>? TableMigrationOrder
        => Volatile.Read(ref _state)._tableMigrationOrder;

    /// <summary>G04（2026-12-14）：[SoftDelete] 实体的软删列名（生成期由模型发射）。
    /// 未注册/非软删实体抛明确异常——运行时不再硬编码 "deleted_at"。</summary>
    public static string SoftDeleteColumn(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return Volatile.Read(ref _state)._softDeleteColumns.TryGetValue(entityType, out string? column)
            ? column
            : throw new InvalidOperationException(
                $"Type '{entityType.FullName}' has no soft-delete column registered; "
                + "the model assembly was generated before G04 or the entity is not [SoftDelete].");
    }

    /// <summary>G04：软删列名的 "deleted_at" 既有契约回退——注册表尚未含该类型时（旧片段、
    /// 手工构造夹具）使用约定名，保持 B06 前行为。</summary>
    public static string SoftDeleteColumnOrDefault(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return Volatile.Read(ref _state)._softDeleteColumns.TryGetValue(entityType, out string? column)
            ? column
            : "deleted_at";
    }

    /// <summary>G04：[TenantAware] 实体的租户列名（生成期由模型发射）。</summary>
    public static string TenantColumn(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return Volatile.Read(ref _state)._tenantColumns.TryGetValue(entityType, out string? column)
            ? column
            : throw new InvalidOperationException(
                $"Type '{entityType.FullName}' has no tenant column registered; "
                + "the model assembly was generated before G04 or the entity is not [TenantAware].");
    }

    /// <summary>G04：租户列名的 "tenant_id" 既有契约回退（旧片段/手工夹具）。</summary>
    public static string TenantColumnOrDefault(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return Volatile.Read(ref _state)._tenantColumns.TryGetValue(entityType, out string? column)
            ? column
            : "tenant_id";
    }

    /// <summary>当前运行时支持的生成器契约协议版本（P1-8/D9，2026-12-06）。内部契约的破坏性
    /// 变更（删除/改名/改类型/改构造签名/新增 required 成员）必须递增本值；生成器在
    /// <see cref="RegistryFragment.ApiVersion"/> 写入同一值，混用版本在模块初始化期即得到
    /// 可读异常而非 MissingMethodException / NRE。
    /// v2（7.2.0）：删除 <c>CrudMetadata.Sqls</c> 字段与 legacy 6 参构造（API-26）。
    /// v3（7.7.0）：B06 移除 B06 前的生成器回退面（<c>CrudBindings</c> 八成员去可空、删兼容构造）。
    /// v4（7.7.0）：G01——<c>CommandSqlSet</c> 的 UPSERT 两个成员改为 <c>UpsertSqlParts</c> 切段描述。</summary>
    public const int ContractApiVersion = 4;

    /// <summary>原子验证并合并一个模型程序集生成的实体元数据片段。</summary>
    /// <exception cref="InvalidOperationException">同一实体类型已由另一个片段注册，或
    /// <see cref="RegistryFragment.ApiVersion"/> 与运行时协议不兼容。</exception>
    public static void Register(RegistryFragment fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);

        // P1-8/D9：版本握手先于一切校验——0 是B06 前的生成器（未赋值）走兼容路径；
        // 非 0 且不等于当前协议版本时给出可操作的迁移指引（堆栈会指向用户模块初始化，
        // 若无本消息排查成本极高：旧生成物在新运行时上表现为 MissingMethodException/NRE）。
        if (fragment.ApiVersion != 0 && fragment.ApiVersion != ContractApiVersion)
        {
            throw new InvalidOperationException(
                $"PalORM registry contract mismatch: the generated code uses API version "
                + $"{fragment.ApiVersion} but this PalORM.Core runtime supports {ContractApiVersion}. "
                + "PalORM.Core and PalORM.SourceGen are separate NuGet packages — upgrade both to the "
                + "same major version (and rebuild), then rerun. Mixed versions cannot be mixed at runtime.");
        }

        lock (_registrationLock)
        {
            RuntimeRegistryState current = Volatile.Read(ref _state);
            var entityTypes = fragment.TableNames.Keys.ToHashSet();
            // RowFactories 超集校验（v6.0 R1）：[Table] 实体必须全部有物化工厂（缺失=片段残缺，
            // 运行期 QueryAsync 的 not registered 响亮兜底）；[Projection] 类型只进 RowFactories
            // 不进 TableNames（物化注册与实体注册解耦——进 TableNames 会被 MigrateAsync 建表）。
            // 原 SetEquals 校验会拒绝"携带投影键"的片段，与其余 required 字典的语义分化于此。
            Type? missingFactory = entityTypes.FirstOrDefault(
                type => !fragment.RowFactories.ContainsKey(type));
            if (missingFactory is not null)
                throw new InvalidOperationException(
                    $"Registry fragment 'RowFactories' is missing entity type '{missingFactory.FullName}'.");
            // CommandSqls（legacy 兼容载荷）校验放宽为可选键集：旧片段携带、新片段为空集均为合法
            // （评审 2026-09-02 收敛——运行时不消费该载荷，仅要求不含未知实体键）。
            ValidateOptionalKeys(entityTypes, fragment.CommandSqls.Keys, nameof(fragment.CommandSqls));
            ValidateOptionalKeys(entityTypes, fragment.CommandSqlsByDialect.Keys,
                nameof(fragment.CommandSqlsByDialect));
            ValidateRequiredKeys(entityTypes, fragment.BindInsert.Keys, nameof(fragment.BindInsert));
            ValidateRequiredKeys(entityTypes, fragment.BindUpdate.Keys, nameof(fragment.BindUpdate));
            ValidateRequiredKeys(entityTypes, fragment.BindDelete.Keys, nameof(fragment.BindDelete));
            ValidateRequiredKeys(entityTypes, fragment.PkColumns.Keys, nameof(fragment.PkColumns));
            ValidateRequiredKeys(entityTypes, fragment.ColumnNames.Keys, nameof(fragment.ColumnNames));
            ValidateRequiredKeys(entityTypes, fragment.PropertyToColumn.Keys, nameof(fragment.PropertyToColumn));
            ValidateOptionalKeys(entityTypes, fragment.ColumnConverters.Keys, nameof(fragment.ColumnConverters));
            ValidateOptionalKeys(entityTypes, fragment.NullableColumns.Keys, nameof(fragment.NullableColumns));
            // CreateTableSql（legacy 兼容载荷）校验放宽为可选键集：旧片段携带、新片段为空集均为合法
            // （ADR-J——运行时不执行该载荷，仅要求不含未知实体键）。
            ValidateOptionalKeys(entityTypes, fragment.CreateTableSql.Keys, nameof(fragment.CreateTableSql));
            ValidateOptionalKeys(entityTypes, fragment.CreateTableSqlByDialect.Keys,
                nameof(fragment.CreateTableSqlByDialect));
            ValidateOptionalKeys(entityTypes, fragment.CreateIndexSqlByDialect.Keys,
                nameof(fragment.CreateIndexSqlByDialect));
            ValidateRequiredKeys(entityTypes, fragment.CrudMetadatas.Keys, nameof(fragment.CrudMetadatas));
            ValidateRequiredKeys(entityTypes, fragment.EntityFeatures.Keys, nameof(fragment.EntityFeatures));
            ValidateOptionalKeys(entityTypes, fragment.SetIdDelegates.Keys, nameof(fragment.SetIdDelegates));
            ValidateOptionalKeys(entityTypes, fragment.MaxGeneratedIds.Keys, nameof(fragment.MaxGeneratedIds));
            ValidateOptionalKeys(entityTypes, fragment.SensitiveColumnMasks.Keys,
                nameof(fragment.SensitiveColumnMasks));
            ValidateOptionalKeys(entityTypes, fragment.SoftDeleteColumns.Keys,
                nameof(fragment.SoftDeleteColumns));
            ValidateOptionalKeys(entityTypes, fragment.TenantColumns.Keys,
                nameof(fragment.TenantColumns));

            Type? duplicate = entityTypes
                .Where(current._tableNames.ContainsKey)
                .OrderBy(static type => type.FullName, StringComparer.Ordinal)
                .FirstOrDefault();
            if (duplicate is not null)
                throw new InvalidOperationException($"Entity type '{duplicate.FullName}' is already registered in PalORM runtime metadata.");

            var propertyMappings = new Dictionary<Type, FrozenDictionary<string, string>>(current._propertyToColumn);
            foreach (var pair in fragment.PropertyToColumn)
                propertyMappings.Add(pair.Key, pair.Value.ToFrozenDictionary(StringComparer.Ordinal));

            var columnConverters = new Dictionary<Type, FrozenDictionary<string, ColumnValueConverter>>(current._columnConverters);
            foreach (var pair in fragment.ColumnConverters)
                columnConverters.Add(pair.Key, pair.Value.ToFrozenDictionary(StringComparer.Ordinal));

            var nullableColumns = new Dictionary<Type, FrozenSet<string>>(current._nullableColumns);
            foreach (var pair in fragment.NullableColumns)
                nullableColumns.Add(pair.Key, pair.Value.ToFrozenSet(StringComparer.Ordinal));

            var columnNames = new Dictionary<Type, IReadOnlyList<string>>(current._columnNames);
            foreach (var pair in fragment.ColumnNames)
                columnNames.Add(pair.Key, Array.AsReadOnly((string[])pair.Value.Clone()));
            // G09：投影列序并入同一查找面（不参与 required 键集校验——键必须是已注册实体，
            // 投影不在 TableNames）；TryAdd 防与实体列集冲突（生成器保证键不重叠）。
            foreach (var pair in fragment.ProjectionColumnNames)
                columnNames.TryAdd(pair.Key, Array.AsReadOnly((string[])pair.Value.Clone()));

            var crudMetadatas = new Dictionary<Type, CrudMetadata>(current._crudMetadatas);
            foreach (var pair in fragment.CrudMetadatas)
                crudMetadatas.Add(pair.Key, pair.Value.Copy());

            // ITM-763(r21)：敏感列掩码表——内层字典做防御性冻结快照（与 PropertyToColumn 同纪律）
            var sensitiveMasks = new Dictionary<Type, IReadOnlyDictionary<string, string>>(current._sensitiveColumnMasks);
            foreach (var pair in fragment.SensitiveColumnMasks)
                sensitiveMasks.Add(pair.Key, pair.Value.ToFrozenDictionary(StringComparer.Ordinal));

            // 防御性拷贝（ITM-204，与 ColumnNames 纪律对齐）：片段传入的是生成代码
            // static readonly string[] 的裸引用，Get() 返回值可被向下转型修改——
            // 注册时包装为只读快照，保证注册表"完整不可变"声明成立。
            var createIndexSql = new Dictionary<Type, CreateIndexSqlSet>(current._createIndexSqlByDialect);
            foreach (var pair in fragment.CreateIndexSqlByDialect)
            {
                createIndexSql.Add(pair.Key, new CreateIndexSqlSet(
                    Array.AsReadOnly(pair.Value.Sqlite.ToArray()),
                    Array.AsReadOnly(pair.Value.PostgreSql.ToArray()),
                    Array.AsReadOnly(pair.Value.MySql.ToArray())));
            }

            var next = new RuntimeRegistryState
            {
                _rowFactories = Merge(current._rowFactories, fragment.RowFactories),
                _nameBoundRowFactories = Merge(current._nameBoundRowFactories, fragment.NameBoundRowFactories),
                _tableNames = Merge(current._tableNames, fragment.TableNames),
                _commandSqlsByDialect = Merge(
                    current._commandSqlsByDialect, fragment.CommandSqlsByDialect),
                _bindInsert = Merge(current._bindInsert, fragment.BindInsert),
                _bindUpdate = Merge(current._bindUpdate, fragment.BindUpdate),
                _bindDelete = Merge(current._bindDelete, fragment.BindDelete),
                _pkColumns = Merge(current._pkColumns, fragment.PkColumns),
                _concurrencyColumns = Merge(current._concurrencyColumns, fragment.ConcurrencyColumns),
                _bindVersionValues = Merge(current._bindVersionValues, fragment.BindVersionValues),
                _versionArrayElementTypes = Merge(
                    current._versionArrayElementTypes, fragment.VersionArrayElementTypes),
                _createVersionArrays = Merge(
                    current._createVersionArrays, fragment.CreateVersionArrays),
                _fillVersionArrays = Merge(
                    current._fillVersionArrays, fragment.FillVersionArrays),
                _columnNames = columnNames.ToFrozenDictionary(),
                _propertyToColumn = propertyMappings.ToFrozenDictionary(),
                _columnConverters = columnConverters.ToFrozenDictionary(),
                _nullableColumns = nullableColumns.ToFrozenDictionary(),
                _createTableSqlByDialect = Merge(
                    current._createTableSqlByDialect, fragment.CreateTableSqlByDialect),
                _createIndexSqlByDialect = createIndexSql.ToFrozenDictionary(),
                _setIdDelegates = Merge(current._setIdDelegates, fragment.SetIdDelegates),
                _maxGeneratedIds = Merge(current._maxGeneratedIds, fragment.MaxGeneratedIds),
                _crudMetadatas = crudMetadatas.ToFrozenDictionary(),
                _entityFeatures = Merge(current._entityFeatures, fragment.EntityFeatures),
                _sensitiveColumnMasks = sensitiveMasks.ToFrozenDictionary(),
                _softDeleteColumns = Merge(current._softDeleteColumns, fragment.SoftDeleteColumns),
                _tenantColumns = Merge(current._tenantColumns, fragment.TenantColumns),
                _tableMigrationOrder = MergeMigrationOrder(
                    current._tableMigrationOrder, fragment.TableMigrationOrder)
            };

            // P1-2：合并视图在全部源字典定型后从 next 构建（键集 = TableNames；三个源字典经
            // 上方键集校验对实体类型恒同时有值，GetValueOrDefault 的缺省值仅是防御形态）。
            var entityInfo = new Dictionary<Type, EntityRuntimeInfo>(next._tableNames.Count);
            foreach (KeyValuePair<Type, string> pair in next._tableNames)
            {
                IReadOnlyList<string> entityColumnNames = next._columnNames[pair.Key];
                string? pkColumn = next._pkColumns.GetValueOrDefault(pair.Key);
                // 2026-10-20：主键 ordinal 与 RowFactory 同源同序（两者都按注册期
                // ColumnNames 顺序读取），在注册期算一次；-1 表示无主键或投影类型。
                int pkOrdinal = ResolvePkOrdinal(entityColumnNames, pkColumn);
                entityInfo[pair.Key] = new EntityRuntimeInfo
                {
                    RowFactory = next._rowFactories[pair.Key],
                    TableName = pair.Value,
                    ColumnNames = entityColumnNames,
                    Features = next._entityFeatures.GetValueOrDefault(pair.Key),
                    Crud = next._crudMetadatas.GetValueOrDefault(pair.Key),
                    Plan = next._crudMetadatas.TryGetValue(pair.Key, out CrudMetadata crudPlanSource)
                        ? new CrudPlan(crudPlanSource, pkOrdinal)
                        : null,
                    BindDelete = next._bindDelete.GetValueOrDefault(pair.Key),
                    SetId = next._setIdDelegates.GetValueOrDefault(pair.Key),
                    MaxGeneratedId = next._maxGeneratedIds.GetValueOrDefault(pair.Key, long.MaxValue),
                    PkColumn = pkColumn,
                    ConcurrencyColumn = next._concurrencyColumns.GetValueOrDefault(pair.Key),
                    BindVersionValue = next._bindVersionValues.GetValueOrDefault(pair.Key),
                    VersionArrayElementType = next._versionArrayElementTypes.GetValueOrDefault(pair.Key),
                    CreateVersionArray = next._createVersionArrays.GetValueOrDefault(pair.Key),
                    FillVersionArray = next._fillVersionArrays.GetValueOrDefault(pair.Key),
                };
            }
            next._entityInfo = entityInfo.ToFrozenDictionary();

            Volatile.Write(ref _state, next);
            // M3'：读-改-写改原子自增，防并发 Register/RestoreState 丢失自增
            Interlocked.Increment(ref _registryGeneration);
        }
    }

    /// <summary>2026-10-20：主键在 ColumnNames（= RowFactory / RETURNING 结果集）中的序号。
    /// 注册期一次线性扫描，热路径免 reader.GetOrdinal；无主键或名称不在列集内返回 -1。</summary>
    private static int ResolvePkOrdinal(IReadOnlyList<string> columnNames, string? pkColumn)
    {
        if (pkColumn is null)
            return -1;
        for (int i = 0; i < columnNames.Count; i++)
        {
            if (string.Equals(columnNames[i], pkColumn, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    /// <summary>建表拓扑序合并：按片段注册序拼接（每片段内部已生成期拓扑排序）。
    /// 任一片段携带即产生序列；全部缺省（B06 前的生成器）保持 null。</summary>
    private static Type[]? MergeMigrationOrder(Type[]? current, IReadOnlyList<Type>? fragment)
    {
        if (fragment is null) return current;
        var merged = new List<Type>(current?.Length + fragment.Count ?? fragment.Count);
        if (current is not null) merged.AddRange(current);
        merged.AddRange(fragment);
        return [.. merged];
    }

    private static FrozenDictionary<Type, TValue> Merge<TValue>(
        FrozenDictionary<Type, TValue> current,
        IReadOnlyDictionary<Type, TValue> fragment)
    {
        var merged = new Dictionary<Type, TValue>(current);
        foreach (var pair in fragment)
        {
            // ITM-864（r23）：重复键统一友好异常——裸 Add 抛不含类型名的 ArgumentException
            // （跨片段重复注册 [Projection] 类型时 TableNames 查不到该重复，消息不可定位），
            // 与实体重复检测的消息口径一致。锁内抛出、next 未发布，状态不变。
            if (merged.ContainsKey(pair.Key))
                throw new InvalidOperationException(
                    $"Type '{pair.Key.FullName}' is already registered in PalORM runtime metadata.");
            merged.Add(pair.Key, pair.Value);
        }
        return merged.ToFrozenDictionary();
    }

    private static void ValidateRequiredKeys(
        HashSet<Type> entityTypes,
        IEnumerable<Type> metadataTypes,
        string metadataName)
    {
        if (!entityTypes.SetEquals(metadataTypes))
            throw new InvalidOperationException($"Registry fragment '{metadataName}' keys must match TableNames keys.");
    }

    private static void ValidateOptionalKeys(
        HashSet<Type> entityTypes,
        IEnumerable<Type> metadataTypes,
        string metadataName)
    {
        Type? unexpected = metadataTypes.FirstOrDefault(type => !entityTypes.Contains(type));
        if (unexpected is not null)
            throw new InvalidOperationException($"Registry fragment '{metadataName}' contains unknown entity type '{unexpected.FullName}'.");
    }

    internal sealed class RuntimeRegistryState
    {
        internal static readonly RuntimeRegistryState Empty = new();

        // 字段名加 _ 前缀：避免与外部类 PalORM_Runtime 的同名 public 属性构成 Sonar S3218 遮蔽。
        internal FrozenDictionary<Type, object> _rowFactories { get; init; } = FrozenDictionary<Type, object>.Empty;
        internal FrozenDictionary<Type, object> _nameBoundRowFactories { get; init; } = FrozenDictionary<Type, object>.Empty;
        internal FrozenDictionary<Type, string> _tableNames { get; init; } = FrozenDictionary<Type, string>.Empty;
        internal FrozenDictionary<Type, CommandSqlByDialect> _commandSqlsByDialect { get; init; } = FrozenDictionary<Type, CommandSqlByDialect>.Empty;
        internal FrozenDictionary<Type, Action<DbCommand, object, int>> _bindInsert { get; init; } = FrozenDictionary<Type, Action<DbCommand, object, int>>.Empty;
        internal FrozenDictionary<Type, Action<DbCommand, object>> _bindUpdate { get; init; } = FrozenDictionary<Type, Action<DbCommand, object>>.Empty;
        internal FrozenDictionary<Type, Action<DbCommand, object>> _bindDelete { get; init; } = FrozenDictionary<Type, Action<DbCommand, object>>.Empty;
        internal FrozenDictionary<Type, string> _pkColumns { get; init; } = FrozenDictionary<Type, string>.Empty;
        internal FrozenDictionary<Type, string> _concurrencyColumns { get; init; } = FrozenDictionary<Type, string>.Empty;
        internal FrozenDictionary<Type, Action<DbParameter[], object, int>> _bindVersionValues { get; init; }
            = FrozenDictionary<Type, Action<DbParameter[], object, int>>.Empty;
        internal FrozenDictionary<Type, Type> _versionArrayElementTypes { get; init; }
            = FrozenDictionary<Type, Type>.Empty;
        internal FrozenDictionary<Type, Func<int, Array>> _createVersionArrays { get; init; }
            = FrozenDictionary<Type, Func<int, Array>>.Empty;
        internal FrozenDictionary<Type, Action<IReadOnlyList<object>, int, int, Array>> _fillVersionArrays { get; init; }
            = FrozenDictionary<Type, Action<IReadOnlyList<object>, int, int, Array>>.Empty;
        internal FrozenDictionary<Type, IReadOnlyList<string>> _columnNames { get; init; } = FrozenDictionary<Type, IReadOnlyList<string>>.Empty;
        internal FrozenDictionary<Type, FrozenDictionary<string, string>> _propertyToColumn { get; init; } = FrozenDictionary<Type, FrozenDictionary<string, string>>.Empty;
        internal FrozenDictionary<Type, FrozenDictionary<string, ColumnValueConverter>> _columnConverters { get; init; }
            = FrozenDictionary<Type, FrozenDictionary<string, ColumnValueConverter>>.Empty;
        internal FrozenDictionary<Type, FrozenSet<string>> _nullableColumns { get; init; }
            = FrozenDictionary<Type, FrozenSet<string>>.Empty;
        internal FrozenDictionary<Type, CreateTableSqlSet> _createTableSqlByDialect { get; init; } = FrozenDictionary<Type, CreateTableSqlSet>.Empty;
        internal FrozenDictionary<Type, CreateIndexSqlSet> _createIndexSqlByDialect { get; init; } = FrozenDictionary<Type, CreateIndexSqlSet>.Empty;
        internal FrozenDictionary<Type, Action<object, long>> _setIdDelegates { get; init; } = FrozenDictionary<Type, Action<object, long>>.Empty;
        internal FrozenDictionary<Type, long> _maxGeneratedIds { get; init; } = FrozenDictionary<Type, long>.Empty;
        internal FrozenDictionary<Type, CrudMetadata> _crudMetadatas { get; init; } = FrozenDictionary<Type, CrudMetadata>.Empty;
        internal FrozenDictionary<Type, EntityFeatures> _entityFeatures { get; init; } = FrozenDictionary<Type, EntityFeatures>.Empty;
        internal FrozenDictionary<Type, IReadOnlyDictionary<string, string>> _sensitiveColumnMasks { get; init; }
            = FrozenDictionary<Type, IReadOnlyDictionary<string, string>>.Empty;
        internal FrozenDictionary<Type, string> _softDeleteColumns { get; init; } = FrozenDictionary<Type, string>.Empty;
        internal FrozenDictionary<Type, string> _tenantColumns { get; init; } = FrozenDictionary<Type, string>.Empty;
        // P1-2：合并视图由 Register 在源字典定型后填充——init-only 属性无法支持
        // "构建自同批合并结果"的两步形态（private set 对外围类不可见），故用 internal 字段。
        internal FrozenDictionary<Type, EntityRuntimeInfo> _entityInfo
            = FrozenDictionary<Type, EntityRuntimeInfo>.Empty;
        internal Type[]? _tableMigrationOrder { get; init; }
    }
}
