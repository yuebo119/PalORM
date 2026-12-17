using System.ComponentModel;
using System.Data.Common;

namespace PalORM;

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>CRUD 委托与工厂聚合——4 个委托打包为单参数，避免 CrudMetadata ctor 参数过多（S107）。
/// 与 CrudMetadata 同生命周期：注册时一次绑定，运行时按类型查找后调用。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct CrudBindings
{
    /// <summary>Insert 参数绑定委托（支持批量 paramOffset 偏移）。</summary>
    public readonly Action<DbCommand, object, int> BindInsert;
    /// <summary>v4.6：仅设置预分配参数 Value 的委托（跨批参数复用路径）。
    /// B06（2026-12-14）：生成器恒发射，成员非空；B06 前的生成器程序集由 ApiVersion 握手拒绝。</summary>
    public readonly Action<DbParameter[], object, int> BindInsertValues;
    /// <summary>Upsert 参数绑定委托。</summary>
    public readonly Action<DbCommand, object> BindUpsert;
    /// <summary>Update 参数绑定委托。</summary>
    public readonly Action<DbCommand, object> BindUpdate;
    /// <summary>v5.6：仅设置预分配 UPDATE 参数 Value 的委托（批量 UPDATE 参数池路径，
    /// 零 CreateParameter 分配）。B06 前的生成器程序集为 null，消费方应回退逐行绑定。</summary>
    public readonly Action<DbParameter[], object, int> BindUpdateValues;
    /// <summary>行读取工厂委托（装箱为 object）。</summary>
    public readonly object RowFactory;
    /// <summary>v5.6.0：INSERT ... RETURNING 只回主键（生成器静态判定：唯一自增主键之外
    /// 全部列可直接插入且无转换器/OwnedJson/IgnoreOnInsert/Computed/Timestamp——
    /// RETURNING 的整行与插入值恒等，物化等价于返回调用方实体+回填 ID）。
    /// 消费方（InsertCoreAsync）据此走标量读取路径；B06 前的生成器缺省 false 走整行物化。</summary>
    public readonly bool InsertReturningKeyOnly;
    /// <summary>PL-3：INSERT 不读返回（生成器静态判定 SupportsInsertWithoutReturning：
    /// 唯一非自增主键 + 全部列 IsInsertable 且无转换器/OwnedJson——插入值即行值，
    /// 纯 INSERT 即完成语义）。消费方（InsertCoreAsync）走 ExecuteNonQuery 路径，
    /// 省 RETURNING/LAST_INSERT_ID 的读返回与物化；B06 前的生成器缺省 false 走读返回路径。</summary>
    public readonly bool InsertNoReturning;
    /// <summary>PL-3.2：仅设置预分配 UPSERT 参数 Value 的委托（批量 UPSERT 参数池路径，
    /// 与 BindUpsert 同列序）。B06 前的生成器缺省 false 走读返回路径。</summary>
    public readonly Action<DbParameter[], object, int> BindUpsertValues;
    /// <summary>O1（2026-10-01）：二进制 COPY 定型行写入委托（PG Binary COPY 路径，
    /// 与 BindInsertValues 同列序同谓词）。仅当实体全部可插入列的 provider 类型都在
    /// IBinaryRowSink 支持面内时由生成器发射；B06 前的生成器或含未支持类型时为 null，
    /// 消费方回退参数池路径（零行为变化）。</summary>
    public readonly Action<IBinaryRowSink, object>? CopyWriteRow;
    /// <summary>B21（2026-10-01）：INSERT 池 DbType 一次性初始化委托（消费方 = MultiValueBulkInsert
    /// 自建池路径，建池后调用一次）。新旧形态互斥：非 null 时 BindInsertValues 只写 Value
    /// （DbType 已由本委托建立，池存续期内恒定）；null（B06 前的生成器程序集）时 BindInsertValues
    /// 保持"每行写 DbType+Value"的旧形态。</summary>
    public readonly Action<DbParameter[], int> InitInsertParameters;

    /// <summary>UNNEST-1（2026-10-02）：主键数组构造器——把键对象序列转成类型化数组
    /// （<c>BuildDeleteKeyArray(keys, start, count)</c>），供 PG 的 <c>pk = ANY(@ids)</c> 形态使用。
    /// <para>元素类型与元素值均由生成物静态确定（零反射，AOT 安全）；元素值与
    /// <c>BindDelete</c> 同一归一化真源，两条路径绑定语义逐位一致。</para>
    /// <para>返回 null 表示**该实体不支持数组形态**（复合主键——UNNEST 需行构造器数组，
    /// 收益与复杂度不成比例）；B06 前的生成器程序集亦缺此委托。两种情况调用方均回退 IN 占位符形态。</para></summary>
    public readonly Func<IReadOnlyList<object>, int, int, Array?>? BuildDeleteKeyArray;

    /// <summary>UNNEST 阶段 B（2026-10-02）：逐列类型化数组填充器——把实体区间按 UPDATE 列序
    /// （SET 列 → 主键 → 并发令牌）填入调用方预建的数组。
    /// <para><c>FillUpdateColumnArrays(entities, start, count, arrays, arrayOffset)</c>：元素类型
    /// 与元素值均与 <c>BindUpdateValues</c> 同一真源（共享 <c>GetParameterValueExpressionCore</c>
    /// 与 <c>GetUpdateColumnOrder</c>），两条路径绑定语义逐位一致。</para>
    /// <para>返回 null 表示B06 前的生成器程序集；调用方回退 VALUES 形态。</para></summary>
    public readonly Action<IReadOnlyList<object>, int, int, Array[], int>? FillUpdateColumnArrays;

    /// <summary>UNNEST 阶段 B：逐列数组的元素类型（与 <see cref="CrudBindings.FillUpdateColumnArrays"/> 同序同长度）。
    /// <para><b>为什么必须带可空标注</b>：数组元素类型决定能否承载 null——值类型必须建成
    /// <c>T?[]</c>（探针实测 PG 正确写 SQL NULL），非可空列建成裸 <c>T[]</c>（可省一次 Nullable
    /// 包装）。生成期已知，故直接发自真源而非运行时推断。</para>
    /// <para>注册时做只读快照（与 ColumnNames 同纪律）：片段传入的是生成代码的静态数组裸引用。</para></summary>
    public readonly IReadOnlyList<Type>? UpdateColumnArrayElementTypes;

    /// <summary>UNNEST 阶段 B：逐列类型化数组分配器——<c>CreateUpdateColumnArrays(count)</c> 返回
    /// 长度 <c>count</c> 的各列数组，<b>静态类型 <c>new T[count]</c> 分配</b>。
    /// <para><b>为什么分配必须在生成物内</b>：Core 侧按 <c>Type</c> 建数组只能走
    /// <c>Array.CreateInstance(Type, …)</c>，该方法带 <c>RequiresDynamicCode</c>（IL3050），
    /// AOT 下不可用——生成物内写静态类型 <c>new T[count]</c> 才是 AOT 安全的（G4/G6 门禁）。</para></summary>
    public readonly Func<int, Array[]>? CreateUpdateColumnArrays;

    /// <summary>UNNEST 阶段 B：UPSERT 的逐列数组填充器——列序 = <c>IsUpsertable</c> 声明序
    /// （与 <c>BindUpsertValues</c> / <c>UpsertColumns</c> 同源同序）。语义与
    /// <see cref="CrudBindings.FillUpdateColumnArrays"/> 同构，只是列集不同（UPSERT 含非更新列，不含并发令牌）。</summary>
    public readonly Action<IReadOnlyList<object>, int, int, Array[], int>? FillUpsertColumnArrays;

    /// <summary>UNNEST 阶段 B：UPSERT 逐列数组的元素类型（与 <see cref="CrudBindings.FillUpsertColumnArrays"/>
    /// 同序同长度；注册时做只读快照）。</summary>
    public readonly IReadOnlyList<Type>? UpsertColumnArrayElementTypes;

    /// <summary>UNNEST 阶段 B：UPSERT 逐列数组分配器（AOT 安全，同 <see cref="CrudBindings.CreateUpdateColumnArrays"/>）。</summary>
    public readonly Func<int, Array[]>? CreateUpsertColumnArrays;

    /// <summary>N4（2026-10-04 全量复读）：UPSERT 池 DbType 一次性初始化委托（消费方 =
    /// BatchUpsertAsync 自建池路径，建池后调用一次）。新旧形态互斥：非 null 时
    /// <see cref="CrudBindings.BindUpsertValues"/> 只写 Value（DbType 已由本委托建立，池存续期内恒定）；
    /// null（B06 前的生成器程序集）时 BindUpsertValues 保持"每行写 DbType+Value"的旧形态
    ///（B21 对 INSERT 池的契约同构）。</summary>
    public readonly Action<DbParameter[], int> InitUpsertParameters;

    /// <summary>N4（2026-10-04 全量复读）：UPDATE 池 DbType 一次性初始化委托（消费方 =
    /// ExecuteBulkUpdatePooledAsync / ExecuteBulkUpdateBatchesAsync 的参数池，建池后调用一次；
    /// PL-2 单行复用槽不经此——其池经 BindUpdate 建参时已带 DbTypeHint）。新旧形态互斥同
    /// <see cref="CrudBindings.InitUpsertParameters"/>。</summary>
    public readonly Action<DbParameter[], int> InitUpdateParameters;

    /// <summary>2026-10-22：列子集更新——按 UpdateColumns 序号绑定单个 SET 列到调用方预建的
    /// 参数（设置 DbType 提示与 Value）。B06 前的生成器程序集为 null，消费方回退全量 BindUpdate
    /// + 裁剪参数的兼容路径。</summary>
    public readonly Action<object, DbParameter, int> BindUpdateColumn;

    /// <summary>2026-10-22：列子集更新——绑定 UPDATE WHERE 的主键/并发令牌参数，参数名从
    /// <c>parameterOffset</c> 起连续编号。B06 前的生成器程序集为 null（回退路径）。</summary>
    public readonly Action<object, DbCommand, int> BindUpdateWhere;

    /// <summary>C5（2026-12-03）：生成器静态判定——单列主键 CLR 类型为 <c>long</c> 且无
    /// <see cref="ConverterAttribute"/>。仅此时单键复用槽可对 <c>key is long</c> 跳过
    /// <see cref="CrudBindings.ConvertDeleteKey"/>；B06 前的生成器缺省 false（保守走转换器）。</summary>
    public readonly bool IsIdentityLongKey;

    /// <summary>H12（2026-12-03）：生成器静态判定——单列主键无 <see cref="ConverterAttribute"/>
    /// （键值直接透传给驱动无需转换）。用于 <c>BulkDeleteAsync&lt;T, TKey&gt;</c> 替代运行时样本探针。</summary>
    public readonly bool IsIdentityPrimaryKey;

    /// <summary>C3（2026-10-11 执行流程复核）：单键标量转换委托 <c>ConvertDeleteKey(key)</c>——
    /// 主键值归一化产出，与 <c>BindDelete</c> 的 @p0 参数值同一生成真源（两条路径逐位一致，
    /// 契约由 KeyConversionTests 锁定）。消费方：GetByKey 复用槽（TryAcquireGetByKeyCommand）
    /// ——命中时经它就地写键参数 Value，替代原 keyProbe 探针命令的 Clear+重绑形态（每调用省
    /// 一次 CreateParameter，探针命令整体退役）；IN 形态批量删除的后续满批（WriteInFormValues，
    /// C3 延伸 2026-10-11）——每键直写 Value，消除 scratch 载体的每键参数创建。
    /// <para>复合主键或B06 前的生成器程序集为 null——复用槽据此不晋升，走每调用新建命令路径
    /// （与 <see cref="CrudBindings.BindUpdateValues"/> 的旧程序集回退判定同模式）。</para></summary>
    public readonly Func<object, object?>? ConvertDeleteKey;

    /// <summary>构造 CRUD 委托聚合（含静态主键恒等标志，C5/H12）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:Constructor should not have more than 7 parameters",
        Justification = "本聚合承载生成代码的 CRUD 委托与静态标志；新增重载保持旧 23 参二进制兼容。")]
    public CrudBindings(
        Action<DbCommand, object, int> bindInsert,
        Action<DbParameter[], object, int> bindInsertValues,
        Action<DbCommand, object> bindUpsert,
        Action<DbCommand, object> bindUpdate,
        object rowFactory,
        Action<DbParameter[], object, int> bindUpdateValues,
        bool insertReturningKeyOnly,
        bool insertNoReturning,
        Action<DbParameter[], object, int> bindUpsertValues,
        Action<IBinaryRowSink, object>? copyWriteRow,
        Action<DbParameter[], int> initInsertParameters,
        Func<IReadOnlyList<object>, int, int, Array?>? buildDeleteKeyArray,
        Action<IReadOnlyList<object>, int, int, Array[], int>? fillUpdateColumnArrays,
        IReadOnlyList<Type>? updateColumnArrayElementTypes,
        Func<int, Array[]>? createUpdateColumnArrays,
        Action<IReadOnlyList<object>, int, int, Array[], int>? fillUpsertColumnArrays,
        IReadOnlyList<Type>? upsertColumnArrayElementTypes,
        Func<int, Array[]>? createUpsertColumnArrays,
        Action<DbParameter[], int> initUpsertParameters,
        Action<DbParameter[], int> initUpdateParameters,
        Func<object, object?>? convertDeleteKey,
        Action<object, DbParameter, int> bindUpdateColumn,
        Action<object, DbCommand, int> bindUpdateWhere,
        bool isIdentityLongKey,
        bool isIdentityPrimaryKey)
    {
        BindInsert = bindInsert;
        BindInsertValues = bindInsertValues;
        BindUpsert = bindUpsert;
        BindUpsertValues = bindUpsertValues;
        BindUpdate = bindUpdate;
        RowFactory = rowFactory;
        BindUpdateValues = bindUpdateValues;
        InsertReturningKeyOnly = insertReturningKeyOnly;
        InsertNoReturning = insertNoReturning;
        CopyWriteRow = copyWriteRow;
        InitInsertParameters = initInsertParameters;
        BuildDeleteKeyArray = buildDeleteKeyArray;
        FillUpdateColumnArrays = fillUpdateColumnArrays;
        UpdateColumnArrayElementTypes = updateColumnArrayElementTypes;
        CreateUpdateColumnArrays = createUpdateColumnArrays;
        FillUpsertColumnArrays = fillUpsertColumnArrays;
        UpsertColumnArrayElementTypes = upsertColumnArrayElementTypes;
        CreateUpsertColumnArrays = createUpsertColumnArrays;
        InitUpsertParameters = initUpsertParameters;
        InitUpdateParameters = initUpdateParameters;
        ConvertDeleteKey = convertDeleteKey;
        BindUpdateColumn = bindUpdateColumn;
        BindUpdateWhere = bindUpdateWhere;
        IsIdentityLongKey = isIdentityLongKey;
        IsIdentityPrimaryKey = isIdentityPrimaryKey;
    }

    }

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>INSERT/UPSERT/UPDATE 涉及的列名聚合——把三个 IReadOnlyList 打包为单参数。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct CrudColumns
{
    /// <summary>INSERT 涉及的列名（排除自增主键与计算列）。</summary>
    public readonly IReadOnlyList<string> Insert;
    /// <summary>UPSERT 涉及的列名。</summary>
    public readonly IReadOnlyList<string> Upsert;
    /// <summary>UPDATE SET 涉及的列名（ITM-642：与生成器 IsUpdatableColumn 谓词同序——
    /// BulkUpdateBatchAsync 直接消费本真源，不再解析生成 SQL 文本）。</summary>
    public readonly IReadOnlyList<string> Update;

    /// <summary>构造列名聚合。三个列表做只读快照，调用方可安全复用生成代码的静态数组。
    /// 快照幂等（2026-10-06，10-05 审计 P3）：已是 ReadOnlyCollection 的输入直接复用——
    /// CrudMetadata.Copy() 经本 ctor 重建时不再对注册期已快照的列表二次拷贝。</summary>
    public CrudColumns(IReadOnlyList<string> insert, IReadOnlyList<string> upsert, IReadOnlyList<string> update)
    {
        Insert = Snapshot(insert);
        Upsert = Snapshot(upsert);
        Update = Snapshot(update);
    }

    /// <summary>只读快照幂等化：裸数组/可变列表包装为 ReadOnlyCollection；已是只读快照
    /// （注册期产物，Copy 路径的输入恒为此形态）直接复用原引用。</summary>
    private static System.Collections.ObjectModel.ReadOnlyCollection<string> Snapshot(IReadOnlyList<string> source)
        => source is System.Collections.ObjectModel.ReadOnlyCollection<string> snapshot
            ? snapshot
            : Array.AsReadOnly(source.ToArray());
}

/// <summary>CRUD 热路径的引用型视图——把 <see cref="CrudMetadata"/>（约 230B 的 readonly struct）
/// 在注册期一次性投影为引用类型。异步方法跨 await 持有值类型时，编译器把整个 struct 复制进
/// 状态机；单行 Insert/Update/Delete/Save 每操作因此白付一份 230B 级复制。本视图让热路径
/// 只持有 8B 引用，公开的 <see cref="CrudMetadata"/> 与注册链保持原样。</summary>
internal sealed class CrudPlan
{
    /// <summary>CRUD 委托聚合——G05（2026-12-14）起整体持有，不再逐字段投影副本。
    /// <para><b>为什么仍是引用类型</b>：异步方法跨 await 持有值类型时编译器把整个 struct
    /// 复制进状态机；本类让热路径只持 8B 引用。<see cref="Bindings"/> 作为 readonly 字段，
    /// 调用点 <c>plan.Bindings.BindInsert</c> 是对引用类型内 struct 字段的直接寻址，不产生
    /// 200B 级副本。</para></summary>
    internal readonly CrudBindings Bindings;

    /// <summary>列名聚合（Insert/Upsert/Update，与 <see cref="CrudMetadata.Columns"/> 同源）。</summary>
    internal readonly CrudColumns Columns;

    /// <summary>递增并发令牌委托；实体无 [ConcurrencyCheck] 时为 null。</summary>
    internal readonly Action<object>? IncrementVersion;

    /// <summary>T3（2026-12-15）：读取/写入并发令牌的生成委托（int/long 令牌，统一按 long 承载）——
    /// 库自有事务回滚时还原 ORM 写入的内存版本。旧生成器程序集为 null（回退：不还原）。</summary>
    internal readonly Func<object, long>? ReadVersion;

    internal readonly Action<object, long>? WriteVersion;

    /// <summary>判断实体主键是否仍为默认值（用于 Save 区分 Insert/Update）。</summary>
    internal readonly Func<object, bool> HasDefaultKey;

    /// <summary>主键在 RowFactory / INSERT ... RETURNING 结果集中的序号（注册期由
    /// ColumnNames 与 PkColumn 计算；-1 = 无主键或投影类型）。非 key-only RETURNING
    /// 回填路径据此免去每行一次 <c>reader.GetOrdinal</c> 名称查找。</summary>
    internal readonly int PkOrdinal;

    internal CrudPlan(CrudMetadata metadata, int pkOrdinal = -1)
    {
        PkOrdinal = pkOrdinal;
        Bindings = metadata.Bindings;
        Columns = metadata.Columns;
        IncrementVersion = metadata.IncrementVersion;
        ReadVersion = metadata.ReadVersion;
        WriteVersion = metadata.WriteVersion;
        HasDefaultKey = metadata.HasDefaultKey;
    }
}

/// <summary>CRUD 元数据聚合——单次字典查找替代四次独立查找。
/// <para><b>可见性（2026-10-31 D4）</b>：标 public 而非 internal——Provider 与生成代码是独立
/// 程序集，需跨程序集访问；仍是 PalORM 生成代码契约，不写入公共文档、不保证兼容。
/// 7.0 收敛窗口内改 internal。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct CrudMetadata
{
    /// <summary>G05（2026-12-14）：CRUD 委托聚合整体持有——原实现把 25 个成员逐个复制成本类型的
    /// 同名字段（构造函数与 <see cref="Copy"/> 两处逐字段同步，漏一处即静默失效）。改为整体持有后，
    /// 新增/删除委托成员只改 <see cref="CrudBindings"/> 定义与生成器发射两处。</summary>
    public readonly CrudBindings Bindings;

    /// <summary>列名聚合（Insert/Upsert/Update；<see cref="CrudColumns"/> 构造已做只读快照，
    /// 元素类型数组由生成器以 <c>Array.AsReadOnly</c> 发射，注册期无需二次快照）。</summary>
    public readonly CrudColumns Columns;

    /// <summary>递增并发令牌委托；实体无 [ConcurrencyCheck] 时为 null。</summary>
    public readonly Action<object>? IncrementVersion;

    /// <summary>T3（2026-12-15）：读取并发令牌（int/long 统一为 long）；旧生成器为 null。</summary>
    public readonly Func<object, long>? ReadVersion;

    /// <summary>T3（2026-12-15）：写入并发令牌（回滚还原用）；旧生成器为 null。</summary>
    public readonly Action<object, long>? WriteVersion;

    /// <summary>判断实体主键是否仍为默认值（用于 Save 区分 Insert/Update）。</summary>
    public readonly Func<object, bool> HasDefaultKey;

    /// <summary>v4.3：源生成器保证 binder 参数数 == 列数，probe 只需验证一次。注册时设 true。</summary>
    public readonly bool InsertBinderValidated;

    /// <summary>推荐构造——接受聚合对象，避免参数列表过长（S107）。
    /// 评审 2026-09-02 收敛后的新形态：不含 legacy 无方言 SQL 载荷。
    /// 保留原签名供旧生成器程序集使用（ReadVersion/WriteVersion 为 null）。</summary>
    /// <param name="bindings">CRUD 委托聚合（含全部绑定委托与数组形态载荷）。</param>
    /// <param name="columns">列名聚合（Insert/Upsert/Update，注册时做只读快照）。</param>
    /// <param name="incrementVersion">递增并发令牌委托，无并发列时传 null。</param>
    /// <param name="hasDefaultKey">主键默认值判断委托。</param>
    /// <param name="insertBinderValidated">源生成器已验证 binder 参数数 == 列数时为 true，跳过运行时 probe。</param>
    public CrudMetadata(
        CrudBindings bindings,
        CrudColumns columns,
        Action<object>? incrementVersion,
        Func<object, bool> hasDefaultKey,
        bool insertBinderValidated = true)
        : this(bindings, columns, incrementVersion, null, null, hasDefaultKey, insertBinderValidated)
    {
    }

    /// <summary>T3 构造重载：带并发令牌读写委托（版本回滚日志消费）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:Constructor should not have more than 7 parameters",
        Justification = "生成器契约聚合构造；新增重载并存以保持旧签名二进制兼容。")]
    public CrudMetadata(
        CrudBindings bindings,
        CrudColumns columns,
        Action<object>? incrementVersion,
        Func<object, long>? readVersion,
        Action<object, long>? writeVersion,
        Func<object, bool> hasDefaultKey,
        bool insertBinderValidated = true)
    {
        Bindings = bindings;
        Columns = columns;
        IncrementVersion = incrementVersion;
        ReadVersion = readVersion;
        WriteVersion = writeVersion;
        HasDefaultKey = hasDefaultKey;
        InsertBinderValidated = insertBinderValidated;
    }

    /// <summary>深拷贝——G05 后只剩聚合对象的整体复制，新增委托成员无需改本方法
    /// （原实现此处逐字段重建 25 参 CrudBindings，是全仓最高频的「加字段漏改」点）。</summary>
    internal CrudMetadata Copy()
        => new(Bindings, Columns, IncrementVersion, ReadVersion, WriteVersion, HasDefaultKey, InsertBinderValidated);
}
