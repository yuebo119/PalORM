using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using DeleteAction = PalORM.SourceGenDeleteAction;

namespace PalORM.SourceGen;

/// <summary>源生成器数据模型——从 [Table] 注解提取的编译时元数据。</summary>
internal sealed record TableModel(
    string Namespace,
    string ClassName,
    string EntityTypeName,
    string GeneratedTypeSuffix,
    string TableName,
    bool IsSoftDelete,
    bool IsTenantAware,
    EquatableArray<ColumnModel> Columns,
    EquatableArray<IndexModel> Indexes,
    EquatableArray<ForeignKeyModel> ForeignKeys,
    string? SoftDeleteColumnName = null,
    string? TenantColumnName = null,
    // A-04（7.9.0）：[Projection] 构造器物化的列读取顺序（值为 Columns 下标）；null = 对象初始化器路径。
    EquatableArray<int>? ConstructorColumnOrder = null)
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "TableModel 一次性收集所有注解元数据（Column/Key/ForeignKey/Index/Converter/Computed）。"
            + "大 foreach 内的多分支是必然——按注解类型拆 BuildColumn/BuildForeignKey/BuildCompositeIndex "
            + "会把单列构建拆到 3 个方法，调用关系复杂。当前结构按属性顺序线性阅读，更清晰。")]
    public static EntityModelResult FromContext(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return EntityModelResult.Skipped("<unknown>",
                "the [Table] target symbol is not a named type");
        if (typeSymbol.TypeKind != TypeKind.Class)
            return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                "the [Table] target is not a class or record (interfaces/enums are not supported; "
                + "structs are rejected earlier by the attribute's AttributeUsage)");
        if (!SourceGenerationValidation.CanGenerateEntity(typeSymbol))
            return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                "entity declaration or primary key shape is not supported (generic/nested/abstract/static type, "
                + "missing public parameterless constructor, non-writable properties, missing/invalid [Key], "
                + "or an invalid value mapping; see PALORM015/016/022)");

        // ITM-512：注解匹配全程校验命名空间为 PalORM（IsPalORMAttribute），
        // 避免混挂 EF Core/System.ComponentModel.DataAnnotations 同名注解时误判。
        var tableAttr = typeSymbol.GetAttributes().FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));
        if (tableAttr is null)
            return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                "no PalORM [Table] attribute found (unexpected: the pipeline filters by it)");

        string tableName = tableAttr.ConstructorArguments.FirstOrDefault().Value as string
            ?? typeSymbol.Name;

        // 租户列在实体模型中只读：INSERT 由实体承载（ITM-599），UPDATE/UPSERT 的 SET 不得写它，
        // 否则租户会话可把行搬到别的租户（2026-10-21 审计修复）。
        // S-03：沿基类链收集——[TenantAware] 标在基类时派生实体同样获得租户语义。
        bool isTenantAware = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            typeSymbol, PalORMAttributeNames.TenantAware);

        List<ColumnModel> columns = [];
        List<IndexModel> indexes = [];
        List<ForeignKeyModel> foreignKeys = [];

        foreach (IPropertySymbol prop in SourceGenerationValidation.EnumerateMappedProperties(typeSymbol))
        {
            // G-01（2026-12-04）：每属性特性集单次物化——此前本循环对同一属性约 14 次
            // GetAttributes()（每次构造新的 ImmutableArray 视图），现取一次向下复用。
            ImmutableArray<AttributeData> propertyAttributes = prop.GetAttributes();

            var columnAttr = propertyAttributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                ?? prop.Name;
            // R3（v6.0）：[Column] 架构参数（Length/Precision/Scale/TypeName）——参与 DDL 类型细化
            //（MigrationEmitter.GetDbType 拦截消费）；StoreAs 由下方 TryResolveEnumStorage 解析
            //（v6.1 起读写双路径已实现，PALORM053 拦截非法组合）。
            int? columnLength = GetNamedInt(columnAttr, "Length");
            int? columnPrecision = GetNamedInt(columnAttr, "Precision");
            int? columnScale = GetNamedInt(columnAttr, "Scale");
            string? columnTypeName = columnAttr?.NamedArguments
                .FirstOrDefault(static na => na.Key == "TypeName").Value.Value as string;
            // G-06（2026-12-04）：[Column(TypeName)] 会原样直通 DDL 类型位——控制字符/空白会
            // 生成非法或不可控的 DDL。分析器 PALORM051 定位报错；分析器被降级时生成器自守卫
            // 跳过，不得把该文本写进 CREATE TABLE。
            if (columnTypeName is not null
                && SourceGenerationValidation.HasUnsafeSqlIdentifier(columnTypeName))
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[Column(TypeName)] on property '{prop.Name}' is empty or contains a control character (PALORM051)");
            // ITM-553（v6.1 已实现，D4 2026-12-03 订正过时注释）：[Column(StoreAs=...)] 的枚举存储策略
            // 在下方 TryResolveEnumStorage 解析——provider 类型覆写为 int/long/string，读写双路径
            //（RowFactoryEmitter/CommandFactoryEmitter 的 EnumStorage 分支）与 DDL 列类型均按 StoreAs
            // 映射；非枚举属性带 StoreAs 或与 [Converter] 并存由 PALORM053 在编译期拦截。

            // [Unique] → 单列唯一索引（ADR-B：属性级 Unique 升为唯一索引）
            if (propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Unique)))
            {
                indexes.Add(new IndexModel(
                    $"ux_{tableName}_{columnName}",
                    new EquatableArray<string>(new[] { columnName }),
                    Unique: true));
            }

            bool isKey = propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
            // [Key(AutoIncrement = false)] 关闭数值主键的自增推断（雪花 ID 等应用侧赋值主键）
            bool autoIncrementEnabled = propertyAttributes
                .FirstOrDefault(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key))?
                .NamedArguments.FirstOrDefault(na => na.Key == "AutoIncrement").Value.Value is not false;
            bool isAutoIncrement = isKey && autoIncrementEnabled
                && prop.Type.SpecialType is SpecialType.System_Int64 or SpecialType.System_Int32;
            // P1-2（2026-11-26）：[Key(PreventIdReuse = true)] 让 SQLite 自增主键生成 AUTOINCREMENT
            // （禁止 ROWID 复用）。默认 false：官方文档称该关键字有额外 CPU/内存/磁盘开销，
            // 本仓实测 20 万行顺序插入慢 43%。仅对 isAutoIncrement 为真的列有意义。
            bool preventIdReuse = isAutoIncrement && propertyAttributes
                .FirstOrDefault(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key))?
                .NamedArguments.FirstOrDefault(na => na.Key == "PreventIdReuse").Value.Value is true;
            bool ignoreOnInsert = propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.IgnoreOnInsert));
            bool isConcurrencyToken = propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ConcurrencyCheck));
            bool isTimestamp = propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp));
            bool isRequired = propertyAttributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Required));
            // ITM-713(r20)：[SensitiveData] 的掩码随生成物携带，标注在参数的 SourceColumn 上供
            // 审计拦截器脱敏——无需运行时解析 SQL 文本反查列（与 ITM-642 同一取向）。
            // ITM-751(r21)：空/空白 Mask 归一为默认值——若放行 `Mask = ""`，生成物写出
            // `p.SourceColumn = "";`，而读侧用 IsNullOrEmpty 判"无掩码"→ 回落输出真实值，
            // 把脱敏静默关成明文（安全洞）。此处收敛：空白即视为未指定，取默认掩码。
            var sensitiveAttr = propertyAttributes
                .FirstOrDefault(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.SensitiveData));
            string? sensitiveMask = null;
            if (sensitiveAttr is not null)
            {
                string? declaredMask = sensitiveAttr
                    .NamedArguments.FirstOrDefault(static na => na.Key == "Mask").Value.Value as string;
                sensitiveMask = string.IsNullOrWhiteSpace(declaredMask) ? "***MASKED***" : declaredMask;
            }
            // ITM-554：改用本文件 helper（ITM-512 引入），与其余注解判定一致，避免裸串命名空间比对
            string? computedExpression = propertyAttributes
                .FirstOrDefault(static attribute =>
                    SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Computed))?
                .ConstructorArguments.FirstOrDefault().Value as string;
            // ITM-584：[Computed] 表达式是编译期常量（Raw 同级信任），但 NUL/未配对括号会生成
            // 非法 DDL 延迟到 MigrateAsync 才炸——快检拒绝，实体整体跳过。
            // ITM-640 收口：原注释声称"PALORM015 兜底提示"系误指（015 不覆盖此形态，编译期
            // 零反馈直到运行期 not registered）——现由 PALORM044 定位报错，此处防御性跳过。
            if (computedExpression is not null
                && (string.IsNullOrWhiteSpace(computedExpression)
                    || computedExpression.Contains('\0')
                    || !SourceGenerationValidation.IsBalancedParentheses(computedExpression)))
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[Computed] expression on property '{prop.Name}' is empty, contains a NUL character, or has unbalanced parentheses (PALORM044)");
            // G-07（2026-12-04）：[Computed]（GENERATED ALWAYS AS）与自增 [Key]
            //（AUTO_INCREMENT/IDENTITY/AUTOINCREMENT）互斥——两者同时出现在同一列时三方言
            // 均拒绝该 DDL。分析器 PALORM057 定位报错；分析器被降级时生成器自守卫跳过。
            if (computedExpression is not null && isAutoIncrement)
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[Computed] on property '{prop.Name}' conflicts with an auto-increment [Key] (PALORM057)");
            // R2（v6.0）：[DefaultValue] 表达式——原样直通三方言 DDL 的 DEFAULT 子句（与 [Computed]
            // ITM-541 同契约：不经转义、不做方言翻译，合法性由调用方负责）。NUL/未配对括号快检
            // 与 [Computed]（ITM-584）同型：PALORM048 在编译期定位报错，此处防御性跳过。
            string? defaultValueExpression = propertyAttributes
                .FirstOrDefault(static attribute =>
                    SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.DefaultValue))?
                .ConstructorArguments.FirstOrDefault().Value as string;
            if (defaultValueExpression is not null
                && (string.IsNullOrWhiteSpace(defaultValueExpression)
                    || defaultValueExpression.Contains('\0')
                    || !SourceGenerationValidation.IsBalancedParentheses(defaultValueExpression)))
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[DefaultValue] expression on property '{prop.Name}' is empty, contains a NUL character, or has unbalanced parentheses (PALORM048)");
            // R2：[DefaultValue] 互斥三态（PALORM047 定位报错，此处防御性跳过）：
            // ×[Computed]——GENERATED 列不得带 DEFAULT（与 ITM-626 Timestamp×Computed 同理）；
            // ×[Timestamp]——该注解内建 DEFAULT CURRENT_TIMESTAMP，双 DEFAULT 生成非法 DDL；
            // ×自增 [Key]——AUTO_INCREMENT / IDENTITY / AUTOINCREMENT 列禁 DEFAULT
            //   （[Key(AutoIncrement = false)] 或 Guid 主键不受限，应用侧默认值主键是合法用法）。
            if (defaultValueExpression is not null
                && (computedExpression is not null || isTimestamp || isAutoIncrement))
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[DefaultValue] on property '{prop.Name}' conflicts with [Computed]/[Timestamp]/auto-increment [Key] (PALORM047)");
            var ownedJsonAttr = propertyAttributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.OwnedJson));
            bool isOwnedJson = ownedJsonAttr is not null;
            string? ownedJsonContextTypeName = ownedJsonAttr?.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol contextType
                ? contextType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null;

            AttributeData? converterAttr = SourceGenerationValidation.GetConverterAttribute(propertyAttributes);
            INamedTypeSymbol? converterType = null;
            ITypeSymbol providerType =
                SourceGenerationValidation.UnwrapNullable(prop.Type);
            if (converterAttr is not null
                && SourceGenerationValidation.TryGetConverterTypes(
                    prop, converterAttr, out converterType, out ITypeSymbol? mappedProviderType)
                && mappedProviderType is not null)
            {
                providerType = mappedProviderType;
            }
            // ITM-621：转换器解析失败（非法构造/基类链属性绕过 CanGenerateEntity 的校验循环）
            // 按原属性类型映射兜底——此前 bool 返回值被丢弃 + `!` 抑制，失败路径
            // providerType 为 null 在 ToDisplayString 处 NRE 崩掉生成器。
            // ITM-553（v6.1）：枚举存储策略——无 converter 的枚举属性按 StoreAs（缺省=字符串）
            // 覆写 provider 类型；非枚举/×[Converter] 形态由 PALORM053 定位报错，此处防御性
            // 不覆写（保持原类型映射，Error 级诊断已阻断编译）。
            string? enumClrTypeName = null;
            string? enumParseSwitchBody = null;
            string? enumWriteSwitchBody = null;
            EnumStorageKind enumStorage = EnumStorageKind.None;
            if (converterType is null
                && TryResolveEnumStorage(prop, columnAttr, ctx.SemanticModel.Compilation,
                    out ITypeSymbol? enumProviderOverride, out enumClrTypeName,
                    out enumStorage, out enumParseSwitchBody, out enumWriteSwitchBody))
            {
                providerType = enumProviderOverride!;
            }

            // ITM-626：[Timestamp]（DEFAULT CURRENT_TIMESTAMP）与 [Computed]（GENERATED ALWAYS AS）
            // 同标一属性会生成 "GENERATED ... STORED ... DEFAULT"——MySQL/PG 均拒绝（GENERATED 列
            // 不得带 DEFAULT）。ITM-640 收口：此前在此 throw InvalidOperationException（用户收到
            // CS8785 生成器崩溃堆栈）；现按 PALORM022 分工——生成器静默跳过，
            // PALORM042 在编译期定位报错（Error 级阻断后续流程）。
            if (isTimestamp && computedExpression is not null)
                return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    $"[Timestamp] and [Computed] conflict on property '{prop.Name}' (PALORM042)");

            var fkAttr = propertyAttributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ForeignKey));  // ITM-512
            if (fkAttr is not null && fkAttr.ConstructorArguments.Length >= 2)
            {
                // ITM-602: ForeignKeyModel.OnDelete 此前恒写 0（NoAction），用户 [ForeignKey(OnDelete=...)]
                // 设置完全丢弃——PALORM004 曾称“FK 不生成 DDL”（ADR-B 补充实施后 FK 已随
                // CREATE TABLE 内联生成），字段语义必须与用户声明一致，当前 DDL 才能正确落地。
                // 从命名参数提取 OnDelete 整数值，默认 NoAction。
                int onDelete = 0;  // DeleteAction.NoAction
                var onDeleteArg = fkAttr.NamedArguments.FirstOrDefault(static na => na.Key == "OnDelete");
                if (onDeleteArg.Value.Value is int value)
                    onDelete = value;
                foreignKeys.Add(new ForeignKeyModel(
                    prop.Name,
                    fkAttr.ConstructorArguments[0].Value as string ?? "",
                    fkAttr.ConstructorArguments[1].Value as string ?? "",
                    onDelete));
            }

            columns.Add(new ColumnModel(
                prop.Name, columnName,
                prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                providerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                MapToDbType(providerType), isKey, isAutoIncrement,
                prop.NullableAnnotation == NullableAnnotation.Annotated, isRequired,
                ignoreOnInsert, isConcurrencyToken, isTimestamp, computedExpression, isOwnedJson,
                ownedJsonContextTypeName,
                converterType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                sensitiveMask,
                // GEN-007（2026-09-23）：引用类型且 NRT 未启用（NullableAnnotation.None）——
                // 可空性无从判断。注意与 NotAnnotated 区分：后者是"NRT 开启且显式声明非空"，
                // 属契约而非缺陷，读路径保持直读（零额外 reader 访问）。
                prop.Type.IsReferenceType && prop.NullableAnnotation == NullableAnnotation.None,
                defaultValueExpression,
                columnLength, columnPrecision, columnScale, columnTypeName,
                enumStorage, enumClrTypeName, enumParseSwitchBody, enumWriteSwitchBody,
                IsTenantColumn: isTenantAware
                    // G08（2026-12-09，P1-22）：租户列识别改大小写不敏感——原 Ordinal 精确匹配
                    // 使 [Column("Tenant_Id")] 等大小写变体不进租户列语义（UPDATE SET 包含租户列，
                    // 可跨租户改写归属）。SQLite 标识符大小写不敏感、PG 未引号标识符折叠小写。
                    && string.Equals(columnName, "tenant_id", StringComparison.OrdinalIgnoreCase),
                ConverterConcreteCall: HasPublicConcreteConverterMethods(converterType, prop.Type, providerType),
                PreventIdReuse: preventIdReuse));
        }

        // S-03：沿基类链收集——[SoftDelete] 标在基类时派生实体同样获得软删语义（ITM-512 同源）。
        bool isSoftDelete = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            typeSymbol, PalORMAttributeNames.SoftDelete);

        // [Index("name", "col1", "col2", Unique = ...)] → 复合索引（ADR-B）
        // 无名/空列声明跳过生成——PALORM020 已在编译期报错，此处跳过防级联生成错误
        foreach (var indexAttr in typeSymbol.GetAttributes().Where(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Index)))  // ITM-512
        {
            if (indexAttr.ConstructorArguments.Length < 2) continue;
            if (indexAttr.ConstructorArguments[0].Value is not string indexName) continue;
            string[] indexColumns = indexAttr.ConstructorArguments[1].Values
                .Select(static v => v.Value as string)
                .Where(static v => v is not null)
                .Cast<string>()
                .ToArray();
            if (indexColumns.Length == 0) continue;
            bool unique = indexAttr.NamedArguments
                .FirstOrDefault(static na => na.Key == "Unique").Value.Value is true;
            indexes.Add(new IndexModel(indexName, new EquatableArray<string>(indexColumns), unique));
        }

        string entityTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        // G-05（2026-12-04）：生成器自守卫——PALORM020/021/052 在分析器被 .editorconfig/ruleset
        // 降级或未加载时不得产出非法 DDL（重复列/重复索引/引用不存在列会在 MigrateAsync 期炸）。
        // 判定口径与分析器一致：列名/索引名大小写不敏感；索引列存在性取宽匹配
        //（OrdinalIgnoreCase）——PG 大小写敏感形态仍由 PALORM020 定位，避免误跳过
        // SQLite/MySQL 合法实体。
        var seenColumnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnModel column in columns)
        {
            if (!seenColumnNames.Add(column.ColumnName))
                return EntityModelResult.Skipped(entityTypeName,
                    $"multiple properties map to column '{column.ColumnName}'; INSERT/UPDATE would reference it twice (PALORM021)");
        }
        var seenIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (IndexModel index in indexes)
        {
            if (SourceGenerationValidation.ExceedsMaxIndexNameLength(index.Name))
                return EntityModelResult.Skipped(entityTypeName,
                    $"index name '{index.Name}' exceeds the strictest supported limit of "
                    + $"{SourceGenerationValidation.MaxIndexNameLength} UTF-8 bytes (PALORM052)");
            if (!seenIndexNames.Add(index.Name))
                return EntityModelResult.Skipped(entityTypeName,
                    $"index name '{index.Name}' is declared more than once on this entity (PALORM020)");
            foreach (string indexColumn in index.Columns.AsSpan())
            {
                if (!seenColumnNames.Contains(indexColumn))
                    return EntityModelResult.Skipped(entityTypeName,
                        $"index '{index.Name}' references column '{indexColumn}' which does not exist on the entity (PALORM020)");
            }
        }

        // ITM-618/ITM-640 收口：进入 SQL 的标识符在发射前统一快检（控制字符/空串）——
        // 此前深藏在 SqlGeneration.QuoteIdentifier 的 throw 会让用户收到 CS8785 生成器崩溃；
        // 现按 PALORM022 分工：生成器静默跳过，PALORM043 在编译期定位报错。
        // 扫描面与 MigrationEmitter/CommandFactoryEmitter 的 Quote 消费面一一对应：
        // 表名 / 列名 / 索引名与索引列 / FK 引用表列。属性名兜底形态不可能命中
        // （C# 标识符无控制字符），扫描仅对显式注解字符串有实际约束力。
        if (SourceGenerationValidation.HasUnsafeSqlIdentifier(tableName)
            || columns.Any(static c => SourceGenerationValidation.HasUnsafeSqlIdentifier(c.ColumnName))
            || indexes.Any(i => SourceGenerationValidation.HasUnsafeSqlIdentifier(i.Name)
                || i.Columns.ToArray().Any(SourceGenerationValidation.HasUnsafeSqlIdentifier))
            || foreignKeys.Any(fk => SourceGenerationValidation.HasUnsafeSqlIdentifier(fk.ReferencedTable)
                || SourceGenerationValidation.HasUnsafeSqlIdentifier(fk.ReferencedColumn)))
        {
            return EntityModelResult.Skipped(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                "a SQL identifier (table/column/index/FK name) contains a control character or is empty (PALORM043)");
        }

        // F14（2026-12-04，P1-10）实施结论：生成器层不做零列跳过。
        // 原方案要求"无插入列/无更新列由生成器拒绝"，但产品设计有意支持这两类实体——
        // key-only 实体（只读键）的 UPSERT 走幂等冲突分支（SaveCoreAsync 注释），
        // 生成列-only 实体仍可用于查询/批量读。跳过生成会让这些合法实体在运行期
        // "not registered"。零列的 INSERT/UPDATE 入口由运行期守卫拒绝（
        // InsertCoreAsync/UpdateCoreAsync 的 "no insertable/updatable columns"，
        // 分析器 PALORM028/029 负责编译期定位）。

        return EntityModelResult.Generated(new TableModel(
            typeSymbol.ContainingNamespace.ToDisplayString(),
            typeSymbol.Name,
            entityTypeName,
            PalORMGenerator.CreateGeneratedTypeSuffix(entityTypeName),
            tableName, isSoftDelete, isTenantAware,
            new EquatableArray<ColumnModel>(columns.ToArray()),
            new EquatableArray<IndexModel>(indexes.ToArray()),
            new EquatableArray<ForeignKeyModel>(foreignKeys.ToArray()),
            // G04（2026-12-14）：软删/租户列名进入模型——运行时据此构造过滤与软删 SQL，
            // 不再硬编码 "deleted_at"/"tenant_id"（列名契约仍由 PALORM014/018 保证存在）。
            SoftDeleteColumnName: isSoftDelete
                ? columns.FirstOrDefault(static c =>
                    string.Equals(c.ColumnName, "deleted_at", StringComparison.OrdinalIgnoreCase))?.ColumnName
                  ?? "deleted_at"
                : null,
            TenantColumnName: isTenantAware
                ? columns.FirstOrDefault(static c => c.IsTenantColumn)?.ColumnName ?? "tenant_id"
                : null));
    }

    /// <summary>H26（2026-12-03）：通过 FindImplementationForInterfaceMember 精确检查转换器是否以
    /// 公共非显式方法实现对应 IValueConverter&lt;TModel, TProvider&gt; 的 ToProvider/FromProvider。</summary>
    internal static bool HasPublicConcreteConverterMethods(
        INamedTypeSymbol? converterType, ITypeSymbol propertyType, ITypeSymbol providerType)
    {
        if (converterType is null)
            return false;
        ITypeSymbol unwrappedModel = SourceGenerationValidation.UnwrapNullable(propertyType);
        foreach (INamedTypeSymbol iface in converterType.AllInterfaces)
        {
            if (iface.Name != "IValueConverter" || iface.TypeArguments.Length != 2)
                continue;
            if (!SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], unwrappedModel)
                || !SymbolEqualityComparer.Default.Equals(iface.TypeArguments[1], providerType))
                continue;
            IMethodSymbol? toIface = iface.GetMembers("ToProvider").OfType<IMethodSymbol>().FirstOrDefault();
            IMethodSymbol? fromIface = iface.GetMembers("FromProvider").OfType<IMethodSymbol>().FirstOrDefault();
            if (toIface is null || fromIface is null)
                return false;
            return converterType.FindImplementationForInterfaceMember(toIface) is IMethodSymbol
                {
                    DeclaredAccessibility: Accessibility.Public,
                    ExplicitInterfaceImplementations.Length: 0
                }
                && converterType.FindImplementationForInterfaceMember(fromIface) is IMethodSymbol
                {
                    DeclaredAccessibility: Accessibility.Public,
                    ExplicitInterfaceImplementations.Length: 0
                };
        }
        return false;
    }

    /// <summary>ITM-553（v6.1）：解析枚举属性的存储策略——返回 provider 覆写类型
    ///（string/int/long）、枚举全名与字符串形态的解析 switch 体。StoreAs 实参是编译期
    /// 枚举常量（盒装 int）：Default(0)/AsInt32(1)/AsInt64(2)/AsString(3)，缺省与未知值
    /// 均落字符串（与枚举不可用时期的 TEXT 映射形态一致，升级零迁移）。
    /// <para>N2（2026-10-04 全量复读）：新增写侧 switch 体（成员名常量 → 字符串字面量），
    /// 供 CommandFactoryEmitter 发射 <c>EnumStr_X</c> 辅助——替代写路径逐行
    /// <c>ToString()</c> 的每行字符串分配（读侧 Parse_X 的对称物）。别名成员（重复常量值）
    /// 不进写侧臂：重复常量模式的 switch 臂是编译错误，且 <c>ToString()</c> 对别名值的
    /// 选取本就无定义——唯一值成员走常量臂（零分配），别名与未定义值统一落
    /// <c>_ => value.ToString()</c> 兜底，行为与旧形态一致。</para></summary>
    internal static bool TryResolveEnumStorage(
        IPropertySymbol prop, AttributeData? columnAttr, Compilation compilation,
        out ITypeSymbol? providerOverride, out string? enumClrTypeName,
        out EnumStorageKind storage, out string? parseSwitchBody,
        out string? writeSwitchBody)
    {
        providerOverride = null;
        enumClrTypeName = null;
        storage = EnumStorageKind.None;
        parseSwitchBody = null;
        writeSwitchBody = null;
        ITypeSymbol unwrapped = SourceGenerationValidation.UnwrapNullable(prop.Type);
        if (unwrapped.TypeKind != TypeKind.Enum)
            return false;
        storage = (columnAttr?.NamedArguments
            .FirstOrDefault(static na => na.Key == "StoreAs").Value.Value as int?) switch
        {
            1 => EnumStorageKind.AsInt32,
            2 => EnumStorageKind.AsInt64,
            _ => EnumStorageKind.AsString,
        };
        providerOverride = compilation.GetSpecialType(storage switch
        {
            EnumStorageKind.AsInt32 => SpecialType.System_Int32,
            EnumStorageKind.AsInt64 => SpecialType.System_Int64,
            _ => SpecialType.System_String,
        });
        enumClrTypeName = unwrapped.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (storage == EnumStorageKind.AsString)
        {
            var parseArms = new System.Text.StringBuilder();
            var writeArms = new System.Text.StringBuilder();
            // N2：按常量值计数识别别名成员（同一枚举内底层类型一致，盒装值相等即同值）
            var valueCounts = new System.Collections.Generic.Dictionary<object, int>();
            var namedMembers = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, object>>();
            foreach (IFieldSymbol member in unwrapped.GetMembers().OfType<IFieldSymbol>())
            {
                // 合成字段 value__ 的 ConstantValue 为 null——据此过滤，只取具名成员
                if (member.ConstantValue is null) continue;
                namedMembers.Add(new(member.Name, member.ConstantValue));
                valueCounts[member.ConstantValue] = valueCounts.TryGetValue(member.ConstantValue, out int count)
                    ? count + 1
                    : 1;
            }
            foreach (System.Collections.Generic.KeyValuePair<string, object> named in namedMembers)
            {
                // P2-9：枚举成员名为 C# 关键字（如 @class）时，生成源的类型引用必须带 @；
                // 数据库字符串/Parse 字面量仍用裸名（member.Name 已剥掉 @）。
                string memberReference = SyntaxFacts.GetKeywordKind(named.Key) != SyntaxKind.None
                    ? "@" + named.Key
                    : named.Key;
                parseArms.Append('"').Append(named.Key).Append('"').Append(" => ").Append(enumClrTypeName)
                    .Append('.').Append(memberReference).Append(", ");
                if (valueCounts[named.Value] == 1)
                    writeArms.Append(enumClrTypeName).Append('.').Append(memberReference)
                        .Append(" => \"").Append(named.Key).Append("\", ");
            }
            parseSwitchBody = parseArms.ToString();
            writeSwitchBody = writeArms.ToString();
        }
        return true;
    }

    private static int? GetNamedInt(AttributeData? attribute, string name)
        => attribute is null ? null
            : attribute.NamedArguments.FirstOrDefault(na => na.Key == name).Value.Value is int v && v != 0
                ? v
                : null;

    private static string MapToDbType(ITypeSymbol type)
    {
        // byte[] 一维数组：legacy 单方言 DDL（SQLite 风格）映射 BLOB；方言重载走
        // MigrationEmitter.GetBinaryDbType（BYTEA/BLOB/LONGBLOB + VARBINARY 索引前缀）
        if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte, Rank: 1 })
            return "BLOB";
        return type.SpecialType switch
        {
            SpecialType.System_Int64 => "BIGINT",
            SpecialType.System_Int32 => "INTEGER",
            SpecialType.System_Int16 => "SMALLINT",
            SpecialType.System_Byte => "SMALLINT",
            SpecialType.System_String => "TEXT",
            SpecialType.System_Char => "TEXT",
            SpecialType.System_Boolean => "BOOLEAN",
            SpecialType.System_Decimal => "DECIMAL",
            SpecialType.System_Double => "DOUBLE",
            SpecialType.System_Single => "FLOAT",
            SpecialType.System_DateTime => "TIMESTAMP",
            _ => type.Name switch
            {
                "DateTimeOffset" => "TIMESTAMPTZ",
                "Guid" => "UUID",
                "DateOnly" => "DATE",
                "TimeOnly" => "TIME",
                // ITM-661(r4) 登记：其余未支持类型落 TEXT——PG TEXT 拒绝 0x00 字节、
                // MySQL TEXT 有二进制截断/校对风险。这些类型是未声明的不支持面，
                // 当前映射为存储文本的兜底而非 BLOB 语义。
                _ => "TEXT"
            }
        };
    }
}

/// <summary>ITM-553（v6.1）：枚举列存储形态。None=非枚举列；AsString=成员名字符串
///（缺省默认——DDL TEXT，与历史枚举不可用时期的映射形态一致）；AsInt32/AsInt64=底层整数
///（DDL INTEGER/BIGINT）。[Column(StoreAs=…)] 显式选择，非枚举/×[Converter] 由 PALORM053 拦截。</summary>
internal enum EnumStorageKind
{
    None,
    AsString,
    AsInt32,
    AsInt64
}

internal sealed record ColumnModel(
    string PropertyName, string ColumnName, string ClrTypeName, string ProviderClrTypeName,
    string DbTypeName, bool IsPrimaryKey, bool IsAutoIncrement, bool IsNullable,
    bool IsRequired,
    bool IgnoreOnInsert, bool IsConcurrencyToken, bool IsTimestamp, string? ComputedExpression,
    bool IsOwnedJson, string? OwnedJsonContextTypeName, string? ConverterTypeName,
    string? SensitiveMask = null,
    bool IsNullabilityUnknown = false,
    string? DefaultValueExpression = null,
    int? Length = null, int? Precision = null, int? Scale = null, string? TypeName = null,
    // ITM-553（v6.1）：枚举列的存储策略三件套——EnumClrTypeName 供两侧 Emitter 强转，
    // ParseSwitchBody 是字符串形态的生成式 switch 解析体（AOT 零反射），仅 AsString 非空。
    EnumStorageKind EnumStorage = EnumStorageKind.None,
    string? EnumClrTypeName = null,
    string? EnumParseSwitchBody = null,
    string? EnumWriteSwitchBody = null,
    // [TenantAware] 实体的 tenant_id 列（PALORM018 保证存在）。INSERT 由实体承载；
    // UPDATE/UPSERT 的 SET 必须排除——否则租户会话可把行搬到别的租户。
    bool IsTenantColumn = false,
    // M4.7（2026-10-31）：转换器是否以 public 实例方法隐式实现 FromProvider/ToProvider。
    // 为 true 时 Emitter 用具体类型声明字段（可去虚化/内联）；显式接口实现保持接口字段。
    bool ConverterConcreteCall = false,
    // P1-2（2026-11-26）：SQLite 自增主键是否生成 AUTOINCREMENT（禁止 ROWID 复用）。
    // 默认 false：官方文档称该关键字有额外 CPU/内存/磁盘开销，本仓实测顺序插入慢 43%。
    // 仅对 SQLite 生效，仅 [Key] 自增列有意义（TableModel 侧已按 isAutoIncrement 门控）。
    bool PreventIdReuse = false)
{
    internal bool IsInsertable =>
        !IgnoreOnInsert && !IsAutoIncrement && ComputedExpression is null && !IsTimestamp;

    internal bool IsUpsertable =>
        !IgnoreOnInsert && ComputedExpression is null && !IsTimestamp;

    /// <summary>生成物代码中安全使用的属性名——C# 保留关键字属性（如 <c>@class</c>）在
    /// 成员访问/对象初始化器中必须带 @ 前缀，否则生成源不可编译（ITM-670）。
    /// 字段名拼接（_conv_X/JsonTypeInfo_X）不受影响，继续用裸 PropertyName。</summary>
    internal string EscapedPropertyName =>
        SyntaxFacts.GetKeywordKind(PropertyName) != SyntaxKind.None
            ? "@" + PropertyName
            : PropertyName;
}

internal sealed record IndexModel(string Name, EquatableArray<string> Columns, bool Unique);

internal sealed record ForeignKeyModel(
    string PropertyName, string ReferencedTable, string ReferencedColumn, int OnDelete);

/// <summary>R1（v6.0）：[Projection] 只读物化模型——无表、无写命令、无迁移 DDL。
/// 与 TableModel 共享 ColumnModel 与 RowFactoryEmitter（物化契约同源，ADR-A ordinal 映射）。
/// 属性仅消费 [Column]（列名，错误消息用）/ [Converter] / [NotMapped]，其余实体注解无效果。</summary>
internal sealed record ProjectionModel(
    string Namespace, string ClassName, string EntityTypeName, string GeneratedTypeSuffix,
    EquatableArray<ColumnModel> Columns,
    bool UsesConstructor = false)
{
    public static ProjectionModelResult FromContext(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return ProjectionModelResult.Skipped("<unknown>",
                "the [Projection] target symbol is not a named type");
        string displayName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        // 与实体同款形态校验（泛型/嵌套/抽象/静态/公共无参构造/属性 setter 走基类链），
        // 但无 [Key] 要求——投影不参与 CRUD 主键语义。形态失败面由 PALORM045 兜底呈现。
        // A-04（7.9.0）：类无公有参数less构造时允许构造器物化（IsSupportedProjection），
        // 构造器匹配在列收集后经 ResolveProjectionConstructor 校验。
        if (!SourceGenerationValidation.IsSupportedProjection(typeSymbol))
            return ProjectionModelResult.Skipped(displayName,
                "projection declaration is not supported (generic/nested/abstract/static type, "
                + "missing public parameterless constructor, or non-writable properties)");
        // PALORM049 定位报错（分析器），此处防御性跳过——双管线同类型会生成重复 hint 源文件。
        if (typeSymbol.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table)))
            return ProjectionModelResult.Skipped(displayName,
                "type has both [Projection] and [Table] (PALORM049)");

        List<ColumnModel> columns = [];
        List<IPropertySymbol> columnProperties = [];
        foreach (IPropertySymbol prop in SourceGenerationValidation.EnumerateMappedProperties(typeSymbol))
        {
            // PALORM050 定位报错（分析器），此处防御性跳过——OwnedJson 对象读路径引用实体
            // CommandFactory 的 JsonTypeInfo，投影不生成 CommandFactory（生成物 CS0104）。
            if (prop.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.OwnedJson)))
                return ProjectionModelResult.Skipped(displayName,
                    $"property '{prop.Name}' has [OwnedJson] which is not supported on [Projection] types (PALORM050)");
            if (!SourceGenerationValidation.HasValidValueMapping(prop))
                return ProjectionModelResult.Skipped(displayName,
                    $"property '{prop.Name}' has no valid value mapping");

            var columnAttr = prop.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                ?? prop.Name;

            AttributeData? converterAttr = SourceGenerationValidation.GetConverterAttribute(prop);
            INamedTypeSymbol? converterType = null;
            ITypeSymbol providerType = SourceGenerationValidation.UnwrapNullable(prop.Type);
            if (converterAttr is not null
                && SourceGenerationValidation.TryGetConverterTypes(
                    prop, converterAttr, out converterType, out ITypeSymbol? mappedProviderType)
                && mappedProviderType is not null)
            {
                providerType = mappedProviderType;
            }

            // ITM-553（v6.1）：投影同款枚举存储覆写（读路径共享 RowFactoryEmitter）。
            string? projEnumClr = null;
            string? projEnumParse = null;
            string? projEnumWrite = null;
            EnumStorageKind projEnumStorage = EnumStorageKind.None;
            if (converterType is null
                && TableModel.TryResolveEnumStorage(prop, columnAttr, ctx.SemanticModel.Compilation,
                    out ITypeSymbol? projOverride, out projEnumClr,
                    out projEnumStorage, out projEnumParse, out projEnumWrite))
            {
                providerType = projOverride!;
            }

            columns.Add(new ColumnModel(
                prop.Name, columnName,
                prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                providerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                "TEXT", IsPrimaryKey: false, IsAutoIncrement: false,
                IsNullable: prop.NullableAnnotation == NullableAnnotation.Annotated, IsRequired: false,
                IgnoreOnInsert: false, IsConcurrencyToken: false, IsTimestamp: false,
                ComputedExpression: null, IsOwnedJson: false, OwnedJsonContextTypeName: null,
                ConverterTypeName: converterType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                SensitiveMask: null,
                IsNullabilityUnknown: prop.Type.IsReferenceType && prop.NullableAnnotation == NullableAnnotation.None,
                EnumStorage: projEnumStorage, EnumClrTypeName: projEnumClr, EnumParseSwitchBody: projEnumParse,
                EnumWriteSwitchBody: projEnumWrite,
                ConverterConcreteCall: TableModel.HasPublicConcreteConverterMethods(converterType, prop.Type, providerType)));
            columnProperties.Add(prop);
        }

        if (columns.Count == 0)
            return ProjectionModelResult.Skipped(displayName, "projection type has no mappable properties");

        // A-04：构造器物化——无公有参数less构造时按构造参数顺序重排列（列注册/读取顺序统一为
        // 构造参数序），并提供给 RowFactoryEmitter 生成 new T(...)。
        bool usesConstructor = false;
        if (typeSymbol.TypeKind == TypeKind.Class
            && SourceGenerationValidation.ResolveProjectionConstructor(
                typeSymbol, columnProperties,
                columns.Select(static c => c.ColumnName).ToArray()) is { } constructorPlan)
        {
            if (constructorPlan.Error is { } error)
                return ProjectionModelResult.Skipped(displayName,
                    $"projection constructor mapping is invalid: {error} (PALORM067)");
            int[] order = constructorPlan.ColumnOrder!;
            ColumnModel[] reordered = new ColumnModel[order.Length];
            for (int i = 0; i < order.Length; i++)
                reordered[i] = columns[order[i]];
            columns = [.. reordered];
            usesConstructor = true;
        }

        return ProjectionModelResult.Generated(new ProjectionModel(
            typeSymbol.ContainingNamespace.ToDisplayString(),
            typeSymbol.Name,
            displayName,
            PalORMGenerator.CreateGeneratedTypeSuffix(displayName),
            new EquatableArray<ColumnModel>(columns.ToArray()),
            UsesConstructor: usesConstructor));
    }
}

/// <summary>投影模型提取结果——与 EntityModelResult 同分工（PALORM045 兜底覆盖失败面）。</summary>
internal sealed record ProjectionModelResult(
    ProjectionModel? Model, string? EntityDisplayName, string? FailureReason)
{
    public static ProjectionModelResult Generated(ProjectionModel model) => new(model, null, null);

    public static ProjectionModelResult Skipped(string entityDisplayName, string failureReason)
        => new(null, entityDisplayName, failureReason);
}

/// <summary>实体模型提取结果——<see cref="Model"/> 为 null 表示实体被生成器防御性跳过。
/// <para><b>评审 2026-09-02（PALORM045）</b>：原 FromContext 失败面恒返 null、编译期零反馈，
/// 兜底完全依赖可被 .editorconfig/ruleset 降级关闭的分析器诊断——分析器规则被抑制时实体
/// 静默不注册，故障延迟到运行期 "not registered"。本结果让生成器管线在失败面发射
/// PALORM045 兜底 Warning，保证该场景下至少有一条可检索的编译期线索。</para>
/// <para>纯 record + 字符串成员保证值相等语义，安全进入增量缓存（WithComparer）。</para></summary>
internal sealed record EntityModelResult(
    TableModel? Model,
    string? EntityDisplayName,
    string? FailureReason)
{
    public static EntityModelResult Generated(TableModel model) => new(model, null, null);

    public static EntityModelResult Skipped(string entityDisplayName, string failureReason)
        => new(null, entityDisplayName, failureReason);
}

// DeleteAction 定义在 src/Shared/PalORMAnnotations.cs，与 Core 共享单一真源。

