using System.Text;

namespace PalORM.SourceGen;

internal static class RegistryEmitter
{
    /// <summary>单块 IL 预算（估算值）——累计估算超过它即切块。
    /// <para><b>为什么分块</b>：注册代码原先全部落在单个 <c>[ModuleInitializer] Initialize()</c> 里，
    /// IL 随实体数线性增长——500 实体即**单方法 611,449 B IL**。实测（<c>RegistryScaleTests</c>，
    /// 3 样本/侧）把同一份 IL 摊到 22 个方法后，全部方法的 JIT 编译耗时中位数从 1299.2 ms 降到
    /// 376.8 ms（−71%）：超大方法的 JIT 成本是**超线性**的，分块不只是"把风险摊开"。</para>
    /// <para><b>为什么不是"每块各自调 Register"</b>：<c>PalORM_Runtime.Register</c> 每次调用都会
    /// 复制并重建当前累计状态——逐块调用会把 15 个字典反复拷贝，N 块累计 O(N²/块) 次插入。
    /// 因此分块只切**构建**：所有块写进同一个 draft，最后仍是一次 <c>Register</c>。</para>
    /// <para><b>为什么按估算 IL 而不是固定实体数</b>：单实体 IL 随列数增长（实测 4 列实体
    /// ≈1089 B/实体），固定"每块 25 个实体"在宽表上会重新撑破方法体——20 列实体单块可达 80 KB。
    /// 按估算切块后，块大小与实体数、列宽都解耦。</para></summary>
    private const int ChunkIlBudget = 24 * 1024;

    /// <summary>每实体固定开销的 IL 估算（21 条方言 SQL 字面量、15 个字典插入、
    /// 委托赋值、表名/主键/特性等与列数无关的部分）。</summary>
    private const int PerEntityIlEstimate = 900;

    /// <summary>每列开销的 IL 估算（PropertyToColumn 逐列一条、列名数组逐列一项等）。
    /// 由两个实测点反解——4 列实体 1032 B/实体、30 列实体 2392 B/实体 →
    /// 斜率 (2392−1032)/26 ≈ 52，截距 ≈823。两处都取整偏高约 10%，即估算偏保守、块偏小。</summary>
    private const int PerColumnIlEstimate = 60;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "Registry 注册代码生成器：每个注册字典（RowFactories/TableNames/...）按顺序 "
            + "Append 到 StringBuilder。线性结构清晰，按字典拆分 Append* 方法会复制 15 次 foreach "
            + "样板，反而损害可读性。快照测试已覆盖字节级输出正确性。")]
    internal static string Generate(EquatableArray<TableModel> models, DialectSelection dialects)
    {
        // G-04（2026-12-03）：入口先按 EntityTypeName（Ordinal）稳定排序，再做外键拓扑排序——
        // 增量编译下 models 的到达顺序取决于语法树调度（同一工程两次构建可能不同），
        // 无 FK 依赖的实体原本"保持模型原序"会让注册表（以及快照/Migrate 建表顺序）随调度漂移。
        // OrderBy 是稳定排序：同实体名的相对序保持输入序，FK 拓扑约束在其上生效。
        TableModel[] all = OrderByForeignKeyDependencies(
            models.AsSpan().ToArray()
                .OrderBy(static model => model.EntityTypeName, StringComparer.Ordinal)
                .ToArray());
        var sb = new StringBuilder();
        GeneratedFilePreamble.Append(sb, "internal static class PalORM_RegistryInitializer");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("    internal static void Initialize()");
        sb.AppendLine("    {");
        sb.AppendLine("        var draft = new RegistryDraft();");
        List<TableModel[]> chunks = SplitIntoChunks(all);
        for (int index = 0; index < chunks.Count; index++)
            sb.AppendLine($"        AddChunk{index}(draft);");
        sb.AppendLine("        Register(draft);");
        sb.AppendLine("    }");
        sb.AppendLine();

        for (int index = 0; index < chunks.Count; index++)
        {
            TableModel[] chunk = chunks[index];
            int estimated = chunk.Sum(EstimateIl);
            sb.AppendLine($"    /// <summary>注册 {chunk.Length} 个实体（估算 IL ≈{estimated} B）——"
                + "分块边界即单方法 IL 的上界。</summary>");
            sb.AppendLine($"    private static void AddChunk{index}(RegistryDraft draft)");
            sb.AppendLine("    {");
            foreach (var model in chunk)
                AppendEntityPayload(sb, model, dialects);
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        AppendRegisterMethod(sb);
        AppendDraftType(sb);
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>按 FK 依赖拓扑排序（ADR-B 限制④根治）：被引用的表排在引用表之前，
    /// 保证空库首迁时前向 FK 引用（实体 A 的 [ForeignKey] 指向实体 B 的表而 B 排后）
    /// 可建。无 FK 依赖的实体保持模型原序（稳定排序，快照 diff 只反映真实依赖变化）。
    /// <para><b>环处理</b>：FK 环（A→B→A）在关系库中本就需要延迟约束或先建后改，
    /// 生成期不阻断——剩余节点按模型原序追加并依赖数据库端报错暴露（与"生成器静默
    /// 造出用户没写的约束"相比，响亮失败是正确形态）。</para>
    /// <para>依赖边按表名（<see cref="TableModel.TableName"/>）聚合：同表名多实体视为
    /// 同一节点；引用不存在的表（跨程序集/PALORM003 已报）不构成边。</para></summary>
    private static TableModel[] OrderByForeignKeyDependencies(TableModel[] all)
    {
        bool hasForeignKeys = all.Any(m => m.ForeignKeys.AsSpan().Length > 0);
        if (!hasForeignKeys) return all;

        var indexByTable = new Dictionary<string, int>(StringComparer.Ordinal);
        // 同表名多实体：同节点，取最小索引为代表（组内相对序由稳定排序保持）。
        // representativeOf 把每个实体索引归一到其表名代表——Kahn 图的两端必须都在「代表索引」
        // 这一命名空间内：旧实现 dependsOn 用实体 i 作键、ready 只枚举代表索引，两者混用会让
        // 同表名第二个实体（非代表且带 FK）被 ready 加入后在 dependents[node] 上找不到键
        // （实测 KeyNotFoundException: '1'）。
        var representativeOf = new int[all.Length];
        for (int i = 0; i < all.Length; i++)
        {
            if (!indexByTable.TryGetValue(all[i].TableName, out int representative))
            {
                representative = i;
                indexByTable.Add(all[i].TableName, representative);
            }
            representativeOf[i] = representative;
        }

        // 依赖边：代表索引 → 它依赖的代表索引集合（表名级，两端同源）
        var dependsOn = new Dictionary<int, HashSet<int>>();
        for (int i = 0; i < all.Length; i++)
        {
            int from = representativeOf[i];
            foreach (ForeignKeyModel fk in all[i].ForeignKeys.AsSpan())
            {
                if (fk.ReferencedTable == all[i].TableName) continue;
                if (!indexByTable.TryGetValue(fk.ReferencedTable, out int dep)) continue;
                if (dep == from) continue;
                HashSet<int> edges;
                if (!dependsOn.TryGetValue(from, out edges)) dependsOn[from] = edges = new HashSet<int>();
                edges.Add(dep);
            }
        }
        if (dependsOn.Count == 0) return all;

        // Kahn：入度 = 被依赖数；同层按模型原序出队（SortedSet 用原索引保稳定）
        var dependents = new Dictionary<int, SortedSet<int>>();
        foreach (var pair in indexByTable)
            dependents[pair.Value] = new SortedSet<int>();
        foreach (var pair in dependsOn)
            foreach (int dep in pair.Value)
                dependents[dep].Add(pair.Key);

        var ready = new SortedSet<int>();
        foreach (var pair in indexByTable)
        {
            HashSet<int> edges;
            if (!dependsOn.TryGetValue(pair.Value, out edges) || edges.Count == 0)
                ready.Add(pair.Value);
        }
        var ordered = new List<TableModel>(all.Length);
        var placed = new HashSet<int>();
        while (ready.Count > 0)
        {
            int node = ready.Min;
            ready.Remove(node);
            ordered.Add(all[node]);
            placed.Add(node);
            foreach (int dependent in dependents[node])
            {
                dependsOn[dependent].Remove(node);
                if (dependsOn[dependent].Count == 0 && !placed.Contains(dependent))
                    ready.Add(dependent);
            }
        }
        // 环剩余：按模型原序追加（响亮失败留给数据库端）
        for (int i = 0; i < all.Length; i++)
            if (!placed.Contains(i)) ordered.Add(all[i]);
        return ordered.ToArray();
    }

    /// <summary>按估算 IL 贪心切块——顺序保持模型原序，故各字典的插入顺序与切块前一致。</summary>
    private static List<TableModel[]> SplitIntoChunks(TableModel[] models)
    {
        var chunks = new List<TableModel[]>();
        var current = new List<TableModel>();
        int estimate = 0;
        foreach (var model in models)
        {
            int cost = EstimateIl(model);
            // 单实体就超预算时独占一块（current.Count 守卫）——切成空块没有意义
            if (current.Count > 0 && estimate + cost > ChunkIlBudget)
            {
                chunks.Add([.. current]);
                current.Clear();
                estimate = 0;
            }
            current.Add(model);
            estimate += cost;
        }
        if (current.Count > 0) chunks.Add([.. current]);
        return chunks;
    }

    private static int EstimateIl(TableModel model)
        => PerEntityIlEstimate + (PerColumnIlEstimate * model.Columns.AsSpan().Length);

    /// <summary>单个实体的全部注册项——15 个字典各一行到数行，顺序与字典顺序一致。
    /// 分块方法只调用它多次，因此实体级新增载荷（如新的可选字典）只需改这一处。</summary>
    private static void AppendEntityPayload(StringBuilder sb, TableModel m, DialectSelection dialects)
    {
        sb.AppendLine($"        draft.RowFactories[typeof({m.EntityTypeName})] = RowFactory_{m.GeneratedTypeSuffix}.Read;");
        sb.AppendLine($"        draft.NameBoundRowFactories[typeof({m.EntityTypeName})] = RowFactory_{m.GeneratedTypeSuffix}.ReadByName;");
        sb.AppendLine($"        draft.TableNames[typeof({m.EntityTypeName})] = {MigrationEmitter.ToCSharpLiteral(m.TableName)};");
        // ADR-B 限制④：建表拓扑序——Add 顺序即 Generate 的拓扑排序结果（分块保持原序）
        sb.AppendLine($"        draft.TableMigrationOrder.Add(typeof({m.EntityTypeName}));");

        sb.AppendLine($"        draft.CommandSqlsByDialect[typeof({m.EntityTypeName})] = new global::PalORM.CommandSqlByDialect(");
        // GEN-008（2026-09-23）：未目标方言发射 default（全空 CommandSqlSet）——运行时 Get 取到
        // 即抛带方言名的响亮错误（提示加进 PalORMTargetDialects 并重编译），不会静默产出空 SQL。
        AppendCommandSqlSetIfTargeted(sb, m, SqlGenerationDialect.Sqlite, dialects.Sqlite, indent: 12);
        AppendCommandSqlSetIfTargeted(sb, m, SqlGenerationDialect.PostgreSql, dialects.PostgreSql, indent: 12);
        AppendCommandSqlSetIfTargeted(sb, m, SqlGenerationDialect.MySql, dialects.MySql, indent: 12, isLast: true);
        sb.AppendLine("        );");

        // R3-S4-2（2026-10-12）：绑定委托单份发射——原 draft.BindXxx 与 CrudBindings 各写一份
        // 等价 lambda（每实体 2 个冗余委托实例 + 双份 IL），显式类型局部变量建一次两处引用。
        // 变量名带实体后缀：同一分块方法内多实体共存，裸名会 CS0128。
        sb.AppendLine($"        global::System.Action<global::System.Data.Common.DbCommand, object, int> __bindInsert_{m.GeneratedTypeSuffix} = (cmd, obj, off) => CommandFactory_{m.GeneratedTypeSuffix}.BindInsertToBatch(cmd, ({m.EntityTypeName})obj, off);");
        sb.AppendLine($"        global::System.Action<global::System.Data.Common.DbCommand, object> __bindUpdate_{m.GeneratedTypeSuffix} = (cmd, obj) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpdate(cmd, ({m.EntityTypeName})obj);");
        sb.AppendLine($"        global::System.Action<global::System.Data.Common.DbCommand, object> __bindDelete_{m.GeneratedTypeSuffix} = (cmd, key) => CommandFactory_{m.GeneratedTypeSuffix}.BindDelete(cmd, key);");
        sb.AppendLine($"        draft.BindInsert[typeof({m.EntityTypeName})] = __bindInsert_{m.GeneratedTypeSuffix};");
        sb.AppendLine($"        draft.BindUpdate[typeof({m.EntityTypeName})] = __bindUpdate_{m.GeneratedTypeSuffix};");
        sb.AppendLine($"        draft.BindDelete[typeof({m.EntityTypeName})] = __bindDelete_{m.GeneratedTypeSuffix};");

        // CrudMetadata 用聚合 ctor（CrudBindings + CrudColumns）避免 9 参参数列表（S107）。
        // 评审 2026-09-02：用不含 legacy SQL 载荷的新 ctor——方言 SQL 走 CommandSqlsByDialect。
        sb.AppendLine($"        draft.CrudMetadatas[typeof({m.EntityTypeName})] = new global::PalORM.CrudMetadata(");
        // v5.6.0：RETURNING 收窄判定（保守条件见 SupportsKeyOnlyReturning 文档）
        bool keyOnlyReturning = CommandFactoryEmitter.SupportsKeyOnlyReturning(m);
        // PL-3：INSERT 不读返回判定（保守条件见 SupportsInsertWithoutReturning 文档）
        bool insertNoReturning = CommandFactoryEmitter.SupportsInsertWithoutReturning(m);
        // O1（2026-10-01）：COPY 定型行写入委托——全列 provider 类型可直写才发射；
        // 未支持形态不传参（默认 null），运行时回退参数池路径。
        bool copyRowSupported = CommandFactoryEmitter.SupportsCopyRowWrite(m);
        // ITM-640：单次物化 Columns（本块原 3 处 AsSpan().ToArray() 重复分配；另 3 处
        // 分属独立 per-model 循环无法共用——复检轮计数订正）
        var columns = m.Columns.AsSpan().ToArray();
        // UNNEST-1（2026-10-02）：PG 批量删除的数组形态（pk = ANY(@ids)）需要主键数组构造器。
        // CanGenerateEntity 保证恰一个 [Key]（多于一个即拒绝生成），故这里恒为 true——
        // 保留判定与 CommandFactory 的 BuildDeleteKeyArray 同源，便于该契约若放松时两处同步失守。
        bool hasSingleColumnPrimaryKey = columns.Count(static column => column.IsPrimaryKey) == 1;
        sb.AppendLine("                new global::PalORM.CrudBindings(");
        sb.AppendLine($"                    __bindInsert_{m.GeneratedTypeSuffix},");
        sb.AppendLine($"                    (parameters, obj, off) => CommandFactory_{m.GeneratedTypeSuffix}.BindInsertValues(parameters, ({m.EntityTypeName})obj, off),");
        sb.AppendLine($"                    (cmd, obj) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpsert(cmd, ({m.EntityTypeName})obj),");
        sb.AppendLine($"                    __bindUpdate_{m.GeneratedTypeSuffix},");
        sb.AppendLine($"                    RowFactory_{m.GeneratedTypeSuffix}.Read,");
        // v5.6：批量 UPDATE 参数池的取值绑定器（只写 Value，不建参数）。放在末位可选参数，
        // 与 BindInsertValues 同机制；消费点 ExecuteBatchUpdateAsync 在 null 时回退逐行 BindUpdate。
        sb.AppendLine($"                    (parameters, obj, off) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpdateValues(parameters, ({m.EntityTypeName})obj, off),");
        sb.AppendLine($"                    insertReturningKeyOnly: {(keyOnlyReturning ? "true" : "false")},");
        sb.AppendLine($"                    insertNoReturning: {(insertNoReturning ? "true" : "false")},");
        sb.AppendLine($"                    bindUpsertValues: (parameters, obj, off) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpsertValues(parameters, ({m.EntityTypeName})obj, off),");
        // B21（2026-10-01 全 API 逐项轮）：INSERT 池 DbType 一次性初始化委托——消费方
        // （MultiValueBulkInsert 自建池路径）建池后调用一次；旧生成器程序集为 null 时
        // 消费方不调（其 BindInsertValues 自写 DbType 的旧形态）。
        sb.AppendLine($"                    initInsertParameters: (parameters, off) => CommandFactory_{m.GeneratedTypeSuffix}.InitInsertParameters(parameters, off),");
        // O1（2026-10-01）：COPY 定型行写入委托——全列 provider 类型可直写才发射；
        // 未支持形态传 null，运行时回退参数池路径（零行为变化）。
        // R3-S4（2026-10-12）：PG 专属族叠加方言门控——未目标 PG 一律传 null
        //（CommandFactory 同轮不发射对应方法，引用不存在的方法会编译错，两端必须同步）。
        string copyRowArg = copyRowSupported && dialects.PostgreSql
            ? $"(sink, obj) => CommandFactory_{m.GeneratedTypeSuffix}.CopyWriteRow(sink, ({m.EntityTypeName})obj)"
            : "null";
        // UNNEST-1（2026-10-02）：主键数组构造器——消费方 = BulkDeleteAsync 的 PG 数组形态。
        // 复合主键传 null，运行时回退 IN 占位符形态。
        string keyArrayArg = hasSingleColumnPrimaryKey && dialects.PostgreSql
            ? $"(keys, start, count) => CommandFactory_{m.GeneratedTypeSuffix}.BuildDeleteKeyArray(keys, start, count)"
            : "null";
        // UNNEST 阶段 B（2026-10-02）：逐列数组填充器——消费方 = PG 的批量 UPDATE/UPSERT 数组形态。
        string fillArraysArg = dialects.PostgreSql
            ? $"(entities, start, count, arrays, arrayOffset) => CommandFactory_{m.GeneratedTypeSuffix}"
              + $".FillUpdateColumnArrays(entities, start, count, arrays, arrayOffset)"
            : "null";
        // G05（2026-12-14）：元素类型数组在发射点包 Array.AsReadOnly——注册期不再做
        // CrudMetadata.SnapshotElementTypes 的二次快照（生成物传入的静态数组裸引用即被包装），
        // 新增委托成员因此只需改 CrudBindings 定义与本发射点两处。
        string updateElementTypesArg = dialects.PostgreSql
            ? $"global::System.Array.AsReadOnly(CommandFactory_{m.GeneratedTypeSuffix}.UpdateColumnArrayElementTypes())"
            : "null";
        string createUpdateArraysArg = dialects.PostgreSql
            ? $"CommandFactory_{m.GeneratedTypeSuffix}.CreateUpdateColumnArrays"
            : "null";
        string fillUpsertArraysArg = dialects.PostgreSql
            ? $"(entities, start, count, arrays, arrayOffset) => CommandFactory_{m.GeneratedTypeSuffix}.FillUpsertColumnArrays(entities, start, count, arrays, arrayOffset)"
            : "null";
        string upsertElementTypesArg = dialects.PostgreSql
            ? $"global::System.Array.AsReadOnly(CommandFactory_{m.GeneratedTypeSuffix}.UpsertColumnArrayElementTypes())"
            : "null";
        string createUpsertArraysArg = dialects.PostgreSql
            ? $"CommandFactory_{m.GeneratedTypeSuffix}.CreateUpsertColumnArrays"
            : "null";
        sb.AppendLine($"                    copyWriteRow: {copyRowArg},");
        sb.AppendLine($"                    buildDeleteKeyArray: {keyArrayArg},");
        sb.AppendLine($"                    fillUpdateColumnArrays: {fillArraysArg},");
        sb.AppendLine($"                    updateColumnArrayElementTypes: {updateElementTypesArg},");
        sb.AppendLine($"                    createUpdateColumnArrays: {createUpdateArraysArg},");
        // UNNEST 阶段 B：UPSERT 的逐列数组三件套（列序 = IsUpsertable，与 UPDATE 那套独立）。
        sb.AppendLine($"                    fillUpsertColumnArrays: {fillUpsertArraysArg},");
        sb.AppendLine($"                    upsertColumnArrayElementTypes: {upsertElementTypesArg},");
        sb.AppendLine($"                    createUpsertColumnArrays: {createUpsertArraysArg},");
        // N4（2026-10-04 全量复读）：UPSERT/UPDATE 池 DbType 一次性初始化委托——B21 对两类
        // 池的对称化；消费方（BatchUpsertAsync / ExecuteBulkUpdatePooled/Batches）建池后调用
        // 一次。旧生成器程序集为 null 时消费方不调（其 BindUpsert/UpdateValues 自写 DbType）。
        sb.AppendLine($"                    initUpsertParameters: (parameters, off) => CommandFactory_{m.GeneratedTypeSuffix}.InitUpsertParameters(parameters, off),");
        // C3（2026-10-11 执行流程复核）：单键标量转换委托——消费方 = GetByKey 复用槽
        // （TryAcquireGetByKeyCommand）：命中时经它就地写键参数 Value（原 keyProbe 探针
        // 命令形态退役）。复合主键传 null，运行时复用槽不晋升（走每调用新建命令路径）。
        string convertKeyArg = hasSingleColumnPrimaryKey
            ? $"key => CommandFactory_{m.GeneratedTypeSuffix}.ConvertDeleteKey(key)"
            : "null";
        sb.AppendLine($"                    initUpdateParameters: (parameters, off) => CommandFactory_{m.GeneratedTypeSuffix}.InitUpdateParameters(parameters, off),");
        sb.AppendLine($"                    convertDeleteKey: {convertKeyArg},");
        // 2026-10-22：列子集更新——逐 SET 列绑定 + WHERE（主键/版本）绑定；旧生成器程序集
        // 无此二委托，运行时回退全量 BindUpdate + 裁剪参数的兼容路径。
        ColumnModel? singlePk = hasSingleColumnPrimaryKey ? columns.FirstOrDefault(static c => c.IsPrimaryKey) : null;
        bool isIdentityPrimaryKey = singlePk is not null
            && singlePk.ConverterTypeName is null
            && singlePk.EnumStorage == EnumStorageKind.None
            && !singlePk.IsOwnedJson;
        bool isIdentityLongKey = isIdentityPrimaryKey
            && singlePk!.ClrTypeName is "long" or "global::System.Int64";
        sb.AppendLine($"                    bindUpdateColumn: (obj, parameter, columnIndex) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpdateColumn(obj, parameter, columnIndex),");
        sb.AppendLine($"                    bindUpdateWhere: (obj, cmd, parameterOffset) => CommandFactory_{m.GeneratedTypeSuffix}.BindUpdateWhere(obj, cmd, parameterOffset),");
        sb.AppendLine($"                    isIdentityLongKey: {(isIdentityLongKey ? "true" : "false")},");
        sb.AppendLine($"                    isIdentityPrimaryKey: {(isIdentityPrimaryKey ? "true" : "false")}),");
        string insertColumns = BuildStringArrayLiteral(
            columns.Where(static column => column.IsInsertable)
                .Select(static column => column.ColumnName));
        string upsertColumns = BuildStringArrayLiteral(
            columns.Where(static column => column.IsUpsertable)
                .Select(static column => column.ColumnName));
        // ITM-642：UpdateColumns 与 BuildUpdateSql/BindUpdate 同源同序（ITM-552 单一谓词）——
        // 运行时 BulkUpdateBatchAsync 消费本真源，不再解析生成 SQL 文本反解列名。
        string updateColumns = BuildStringArrayLiteral(
            columns.Where(CommandFactoryEmitter.IsUpdatableColumn)
                .Select(static column => column.ColumnName));
        sb.AppendLine("                new global::PalORM.CrudColumns(");
        sb.AppendLine($"                    {insertColumns},");
        sb.AppendLine($"                    {upsertColumns},");
        sb.AppendLine($"                    {updateColumns}),");
        bool hasConcurrency = columns.Any(c => c.IsConcurrencyToken);
        if (hasConcurrency)
        {
            sb.AppendLine($"                obj => CommandFactory_{m.GeneratedTypeSuffix}.IncrementVersion(({m.EntityTypeName})obj),");
            sb.AppendLine($"                obj => CommandFactory_{m.GeneratedTypeSuffix}.ReadVersion(({m.EntityTypeName})obj),");
            sb.AppendLine($"                (obj, value) => CommandFactory_{m.GeneratedTypeSuffix}.WriteVersion(({m.EntityTypeName})obj, value),");
        }
        else
        {
            sb.AppendLine("                null,");
            sb.AppendLine("                null,");
            sb.AppendLine("                null,");
        }
        sb.AppendLine($"                obj => CommandFactory_{m.GeneratedTypeSuffix}.HasDefaultKey(({m.EntityTypeName})obj));");

        // 按位组合 SoftDelete/TenantAware 特性；两者皆无则 None。
        var parts = new List<string>(2);
        if (m.IsSoftDelete) parts.Add("global::PalORM.EntityFeatures.SoftDelete");
        if (m.IsTenantAware) parts.Add("global::PalORM.EntityFeatures.TenantAware");
        string features = parts.Count == 0
            ? "global::PalORM.EntityFeatures.None"
            : string.Join(" | ", parts);
        sb.AppendLine($"        draft.EntityFeatures[typeof({m.EntityTypeName})] = {features};");
        // G04（2026-12-14）：软删/租户列名进入注册表——运行时过滤与软删 SQL 不再硬编码
        // "deleted_at"/"tenant_id"（列名契约仍由 PALORM014/018 保证存在）。
        if (m.SoftDeleteColumnName is { Length: > 0 } softDeleteColumn)
            sb.AppendLine($"        draft.SoftDeleteColumns[typeof({m.EntityTypeName})] = {MigrationEmitter.ToCSharpLiteral(softDeleteColumn)};");
        if (m.TenantColumnName is { Length: > 0 } tenantColumn)
            sb.AppendLine($"        draft.TenantColumns[typeof({m.EntityTypeName})] = {MigrationEmitter.ToCSharpLiteral(tenantColumn)};");

        // ITM-581: CanGenerateEntity 契约保证恰一个 [Key]——此处缺 PK 是上游破坏，
        // 静默兜底 "id" 会让错误列名进注册表，改为立即失败暴露契约破坏点。
        // ITM-640 处置 + 评审 2026-09-02：保留立即失败——transform 失败面已由 PALORM045
        // 兜底诊断覆盖（CanGenerateEntity 失败的实体到不了这里）；到达此处仅当管道自身回归，
        // 属不可达内部不变量断言而非用户错误面。
        var pk = columns.FirstOrDefault(c => c.IsPrimaryKey);
        string pkName = pk?.ColumnName ?? throw new InvalidOperationException(
            $"Entity '{m.EntityTypeName}' reached RegistryEmitter without a primary key column; " +
            "CanGenerateEntity should have rejected it.");
        sb.AppendLine($"        draft.PkColumns[typeof({m.EntityTypeName})] = {MigrationEmitter.ToCSharpLiteral(pkName)};");
        // 版本化单语句批量更新（S6 后续）：并发令牌列名 + 版本参数/数组三件套。
        // 仅 SupportedConcurrencyColumn 判定的形态发射；其余运行时按缺失回退逐条。
        ColumnModel? versionColumn = CommandFactoryEmitter.SupportedConcurrencyColumn(m);
        if (versionColumn is not null)
        {
            sb.AppendLine($"        draft.ConcurrencyColumns[typeof({m.EntityTypeName})] = "
                + $"{MigrationEmitter.ToCSharpLiteral(versionColumn.ColumnName)};");
            sb.AppendLine($"        draft.BindVersionValues[typeof({m.EntityTypeName})] = "
                + $"(parameters, obj, index) => CommandFactory_{m.GeneratedTypeSuffix}.BindVersionValue("
                + $"parameters, ({m.EntityTypeName})obj, index);");
            if (dialects.PostgreSql)
            {
                string versionElementType = versionColumn.ClrTypeName;
                sb.AppendLine($"        draft.VersionArrayElementTypes[typeof({m.EntityTypeName})] = "
                    + $"typeof({versionElementType});");
                sb.AppendLine($"        draft.CreateVersionArrays[typeof({m.EntityTypeName})] = "
                    + $"CommandFactory_{m.GeneratedTypeSuffix}.CreateVersionArray;");
                sb.AppendLine($"        draft.FillVersionArrays[typeof({m.EntityTypeName})] = "
                    + $"(entities, start, count, array) => CommandFactory_{m.GeneratedTypeSuffix}"
                    + $".FillVersionArray(entities, start, count, array);");
            }
        }

        string names = BuildStringArrayLiteral(columns.Select(static column => column.ColumnName));
        sb.AppendLine($"        draft.ColumnNames[typeof({m.EntityTypeName})] = {names};");

        sb.AppendLine($"        draft.PropertyToColumn[typeof({m.EntityTypeName})] = new global::System.Collections.Generic.Dictionary<string, string>");
        sb.AppendLine("        {");
        foreach (var column in columns)
            sb.AppendLine($"            [{MigrationEmitter.ToCSharpLiteral(column.PropertyName)}] = {MigrationEmitter.ToCSharpLiteral(column.ColumnName)},");
        sb.AppendLine("        };");

        // M1（2026-12-15）：特殊列（枚举 StoreAs / [Converter]）的 CLR↔存储值转换器——
        // 成员型查询与 CRUD 共用同一份持久化映射；普通同型列实体不发射（零开销）。
        ColumnModel[] convertedColumns = columns
            .Where(static column => column.ConverterTypeName is not null || column.EnumStorage != EnumStorageKind.None)
            .ToArray();
        if (convertedColumns.Length > 0)
        {
            sb.AppendLine($"        draft.ColumnConverters[typeof({m.EntityTypeName})] = new global::System.Collections.Generic.Dictionary<string, global::PalORM.ColumnValueConverter>");
            sb.AppendLine("        {");
            foreach (var column in convertedColumns)
            {
                string kind = column.ConverterTypeName is not null
                    ? "CustomConverter"
                    : column.EnumStorage == EnumStorageKind.AsString ? "EnumString" : "EnumNumeric";
                string prop = column.PropertyName;
                sb.AppendLine($"            [{MigrationEmitter.ToCSharpLiteral(column.ColumnName)}] = new global::PalORM.ColumnValueConverter(");
                sb.AppendLine($"                global::PalORM.ColumnValueConversionKind.{kind},");
                sb.AppendLine($"                obj => CommandFactory_{m.GeneratedTypeSuffix}.ToProvider_{prop}(obj),");
                sb.AppendLine($"                obj => CommandFactory_{m.GeneratedTypeSuffix}.FromProvider_{prop}(obj),");
                sb.AppendLine($"                values => CommandFactory_{m.GeneratedTypeSuffix}.CreateProviderArray_{prop}(values)),");
            }
            sb.AppendLine("        };");
        }

        // 评审 2026-09-02 第二批（ADR-J）：legacy CreateTableSql 字典不再发射——其产物为
        // SQLite 风格单方言 DDL，运行时自 ITM-569 起拒绝执行；方言 DDL
        // （CreateTableSqlByDialect）是唯一真源。RegistryFragment.CreateTableSql 保留为
        // 空集默认的可选属性，仅兼容旧生成器片段。
        sb.AppendLine($"        draft.CreateTableSqlByDialect[typeof({m.EntityTypeName})] = new global::PalORM.CreateTableSqlSet(");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateTableSqlite,");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateTablePostgreSql,");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateTableMySql);");

        // r18/ITM-672：零索引实体也发射空 CreateIndexSqlSet——运行时"缺键即拒绝"才能区分
        // "无索引"（空集，合法）与"旧生成器/手工片段"（键缺失，必须拒绝）。
        sb.AppendLine($"        draft.CreateIndexSqlByDialect[typeof({m.EntityTypeName})] = new global::PalORM.CreateIndexSqlSet(");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateIndexesSqlite,");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateIndexesPostgreSql,");
        sb.AppendLine($"                Migration_{m.GeneratedTypeSuffix}.CreateIndexesMySql);");

        bool hasGeneratedKey = columns.Any(static column => column.IsPrimaryKey && column.IsAutoIncrement);
        if (hasGeneratedKey)
        {
            sb.AppendLine($"        draft.SetIdDelegates[typeof({m.EntityTypeName})] = (entity, id) => CommandFactory_{m.GeneratedTypeSuffix}.SetId(({m.EntityTypeName})entity, id);");
            // M2（2026-12-15）：自增主键 CLR 可表示上界（int/long 两类），运行时回填前校验。
            var generatedKeyColumn = columns.FirstOrDefault(static column => column.IsPrimaryKey && column.IsAutoIncrement);
            string maxIdLiteral = generatedKeyColumn is not null
                && generatedKeyColumn.ClrTypeName is "int" or "global::System.Int32"
                ? "2147483647L"
                : "9223372036854775807L";
            sb.AppendLine($"        draft.MaxGeneratedIds[typeof({m.EntityTypeName})] = {maxIdLiteral};");
        }

        // ITM-763(r21)：[SensitiveData] 掩码表——运行时载体。仅当存在敏感列时发射条目；
        // 无敏感列的片段缺省该属性（可选键，旧片段兼容）。消费链：QueryBuilder.Set 查表
        // → 记录参数名→掩码 → QueryContext.SensitiveParameterMasks → AuditInterceptor。
        if (columns.Any(static c => c.SensitiveMask is not null))
        {
            sb.AppendLine($"        draft.SensitiveColumnMasks[typeof({m.EntityTypeName})] = new global::System.Collections.Generic.Dictionary<string, string>");
            sb.AppendLine("        {");
            foreach (var column in columns)
                if (column.SensitiveMask is not null)
                    sb.AppendLine($"            [{MigrationEmitter.ToCSharpLiteral(column.ColumnName)}] = {MigrationEmitter.ToCSharpLiteral(column.SensitiveMask)},");
            sb.AppendLine("        };");
        }

        // Q1（2026-12-15）：可空列清单——稳定键集分页拒绝可空排序列（旧片段缺省按不可空）。
        ColumnModel[] nullableColumns = columns.Where(static column => column.IsNullable).ToArray();
        if (nullableColumns.Length > 0)
        {
            string nullableLiteral = string.Join(", ",
                nullableColumns.Select(static column => MigrationEmitter.ToCSharpLiteral(column.ColumnName)));
            sb.AppendLine($"        draft.NullableColumns[typeof({m.EntityTypeName})] = new string[] {{ {nullableLiteral} }};");
        }

        sb.AppendLine();
    }

    /// <summary>一次 <c>Register</c>：draft 的 15 个字典原样交给片段（运行时内部自行冻结，
    /// 不持有 draft 引用），因此分块不会带来重复拷贝。</summary>
    private static void AppendRegisterMethod(StringBuilder sb)
    {
        sb.AppendLine("    private static void Register(RegistryDraft draft)");
        sb.AppendLine("    {");
        sb.AppendLine("        global::PalORM.PalORM_Runtime.Register(new global::PalORM.RegistryFragment");
        sb.AppendLine("        {");
        // P1-8/D9：写入协议版本——Core 与 SourceGen 混用时 Register 给出可读异常，
        // 而不是在 ValidateRequiredKeys 处 NRE 或模块初始化期 MissingMethodException。
        sb.AppendLine($"            ApiVersion = {GeneratorContract.ApiVersion},");
        sb.AppendLine("            RowFactories = draft.RowFactories,");
        sb.AppendLine("            NameBoundRowFactories = draft.NameBoundRowFactories,");
        sb.AppendLine("            TableNames = draft.TableNames,");
        sb.AppendLine("            CommandSqlsByDialect = draft.CommandSqlsByDialect,");
        sb.AppendLine("            BindInsert = draft.BindInsert,");
        sb.AppendLine("            BindUpdate = draft.BindUpdate,");
        sb.AppendLine("            BindDelete = draft.BindDelete,");
        sb.AppendLine("            CrudMetadatas = draft.CrudMetadatas,");
        sb.AppendLine("            EntityFeatures = draft.EntityFeatures,");
        sb.AppendLine("            PkColumns = draft.PkColumns,");
        sb.AppendLine("            ConcurrencyColumns = draft.ConcurrencyColumns,");
        sb.AppendLine("            BindVersionValues = draft.BindVersionValues,");
        sb.AppendLine("            VersionArrayElementTypes = draft.VersionArrayElementTypes,");
        sb.AppendLine("            CreateVersionArrays = draft.CreateVersionArrays,");
        sb.AppendLine("            FillVersionArrays = draft.FillVersionArrays,");
        sb.AppendLine("            ColumnNames = draft.ColumnNames,");
        sb.AppendLine("            PropertyToColumn = draft.PropertyToColumn,");
        sb.AppendLine("            ColumnConverters = draft.ColumnConverters,");
        sb.AppendLine("            NullableColumns = draft.NullableColumns,");
        sb.AppendLine("            CreateTableSqlByDialect = draft.CreateTableSqlByDialect,");
        sb.AppendLine("            CreateIndexSqlByDialect = draft.CreateIndexSqlByDialect,");
        sb.AppendLine("            SetIdDelegates = draft.SetIdDelegates,");
        sb.AppendLine("            MaxGeneratedIds = draft.MaxGeneratedIds,");
        sb.AppendLine("            SensitiveColumnMasks = draft.SensitiveColumnMasks,");
        sb.AppendLine("            SoftDeleteColumns = draft.SoftDeleteColumns,");
        sb.AppendLine("            TenantColumns = draft.TenantColumns,");
        sb.AppendLine("            TableMigrationOrder = draft.TableMigrationOrder,");
        sb.AppendLine("        });");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>分块写入用的可变载体——生成器私有类型，不进公共 API。
    /// 字段类型即 <c>RegistryFragment</c> 所需接口的实现类型，注册时直接传递引用。</summary>
    private static void AppendDraftType(StringBuilder sb)
    {
        sb.AppendLine("    /// <summary>分块构建期的可变载体（生成器私有）——最后整体交给 RegistryFragment。</summary>");
        sb.AppendLine("    private sealed class RegistryDraft");
        sb.AppendLine("    {");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, object> RowFactories = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, object> NameBoundRowFactories = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> TableNames = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::PalORM.CommandSqlByDialect> CommandSqlsByDialect = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<global::System.Data.Common.DbCommand, object, int>> BindInsert = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<global::System.Data.Common.DbCommand, object>> BindUpdate = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<global::System.Data.Common.DbCommand, object>> BindDelete = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::PalORM.CrudMetadata> CrudMetadatas = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::PalORM.EntityFeatures> EntityFeatures = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> PkColumns = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> ConcurrencyColumns = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<global::System.Data.Common.DbParameter[], object, int>> BindVersionValues = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Type> VersionArrayElementTypes = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Func<int, global::System.Array>> CreateVersionArrays = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<global::System.Collections.Generic.IReadOnlyList<object>, int, int, global::System.Array>> FillVersionArrays = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string[]> ColumnNames = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Collections.Generic.IReadOnlyDictionary<string, string>> PropertyToColumn = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Collections.Generic.IReadOnlyDictionary<string, global::PalORM.ColumnValueConverter>> ColumnConverters = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string[]> NullableColumns = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::PalORM.CreateTableSqlSet> CreateTableSqlByDialect = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::PalORM.CreateIndexSqlSet> CreateIndexSqlByDialect = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Action<object, long>> SetIdDelegates = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, long> MaxGeneratedIds = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Collections.Generic.IReadOnlyDictionary<string, string>> SensitiveColumnMasks = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.List<global::System.Type> TableMigrationOrder = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> SoftDeleteColumns = new();");
        sb.AppendLine("        internal readonly global::System.Collections.Generic.Dictionary<global::System.Type, string> TenantColumns = new();");
        sb.AppendLine("    }");
    }

    /// <summary>按方言族只发射**会被读到**的 SQL 载荷，另一族的字段发空串。
    /// <para>依据（实测 + 消费者核实）：运行时按 <c>TProvider.SupportsReturningClause</c> 分发——
    /// PG/SQLite 读 <c>InsertReturning</c>/<c>UpsertReturning</c>，MySQL 读
    /// <c>InsertWithLastInsertId</c>/<c>UpsertMySql</c>；<c>Insert</c>（纯 INSERT）自 PL-3 起
    /// 由 <c>InsertNoReturning</c> 实体三方言消费并恢复发射。</para>
    /// <para>收益：快照实测死载荷占注册文件 <b>27%</b>（SQL 载荷的 49%，当时含 Insert 5.7% +
    /// 非 MySQL 族的 UpsertMySql/InsertWithLastInsertId + MySQL 族的两个 RETURNING 变体）。
    /// 500 实体 × 30 列规模下约节省 1.6 MB 元数据字符串（Insert 恢复发射前的口径，
    /// PL-3 后余下死载荷为跨族字段部分）。</para>
    /// <para>为什么置空而不是删除字段：删除是破坏性 API 变更（旧生成器产物与外部构造点编译失败）。
    /// 置空对既有消费者零破坏，代价是外部读者读到空串——由 <c>CommandSqlSet</c> 的字段文档
    /// 与实际发射面共同声明；后续主版本可连同其它破坏性项一并移除。</para></summary>
    /// <summary>按方言选择性发射（GEN-008）：目标方言走完整 SQL 集，未目标方言发射 <c>default</c>
    /// （全空）——体积收益来自"不发射未目标方言的 UPDATE/DELETE 与族内字段"，语义由运行时
    /// <c>CommandSqlByDialect.Get</c> 的响亮守卫兜底。</summary>
    private static void AppendCommandSqlSetIfTargeted(
        StringBuilder builder,
        TableModel model,
        SqlGenerationDialect dialect,
        bool targeted,
        int indent,
        bool isLast = false)
    {
        if (!targeted)
        {
            builder.Append(new string(' ', indent));
            builder.Append(isLast ? "default" : "default,");
            builder.AppendLine();
            return;
        }
        AppendCommandSqlSet(builder, model, dialect, indent, isLast);
    }

    private static void AppendCommandSqlSet(
        StringBuilder builder,
        TableModel model,
        SqlGenerationDialect dialect,
        int indent,
        bool isLast = false)
    {
        string pad = new(' ', indent);
        bool mySqlFamily = dialect == SqlGenerationDialect.MySql;
        // Insert：纯 INSERT（PL-3）——InsertNoReturning 实体的运行时消费形态
        // （显式主键 + 全列恒等，判定见 SupportsInsertWithoutReturning）；
        // 其余实体运行时仍走 InsertReturning / InsertWithLastInsertId。
        string insert = CommandFactoryEmitter.BuildInsertSql(model, dialect);
        string update = CommandFactoryEmitter.BuildUpdateSql(model, dialect);
        string delete = CommandFactoryEmitter.BuildDeleteSql(model, dialect);
        string returning = mySqlFamily ? string.Empty : CommandFactoryEmitter.BuildInsertReturningSql(model, dialect);
        // G01（2026-12-14）：UPSERT 发射切段描述（Head + 赋值列 + Tail + 末项位），
        // 守卫形态由运行时 UpsertSqlTemplate.Build 拼装；本族之外的成员为 default。
        var upsertReturning = mySqlFamily
            ? default
            : CommandFactoryEmitter.BuildUpsertReturningParts(model, dialect);
        var upsertMySql = mySqlFamily
            ? CommandFactoryEmitter.BuildUpsertMySqlParts(model, dialect)
            : default;
        // F07（2026-12-25）：无条件发射的 InsertWithLastInsertId 只在自增主键实体
        //（info.SetId is not null）可达——非自增主键实体由运行时 InsertCoreAsync 走纯 INSERT。
        string insertLastId = mySqlFamily
            ? CommandFactoryEmitter.BuildInsertWithLastInsertIdSql(model, dialect)
            : string.Empty;
        builder.AppendLine($"{pad}new global::PalORM.CommandSqlSet(");
        builder.AppendLine($"{pad}    {MigrationEmitter.ToCSharpLiteral(insert)},");
        builder.AppendLine($"{pad}    {MigrationEmitter.ToCSharpLiteral(update)},");
        builder.AppendLine($"{pad}    {MigrationEmitter.ToCSharpLiteral(delete)},");
        builder.AppendLine($"{pad}    {MigrationEmitter.ToCSharpLiteral(returning)},");
        builder.AppendLine($"{pad}    {EmitUpsertSqlParts(upsertReturning)},");
        builder.AppendLine($"{pad}    {EmitUpsertSqlParts(upsertMySql)},");
        builder.AppendLine($"{pad}    {MigrationEmitter.ToCSharpLiteral(insertLastId)}){(isLast ? "" : ",")}");
    }

    /// <summary>G01：<c>UpsertSqlParts</c> 的 C# 字面量。<paramref name="parts"/> 为 default 时
    /// 发射空描述（Head/Tail 空串、空数组、末项位 false）——对应「该方言族不发射本族载荷」。</summary>
    private static string EmitUpsertSqlParts(
        (string Head, string[] AssignmentColumns, string Tail, bool LastAssignmentIsLastInsertId) parts)
    {
        string columns = parts.AssignmentColumns is null or { Length: 0 }
            ? "global::System.Array.Empty<string>()"
            : BuildStringArrayLiteral(parts.AssignmentColumns);
        return "new global::PalORM.UpsertSqlParts("
            + $"{MigrationEmitter.ToCSharpLiteral(parts.Head ?? string.Empty)}, "
            + $"{columns}, "
            + $"{MigrationEmitter.ToCSharpLiteral(parts.Tail ?? string.Empty)}, "
            + $"{(parts.LastAssignmentIsLastInsertId ? "true" : "false")})";
    }

    internal static string BuildStringArrayLiteral(IEnumerable<string> values)
    {
        string[] items = values.ToArray();
        if (items.Length == 0)
            return "global::System.Array.Empty<string>()";

        return "new[] { " + string.Join(", ",
            items.Select(MigrationEmitter.ToCSharpLiteral)) + " }";
    }
}
