using System.Text;

namespace PalORM.SourceGen;

internal static class CommandFactoryEmitter
{
    /// <summary>R3-S4（2026-10-12）：方言门控——PG 专属方法族（COPY 写入器 / 删除键数组 /
    /// UNNEST 逐列数组三件套 ×2）在未目标 PG 的构建不发射，注册侧同轮置 null（消费方
    /// 的 null 回退路径既有：UseUnnestArraysFor* / IN 占位符 / 参数池路径）。缺省（未声明
    /// PalORMTargetDialects）恒全发射，与既有生成物逐位一致（快照零变化）。ConvertDeleteKey
    /// 不门控——GetByKey/Delete 复用槽是三方言共有消费方。</summary>
    internal static string Generate(TableModel model, DialectSelection dialects)
    {
        var sb = new StringBuilder();
        GeneratedFilePreamble.Append(sb, $"internal static class CommandFactory_{model.GeneratedTypeSuffix}");

        // v4.0 性能优化 A：Converter 单例对齐 RowFactory 模式（字段由 <see cref="ConverterSingletonFieldEmitter"/> 生成）。
        // v3.1 RowFactoryEmitter 已用 static readonly Converter 字段，CommandFactory 仍每次 new——不对称。
        // Bind 路径（Insert/Update/Upsert/Delete）被高频调用：百万行 BulkInsert 含 2 Converter 列省 ~200 万 Gen0 分配。
        int converterCount = ConverterSingletonFieldEmitter.EmitConverterSingletonFields(model, sb);
        if (converterCount > 0)
            sb.AppendLine();

        foreach (var column in model.Columns.AsSpan())
        {
            if (!IsObjectOwnedJson(column)) continue;
            // JsonSerializerContext（OwnedJson 用的 context.Default）只有非泛型 GetTypeInfo(Type)——
            // 泛型 GetTypeInfo<T>() 在 JsonSerializerOptions 上（不在 Context 上），此处保持强转形态。
            sb.AppendLine($"    internal static readonly global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{column.ClrTypeName}> JsonTypeInfo_{column.PropertyName} = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{column.ClrTypeName}>)({column.OwnedJsonContextTypeName}.Default.GetTypeInfo(typeof({column.ClrTypeName})) ?? throw new global::System.InvalidOperationException(\"OwnedJson type metadata was not generated.\"));");
        }
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>绑定实体属性到 INSERT 参数（支持批量 offset 偏移）。</summary>");
        sb.AppendLine($"    internal static void BindInsertToBatch(global::System.Data.Common.DbCommand cmd, {model.EntityTypeName} entity, int paramOffset)");
        sb.AppendLine("    {");
        GenerateBindInsertBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // v4.6：参数复用路径 -- 接收预分配的 DbParameter[]，只改 Value，不 CreateParameter/Add
        sb.AppendLine($"    /// <summary>仅设置预分配参数的 Value（跨批复用路径，零 CreateParameter 分配）。</summary>");
        sb.AppendLine($"    internal static void BindInsertValues(global::System.Data.Common.DbParameter[] parameters, {model.EntityTypeName} entity, int paramOffset)");
        sb.AppendLine("    {");
        GenerateBindValuesBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // B21（2026-10-01 全 API 逐项轮）：INSERT 池 DbType 一次性初始化——池参数跨批复用时
        // 原 BindInsertValues 每行每列重写 DbType（值恒定，纯冗余）；分解后消费方（自建池的
        // MultiValueBulkInsert）建池后调用本方法一次，行循环只写 Value。旧生成器程序集无
        // 本委托（CrudBindings.InitInsertParameters 为 null）时其 BindInsertValues 保持
        // 自写 DbType 的旧形态，消费方按非空判定分支（两形态互斥且各自自洽）。
        sb.AppendLine($"    /// <summary>B21：建池后一次性写 INSERT 参数 DbType（配合 BindInsertValues 只写 Value 的分解形态）。</summary>");
        sb.AppendLine($"    internal static void InitInsertParameters(global::System.Data.Common.DbParameter[] parameters, int paramOffset)");
        sb.AppendLine("    {");
        GenerateInitInsertParametersBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // O1（2026-10-01）：二进制 COPY 定型行写入器——全部可插入列的 provider 类型都在
        // IBinaryRowSink 支持面内才发射（全有或全无）；含未支持类型的实体不发射，
        // 消费方（PostgreSqlProvider.BulkInsertAsync）读到 null 回退参数池路径（零行为变化）。
        // R3-S4：叠加 PG 门控——COPY 是 PG 专属路径，未目标 PG 不发射。
        if (dialects.PostgreSql && SupportsCopyRowWrite(model))
        {
            sb.AppendLine("    /// <summary>O1：COPY 定型行写入——列序 = IsInsertable 声明序（与 BindInsertValues/InsertColumns 同源同序）。</summary>");
            sb.AppendLine($"    internal static void CopyWriteRow(global::PalORM.IBinaryRowSink sink, {model.EntityTypeName} entity)");
            sb.AppendLine("    {");
            GenerateCopyWriteRowBody(model, sb);
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        sb.AppendLine($"    /// <summary>绑定实体属性到 UPSERT 参数，包含主键。</summary>");
        sb.AppendLine($"    internal static void BindUpsert(global::System.Data.Common.DbCommand cmd, {model.EntityTypeName} entity)");
        sb.AppendLine("    {");
        GenerateBindUpsertBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // PL-3.2：UPSERT 参数池路径——与 BindUpsert 同列序（IsUpsertable 声明序），
        // 只写 Value 不建参数。消费点 BatchUpsertAsync（原 scratch 命令逐行建参数再值拷贝）。
    sb.AppendLine($"    /// <summary>仅设置预分配 UPSERT 参数的 Value（批量 UPSERT 参数池路径，零 CreateParameter 分配）。</summary>");
    sb.AppendLine($"    internal static void BindUpsertValues(global::System.Data.Common.DbParameter[] parameters, {model.EntityTypeName} entity, int paramOffset)");
    sb.AppendLine("    {");
    // N4（2026-10-04 全量复读）：DbType 分解至 InitUpsertParameters 一次性建立（B21 对
    // UPSERT 池的对称化）——原 emitSelectiveDbType:true 形态对可空/byte[] 列每行每列重写
    // 恒定 DbType（PG-4 实测纯成本：31ns vs 13ns），池存续期内值不变，属纯冗余。
    // 旧生成器程序集无 Init 委托时消费方按 null 判定不调，其 BindUpsertValues 保持
    // 自写 DbType 的旧形态（两形态互斥且各自自洽，与 B21 的 INSERT 契约同构）。
    GenerateBindValuesBody(model, sb, static column => column.IsUpsertable);
    sb.AppendLine("    }");
        sb.AppendLine();
        // N4（2026-10-04 全量复读）：UPSERT 池 DbType 一次性初始化——消费方（BatchUpsertAsync
        // 自建池路径）建池后调用一次；只对 NeedsPoolDbTypeHint 列（可空/byte[]）写提示，
        // 非空标量列保持驱动推断（PG-4 既定决策不变）。
        sb.AppendLine($"    /// <summary>N4：建池后一次性写 UPSERT 参数 DbType（配合 BindUpsertValues 只写 Value 的分解形态）。</summary>");
        sb.AppendLine($"    internal static void InitUpsertParameters(global::System.Data.Common.DbParameter[] parameters, int paramOffset)");
        sb.AppendLine("    {");
        GenerateInitParametersBody(model, sb, static column => column.IsUpsertable, selective: true);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>绑定实体属性到 UPDATE 参数。</summary>");
        sb.AppendLine($"    internal static void BindUpdate(global::System.Data.Common.DbCommand cmd, {model.EntityTypeName} entity)");
        sb.AppendLine("    {");
        GenerateBindUpdateBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 2026-10-22：列子集更新——逐 SET 列绑定 + WHERE（主键/并发令牌）绑定。
        // columnIndex = UpdateColumns（IsUpdatableColumn 声明序）序号；parameterOffset 从
        // 选中 SET 列数起，使全句参数名连续（@p0..@p{k-1} 选中列，@p{k}.. 主键/版本）。
        sb.AppendLine($"    /// <summary>绑定单个 UPDATE SET 列（列子集更新用）。</summary>");
        sb.AppendLine($"    internal static void BindUpdateColumn(object entityObject, global::System.Data.Common.DbParameter parameter, int columnIndex)");
        sb.AppendLine("    {");
        GenerateBindUpdateColumnBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>绑定 UPDATE WHERE 的主键/并发令牌参数（列子集更新用）。</summary>");
        sb.AppendLine($"    internal static void BindUpdateWhere(object entityObject, global::System.Data.Common.DbCommand cmd, int parameterOffset)");
        sb.AppendLine("    {");
        GenerateBindUpdateWhereBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // v5.6：参数复用路径——接收预分配的 DbParameter[]，只改 Value，不 CreateParameter/Add。
        // 与 BindInsertValues 同一机制。消费点是 BulkUpdateBatchAsync 的单语句批量 UPDATE：
        // 其 probe 命令原先逐行 BindUpdate 建参数（40000 行 × 4 列 = 16 万次创建），
        // 而目标参数池本身没问题——真库实测该路径 2671 B/行（PG），远超 MySQL 多值 INSERT 的 359。
        // paramOffset 供扁平池的按行基址使用（池长 batchLen × paramsPerRow）。
        // N4（2026-10-04 全量复读）：DbType 分解至 InitUpdateParameters 一次性建立——原形态对
        // 可空/byte[] 列每行每列重写恒定 DbType（值恒定纯冗余）；PL-2 单行复用路径的池经
        // BindUpdate 建参时已带 DbTypeHint，同样不受影响。旧生成器程序集无 Init 委托时其
        // BindUpdateValues 保持自写 DbType 的旧形态（消费方按 null 判定分支）。
        sb.AppendLine($"    /// <summary>仅设置预分配 UPDATE 参数的 Value（批量 UPDATE 参数池路径，零 CreateParameter 分配）。</summary>");
        sb.AppendLine($"    internal static void BindUpdateValues(global::System.Data.Common.DbParameter[] parameters, {model.EntityTypeName} entity, int paramOffset)");
        sb.AppendLine("    {");
        GenerateBindUpdateValuesBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // N4（2026-10-04 全量复读）：UPDATE 池 DbType 一次性初始化——列序与 BindUpdateValues
        // 共 GetUpdateColumnOrder 单一真源（SET → 主键；并发令牌恒末位且从不带 DbType）。
        sb.AppendLine($"    /// <summary>N4：建池后一次性写 UPDATE 参数 DbType（配合 BindUpdateValues 只写 Value 的分解形态）。</summary>");
        sb.AppendLine($"    internal static void InitUpdateParameters(global::System.Data.Common.DbParameter[] parameters, int paramOffset)");
        sb.AppendLine("    {");
        GenerateInitUpdateParametersBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>绑定主键到 DELETE 参数。</summary>");
        sb.AppendLine($"    internal static void BindDelete(global::System.Data.Common.DbCommand cmd, object key)");
        sb.AppendLine("    {");
        GenerateBindDeleteBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // C3（2026-10-11 执行流程复核）：单键标量转换器——GetByKey 复用槽命中时经它就地写
        // 键参数 Value，替代原 keyProbe 探针命令的 Clear+重绑形态（Core 侧探针整体退役）。
        // 值与 BindDelete 的 @p0 经 DeleteKeyValueExpression 同一真源，逐位一致。
        sb.AppendLine($"    /// <summary>主键值归一化（GetByKey 命令复用路径）——与 BindDelete 的 @p0 值同一真源。</summary>");
        sb.AppendLine($"    internal static object? ConvertDeleteKey(object key)");
        sb.AppendLine("    {");
        GenerateConvertDeleteKeyBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 2026-10-02（UNNEST 形态）：主键数组构造器——把键对象序列转成类型化数组，供 PG 的
        // `pk = ANY(@ids)` 使用。数组**元素类型由生成物静态确定**（编译期已知，零反射/零 AOT 风险）；
        // 元素值走 BuildKeyCastExpression 与 BindDelete 同一真源，两条路径产出逐位相同的 provider 值。
        // R3-S4（2026-10-12）：下方 PG 专属方法族（删除键数组 + UNNEST 逐列数组 ×2 套三件）
        // 按 PalORMTargetDialects 门控——未目标 PG 的构建不发射（体积/启动委托双减），
        // 注册侧同轮置 null，消费方回退路径既有。
        if (dialects.PostgreSql)
        {
        sb.AppendLine($"    /// <summary>构造主键数组（UNNEST 形态用）——元素类型与元素值均与 BindDelete 同源。</summary>");
        sb.AppendLine($"    internal static global::System.Array? BuildDeleteKeyArray(global::System.Collections.Generic.IReadOnlyList<object> keys, int start, int count)");
        sb.AppendLine("    {");
        GenerateBuildDeleteKeyArrayBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 2026-10-02（UNNEST 阶段 B）：逐列类型化数组填充器——UPDATE/UPSERT 的数组形态按**列**
        // 建数组（UNNEST(@c0, @c1, …) 每个参数是一个列的全部值），与阶段 A 的"按行建键数组"不同。
        // 元素类型与元素值均与 BindUpdateValues / BindUpsertValues 同源，见 GenerateFillUpdateColumnArraysBody。
        sb.AppendLine($"    /// <summary>把实体区间逐列填入调用方预建的类型化数组（UNNEST 阶段 B 用）。</summary>");
        sb.AppendLine($"    internal static void FillUpdateColumnArrays(");
        sb.AppendLine("        global::System.Collections.Generic.IReadOnlyList<object> entities, int start, int count,");
        sb.AppendLine("        global::System.Array[] arrays, int arrayOffset)");
        sb.AppendLine("    {");
        GenerateFillUpdateColumnArraysBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 数组分配在生成物内做（new T[count] 静态类型），不由 Core 侧 Array.CreateInstance(Type, …)
        // ——后者带 RequiresDynamicCode（IL3050），AOT 下不可用（G4/G6 门禁）。
        sb.AppendLine($"    /// <summary>分配逐列类型化数组（长度 count）——AOT 安全（静态类型 new）。</summary>");
        sb.AppendLine($"    internal static global::System.Array[] CreateUpdateColumnArrays(int count)");
        sb.AppendLine("    {");
        GenerateCreateColumnArraysBody(sb, UpdateArrayColumns(model));
        sb.AppendLine("    }");
        sb.AppendLine();
        // 2026-10-02（UNNEST 阶段 B）：UPSERT 的逐列数组——列序 = IsUpsertable 声明序
        // （与 BindUpsertValues / UpsertColumns 同源同序），与 UPDATE 的列序不同故各发一套。
        sb.AppendLine($"    /// <summary>把实体区间逐列填入 UPSERT 的预建数组（UNNEST 阶段 B 用）。</summary>");
        sb.AppendLine($"    internal static void FillUpsertColumnArrays(");
        sb.AppendLine("        global::System.Collections.Generic.IReadOnlyList<object> entities, int start, int count,");
        sb.AppendLine("        global::System.Array[] arrays, int arrayOffset)");
        sb.AppendLine("    {");
        GenerateFillUpsertColumnArraysBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>UPSERT 列数组的元素类型（与 FillUpsertColumnArrays 同序同长度）。</summary>");
        sb.AppendLine($"    internal static global::System.Type[] UpsertColumnArrayElementTypes()");
        sb.AppendLine("    {");
        GenerateUpsertColumnArrayElementTypesBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>分配 UPSERT 逐列类型化数组（长度 count）——AOT 安全。</summary>");
        sb.AppendLine($"    internal static global::System.Array[] CreateUpsertColumnArrays(int count)");
        sb.AppendLine("    {");
        GenerateCreateColumnArraysBody(sb, UpsertArrayColumns(model));
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>逐列数组的元素类型与可空性（UNNEST 阶段 B：调用方据此建类型化数组）。</summary>");
        sb.AppendLine($"    internal static global::System.Type[] UpdateColumnArrayElementTypes()");
        sb.AppendLine("    {");
        GenerateUpdateColumnArrayElementTypesBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 版本化单语句批量更新（PG UNNEST）：并发令牌列作为最后一个数组。
        // 仅 SupportedConcurrencyColumn 判定的形态发射；其余形态运行时回退逐条。
        ColumnModel? versionColumn = SupportedConcurrencyColumn(model);
        if (versionColumn is not null)
        {
            string versionElementType = NormalizeClrType(versionColumn.ClrTypeName);
            sb.AppendLine($"    /// <summary>分配版本列数组（UNNEST 版本化批量 UPDATE 用）——AOT 安全。</summary>");
            sb.AppendLine($"    internal static global::System.Array CreateVersionArray(int count)");
            sb.AppendLine("    {");
            sb.AppendLine($"        return new {versionElementType}[count];");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    /// <summary>把实体区间的并发令牌值填入预建数组（UNNEST 版本化批量 UPDATE 用）。</summary>");
            sb.AppendLine($"    internal static void FillVersionArray(");
            sb.AppendLine("        global::System.Collections.Generic.IReadOnlyList<object> entities, int start, int count,");
            sb.AppendLine("        global::System.Array array)");
            sb.AppendLine("    {");
            sb.AppendLine($"        {versionElementType}[] target = ({versionElementType}[])array;");
            sb.AppendLine("        for (int i = 0; i < count; i++)");
            sb.AppendLine("        {");
            sb.AppendLine($"            target[i] = (({model.EntityTypeName})entities[start + i]).{versionColumn.EscapedPropertyName};");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        }
        // SetId: 编译时安全设置自增主键（零反射，替代 MySQL LAST_INSERT_ID 后 Type.GetProperties()）
        sb.AppendLine($"    internal static void SetId({model.EntityTypeName} entity, long id)");
        sb.AppendLine("    {");
        GenerateSetIdBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static void IncrementVersion({model.EntityTypeName} entity)");
        sb.AppendLine("    {");
        GenerateIncrementVersionBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // T3（2026-12-15）：并发令牌读写委托——库自有事务回滚时还原内存版本。
        sb.AppendLine($"    internal static long ReadVersion({model.EntityTypeName} entity)");
        sb.AppendLine("    {");
        GenerateReadVersionBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static void WriteVersion({model.EntityTypeName} entity, long version)");
        sb.AppendLine("    {");
        GenerateWriteVersionBody(model, sb);
        sb.AppendLine("    }");
        sb.AppendLine();
        // 版本化单语句批量更新（MySQL VALUES ROW）：每行一个版本参数，只写 Value。
        if (SupportedConcurrencyColumn(model) is { } bindVersionColumn)
        {
            sb.AppendLine($"    /// <summary>只写版本参数 Value（版本化批量 UPDATE 参数池路径）。</summary>");
            sb.AppendLine($"    internal static void BindVersionValue(");
            sb.AppendLine("        global::System.Data.Common.DbParameter[] parameters, object entity, int index)");
            sb.AppendLine("    {");
            sb.AppendLine($"        parameters[index].Value = (({model.EntityTypeName})entity).{bindVersionColumn.EscapedPropertyName};");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        sb.AppendLine($"    internal static bool HasDefaultKey({model.EntityTypeName} entity)");
        sb.AppendLine("    {");
        GenerateHasDefaultKeyBody(model, sb);
        sb.AppendLine("    }");
        // N2（2026-10-04 全量复读）：字符串存储枚举的写路径转换辅助——读侧 Parse_X 的
        // 对称物。生成式 switch 返回驻留字符串常量（成员名），替代此前所有写形态
        //（参数池/建参数/数组元素/COPY sink）逐行 entity.X.ToString() 的每枚举列每行
        // 一次字符串分配。未定义数值与别名成员落 _ => ToString() 兜底（行为与旧形态一致；
        // 全别名枚举的写臂为空，仅剩兜底臂——switch 仍合法且语义即旧形态）。
        foreach (var col in model.Columns)
        {
            if (col.EnumStorage != EnumStorageKind.AsString) continue;
            sb.AppendLine();
            sb.AppendLine($"    private static string EnumStr_{col.PropertyName}({col.EnumClrTypeName} value)");
            sb.AppendLine("    {");
            sb.AppendLine("        return value switch");
            sb.AppendLine("        {");
            if (!string.IsNullOrEmpty(col.EnumWriteSwitchBody))
                sb.Append("            ").AppendLine(col.EnumWriteSwitchBody);
            // G07（2026-12-09，P1-21）：未定义数值不再 ToString() 兜底——读侧只认具名常量，
            // 写侧放行未定义值会形成"写入成功、查询必抛"的不对称（[Flags] 组合值同理：
            // "A, B" 在写侧可存、读侧无法解析）。写侧显式拒绝使值域闭环（可写 = 可读 =
            // 具名成员）；数值存储请用 [Column(StoreAs = AsInt32/AsInt64)]。
            string defineMemberMessage =
                $"\"Enum value '\" + value + \"' of {col.EnumClrTypeName} has no defined member; \""
                + " + \"string-stored enums require each written value to be a defined member. \""
                + " + \"Use [Column(StoreAs = AsInt32/AsInt64)] for numeric or [Flags] combination values.\"";
            sb.AppendLine("            _ => throw new global::System.InvalidOperationException(");
            sb.AppendLine("                " + defineMemberMessage + ")");
            sb.AppendLine("        };");
            sb.AppendLine("    }");
        }
        // M1（2026-12-15）：特殊列的双向转换与 Provider 类型化数组构造——成员型查询
        // （Set / In / 游标 / Max / Min）复用与 CRUD 写路径同一份持久化映射。
        foreach (var col in model.Columns)
        {
            if (col.ConverterTypeName is not null)
                EmitConverterColumnConversionMethods(sb, col);
            else if (col.EnumStorage == EnumStorageKind.AsString)
                EmitEnumStringConversionMethods(sb, col);
            else if (col.EnumStorage != EnumStorageKind.None)
                EmitEnumNumericConversionMethods(sb, col);
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitEnumStringConversionMethods(StringBuilder sb, ColumnModel col)
    {
        string prop = col.PropertyName;
        string enumType = col.EnumClrTypeName!;
        sb.AppendLine($"    internal static object? ToProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine($"        return EnumStr_{prop}(({enumType})value);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static object? FromProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine("        string text = value as string ?? global::System.Convert.ToString("
            + "value, global::System.Globalization.CultureInfo.InvariantCulture)!;");
        sb.AppendLine("        return text switch");
        sb.AppendLine("        {");
        if (!string.IsNullOrEmpty(col.EnumParseSwitchBody))
            sb.Append("            ").AppendLine(col.EnumParseSwitchBody);
        sb.AppendLine($"            _ => throw new global::System.InvalidOperationException(\"Value '\" + text "
            + $"+ \"' does not match a defined member of {enumType}.\")");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static global::System.Array CreateProviderArray_{prop}(global::System.Collections.Generic.IReadOnlyList<object?> values)");
        sb.AppendLine("    {");
        sb.AppendLine("        var array = new string?[values.Count];");
        sb.AppendLine("        for (int i = 0; i < array.Length; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            object? converted = ToProvider_{prop}(values[i]);");
        sb.AppendLine("            array[i] = converted is null ? null : (string)converted;");
        sb.AppendLine("        }");
        sb.AppendLine("        return array;");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void EmitEnumNumericConversionMethods(StringBuilder sb, ColumnModel col)
    {
        string prop = col.PropertyName;
        string enumType = col.EnumClrTypeName!;
        bool isLong = col.EnumStorage == EnumStorageKind.AsInt64;
        string clr = isLong ? "long" : "int";
        string convert = isLong ? "ToInt64" : "ToInt32";
        sb.AppendLine($"    internal static object? ToProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine($"        return ({clr})({enumType})value;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static object? FromProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine($"        return ({enumType})global::System.Convert.{convert}("
            + "value, global::System.Globalization.CultureInfo.InvariantCulture);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static global::System.Array CreateProviderArray_{prop}(global::System.Collections.Generic.IReadOnlyList<object?> values)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var array = new {clr}?[values.Count];");
        sb.AppendLine("        for (int i = 0; i < array.Length; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            object? converted = ToProvider_{prop}(values[i]);");
        sb.AppendLine($"            array[i] = converted is null ? null : ({clr})converted;");
        sb.AppendLine("        }");
        sb.AppendLine("        return array;");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void EmitConverterColumnConversionMethods(StringBuilder sb, ColumnModel col)
    {
        string prop = col.PropertyName;
        string clrType = col.ClrTypeName;
        string providerType = col.ProviderClrTypeName;
        string providerElementType = providerType.EndsWith("?", StringComparison.Ordinal)
            ? providerType
            : providerType + "?";
        sb.AppendLine($"    internal static object? ToProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine($"        return _conv_{prop}.ToProvider(({clrType})value);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static object? FromProvider_{prop}(object? value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return null;");
        sb.AppendLine($"        return _conv_{prop}.FromProvider({ProviderValueFromObjectExpression(providerType)});");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    internal static global::System.Array CreateProviderArray_{prop}(global::System.Collections.Generic.IReadOnlyList<object?> values)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var array = new {providerElementType}[values.Count];");
        sb.AppendLine("        for (int i = 0; i < array.Length; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            object? converted = ToProvider_{prop}(values[i]);");
        sb.AppendLine($"            array[i] = converted is null ? null : ({providerType})converted;");
        sb.AppendLine("        }");
        sb.AppendLine("        return array;");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>M1：[Converter] 列的 FromProvider 入参归一——聚合/游标读数可能是驱动装箱的
    /// 宽整型，按 Provider 目标类型归一后再交给转换器（与 RowFactory 的强类型读取同口径）。</summary>
    private static string ProviderValueFromObjectExpression(string providerType)
    {
        string normalized = NormalizeClrType(providerType);
        const string Invariant = "global::System.Globalization.CultureInfo.InvariantCulture";
        return normalized switch
        {
            "string" or "System.String"
                => $"value as string ?? global::System.Convert.ToString(value, {Invariant})!",
            "int" or "System.Int32" => $"global::System.Convert.ToInt32(value, {Invariant})",
            "long" or "System.Int64" => $"global::System.Convert.ToInt64(value, {Invariant})",
            "short" or "System.Int16" => $"global::System.Convert.ToInt16(value, {Invariant})",
            "byte" or "System.Byte" => $"global::System.Convert.ToByte(value, {Invariant})",
            "sbyte" or "System.SByte" => $"global::System.Convert.ToSByte(value, {Invariant})",
            "uint" or "System.UInt32" => $"global::System.Convert.ToUInt32(value, {Invariant})",
            "ulong" or "System.UInt64" => $"global::System.Convert.ToUInt64(value, {Invariant})",
            "ushort" or "System.UInt16" => $"global::System.Convert.ToUInt16(value, {Invariant})",
            "bool" or "System.Boolean" => $"global::System.Convert.ToBoolean(value, {Invariant})",
            "decimal" or "System.Decimal" => $"global::System.Convert.ToDecimal(value, {Invariant})",
            "double" or "System.Double" => $"global::System.Convert.ToDouble(value, {Invariant})",
            "float" or "System.Single" => $"global::System.Convert.ToSingle(value, {Invariant})",
            "System.DateTime" => $"global::System.Convert.ToDateTime(value, {Invariant})",
            "System.Guid"
                => $"value is global::System.Guid __guid ? __guid : global::System.Guid.Parse(global::System.Convert.ToString(value, {Invariant})!)",
            "System.DateTimeOffset"
                => $"value is global::System.DateTimeOffset __dto ? __dto : global::System.DateTimeOffset.Parse(global::System.Convert.ToString(value, {Invariant})!, {Invariant})",
            "System.DateOnly"
                => $"value is global::System.DateOnly __date ? __date : global::System.DateOnly.Parse(global::System.Convert.ToString(value, {Invariant})!, {Invariant})",
            "System.TimeOnly"
                => $"value is global::System.TimeOnly __time ? __time : global::System.TimeOnly.Parse(global::System.Convert.ToString(value, {Invariant})!, {Invariant})",
            "System.TimeSpan"
                => $"value is global::System.TimeSpan __span ? __span : global::System.TimeSpan.Parse(global::System.Convert.ToString(value, {Invariant})!, {Invariant})",
            _ => $"({providerType})value"
        };
    }

    /// <summary><c>FillUpdateColumnArrays</c> 与 <c>UpdateColumnArrayElementTypes</c> 的发射体——列序与
    /// <c>BindUpdateValues</c> 共用 <see cref="GetUpdateColumnOrder"/> 单一真源（顺序错位的后果是
    /// 错误数据写入而非编译失败，与 GEN-012 同族）。
    /// <para><b>为什么元素类型静态确定而非运行时推断</b>：生成期已知每列 provider CLR 类型，
    /// 直接 <c>new T[count]</c> 直写；运行时推断（<c>Array.CreateInstance</c> + <c>SetValue</c>）
    /// 每个元素都装箱，探针实测 12 万元素规模下这是纯浪费（B 阶段探针 Q2）。</para>
    /// <para><b>为什么不用 <c>DBNull</c></b>：类型化数组的元素不能是 <c>DBNull</c>（除 object[] 外
    /// 会抛 InvalidCastException）；SQL NULL 由 <c>default</c>（值类型的 <c>T?</c> 之 null）
    /// 或 <c>null</c>（引用类型）表达。可空值类型列声明为 <c>T?[]</c>，探针 Q4 实测 PG 正确写 NULL。</para>
    /// <para><b>元素值</b>：与 <c>BindUpdateValues</c> 同一 <see cref="GetParameterValueExpression"/>，
    /// 但取其"裸值"形态（不包 <c>(object)</c> / <c>DBNull</c>）——转换器、枚举 <c>StoreAs</c>、
    /// OwnedJson 序列化的语义仍是一份真源。</para></summary>
    private static void GenerateFillUpdateColumnArraysBody(TableModel model, StringBuilder sb)
        => GenerateFillColumnArraysBody(model, sb, UpdateArrayColumns(model));

    /// <summary>UPSERT 的逐列数组填充（列序 = IsUpsertable 声明序，与 <c>BindUpsertValues</c> 同源）。</summary>
    private static void GenerateFillUpsertColumnArraysBody(TableModel model, StringBuilder sb)
        => GenerateFillColumnArraysBody(model, sb, UpsertArrayColumns(model));

    /// <summary>UPDATE 数组形态的列序 = <b>SET 列 + 主键</b>（与数组形态 SQL 的参数列表同一契约：
    /// <c>ctx.SetColumns</c> + 主键，共 SetColumnCount + 1 个）。
    /// <para><b>为什么不含并发令牌列</b>：UPDATE 数组形态的列序是 SET 列 + 主键；版本化
    /// 单语句路径使用独立的 <c>FillVersionArray</c>/<c>CreateVersionArray</c>，由 SQL 构造器
    /// 在 UNNEST 参数列表末尾追加版本数组。两套数组分开可以保持非版本化路径的参数个数
    /// 契约不变（非版本化 SQL 的 UNNEST 参数恒为 SET+PK）。</para>
    /// <para>Core 侧 <c>ExecuteBulkUpdateArrayBatchesAsync</c> 断言本契约（个数不符即抛可读错误）。</para></summary>
    private static ColumnModel[] UpdateArrayColumns(TableModel model)
    {
        var (setCols, pkCols, _) = GetUpdateColumnOrder(model);
        return [.. setCols, .. pkCols];
    }

    /// <summary>UPSERT 数组形态的列序（与 <c>BindUpsertValues</c> 共 IsUpsertable 谓词真源）。</summary>
    private static ColumnModel[] UpsertArrayColumns(TableModel model)
        => [.. model.Columns.AsSpan().ToArray().Where(static column => column.IsUpsertable)];

    /// <summary>版本化单语句批量更新的可用并发令牌列；不支持时返回 null（运行时回退逐条）。
    /// <para>限制来自 SQL 形态与数组/参数绑定能力：单列、非空、无转换器、非 OwnedJson、
    /// CLR 类型限 int/long（生成物直接发射类型化数组与 <c>++</c>，其余数值类型不扩面）。</para></summary>
    internal static ColumnModel? SupportedConcurrencyColumn(TableModel model)
    {
        ColumnModel? column = model.Columns.AsSpan().ToArray()
            .FirstOrDefault(static candidate => candidate.IsConcurrencyToken);
        if (column is null || column.IsNullable
            || column.ConverterTypeName is not null || column.IsOwnedJson
            || column.ComputedExpression is not null)
        {
            return null;
        }
        string clrType = NormalizeClrType(column.ClrTypeName);
        return clrType is "int" or "long" or "global::System.Int32" or "global::System.Int64"
            ? column
            : null;
    }

    /// <summary>逐列数组填充的共享发射体（UPDATE 与 UPSERT 同一实现，只有列序来源不同）。
    /// <para><b>为什么元素类型静态确定而非运行时推断</b>：生成期已知每列 provider CLR 类型，
    /// 直接 <c>new T[count]</c> 直写；运行时推断（<c>Array.CreateInstance</c> + <c>SetValue</c>）
    /// 每个元素都装箱，探针实测 12 万元素规模下这是纯浪费（B 阶段探针 Q2）。</para>
    /// <para><b>为什么不用 <c>DBNull</c></b>：类型化数组的元素不能是 <c>DBNull</c>（除 object[] 外
    /// 会抛 InvalidCastException）；SQL NULL 由数组元素的 <c>default</c> 表达。可空值类型列声明为
    /// <c>T?[]</c>，探针 Q4 实测 PG 正确写 NULL。</para></summary>
    private static void GenerateFillColumnArraysBody(
        TableModel model, StringBuilder sb, ColumnModel[] columns)
    {
        // N3（2026-10-04 全量复读）：行主序形态——先逐列解引用数组（每列一次 cast，与原
        // 形态相同的提升），行循环内先做一次 (T)entities[start+i] 强转存局部，再写全部列
        // 数组。原列主序形态每列每行重复一次 IReadOnlyList<object> 接口调用 + 实体强转
        //（C 列实体 = C×N 次，行主序降为 N 次），语义零变化：null 元素仍在首个列访问处
        // NRE，可空守卫的 pattern 变量（v{index}）按列序命名保持唯一。
        sb.AppendLine("        {");
        int index = 0;
        foreach (var col in columns)
        {
            string elementType = ArrayElementTypeFor(col);
            // 元素类型本身带 `[]`（byte[]列）时声明为 `byte[][]`（数组的数组）
            sb.AppendLine($"            {elementType}[] column{index} = ({elementType}[])arrays[arrayOffset + {index}];");
            index++;
        }
        sb.AppendLine("            for (int i = 0; i < count; i++)");
        sb.AppendLine("            {");
        sb.AppendLine($"                var entity = ({model.EntityTypeName})entities[start + i];");
        index = 0;
        foreach (var col in columns)
        {
            string property = $"entity.{col.EscapedPropertyName}";
            if (NeedsNullGuard(col))
            {
                // 可空值类型（含可空枚举）、可空对象型 OwnedJson 或可空转换器列：模式匹配让编译器
                // 知道 v 非 null。C2（2026-12-03）：数组跨批复用，null 必须显式写回 default 覆写上一批残留值。
                string defaultExpr = IsReferenceElementType(ArrayElementProviderTypeName(col)) ? "default!" : "default";
                sb.AppendLine($"                if ({property} is {{ }} v{index})");
                sb.AppendLine($"                {{");
                sb.AppendLine($"                    column{index}[i] = {ArrayElementValueExpression(col, $"v{index}")};");
                sb.AppendLine($"                }}");
                sb.AppendLine($"                else");
                sb.AppendLine($"                {{");
                sb.AppendLine($"                    column{index}[i] = {defaultExpr};");
                sb.AppendLine($"                }}");
            }
            else
            {
                // 引用类型元素（string/byte[]，含可空引用列）：null 直传即 SQL NULL。
                // 编译器按可空性标注发 CS8601（属性声明可空、数组元素类型未标）——null 在此
                // 是合法元素值，故抑制；不用 `is { }` 分支（引用类型的默认值本就是 null）。
                string nullForgiving = col.IsNullable ? "!" : "";
                sb.AppendLine($"                column{index}[i] = {ArrayElementValueExpression(col, property)}{nullForgiving};");
            }
            index++;
        }
        sb.AppendLine("            }");
        sb.AppendLine("        }");
    }

    /// <summary>逐列元素类型数组（与 <see cref="GenerateFillColumnArraysBody"/> 同序同源）。</summary>
    private static void GenerateUpdateColumnArrayElementTypesBody(TableModel model, StringBuilder sb)
        => GenerateColumnArrayElementTypesBody(sb, UpdateArrayColumns(model));

    /// <summary>UPSERT 的逐列元素类型数组。</summary>
    private static void GenerateUpsertColumnArrayElementTypesBody(TableModel model, StringBuilder sb)
        => GenerateColumnArrayElementTypesBody(sb, UpsertArrayColumns(model));

    private static void GenerateColumnArrayElementTypesBody(StringBuilder sb, ColumnModel[] columns)
    {
        sb.AppendLine($"        return new global::System.Type[{columns.Length}]");
        sb.AppendLine("        {");
        foreach (var col in columns)
            sb.AppendLine($"            typeof({ArrayElementTypeFor(col)}),");
        sb.AppendLine("        };");
    }

    /// <summary><c>CreateUpdateColumnArrays</c> / <c>CreateUpsertColumnArrays</c> 的发射体：
    /// <c>new T[count]</c> 静态类型分配（AOT 安全）。数组序与填充器逐位对应。</summary>
    private static void GenerateCreateColumnArraysBody(StringBuilder sb, ColumnModel[] columns)
    {
        sb.AppendLine($"        return new global::System.Array[{columns.Length}]");
        sb.AppendLine("        {");
        foreach (var col in columns)
        {
            // 数组元素本身是数组（byte[]列）时必须写 `new byte[count][]`（交错）——
            // `new byte[][count]` 会被解析成"逗号/右括号"错误（CS1586/CS0178）。
            string elementType = ArrayElementTypeFor(col);
            // 生成器目标 netstandard2.0：不用 range 语法（CS0518/CS0656 缺 System.Range/Index）
            sb.AppendLine(elementType.EndsWith("[]", StringComparison.Ordinal)
                ? $"            new {elementType.Substring(0, elementType.Length - 2)}[count][],"
                : $"            new {elementType}[count],");
        }
        sb.AppendLine("        };");
    }

    /// <summary>列数组的元素类型：**按值的实际形态推导**，而非列声明的 CLR 类型。
    /// <para>三处必须区分（探针与首轮构建各暴露一处）：</para>
    /// <list type="bullet">
    /// <item><b>转换器列</b>取 provider 类型（<c>ToProvider</c> 的产物）；</item>
    /// <item><b>对象型 OwnedJson 列</b>取 <c>string</c>（值是 <c>JsonSerializer.Serialize</c>
    /// 产出的 JSON 文本，不是实体类型——首轮误用实体类型直接 CS0029）；</item>
    /// <item><b>枚举列</b>取存储形态的 provider 类型（AsInt32→int / AsInt64→long / 其他→string）。</item>
    /// </list>
    /// <para>可空值类型列用 <c>T?</c> 承载 SQL NULL；引用类型（string/byte[]）加不加 <c>?</c>
    /// 同类型，统一不加——<c>typeof(T?)</c> 在引用类型上是编译错误（CS8639，首轮实测）。</para></summary>
    private static string ArrayElementTypeFor(ColumnModel col)
    {
        string providerType = ArrayElementProviderTypeName(col);
        if (!col.IsNullable || IsReferenceElementType(providerType)) return providerType;
        return $"{providerType}?";
    }

    /// <summary>列数组元素的 provider 类型名（与 <see cref="ArrayElementValueExpression"/> 的产物同形）。</summary>
    private static string ArrayElementProviderTypeName(ColumnModel col)
    {
        if (col.EnumStorage != EnumStorageKind.None)
        {
            return col.EnumStorage switch
            {
                EnumStorageKind.AsInt32 => "int",
                EnumStorageKind.AsInt64 => "long",
                _ => "string",
            };
        }
        if (IsObjectOwnedJson(col)) return "string";
        return NormalizeClrType(col.ConverterTypeName is null ? col.ClrTypeName : col.ProviderClrTypeName);
    }

    private static bool IsReferenceElementType(string typeName)
        => typeName is "string" or "global::System.String" or "byte[]" or "global::System.Byte[]";

    /// <summary>该列的可空是否需要"模式匹配解包"守卫——判据是<b>列的 CLR 类型</b>是否值类型，
    /// 而不是 provider 元素类型。
    /// <para>差异在可空枚举列（<c>OrderState? Fallback</c>，<c>StoreAs.AsString</c>）：元素类型是
    /// 引用型 <c>string</c>，但属性是 <c>Nullable&lt;E&gt;</c>——直接 <c>(E)属性</c> 在 null 时抛，
    /// 故必须走 <c>is { } v</c> 解包（首轮实测 CS8629）。</para></summary>
    private static bool NeedsNullGuard(ColumnModel col)
        => col.IsNullable && IsValueTypeColumn(col);

    /// <summary>列属性的 CLR 类型是否为值类型（非 String/byte[] 即按值类型处理——
    /// 与 <see cref="IsReferenceElementType"/> 同族判据，覆盖实体列的常见形态）。</summary>
    private static bool IsValueTypeColumn(ColumnModel col)
        => !IsReferenceElementType(NormalizeClrType(col.ClrTypeName));

    /// <summary>列数组的**裸元素值**表达式（不装箱、不产 <c>DBNull</c>）。
    /// <para>null 的落位由调用方决定（<see cref="GenerateFillUpdateColumnArraysBody"/> 对可空值类型列
    /// 发 <c>is { } v</c> 模式匹配，null 时留数组默认值 = SQL NULL），故本助手只负责"有值"时的
    /// provider 值表达式——null 判定不在表达式内，避免与调用方的分支重复。</para>
    /// <para>转换器 / 枚举 StoreAs / OwnedJson 的表达式部分取自
    /// <see cref="GetParameterValueExpressionCore"/>，语义只有一份真源。</para></summary>
    private static string ArrayElementValueExpression(ColumnModel col, string valueExpr)
        => GetParameterValueExpressionCore(col, valueExpr);

    private static void GenerateBindDeleteBody(TableModel model, StringBuilder sb)
    {
        var pkCols = model.Columns.AsSpan().ToArray().Where(c => IsPrimaryKeyColumn(c)).ToArray();
        int pi = 0;
        foreach (var col in pkCols)
        {
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = \"@p{pi}\"; {DbTypeHint(col)}p.Value = {DeleteKeyValueExpression(col)}; cmd.Parameters.Add(p); }}");
            pi++;
        }
    }

    /// <summary>DELETE 键参数的 Value 表达式——<see cref="GenerateBindDeleteBody"/>（单值 binder 的
    /// @p0）与 <see cref="GenerateConvertDeleteKeyBody"/>（GetByKey 复用槽的标量转换器）的
    /// <b>单一真源</b>：两份拷贝会在键归一化语义变更时只改一处（B120 同构不对称族）。
    /// <para>表达式形态与抽出的原实现逐字一致：<see cref="BuildKeyCastExpression"/> 归一 →
    /// Converter 列过 ToProvider → 可空列包 DBNull 三元（PK 不可空由 CanGenerateEntity 保证，
    /// 该分支为防御形态）。</para>
    /// <para>R2-A2（2026-10-13 微项包）：数值主键发射 <b>identity 快路径</b>
    /// <c>key is long ? key : (object)Convert.ToInt64(key)</c>——同型装箱键复用调用方装箱实例，
    /// 免去 Convert 解箱 + 重箱（每非槽路径绑定 −24B；槽路径 P1-4 已在 Core 侧同型优化，两路径
    /// 语义同源）。真分支返回的 <c>key</c> 是原始 object 引用（同一箱），零新分配；异型键照走
    /// Convert 归一（既有语义逐位保持）。string/Guid 的精确 cast 本就零转换，不需要快路径。</para></summary>
    private static string DeleteKeyValueExpression(ColumnModel col)
    {
        string castExpr = BuildKeyCastExpression(col, "key");
        string providerValueExpr = col.ConverterTypeName is null
            ? castExpr
            : $"_conv_{col.PropertyName}.ToProvider({castExpr})";
        // R2-A2：数值主键（Converter 为 null 时 castExpr 恒为 Convert.ToXxx(key) 归一）的
        // identity 前置——同型装箱直接复用。Converter 列的 ToProvider 有真实转换语义，不加。
        if (col.ConverterTypeName is null
            && NormalizeClrType(col.ClrTypeName) is "long" or "global::System.Int64"
                or "int" or "global::System.Int32"
                or "short" or "global::System.Int16"
                or "byte" or "global::System.Byte")
        {
            string clrType = NormalizeClrType(col.ClrTypeName);
            string identityExpr = $"key is {clrType} ? key : (object){castExpr}";
            return col.IsNullable
                ? $"{castExpr} is null ? global::System.DBNull.Value : {identityExpr}"
                : identityExpr;
        }
        return col.IsNullable
            ? $"{castExpr} is null ? global::System.DBNull.Value : (object){providerValueExpr}"
            : $"(object){providerValueExpr}";
    }

    /// <summary><c>ConvertDeleteKey</c> 的发射体（C3，2026-10-11 执行流程复核）——GetByKey
    /// 命令复用槽的键值就地写入委托。
    /// <para><b>值语义</b>：与 <c>BindDelete</c> 的 @p0 参数值经 <see cref="DeleteKeyValueExpression"/>
    /// 同一真源，两条路径对同一 key 产出逐位相同的值（KeyConversionTests 契约）。</para>
    /// <para><b>复合主键/无主键</b>：发 <c>return null</c> 占位（与 BuildDeleteKeyArray 同形态）；
    /// 注册侧同判据不装配委托（CrudBindings.ConvertDeleteKey = null），运行时复用槽不晋升。</para></summary>
    private static void GenerateConvertDeleteKeyBody(TableModel model, StringBuilder sb)
    {
        var pkCols = model.Columns.AsSpan().ToArray().Where(c => IsPrimaryKeyColumn(c)).ToArray();
        if (pkCols.Length != 1)
        {
            // 复合主键或无主键：注册侧不装配本委托，本占位不被调用（快照稳定性保留方法形态）
            sb.AppendLine("        return null;");
            return;
        }
        sb.AppendLine($"        return {DeleteKeyValueExpression(pkCols[0])};");
    }

    /// <summary>主键列判定——与 <c>GenerateHasDefaultKeyBody</c> / <c>GenerateSetIdBody</c> 同源，
    /// 收敛为单一判据（原各方法各自 <c>Where(c =&gt; c.IsPrimaryKey)</c>）。</summary>
    private static bool IsPrimaryKeyColumn(ColumnModel col) => col.IsPrimaryKey;

    /// <summary><c>BuildDeleteKeyArray</c> 的发射体（UNNEST 形态，2026-10-02）。
    /// <para><b>只支持单列主键</b>：复合主键在 UNNEST 形态下需要把每列各建一个数组并做元组比较
    ///（<c>WHERE (a, b) = ANY(...)</c> 需行构造器数组），收益与复杂度不成比例——返回 null
    /// 让调用方回退到 IN 占位符形态（该形态对复合主键本就正确）。</para>
    /// <para><b>元素类型</b>：取 provider 侧 CLR 类型（Converter 列用其 provider 类型）。
    /// 无 <c>T?[]</c> 分支：可空值类型主键与可空引用类型主键均被
    /// <c>SourceGenerationValidation.CanGenerateEntity</c> 拒绝（ITM-560），生成物里
    /// 该分支不可达——与单值 binder 的 <c>NullableSharp</c> 形态收敛为同一事实。</para>
    /// <para><b>元素值</b>：与 <c>BindDelete</c> 同一 <see cref="BuildKeyCastExpression"/> 真源，
    /// 故两条路径对同一 key 产出逐位相同的值（否则数组形态会静默改变绑定语义）。</para></summary>
    private static void GenerateBuildDeleteKeyArrayBody(TableModel model, StringBuilder sb)
    {
        var pkCols = model.Columns.AsSpan().ToArray().Where(c => IsPrimaryKeyColumn(c)).ToArray();
        if (pkCols.Length != 1)
        {
            // 复合主键或无主键：不支持数组形态，明确回退（不抛错——回退是正常路径）
            sb.AppendLine("        return null;");
            return;
        }

        var col = pkCols[0];
        // 元素值表达式与 BindDelete 同一真源。此处要的是**元素级 provider 值**，
        // 故取 cast 而非 BindDelete 的 (object) 装箱形态。
        // P1（2026-10-05 审计复现）：默认分支的 Convert.ChangeType 静态返回 object——数组元素
        // 赋值 `values[i] = <object>` 对 decimal/DateTime/enum 等主键是 CS0266（构建中断，
        // 单值 binder 因包了 (object) 不受影响）。故数组路径显式要求目标类型定型。
        string castExpr = BuildKeyCastExpression(col, "keys[start + i]", requireElementType: true);
        // P0-04（2026-12-04）：元素类型与元素值同源——枚举主键按 [StoreAs] 存储形态取
        // provider 类型（AsString→string / AsInt32→int / AsInt64→long），与
        // BuildKeyCastExpression 的枚举分支产出逐位一致；其余列沿用原表达式。
        string elementType = ArrayElementProviderTypeName(col);
        string elementValue = col.ConverterTypeName is null
            ? castExpr
            : $"_conv_{col.PropertyName}.ToProvider({castExpr})";

        sb.AppendLine($"        {elementType}[] values = new {elementType}[count];");
        sb.AppendLine("        for (int i = 0; i < count; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            values[i] = {elementValue};");
        sb.AppendLine("        }");
        sb.AppendLine("        return values;");
    }

    /// <summary>主键值归一化表达式（ITM-587/627/743）——<paramref name="keyExpr"/> 是待归一的值表达式。
    /// <para><b>为什么抽成共享助手</b>：单值 binder（<see cref="GenerateBindDeleteBody"/>）与
    /// 数组 binder（<see cref="GenerateBuildDeleteKeyArrayBody"/>）必须对同一个 key 产出<b>逐位相同</b>
    /// 的 provider 值——两份拷贝会在下次转换器语义变更时只改一处（B120 同构不对称族）。
    /// 此处是主键归一化的<b>唯一真源</b>。</para>
    /// <para>整数主键用 <c>Convert.ToXxx</c> 而非直接 cast：调用方可能传 int（如 BDN 的 NextId()）、
    /// byte 等装箱为 object，直接 <c>(long)key</c> 在 key 是 int 时抛 InvalidCastException。
    /// int/byte 等装箱类型可经 Convert 自动转换，代价仅几 ns。Converter 列同样归一化
    ///（627：先归一到 CLR 侧类型再交 ToProvider）；非基元类型保持类型化 cast。</para></summary>
    private static string BuildKeyCastExpression(ColumnModel col, string keyExpr, bool requireElementType = false)
        => NormalizeClrType(col.ClrTypeName) switch
        {
            "long" or "global::System.Int64" => $"global::System.Convert.ToInt64({keyExpr})",
            "int" or "global::System.Int32" => $"global::System.Convert.ToInt32({keyExpr})",
            "short" or "global::System.Int16" => $"global::System.Convert.ToInt16({keyExpr})",
            "byte" or "global::System.Byte" => $"global::System.Convert.ToByte({keyExpr})",
            // string/Guid 保持精确 cast——语义不同（不接受 int→string 隐式转换）
            "string" or "global::System.String" => $"((string){keyExpr})",
            "global::System.Guid" => $"((global::System.Guid){keyExpr})",
            // ITM-743(r20)：decimal/DateTime 等 IConvertible 主键用 Convert.ChangeType 归一——
            // 此前原样装箱（(object)key）与 int/long 的归一处理不对称，异型 key 靠驱动隐式转换。
            // 同型装箱值 ChangeType 直返，行为不变。Converter 列保持原类型化 cast（先归一到 CLR 侧）。
            _ when col.ConverterTypeName is not null => $"(({col.ClrTypeName}){keyExpr})",
            // P0-04（2026-12-04）：枚举与 byte[] 主键不得走 ChangeType（对两者必抛
            // InvalidCastException，使 Delete/GetByKey/BulkDelete 三路径对这类主键全部运行时
            // 失败）。枚举按 [StoreAs] 存储策略产出 provider 值（与 GetParameterValueExpressionCore
            // 的写路径同形）；byte[] 直接类型化 cast（键由调用方以声明类型传入，cast 即解箱）。
            _ when col.EnumStorage == EnumStorageKind.AsString
                => $"EnumStr_{col.PropertyName}(({col.EnumClrTypeName}){keyExpr})",
            _ when col.EnumStorage == EnumStorageKind.AsInt32
                => $"(int)({col.EnumClrTypeName}){keyExpr}",
            _ when col.EnumStorage == EnumStorageKind.AsInt64
                => $"(long)({col.EnumClrTypeName}){keyExpr}",
            _ when IsByteArrayClrType(col.ClrTypeName) => $"((byte[]){keyExpr})",
            // requireElementType：数组路径（元素赋值给 T[]）必须定型——ChangeType 静态返回 object，
            // 不加转换就是 CS0266（decimal/DateTime/enum 等主键整实体构建中断，2026-10-05 审计复现）。
            // 单值路径（写入参数 Value）由调用方包 (object)，故默认 false 保持原形态。
            _ => requireElementType
                ? $"(({NormalizeClrType(col.ClrTypeName)})global::System.Convert.ChangeType({keyExpr}, typeof({col.ClrTypeName}), global::System.Globalization.CultureInfo.InvariantCulture))"
                : $"global::System.Convert.ChangeType({keyExpr}, typeof({col.ClrTypeName}), global::System.Globalization.CultureInfo.InvariantCulture)"
        };

    /// <summary>P0-04：<c>byte[]</c> 主键判定——Roslyn 的 <c>ToDisplayString</c> 形态在别名限定
    /// 上下文下可能是 <c>byte[]</c> / <c>System.Byte[]</c> / <c>global::System.Byte[]</c>，
    /// 三种都按字节数组处理（其余数组类型不受影响）。</summary>
    private static bool IsByteArrayClrType(string clrTypeName)
        => NormalizeClrType(clrTypeName) is "byte[]" or "global::System.Byte[]"
            or "System.Byte[]" or "Byte[]";

    private static void GenerateHasDefaultKeyBody(TableModel model, StringBuilder sb)
    {
        var pkColumn = model.Columns.AsSpan().ToArray().FirstOrDefault(c => c.IsPrimaryKey);
        if (pkColumn is null)
        {
            sb.AppendLine("        return true;");
            return;
        }
        string pkExpression = $"entity.{pkColumn.EscapedPropertyName}";
        // G01（2026-12-09，P1-15）：类型判别改规范化后的精确匹配——原实现用
        // ClrTypeName.Contains("String"/"Int32"/"Int64")，自定义主键类型（如 StringId/Int32Key）
        // 会命中子串并生成 string.IsNullOrEmpty(entity.Id)，整实体编译失败（CS1503）。
        // ColumnModel 只保存 ToDisplayString 文本（无 ITypeSymbol），规范化后精确比较等价于
        // 符号级 SpecialType 判定。
        string normalizedKeyType = NormalizeClrType(pkColumn.ClrTypeName);
        bool isStringKey = normalizedKeyType is "string" or "global::System.String";
        bool isIntKey = normalizedKeyType is "int" or "global::System.Int32";
        bool isLongKey = normalizedKeyType is "long" or "global::System.Int64";
        if (isStringKey)
            sb.AppendLine($"        return string.IsNullOrEmpty({pkExpression});");
        else if (isIntKey)
            sb.AppendLine($"        return {pkExpression} == 0 || {pkExpression} == int.MinValue;");
        else if (isLongKey)
            sb.AppendLine($"        return {pkExpression} == 0 || {pkExpression} == long.MinValue;");
        else
            sb.AppendLine($"        return global::System.Collections.Generic.EqualityComparer<{pkColumn.ClrTypeName}>.Default.Equals({pkExpression}, default);");
    }

    private static void GenerateIncrementVersionBody(TableModel model, StringBuilder sb)
    {
        var concurrencyColumn = model.Columns.AsSpan().ToArray().FirstOrDefault(c => c.IsConcurrencyToken);
        if (concurrencyColumn is null) return;
        sb.AppendLine($"        entity.{concurrencyColumn.EscapedPropertyName}++;");
    }

    private static void GenerateReadVersionBody(TableModel model, StringBuilder sb)
    {
        var concurrencyColumn = model.Columns.AsSpan().ToArray().FirstOrDefault(c => c.IsConcurrencyToken);
        if (concurrencyColumn is null)
        {
            sb.AppendLine("        return 0;");
            return;
        }
        sb.AppendLine($"        return entity.{concurrencyColumn.EscapedPropertyName};");
    }

    private static void GenerateWriteVersionBody(TableModel model, StringBuilder sb)
    {
        var concurrencyColumn = model.Columns.AsSpan().ToArray().FirstOrDefault(c => c.IsConcurrencyToken);
        if (concurrencyColumn is null) return;
        string cast = NormalizeClrType(concurrencyColumn.ClrTypeName) switch
        {
            "int" or "global::System.Int32" => "(int)",
            "long" or "global::System.Int64" => "",
            _ => "(int)" // 分析器限制 int/long；未知形态按 int 收窄
        };
        sb.AppendLine($"        entity.{concurrencyColumn.EscapedPropertyName} = {cast}version;");
    }

    private static void GenerateSetIdBody(TableModel model, StringBuilder sb)
    {
        var pkCol = model.Columns.AsSpan().ToArray().FirstOrDefault(c => c.IsPrimaryKey);
        if (pkCol is null || !pkCol.IsAutoIncrement)
        {
            sb.AppendLine("        // 仅自增 int/long 主键需要数据库 ID 回填");
            return;
        }
        // 生成的代码: entity.Id = id; 或 entity.UserId = checked((int)id);（IsAutoIncrement 已限定 int/long）
        // M2（2026-12-15）：窄化赋值走 checked 兜底——运行时回填前已按注册上界做范围校验，
        // 此处防止绕过回填入口的直接调用把越界值静默包成负数。
        string cast = NormalizeClrType(pkCol.ClrTypeName) switch
        {
            "int" or "global::System.Int32" => "checked((int)id)",
            "long" or "global::System.Int64" => "id",
            _ => "(long)id" // 默认转为 long 再写入
        };
        sb.AppendLine($"        entity.{pkCol.EscapedPropertyName} = {cast};");
    }

    /// <summary>去除可空标注（string? → string），供主键类型精确匹配——EndsWith 匹配
    /// 会误伤 uint/ulong（ITM-505）。主键不会是可空引用类型，此处仅剥可能的尾随 '?'。</summary>
    private static string NormalizeClrType(string clrTypeName)
        => clrTypeName.EndsWith("?", System.StringComparison.Ordinal)
            ? clrTypeName.Substring(0, clrTypeName.Length - 1)
            : clrTypeName;

    // 评审 2026-09-02 收敛：无方言（Quote 恒等）重载已删除——方言参数必填，方言 SQL 是
    // 唯一真源。此前 legacy 集合发射进注册表后被运行时 GetCommandSqls 拒绝（ITM-684），
    // 纯属"标识符未经引用转义的死载荷"，且是关键字列名静默产出非法 SQL 的隐患面。

    internal static string BuildInsertSql(TableModel model, SqlGenerationDialect dialect)
    {
        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);
        ColumnModel[] columns = model.Columns.AsSpan().ToArray()
            .Where(static column => column.IsInsertable).ToArray();
        var parameterNames = columns.Select((_, index) => $"@p{index}");
        return $"INSERT INTO {Quote(model.TableName)} " +
            $"({string.Join(", ", columns.Select(column => Quote(column.ColumnName)))}) " +
            $"VALUES ({string.Join(", ", parameterNames)})";
    }

    // ITM-552：UPDATE 的 SET 列谓词——BuildUpdateSql（生成 SQL）与 GenerateBindUpdateBody（绑定参数）
    // 曾各自内联复制此条件，二者必须逐字一致否则参数序与占位符错位。提取为单一真源防漂移。
    // ITM-642：RegistryEmitter 发射 CrudColumns.Update 亦消费本谓词——运行时 BulkUpdateBatchAsync
    // 直接读元数据列集，与生成 SQL/绑定序三处同源。
    // 2026-10-21：租户列排除——租户会话的 UPDATE 可凭实体 TenantId 把行搬到别的租户；
    // INSERT 仍由实体承载租户值（ITM-599），更新不得改写作用域键。
    internal static bool IsUpdatableColumn(ColumnModel col)
        => !col.IsPrimaryKey && !col.IsConcurrencyToken
            && !col.IsTimestamp && col.ComputedExpression is null
            && !col.IsTenantColumn;

    internal static string BuildUpdateSql(TableModel model, SqlGenerationDialect dialect)
    {
        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);
        ColumnModel[] columns = model.Columns.AsSpan().ToArray();
        ColumnModel[] primaryKeys = columns.Where(static column => column.IsPrimaryKey).ToArray();
        ColumnModel[] setColumns = columns.Where(static column =>
            IsUpdatableColumn(column)).ToArray();
        ColumnModel? concurrency = columns.FirstOrDefault(static column => column.IsConcurrencyToken);
        int parameterIndex = 0;
        var sets = setColumns.Select(column =>
            $"{Quote(column.ColumnName)} = @p{parameterIndex++}").ToList();
        if (concurrency is not null)
            sets.Add($"{Quote(concurrency.ColumnName)} = {Quote(concurrency.ColumnName)} + 1");
        if (sets.Count == 0)
            return string.Empty;

        var conditions = primaryKeys.Select(column =>
            $"{Quote(column.ColumnName)} = @p{parameterIndex++}").ToList();
        if (concurrency is not null)
            conditions.Add($"{Quote(concurrency.ColumnName)} = @p{parameterIndex}");
        return $"UPDATE {Quote(model.TableName)} SET {string.Join(", ", sets)} " +
            $"WHERE {string.Join(" AND ", conditions)}";
    }

    internal static string BuildDeleteSql(TableModel model, SqlGenerationDialect dialect)
    {
        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);
        ColumnModel[] primaryKeys = model.Columns.AsSpan().ToArray()
            .Where(static column => column.IsPrimaryKey).ToArray();
        var conditions = primaryKeys.Select((column, index) =>
            $"{Quote(column.ColumnName)} = @p{index}");
        return $"DELETE FROM {Quote(model.TableName)} WHERE " +
            string.Join(" AND ", conditions);
    }

    internal static string BuildInsertReturningSql(
        TableModel model, SqlGenerationDialect dialect)
    {
        // MySQL 无 RETURNING：生成空串而非无效 SQL——绕过 SupportsReturningClause 守卫的
        // 误用会以"空 CommandText"明确失败，不会把非法语句发给服务器。
        if (dialect == SqlGenerationDialect.MySql)
            return string.Empty;
        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);
        // v5.6.0 收窄：满足 SupportsKeyOnlyReturning 时只回主键——整行物化等价于
        // 返回调用方实体+回填 ID（判定条件见该方法文档），省整行网络与物化。
        if (SupportsKeyOnlyReturning(model))
        {
            ColumnModel pk = model.Columns.AsSpan().ToArray()
                .First(static c => c.IsPrimaryKey);
            return BuildInsertSql(model, dialect) + " RETURNING " + Quote(pk.ColumnName);
        }
        return BuildInsertSql(model, dialect) + " RETURNING " +
            string.Join(", ", model.Columns.AsSpan().ToArray()
                .Select(column => Quote(column.ColumnName)));
    }

    /// <summary>「RETURNING 只回主键」的静态判定——保守条件，全部满足才收窄：
    /// ① 恰一个主键且自增（唯一需要从 DB 取回的值）；
    /// ② 其余全部列 IsInsertable（无 IgnoreOnInsert——该类列不进 INSERT，
    ///   DB 默认值与调用方实体值**可能不同**，物化返回才是真源；无 Computed/Timestamp——
    ///   DB 计算值必然与插入值不同）；
    /// ③ 无转换器列、无 OwnedJson——值经 f→g 往返不保证恒等。
    /// 任一不满足 → 保持整行 RETURNING + 物化（既有契约）。</summary>
    internal static bool SupportsKeyOnlyReturning(TableModel model)
    {
        var columns = model.Columns.AsSpan().ToArray();
        ColumnModel[] primaryKeys = [.. columns.Where(static c => c.IsPrimaryKey)];
        if (primaryKeys.Length != 1 || !primaryKeys[0].IsAutoIncrement)
            return false;
        return columns.All(static c =>
            (c.IsInsertable && c.ConverterTypeName is null && !c.IsOwnedJson)
            || (c.IsPrimaryKey && c.IsAutoIncrement));
    }

    /// <summary>「INSERT 不读返回」（PL-3）的静态判定——保守条件，全部满足才省 RETURNING/
    /// LAST_INSERT_ID：
    /// ① 恰一个主键且<b>非自增</b>——主键值由调用方给定，无需从 DB 回填；
    /// ② 全部列 IsInsertable（无 IgnoreOnInsert/Computed/Timestamp/AutoIncrement——
    ///   该类列的行值由 DB 决定，省读返回会让调用方实体与行值不一致）；
    /// ③ 无转换器列、无 OwnedJson——值经 f→g 往返不保证恒等。
    /// 全满足时插入值即行值，纯 INSERT 即完成语义（拆账 .ai/perf-probe/TxPathDiag.cs：
    /// 读返回+物化段约占 InsertAsync 路径 3.1 µs/条）。任一不满足 → 保持既有读返回契约。
    /// <para>F07（2026-12-25）：本判定与 emit 保持不变——运行时 <c>InsertCoreAsync</c> 以
    /// <c>info.SetId is not null</c> 作为是否需要数据库生成键回读的唯一判据，非自增主键实体
    /// 恒走纯 INSERT，故 <c>InsertWithLastInsertId</c> 只对 <c>info.SetId is not null</c>
    /// （自增主键）实体可达。</para></summary>
    internal static bool SupportsInsertWithoutReturning(TableModel model)
    {
        var columns = model.Columns.AsSpan().ToArray();
        ColumnModel[] primaryKeys = [.. columns.Where(static c => c.IsPrimaryKey)];
        if (primaryKeys.Length != 1 || primaryKeys[0].IsAutoIncrement)
            return false;
        return columns.All(static c =>
            c.IsInsertable && c.ConverterTypeName is null && !c.IsOwnedJson);
    }

    // ── Upsert SQL 预构建（v4.1 性能优化：消除运行时 LINQ + string.Join 拼接）──
    // 运行时 UpsertWithReturningAsync / UpsertWithMySqlAsync 直接取 const，零分配。

    // ── Upsert SQL 结构描述（G01，2026-12-14）──
    // 原实现发射整串 SQL，运行时再用正则 / LastIndexOf(" RETURNING") 二次加工成守卫形态。
    // G01 改为发射拼装原料：Head（到赋值列表前）、AssignmentColumns（每列一份引号引用）、
    // Tail（RETURNING 子句）、末项位（MySQL 的 LAST_INSERT_ID）。表达式与守卫模板在运行时
    // UpsertSqlTemplate.Build 单点，列名在生成物中只出现一次（体积不随守卫组合增殖，
    // 与 2026-12-04 方案 F23 的 4 变体 ×4 体积路线不同）。

    /// <summary>PG/SQLite 的 UPSERT + RETURNING 切段描述。MySQL 返回 default（空 Head）。</summary>
    internal static (string Head, string[] AssignmentColumns, string Tail, bool LastAssignmentIsLastInsertId)
        BuildUpsertReturningParts(TableModel model, SqlGenerationDialect dialect)
    {
        // MySQL 无 RETURNING：空结构
        if (dialect == SqlGenerationDialect.MySql)
            return (string.Empty, [], string.Empty, false);

        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);

        ColumnModel[] upsertColumns = model.Columns.AsSpan().ToArray()
            .Where(static column => column.IsUpsertable).ToArray();
        ColumnModel[] pkCols = upsertColumns.Where(static c => c.IsPrimaryKey).ToArray();
        if (pkCols.Length == 0)
            return (string.Empty, [], string.Empty, false);

        string pkColumnName = pkCols[0].ColumnName;
        string[] assignmentColumns = upsertColumns
            .Where(column => !string.Equals(column.ColumnName, pkColumnName, StringComparison.Ordinal)
                && !column.IsTenantColumn)
            .Select(column => Quote(column.ColumnName))
            .ToArray();

        string conflictAction = assignmentColumns.Length == 0
            ? "DO NOTHING"
            : "DO UPDATE SET ";

        string columnList = string.Join(", ", upsertColumns.Select(c => Quote(c.ColumnName)));
        string valueList = string.Join(", ",
            Enumerable.Range(0, upsertColumns.Length).Select(static index => $"@p{index}"));
        string returningList = string.Join(", ", model.Columns.AsSpan().ToArray()
            .Select(column => Quote(column.ColumnName)));

        string head = $"INSERT INTO {Quote(model.TableName)} ({columnList}) " +
            $"VALUES ({valueList}) ON CONFLICT ({Quote(pkColumnName)}) {conflictAction}";
        return (head, assignmentColumns, $" RETURNING {returningList}", false);
    }

    /// <summary>MySQL 的 UPSERT 切段描述。PG/SQLite 返回 default（空 Head）。</summary>
    internal static (string Head, string[] AssignmentColumns, string Tail, bool LastAssignmentIsLastInsertId)
        BuildUpsertMySqlParts(TableModel model, SqlGenerationDialect dialect)
    {
        string Quote(string value) => SqlGeneration.QuoteIdentifier(value, dialect);

        ColumnModel[] upsertColumns = model.Columns.AsSpan().ToArray()
            .Where(static column => column.IsUpsertable).ToArray();
        ColumnModel[] pkCols = upsertColumns.Where(static c => c.IsPrimaryKey).ToArray();
        if (pkCols.Length == 0)
            return (string.Empty, [], string.Empty, false);

        string pkColumnName = pkCols[0].ColumnName;
        string[] updateColumns = upsertColumns
            .Where(column => !string.Equals(column.ColumnName, pkColumnName, StringComparison.Ordinal)
                && !column.IsTenantColumn)
            .Select(column => Quote(column.ColumnName))
            .ToArray();

        string columnList = string.Join(", ", upsertColumns.Select(c => Quote(c.ColumnName)));
        string valueList = string.Join(", ",
            Enumerable.Range(0, upsertColumns.Length).Select(static index => $"@p{index}"));

        // ON DUPLICATE KEY UPDATE 赋值项，对齐旧运行时语义（DataSession.BuildMySqlUpsertSetClause）：
        // ITM-608 修复——原 `col == Quote(pk)` 比较在 updateColumns（已排除 PK 再 Quote）上恒 false，
        // LAST_INSERT_ID 赋值与 "; SELECT LAST_INSERT_ID()" 后缀全部丢失 → 自增主键 upsert 后不回填。
        // ① 非 PK 列按 VALUES(col) 回写；② 自增 PK 追加末项（更新已有行时 LAST_INSERT_ID(expr)
        // 返回该行 PK）；③ 空更新列只留 PK 一项保持 no-op upsert 语义（MySQL 无 DO NOTHING，
        // 等价形态 = pk = VALUES(pk) / pk = LAST_INSERT_ID(pk)）。末项位由 LastAssignmentIsLastInsertId
        // 表达，运行时模板据此选 LAST_INSERT_ID 还是 VALUES。
        bool isAutoIncrement = pkCols[0].IsAutoIncrement;
        string quotedPk = Quote(pkCols[0].ColumnName);
        bool appendPk = isAutoIncrement || updateColumns.Length == 0;
        string[] assignmentColumns = appendPk
            ? [.. updateColumns, quotedPk]
            : updateColumns;

        string head = $"INSERT INTO {Quote(model.TableName)} ({columnList}) VALUES ({valueList})" +
            " ON DUPLICATE KEY UPDATE ";
        // B04（2026-12-12 缺陷：每行多一个结果集）：后缀 "; SELECT LAST_INSERT_ID()" 已移除——
        // 非默认键 UPSERT 的实体键由入参确定，2026-10-22 终审 P0-2 起消费端不再回填
        //（租户护栏 IF 假分支下 LAST_INSERT_ID 是会话上一自增值，不能作为实体键）。
        // 后缀仅为历史兼容保留过一次结果集，现改由运行时 ExecuteNonQuery 执行（无结果集）。
        return (head, assignmentColumns, string.Empty, isAutoIncrement);
    }

    private static void GenerateBindInsertBody(TableModel model, StringBuilder sb)
        => GenerateBindBody(model, sb, static column => column.IsInsertable, withOffset: true);

    private static void GenerateBindUpsertBody(TableModel model, StringBuilder sb)
        => GenerateBindBody(model, sb, static column => column.IsUpsertable, withOffset: false);

    /// <summary>共享 Bind 循环。v4.1：withOffset=true 时参数名用 @p{paramOffset+pi}（批量直绑），false 时用 @p{pi}（单行）。
    /// ITM-764(r21)：不再向参数写 SourceColumn——掩码载体已迁移至注册表
    /// SensitiveColumnMasks + QueryContext.SensitiveParameterMasks（Set 路径经 QueryBuilder 记录），
    /// 不挪用 ADO.NET DataAdapter 的列映射标准属性。</summary>
    private static void GenerateBindBody(TableModel model, StringBuilder sb, Func<ColumnModel, bool> predicate, bool withOffset)
    {
        int pi = 0;
        foreach (var col in model.Columns.AsSpan())
        {
            if (!predicate(col)) continue;
            string valueExpr = GetParameterValueExpression(col);
            // withOffset=true 时生成 $\"@p{paramOffset + N}\"（插值表达式），false 时生成 \"@pN\"（字面量）
            // PG-3：DbTypeHint 与 Value 同行，先 DbType 后 Value（Npgsql 的 Value setter 不清除显式映射）
            string paramName = withOffset ? $"global::PalORM.ParameterNameCache.GetName(paramOffset + {pi})" : $"\"@p{pi}\"";
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = {paramName}; {DbTypeHint(col)}p.Value = {valueExpr}; cmd.Parameters.Add(p); }}");
            pi++;
        }
    }


    /// <summary>v4.6：仅设置预分配参数的 Value（无 CreateParameter/Add/ParameterName），用于跨批参数复用。
    /// <para><b>B21（2026-10-01）</b>：INSERT 池的 DbType 分解至
    /// <see cref="GenerateInitInsertParametersBody"/> 一次性初始化（池跨批复用时逐行重写值是
    /// 纯冗余，值为恒定）；本方法对 INSERT 退化为只写 Value。旧生成器程序集无 Init 委托时
    /// 其 BindInsertValues 仍为"每行写 DbType+Value"的旧形态（消费方按
    /// CrudBindings.InitInsertParameters 非空判定分支）。</para>
    /// <para><b>N4（2026-10-04 全量复读）</b>：UPSERT 池同款分解至 InitUpsertParameters——
    /// 原 emitSelectiveDbType:true 形态（ITM-823）对可空/byte[] 列每行重写恒定 DbType，
    /// 选择性判据（<see cref="NeedsPoolDbTypeHint"/>）移入 Init 侧保持不变；非空标量列
    /// 继续保持驱动推断（PG-4 既定决策）。旧生成器程序集的 BindUpsertValues 保持旧形态。</para></summary>
    private static void GenerateBindValuesBody(TableModel model, StringBuilder sb)
        => GenerateBindValuesBody(model, sb, static column => column.IsInsertable);

    /// <summary>共享 Value 直写循环——列序 = <paramref name="predicate"/> 过滤后的声明序，
    /// 与同谓词的 GenerateBindBody（建参数版）逐列一致（PL-3.2：Upsert 版消费 IsUpsertable）。</summary>
    private static void GenerateBindValuesBody(
        TableModel model, StringBuilder sb, Func<ColumnModel, bool> predicate)
    {
        int pi = 0;
        foreach (var col in model.Columns.AsSpan())
        {
            if (!predicate(col)) continue;
            string valueExpr = GetParameterValueExpression(col);
            sb.AppendLine($"        parameters[paramOffset + {pi}].Value = {valueExpr};");
            pi++;
        }
    }

    /// <summary>B21（2026-10-01 全 API 逐项轮）：INSERT 池 DbType 的一次性初始化发射——
    /// 列序 = IsInsertable 声明序（与 BindInsertValues/InsertColumns 同源同序）；内容为原
    /// BindInsertValues 的 DbType 行（PG Binary COPY 逐单元格读类型 + ITM-527 DBNull 修复
    /// 的依据在此一次性建立，池存续期内值恒定）。</summary>
    private static void GenerateInitInsertParametersBody(TableModel model, StringBuilder sb)
    {
        int pi = 0;
        foreach (var col in model.Columns.AsSpan())
        {
            if (!col.IsInsertable) continue;
            if (DbTypeFor(col.ProviderClrTypeName) is { } mapped)
                sb.AppendLine($"        parameters[paramOffset + {pi}].DbType = global::System.Data.DbType.{mapped};");
            pi++;
        }
    }

    /// <summary>N4（2026-10-04 全量复读）：UPSERT 池 DbType 的一次性初始化发射——列序 =
    /// predicate 过滤后的声明序（与 BindUpsertValues 同谓词同序）。selective 判据保持
    /// ITM-823 原形态：只对 <see cref="NeedsPoolDbTypeHint"/> 列（可空/byte[]）写提示，
    /// 非空标量列保持驱动推断（PG-4 决策）。</summary>
    private static void GenerateInitParametersBody(
        TableModel model, StringBuilder sb, Func<ColumnModel, bool> predicate, bool selective)
    {
        int pi = 0;
        foreach (var col in model.Columns.AsSpan())
        {
            if (!predicate(col)) continue;
            if (DbTypeFor(col.ProviderClrTypeName) is { } mapped
                && (!selective || NeedsPoolDbTypeHint(col)))
                sb.AppendLine($"        parameters[paramOffset + {pi}].DbType = global::System.Data.DbType.{mapped};");
            pi++;
        }
    }

    /// <summary>ITM-823（v6.1）：选择性池提示的判据——可空列（DBNull 需要类型提示防 Unknown）
    /// 或 byte[] 列（Binary 确定性契约，S3）。调用方已保证 DbTypeFor 非空（string/int/long/
    /// byte[] 等映射内类型）。</summary>
    private static bool NeedsPoolDbTypeHint(ColumnModel col)
        => col.IsNullable || col.IsNullabilityUnknown || IsBinaryColumn(col);

    // v4.1：MySQL INSERT + SELECT LAST_INSERT_ID() 预构建，消除运行时 string 拼接。
    // F07（2026-12-25）：仅对自增主键实体（info.SetId is not null）可达——非自增主键实体由
    // InsertCoreAsync 路由到纯 INSERT，不会消费本 SQL。
    internal static string BuildInsertWithLastInsertIdSql(
        TableModel model, SqlGenerationDialect dialect)
        => BuildInsertSql(model, dialect) + "; SELECT LAST_INSERT_ID()";

    /// <summary>UPDATE 参数列序的<b>单一真源</b>（审计 GEN-012）：SET 列 → 主键 → 并发令牌。
    /// <para><see cref="GenerateBindUpdateBody"/> 与 <see cref="GenerateBindUpdateValuesBody"/> 的
    /// 发射循环必须消费同一序列——参数序与 <c>BatchUpdateSqlBuilder</c> 的占位符一旦错位，
    /// 后果是<b>错误数据写入而非编译失败</b>。原先两处手写同序计算靠"逐字一致"注释契约维系
    /// （CommandFactoryEmitter 内即可分叉），收敛后只此一处可改。</para></summary>
    private static (ColumnModel[] SetCols, ColumnModel[] PkCols, ColumnModel? ConcurrencyToken)
        GetUpdateColumnOrder(TableModel model)
    {
        var cols = model.Columns.AsSpan().ToArray();
        return (
            cols.Where(IsUpdatableColumn).ToArray(),
            cols.Where(static c => c.IsPrimaryKey).ToArray(),
            cols.FirstOrDefault(static c => c.IsConcurrencyToken));
    }

    private static void GenerateBindUpdateBody(TableModel model, StringBuilder sb)
    {
        var (setCols, pkCols, cc) = GetUpdateColumnOrder(model);

        // SET 列→主键两段发射体同构（仅集合不同），Concat 保序合并；并发令牌恒末位
        int pi = 0;
        foreach (var col in setCols.Concat(pkCols))
        {
            string valueExpr = GetParameterValueExpression(col);
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = \"@p{pi++}\"; {DbTypeHint(col)}p.Value = {valueExpr}; cmd.Parameters.Add(p); }}");
        }
        if (cc is not null)
        {
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = \"@p{pi}\"; {DbTypeHint(cc)}p.Value = entity.{cc.EscapedPropertyName}; cmd.Parameters.Add(p); }}");
        }
    }

    /// <summary>列子集更新的单列绑定体：columnIndex 按 IsUpdatableColumn 声明序 switch；
    /// 值表达式与 BindUpdate 同一 GetParameterValueExpression 真源（转换器/OwnedJson/枚举）。</summary>
    private static void GenerateBindUpdateColumnBody(TableModel model, StringBuilder sb)
    {
        var (setCols, _, _) = GetUpdateColumnOrder(model);
        sb.AppendLine($"        var entity = ({model.EntityTypeName})entityObject;");
        sb.AppendLine("        switch (columnIndex)");
        sb.AppendLine("        {");
        int pi = 0;
        foreach (var col in setCols)
        {
            string valueExpr = GetParameterValueExpression(col);
            sb.AppendLine($"            case {pi++}: {DbTypeHint(col, "parameter")}parameter.Value = {valueExpr}; break;");
        }
        sb.AppendLine("            default: throw new global::System.ArgumentOutOfRangeException(nameof(columnIndex));");
        sb.AppendLine("        }");
    }

    /// <summary>列子集更新的 WHERE 绑定体：主键列（声明序）+ 并发令牌恒末位；参数名从
    /// parameterOffset 起连续编号（与选中 SET 列数衔接）。</summary>
    private static void GenerateBindUpdateWhereBody(TableModel model, StringBuilder sb)
    {
        var (_, pkCols, cc) = GetUpdateColumnOrder(model);
        sb.AppendLine($"        var entity = ({model.EntityTypeName})entityObject;");
        int pi = 0;
        foreach (var col in pkCols)
        {
            string valueExpr = GetParameterValueExpression(col);
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = global::PalORM.ParameterNameCache.GetName(parameterOffset + {pi}); {DbTypeHint(col)}p.Value = {valueExpr}; cmd.Parameters.Add(p); }}");
            pi++;
        }
        if (cc is not null)
        {
            sb.AppendLine($"        {{ var p = cmd.CreateParameter(); p.ParameterName = global::PalORM.ParameterNameCache.GetName(parameterOffset + {pi}); {DbTypeHint(cc)}p.Value = entity.{cc.EscapedPropertyName}; cmd.Parameters.Add(p); }}");
        }
    }

    /// <summary>BindUpdateValues 的发射体——列序与 <see cref="GenerateBindUpdateBody"/> 由
    /// <see cref="GetUpdateColumnOrder"/> 单一真源保证一致（GEN-012：原"逐字一致"注释契约
    /// 已被结构化收敛替代）。差异仅在「写 Value」与「建参数+Add」：目标池由调用方预分配。
    /// <para><b>N4（2026-10-04 全量复读）</b>：不再逐行写 DbType——可空/byte[] 列的提示
    /// 分解至 <see cref="GenerateInitUpdateParametersBody"/> 建池后一次性建立（B21 对 UPDATE
    /// 池的对称化）。非空标量列保持 PG-4 驱动推断决策（探针：DbType+Value 31ns vs Value
    /// 13ns）；byte[]→Binary 的确定性映射（v5.3 PG BYTEA）在 Init 侧保留。</para></summary>
    private static void GenerateBindUpdateValuesBody(TableModel model, StringBuilder sb)
    {
        var (setCols, pkCols, cc) = GetUpdateColumnOrder(model);

        int pi = 0;
        foreach (var col in setCols.Concat(pkCols))
        {
            string valueExpr = GetParameterValueExpression(col);
            sb.AppendLine($"        parameters[paramOffset + {pi}].Value = {valueExpr};");
            pi++;
        }
        if (cc is not null)
        {
            sb.AppendLine($"        parameters[paramOffset + {pi}].Value = entity.{cc.EscapedPropertyName};");
        }
    }

    /// <summary>N4：UPDATE 池 DbType 一次性初始化的发射体——列序与
    /// <see cref="GenerateBindUpdateValuesBody"/> 共 <see cref="GetUpdateColumnOrder"/> 单一真源
    ///（SET 列 → 主键；并发令牌恒末位且从不带 DbType）。只对 <see cref="NeedsPoolDbTypeHint"/>
    /// 列（可空/byte[]）写提示，非空标量列保持驱动推断。</summary>
    private static void GenerateInitUpdateParametersBody(TableModel model, StringBuilder sb)
    {
        var (setCols, pkCols, _) = GetUpdateColumnOrder(model);

        int pi = 0;
        foreach (var col in setCols.Concat(pkCols))
        {
            if (NeedsPoolDbTypeHint(col) && DbTypeFor(col.ProviderClrTypeName) is { } updateMapped)
                sb.AppendLine($"        parameters[paramOffset + {pi}].DbType = global::System.Data.DbType.{updateMapped};");
            pi++;
        }
    }

    /// <summary>byte[] provider 列的参数绑定显式化：DbType.Binary 在生成物中可见——
    /// PG COPY 经 NpgsqlParameter.DbType → NpgsqlDbType.Bytea（不再依赖驱动从 Value 的
    /// 运行时推断），MySQL/SQLite 同步获得确定性二进制分派。
    /// <para><b>PG-3（2026-09-26）扩展到全部标量类型</b>：真库探针（Npgsql 10.0.3 × PG 18.4）
    /// 实测 <c>NpgsqlParameter.NpgsqlDbType</c> getter 对未显式设类型的参数每读一次即重新
    /// 推断（~330ns/次 vs 预置 5ns），且 DBNull 值落 <c>Unknown</c>——COPY 写入每行每列读
    /// 一次该属性，可空列每行走驱动 Unknown 慢路径（实测 52µs/列，显式类型形态 6.6ms/5000 列），
    /// 同时是 ITM-527（整列全 null 无值可推断）的根因。显式 DbType 后 getter 退化为 DbType
    /// 映射的字段读，null 列与全 null 列均获得确定类型。未列出的类型（char/TimeSpan/enum/
    /// 对象型 OwnedJson 等）保持原推断路径，行为不变。</para></summary>
    private static string DbTypeHint(ColumnModel col, string variableName = "p")
    {
        var hint = DbTypeFor(col.ProviderClrTypeName);
        return hint is null ? "" : $"{variableName}.DbType = global::System.Data.DbType.{hint}; ";
    }

    /// <summary>Provider CLR 类型 → DbType 字面量（PG-3）。返回 null = 不显式设置，保持驱动推断。</summary>
    private static string? DbTypeFor(string providerClrTypeName) => providerClrTypeName switch
    {
        "byte[]" or "global::System.Byte[]" => "Binary",
        "bool" or "global::System.Boolean" => "Boolean",
        "byte" or "global::System.Byte" => "Byte",
        "sbyte" or "global::System.SByte" => "SByte",
        "short" or "global::System.Int16" => "Int16",
        "ushort" or "global::System.UInt16" => "UInt16",
        "int" or "global::System.Int32" => "Int32",
        "uint" or "global::System.UInt32" => "UInt32",
        "long" or "global::System.Int64" => "Int64",
        "ulong" or "global::System.UInt64" => "UInt64",
        "float" or "global::System.Single" => "Single",
        "double" or "global::System.Double" => "Double",
        "decimal" or "global::System.Decimal" => "Decimal",
        "string" or "global::System.String" => "String",
        "global::System.Guid" => "Guid",
        "global::System.DateTime" => "DateTime",
        "global::System.DateTimeOffset" => "DateTimeOffset",
        "global::System.DateOnly" => "Date",
        "global::System.TimeOnly" => "Time",
        _ => null,
    };

    private static bool IsBinaryColumn(ColumnModel col)
        => col.ProviderClrTypeName is "byte[]" or "global::System.Byte[]";

    private static string GetParameterValueExpression(ColumnModel col)
        => WrapAsParameterValue(col, GetParameterValueExpressionCore(col, $"entity.{col.EscapedPropertyName}"));

    /// <summary>列 provider 值的**裸表达式内核**——不含 <c>(object)</c> 装箱与 <c>DBNull</c> 归一，
    /// 这两个收尾由具体消费形态决定：参数池要装箱值（<c>DBNull</c> 表 NULL），类型化数组元素
    /// 要裸值（<c>default</c> 表 NULL，见 <see cref="ArrayElementValueExpression"/>）。
    /// <para><b>为什么抽成内核</b>：枚举 <c>StoreAs</c>、<c>[Converter]</c>、<c>OwnedJson</c> 序列化
    /// 三套语义都在此，若数组路径另写一份，任何转换器变更都要改两处（B120 同构不对称族）。</para></summary>
    private static string GetParameterValueExpressionCore(ColumnModel col, string entityExpr)
    {
        // ITM-553（v6.1）：枚举列写路径——按存储策略转 provider 值（int/long 显式强转或
        // 成员名字符串）。可空枚举（E?）先经 (E) 显式转换再转数值（空值已由外层守卫拦截）。
        if (col.EnumStorage != EnumStorageKind.None)
        {
            return col.EnumStorage switch
            {
                EnumStorageKind.AsInt32 => col.IsNullable
                    ? $"(int)({col.EnumClrTypeName}){entityExpr}" : $"(int){entityExpr}",
                EnumStorageKind.AsInt64 => col.IsNullable
                    ? $"(long)({col.EnumClrTypeName}){entityExpr}" : $"(long){entityExpr}",
                // N2（2026-10-04）：字符串形态经 EnumStr_X 生成式 switch（驻留常量零分配），
                // 替代逐行 ToString()。可空先显式转 E（空值已由外层守卫拦截， Nullable<T>
                // 的 ToString 在空时返 "" 且 (object) 下 CS8600——旧行为是转换前必非空，
                // 此处保持同一前提）。
                _ => col.IsNullable
                    ? $"EnumStr_{col.PropertyName}(({col.EnumClrTypeName}){entityExpr})"
                    : $"EnumStr_{col.PropertyName}({entityExpr})",
            };
        }
        if (IsObjectOwnedJson(col))
            return $"global::System.Text.Json.JsonSerializer.Serialize({entityExpr}, JsonTypeInfo_{col.PropertyName})";

        return col.ConverterTypeName is null
            ? entityExpr
            : $"_conv_{col.PropertyName}.ToProvider({entityExpr})";
    }

    /// <summary>把裸值表达式包装为参数池可写的形态：非空列 <c>(object)值</c>，
    /// 可空列 <c>is null ? DBNull.Value : (object)值</c>。</summary>
    private static string WrapAsParameterValue(ColumnModel col, string coreExpression)
    {
        string property = $"entity.{col.EscapedPropertyName}";
        return col.IsNullable || col.IsNullabilityUnknown
            ? $"{property} is null ? global::System.DBNull.Value : (object){coreExpression}"
            : $"(object){coreExpression}";
    }

    private static bool IsObjectOwnedJson(ColumnModel column)
        => column.IsOwnedJson
            && column.ClrTypeName is not "string" and not "global::System.String";

    /// <summary>O1（2026-10-01）：COPY 定型写入的支持面判定——实体全部可插入列的
    /// provider 类型都能映射到 <c>IBinaryRowSink</c> 的定型方法时为 true。
    /// 支持面 = long/int/short/decimal/double/float/bool/Guid/DateTime/DateTimeOffset/
    /// string/byte[]/byte/char + DateOnly/TimeOnly（P2-2 扩面）；枚举列按存储策略转换后的
    /// provider 类型（int/long/string）判定，OwnedJson 列按序列化后的 string 判定。
    /// 未列出的类型（sbyte/ushort/uint/ulong/TimeSpan 等）不入支持面——对应实体整体回退
    /// 参数池路径（TimeSpan 本身已在 PALORM016 分析器层拒绝，Converter 列按转换后的
    /// provider 类型判定）。</summary>
    internal static bool SupportsCopyRowWrite(TableModel model)
    {
        foreach (var col in model.Columns.AsSpan())
        {
            if (col.IsInsertable && SinkMethodFor(col) is null) return false;
        }
        return true;
    }

    /// <summary>O1：provider 类型 → IBinaryRowSink 定型方法名；不支持返回 null。
    /// 类型真源与 <see cref="DbTypeFor"/> 同矩阵同形态（短名与全限定名双形态匹配，
    /// 可空后缀 "?" 先剥离——值类型可空列走生成代码 null 守卫 + .Value）。</summary>
    private static string? SinkMethodFor(ColumnModel col)
    {
        string t = col.ProviderClrTypeName;
        if (t.EndsWith("?", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1);
        return t switch
        {
            "long" or "global::System.Int64" => "WriteInt64",
            "int" or "global::System.Int32" => "WriteInt32",
            "short" or "global::System.Int16" => "WriteInt16",
            "decimal" or "global::System.Decimal" => "WriteDecimal",
            "double" or "global::System.Double" => "WriteDouble",
            "float" or "global::System.Single" => "WriteSingle",
            "bool" or "global::System.Boolean" => "WriteBoolean",
            "global::System.Guid" => "WriteGuid",
            "global::System.DateTime" => "WriteDateTime",
            "global::System.DateTimeOffset" => "WriteDateTimeOffset",
            "string" or "global::System.String" => "WriteString",
            "byte[]" or "global::System.Byte[]" => "WriteBytes",
            // R4（2026-10-12 扩面）：byte → WriteInt16（PG 无 tinyint，byte 列 DDL 即 SMALLINT，
            // short 直写语义精确；byte→short 隐式 widening 零转换发射）；char → WriteString
            //（char 列 DDL 为文本形态；值表达式在 GenerateCopyWriteRowBody 包 .ToString()）。
            // P2-2（2026-10-12 全量重读扩面）：DateOnly/TimeOnly → 定型直写（Npgsql 6+ 的
            // PG date/time 即 DateOnly/TimeOnly，真库往返探针实证——PgCopyDateOnlyTimeOnlyTests）。
            // TimeSpan 不在 PALORM016 支持面（分析器层拒绝，须经 Converter 转成受支持
            // provider 类型——Converter 列按转换后的 provider 类型走本判定，无需单列）。
            "byte" or "global::System.Byte" => "WriteInt16",
            "char" or "global::System.Char" => "WriteString",
            "global::System.DateOnly" => "WriteDateOnly",
            "global::System.TimeOnly" => "WriteTimeOnly",
            _ => null,
        };
    }

    /// <summary>O1：普通值类型列（无转换器/枚举/OwnedJson 且 provider 类型非 string/byte[]）
    /// 的可空属性表达式类型是 Nullable&lt;T&gt;，非空分支需 .Value 解包；
    /// 枚举（转换表达式已解包）、转换器（输出即 provider 非空类型）、OwnedJson（序列化即
    /// string）与引用类型列不走 .Value。</summary>
    private static bool NeedsValueUnwrap(ColumnModel col)
        => col.ConverterTypeName is null
            && col.EnumStorage == EnumStorageKind.None
            && !IsObjectOwnedJson(col)
            && SinkMethodFor(col) is not ("WriteString" or "WriteBytes");

    /// <summary>O1：COPY 行写入的表达式构造——与 <see cref="GetParameterValueExpression"/>
    /// 同源（枚举/OwnedJson/Converter 三分支同一转换），仅去掉 (object) 装箱外壳与
    /// DBNull 三元守卫（守卫由生成代码的 if/else 显式分流到 WriteNull）。
    /// ITM-906（r24 待办收口）：原为 GetParameterValueExpressionCore 的手写拷贝（r24 片 4
    /// 实证当前两处逐位一致），转换器/枚举存储语义变更需双处同步（B120 单一真源原则的
    /// 分叉隐患）——收敛为带 entity 表达式参数的委派，生成物逐字节不变（快照零 diff 验证）。</summary>
    private static string GetSinkValueExpression(ColumnModel col)
        => GetParameterValueExpressionCore(col, $"entity.{col.EscapedPropertyName}");

    /// <summary>O1：CopyWriteRow 主体——列序 = IsInsertable 过滤后的声明序，与
    /// GenerateBindValuesBody 同谓词（列序错位的后果是错误数据写入而非编译失败，
    /// 与 GEN-012 同级契约，故消费同一谓词单一真源）。</summary>
    private static void GenerateCopyWriteRowBody(TableModel model, StringBuilder sb)
    {
        int ordinal = 0;
        foreach (var col in model.Columns.AsSpan())
        {
            if (!col.IsInsertable) continue;
            string method = SinkMethodFor(col)!;
            string expr = GetSinkValueExpression(col);
            // R4（2026-10-12）：char 经 WriteString 写入——sink 无 char 重载，值表达式包
            // ToString()（nullable char? 的 ToString() 产出 ""，但 null 分支已被 IsNullable
            // 外层 if 分流到 WriteNull，此处只在非 null 侧取值）
            string rawType = col.ProviderClrTypeName;
            if (rawType.EndsWith("?", StringComparison.Ordinal)) rawType = rawType.Substring(0, rawType.Length - 1);
            bool isCharColumn = rawType is "char" or "global::System.Char";
            if (isCharColumn) expr = $"{expr}.ToString()";
            if (col.IsNullable || col.IsNullabilityUnknown)
            {
                string valueArg = NeedsValueUnwrap(col) ? $"{expr}.Value" : expr;
                sb.AppendLine($"        if (entity.{col.EscapedPropertyName} is null) {{ sink.WriteNull({ordinal}); }} else {{ sink.{method}({ordinal}, {valueArg}); }}");
            }
            else
            {
                sb.AppendLine($"        sink.{method}({ordinal}, {expr});");
            }
            ordinal++;
        }
    }
}
