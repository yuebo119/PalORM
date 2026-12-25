using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace PalORM.SourceGen;

/// <summary>PalORM 编译时验证——PALORM001-064 号段诊断规则（有效号以 SupportedDiagnostics 为准；006/007 已删，038/039 备用留空）。
/// PALORM006/007 已删除——006 由 SqlFileEmitter 的 Obsolete-error 机制承担，
/// 007 无 schema 对照数据源。编号不复用，避免历史引用混淆。
/// PALORM041 定义于 SqlTemplateEmitter；PALORM045（生成器 transform 失败面兜底，
/// 评审 2026-09-02）定义于 PalORMGenerator——两者均为生成器侧上报。
/// v5.0 扩充（PALORM023-027 实体级硬规则 + PALORM031-033 调用级 + PALORM034-037/040 防静默错误）。
/// ITM-640 收口（PALORM042-044）：生成器 throw/静默跳过的编译期定位面——分工同 PALORM022：
/// 分析器精确定位报错，生成器防御性跳过。</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PalORMAnalyzer : DiagnosticAnalyzer
{
    // PALORM001: Missing primary key
    public static readonly DiagnosticDescriptor MissingPrimaryKey = new(
        "PALORM001", "Type has [Table] but no [Key] property",
        "Type '{0}' has [Table] attribute but no property with [Key] attribute", "PalORM", DiagnosticSeverity.Error, true);

    // F2（消息精准化）：原消息"does not match table schema"语义错位——实际是"建议加 [Column]"，不是 schema 错误。
    public static readonly DiagnosticDescriptor ColumnNameMismatch = new(
        "PALORM002", "Property has no [Column] attribute",
        "Property '{0}' has no [Column] attribute, so it maps to column '{0}' by name convention", "PalORM", DiagnosticSeverity.Warning, true);

    // ITM-585: 表名扫描仅覆盖本程序集（GetAssemblyTableNames）——多程序集实体布局下
    // 引用他程序集表会误报。Analyzer 按类型增量执行、跨编译引用聚合不可靠。
    // 评审 2026-09-02 严重度复议：带已知假阳的启发式规则不符合本项目"P0 防崩溃=Error、
    // 启发式=Warning"分层——默认 Error 会让多程序集用户在合法代码上被阻断编译，
    // 降为 Warning（TreatWarningsAsErrors 项目可按需 dotnet_diagnostic 降级）。
    // ADR-D 已裁决 D3（2026-09-02）——本诊断的 Warning 化即 D3"无法在本程序集验证，
    // 运行时自负"的实现形态；D1（跨程序集扫描）保留为未来选项。
    // F6（消息精准化）：补"如实体在引用程序集"上下文。
    public static readonly DiagnosticDescriptor UnknownTable = new(
        "PALORM003", "Foreign key references unknown table",
        "[ForeignKey] references table '{0}' but no [Table] attribute is found in the current assembly; this can be a false positive if the entity lives in a referenced assembly", "PalORM", DiagnosticSeverity.Warning, true);

    // G14（2026-12-10，P2）：外键被引用列交叉校验——表在当前程序集内存在时，列名拼错是确定
    // 用户错误（迁移期 FK 约束引用不存在的列，DDL 失败）。[Column] 重命名参与口径（列名 =
    // [Column] 值 ?? 属性名，与 TableModel 一致）。
    public static readonly DiagnosticDescriptor UnknownForeignKeyColumn = new(
        "PALORM064", "Foreign key references unknown column",
        "[ForeignKey] on '{0}.{1}' references column '{2}' of table '{3}', but that table does not map such a column in the current assembly; fix the column name or its [Column] mapping",
        "PalORM", DiagnosticSeverity.Error, true);

    // ADR-B 补充实施：FK 约束 DDL 已随 CREATE TABLE 内联生成（MigrationEmitter.BuildForeignKeyClauses）。
    // 本诊断只提示 OnDelete 未声明；缺省 NO ACTION 会写入 DDL，不再声称“无运行时效果”。
    public static readonly DiagnosticDescriptor MissingForeignKey = new(
        "PALORM004", "Foreign key does not declare OnDelete behavior",
        "[ForeignKey] on '{0}' (type '{1}') does not set OnDelete; the generated FOREIGN KEY DDL uses ON DELETE NO ACTION by default. Declare OnDelete explicitly (NO ACTION/CASCADE/SET NULL/RESTRICT) to make the delete behavior intentional.", "PalORM", DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor NPlusOneDetected = new(
        "PALORM005", "Potential N+1 query pattern detected",
        "Database call inside a loop may cause N+1 queries. Consider using JOIN, WhereIn, or a single bulk operation.", "PalORM", DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor MissingOwnedJsonContext = new(
        "PALORM008", "Object OwnedJson requires a source-generated JSON context",
        "Property '{0}' uses [OwnedJson] with object type '{1}' but does not specify a JsonSerializerContext",
        "PalORM", DiagnosticSeverity.Error, true);

    // F8（消息精准化）：补 partial sealed 要求说明——STJ 源生成器要求 context 为 partial sealed，
    // 非 partial 时 STJ 不生成元数据，运行期抛 TypeInitializationException。
    public static readonly DiagnosticDescriptor InvalidOwnedJsonContext = new(
        "PALORM009", "OwnedJson context is not valid for the property type",
        "OwnedJson context '{0}' for property '{1}' must be a partial sealed class deriving from JsonSerializerContext and declaring [JsonSerializable(typeof({2}))]", "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedOwnedJsonDeclaration = new(
        "PALORM010", "OwnedJson declaration is not supported by source generation",
        "Property '{0}' uses [OwnedJson] in unsupported declaration '{1}'; entities and JSON contexts must be non-generic top-level types",
        "PalORM", DiagnosticSeverity.Error, true);

    // F5（消息精准化）：补"emitter 用 ++ 自增，需整型"理由说明。
    public static readonly DiagnosticDescriptor InvalidConcurrencyTokenType = new(
        "PALORM012", "Concurrency token is not supported",
        "[ConcurrencyCheck] property '{0}': {1}", "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MultipleConcurrencyTokens = new(
        "PALORM013", "Multiple concurrency tokens are not supported",
        "Type '{0}' declares multiple [ConcurrencyCheck] properties; exactly zero or one is supported",
        "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MissingSoftDeleteColumn = new(
        "PALORM014", "Soft-delete entity requires a deleted_at column",
        "Type '{0}' uses [SoftDelete] but does not map a property to column 'deleted_at'",
        "PalORM", DiagnosticSeverity.Error, true);

    // F4（消息精准化）：原消息"writable mapped properties"含义模糊，修订为单句原因清单。
    public static readonly DiagnosticDescriptor UnsupportedEntityDeclaration = new(
        "PALORM015", "Entity declaration is not supported by source generation",
        "Type '{0}' cannot be processed by source generation: the entity is generic/nested/abstract/static, lacks a public parameterless constructor, or has a property with a non-public/internal setter (r16-QA1 订正：init-only 列属性实际放行——RowFactory 用对象初始化器赋值合法；仅 [Key] init-only 走 PALORM022)", "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidValueMapping = new(
        "PALORM016", "Property value mapping is not supported",
        "Property '{0}' has unsupported type '{1}'. Supported provider types are long, int, short, byte, string, char, bool, decimal, double, float, DateTime, Guid, DateTimeOffset, DateOnly, TimeOnly, and byte[] (single-dimensional arrays). TimeSpan and other arrays must convert via an accessible parameterless [Converter] to a supported provider type. byte[] entity properties may trigger analyzer CA1819, which is a false positive for ORM columns and should be suppressed locally.",
        "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MissingTenantColumn = new(
        "PALORM018", "Tenant-aware entity requires a tenant_id column",
        "Type '{0}' uses [TenantAware] but does not map a property to column 'tenant_id'; WithTenant filtering would reference a non-existent column",
        "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor CompositePrimaryKey = new(
        "PALORM019", "Composite primary keys are not supported",
        "Type '{0}' declares {1} [Key] properties; PalORM supports exactly one primary key per entity",
        "PalORM", DiagnosticSeverity.Error, true);

    // 评审 2026-09-02：messageFormat 由 "{0}"（整条消息经参数传入，描述符丧失统一格式
    // 约束）改为真实格式——固定前缀 + 类型名 + 细节占位；各调用点只传动态细节。
    public static readonly DiagnosticDescriptor InvalidIndexDeclaration = new(
        "PALORM020", "Index declaration is invalid or conflicting",
        "Invalid [Index] declaration on type '{0}': {1}", "PalORM", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateColumnName = new(
        "PALORM021", "Multiple properties map to the same column name",
        "Properties '{0}' and '{1}' on type '{2}' both map to column '{3}'; generated INSERT/UPDATE would reference the column twice and fail at runtime",
        "PalORM", DiagnosticSeverity.Error, true);

    // PALORM022（ITM-560/561）：主键声明形态生成器无法支持——init-only setter 生成 CS8852，
    // 可空值类型生成 CS0037/CS8117；此前生成器静默跳过、运行期才报 not registered。
    public static readonly DiagnosticDescriptor InvalidKeyDeclaration = new(
        "PALORM022", "Primary key declaration is not supported by source generation",
        "[Key] property '{0}' on type '{1}' {2}; the entity would be silently skipped by source generation",
        "PalORM", DiagnosticSeverity.Error, true);

    // === v5.0 扩充：实体级硬规则（PALORM023-027）===

    // PALORM023：实体无可插入列——运行期 DataSession.Crud.cs:79 / MultiValueBulkInsert.cs:43 throw。
    public static readonly DiagnosticDescriptor NoInsertableColumns = new(
        "PALORM023", "Entity has no insertable columns",
        "Type '{0}' has no insertable columns (all properties are [IgnoreOnInsert]/[Key(AutoIncrement)]/[Computed]/[Timestamp])", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM024：实体无可更新列——运行期 UpdateCoreAsync 空 SET throw / BulkMergeAsync 并发令牌 throw（r9-S-D 去字面行号）。
    public static readonly DiagnosticDescriptor NoUpdatableColumns = new(
        "PALORM024", "Entity has no updatable columns",
        "Type '{0}' has no updatable columns (all non-PK properties are [ConcurrencyCheck]/[Computed]/[Timestamp])", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM025：[Timestamp] 标在非时间类型——ITM-402：MigrationEmitter 仅对 DateTime/DateTimeOffset
    // 生成 DEFAULT CURRENT_TIMESTAMP，其它类型 NOT NULL 无 DEFAULT 每次插入必失败。
    public static readonly DiagnosticDescriptor UnsupportedTimestampType = new(
        "PALORM025", "[Timestamp] property type is not supported",
        "[Timestamp] property '{0}' on type '{1}' has type '{2}', but only DateTime/DateTimeOffset are supported", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM026：[NotMapped] 与映射特性互斥——EnumerateMappedProperties 跳过 [NotMapped]，
    // [Key]+[NotMapped] 会让 AnalyzePrimaryKey 误报 PALORM001"无 Key"。
    public static readonly DiagnosticDescriptor NotMappedConflict = new(
        "PALORM026", "[NotMapped] conflicts with a mapping attribute",
        "Property '{0}' has [NotMapped] alongside [{1}], but [NotMapped] excludes the property from generation, making [{1}] silently ineffective", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM027：[Converter] 与 [OwnedJson] 互斥——HasValidValueMapping:87 拒绝，
    // CanGenerateEntity 返回 false → PALORM015 兜底但消息笼统。
    public static readonly DiagnosticDescriptor ConverterOwnedJsonConflict = new(
        "PALORM027", "[Converter] and [OwnedJson] are mutually exclusive",
        "Property '{0}' has both [Converter] and [OwnedJson], but these are mutually exclusive", "PalORM", DiagnosticSeverity.Error, true);

    // === v5.0 扩充：调用级 API 误用（PALORM031-033）===

    // PALORM031：BulkUpdateBatchAsync<T> 对 [ConcurrencyCheck] 实体调用——PG/MySQL 路径
    // 必抛 NotSupportedException（DataSession_Bulk.cs 的批量 SQL 分支）。
    // ITM-752(r21)：原为 Error 且文案断言"always throws"——但 SQLite 在到达该分支前
    // 已方言回退逐条路径（DataSession_Bulk.cs:182-183），方法文档亦明写
    // "SQLite 回退到 BulkUpdateAsync 则支持"。分析器无 Provider 信息，无法判定方言，
    // 对纯 SQLite 项目按 Error 阻断合法编译即误报。降为 Warning 并订正文案
    //（与同族 PALORM032 因"多程序集/方言局限"取 Warning 的口径一致）。
    public static readonly DiagnosticDescriptor BulkUpdateBatchOnVersionedEntity = new(
        "PALORM031", "Set-based bulk update on [ConcurrencyCheck] entity throws on PostgreSQL/MySQL",
        "BulkUpdateSetBasedAsync<{0}> (formerly BulkUpdateBatchAsync) is called but {0} has [ConcurrencyCheck]; the PostgreSQL/MySQL set-based path throws NotSupportedException at runtime (SQLite falls back to row-by-row and is unaffected)", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM054（D5，2026-10-29）：SaveAsync<T> 对 [ConcurrencyCheck] 实体——UPSERT 会无条件覆盖、
    // 无法遵守乐观锁，产品在所有方言上显式抛 NotSupportedException（DataSession.Crud.cs 的 SaveCoreAsync
    // 守卫）。与 PALORM031 的区别：031 只在 PG/MySQL 的批量路径上抛（SQLite 回退），故为 Warning；
    // 本条在所有方言上无条件抛，因此取 Error。
    public static readonly DiagnosticDescriptor SaveWithConcurrencyToken = new(
        "PALORM054", "SaveAsync on [ConcurrencyCheck] entity always throws",
        "SaveAsync<{0}> is called but {0} has [ConcurrencyCheck]; UPSERT overwrites unconditionally and cannot honor "
        + "optimistic locking, so this call throws NotSupportedException at runtime (use InsertAsync for new rows or "
        + "UpdateAsync, which enforces the version check)", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM065（C02，2026-12-12 全量重读审计缺陷 3）：SaveAsync（UPSERT）对带**非主键唯一索引**
    // 的实体——MySQL 的 ON DUPLICATE KEY UPDATE 对任意唯一键冲突生效（可能更新主键不匹配的
    // 既有行），PG/SQLite 只处理主键冲突并抛唯一约束异常。分析器无 Provider 信息，按 Warning
    // 提示（与 PALORM031 同口径）；行为由 SaveUniqueIndexConflictDialectTests 三方言锁定。
    public static readonly DiagnosticDescriptor SaveWithSecondaryUniqueIndex = new(
        "PALORM065", "SaveAsync on entity with a secondary unique index behaves differently across dialects",
        "SaveAsync<{0}> is called but {0} declares a non-primary unique index; MySQL's ON DUPLICATE KEY UPDATE "
        + "matches ANY unique key (it may update a row whose primary key differs) while PostgreSQL/SQLite throw "
        + "a unique-constraint violation; verify the conflict semantics or use InsertAsync/UpdateAsync explicitly",
        "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM055（P1-2，2026-11-26）：[Key(PreventIdReuse = true)] 与 AutoIncrement = false 同时出现
    // 是矛盾组合——应用侧赋值的主键不经 SQLite 的 ROWID 分配，AUTOINCREMENT 无从生效，属静默无效
    // 配置。Error 级：与 PALORM042/047/048 的互斥参数诊断同口径（配置错误在编译期定位，而非
    // 生成一份用户以为"已禁止 ID 复用"的 DDL）。
    public static readonly DiagnosticDescriptor KeyPreventIdReuseWithoutAutoIncrement = new(
        "PALORM055", "[Key(PreventIdReuse = true)] has no effect together with AutoIncrement = false",
        "Property '{0}' on type '{1}' sets [Key(PreventIdReuse = true)] together with AutoIncrement = false; "
        + "ROWID reuse only applies to database-generated keys, so PreventIdReuse has no effect. "
        + "Remove PreventIdReuse, or leave AutoIncrement at its default (true).",
        "PalORM", DiagnosticSeverity.Error, true);

    // PALORM032：Include/Join 引用未注册实体——QueryBuilder.cs GetRegisteredTableName 的未注册实体 throw（r9-S-E：原字面锚本就指错，语义锚修正）。
    // Warning 级：多程序集场景同 PALORM003 局限。
    public static readonly DiagnosticDescriptor JoinReferencesUnregisteredEntity = new(
        "PALORM032", "Join/Include references an entity without [Table]",
        "Generic argument '{0}' of {1}() has no [Table] attribute, which throws InvalidOperationException at runtime", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM033：实体查询后 Select(projection).ToListAsync()——QueryBuilderExtensions.cs:36 throw。
    public static readonly DiagnosticDescriptor SelectProjectionWithToList = new(
        "PALORM033", "Select(projection) followed by a terminal query always throws",
        "Select(projection) followed by ToListAsync/FirstAsync/SingleAsync/ToPageAsync always throws NotSupportedException at runtime", "PalORM", DiagnosticSeverity.Error, true);

    // === v5.0 扩充：防静默错误（PALORM034-037, 040）——前版误剔的修正 ===

    // PALORM034：[Key] 非默认初始值——HasDefaultKey 永远 false，SaveAsync 永远走 Update，数据静默丢失。
    public static readonly DiagnosticDescriptor KeyWithNonDefaultValue = new(
        "PALORM034", "[Key] property has a non-default initial value",
        "[Key] property '{0}' on type '{1}' has a non-default initial value, so SaveAsync always routes to Update and never Inserts", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM035：[ConcurrencyCheck]+[IgnoreOnInsert]——version 列保持默认 0，
    // 首次并发更新永远成功，乐观锁静默失效。
    public static readonly DiagnosticDescriptor ConcurrencyCheckWithIgnoreOnInsert = new(
        "PALORM035", "[ConcurrencyCheck] with [IgnoreOnInsert] bypasses optimistic locking",
        "Property '{0}' has [ConcurrencyCheck] and [IgnoreOnInsert], leaving the version at default (0) after insert and bypassing the optimistic lock", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM036：#nullable disable 下引用类型不生成 IsDBNull 守卫——
    // RowFactoryEmitter.cs:92-96 注释自承：DB 列为 NULL 时 GetString 抛 SqlNullValueException。
    public static readonly DiagnosticDescriptor NullableContextDisabled = new(
        "PALORM036", "Entity is in a #nullable disable context",
        "Type '{0}' is in a #nullable disable context, so nullable reference type properties will not generate IsDBNull guards", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM037：[Required] + 可空引用类型矛盾——DDL 生成 NOT NULL（MigrationEmitter.cs:92），
    // 但 RowFactoryEmitter 因 IsNullable=true 仍生成 IsDBNull 守卫，行为不一致。
    public static readonly DiagnosticDescriptor RequiredWithNullableAnnotation = new(
        "PALORM037", "[Required] conflicts with nullable reference type annotation",
        // ITM-781(r21)：原模板 '{1}?' 硬编码问号，而 {1} 传 ToDisplayString()（可空值类型
        // 已渲染为 "long?"）→ 消息出现 'long??'。去掉硬编码，{1} 自带可空标记。
        "Property '{0}' has [Required] but is annotated as nullable ('{1}'), which makes DDL and reader behavior inconsistent", "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM040：[TenantAware] 实体 tenant_id 列可空或无 [Required]——
    // 租户隔离完全靠实体 tenant_id 值承载（DataSession.cs:356-359），
    // NULL tenant_id 让跨租户数据可见，多租户安全漏洞比崩溃更严重。
    public static readonly DiagnosticDescriptor TenantColumnNullable = new(
        "PALORM040", "[TenantAware] entity's tenant_id column is nullable",
        "[TenantAware] entity's tenant_id column (property '{0}' on '{1}') is nullable or lacks [Required], bypassing tenant isolation", "PalORM", DiagnosticSeverity.Error, true);

    // === ITM-640 收口（PALORM042-044）：生成器 throw/静默跳过的用户错误面前移 ===
    // 分工与 PALORM022 同型：分析器在此定位报错；生成器侧防御性跳过不崩溃。

    // PALORM042：[Timestamp]+[Computed] 同标——GENERATED 列不得带 DEFAULT（MySQL/PG 拒绝），
    // 此前 TableModel.FromContext throw → 用户收到 CS8785 生成器崩溃堆栈。
    public static readonly DiagnosticDescriptor TimestampComputedConflict = new(
        "PALORM042", "[Timestamp] conflicts with [Computed]",
        "[Timestamp] property '{0}' on type '{1}' also has [Computed]; a column cannot be both GENERATED ALWAYS AS and DEFAULT CURRENT_TIMESTAMP", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM043：进入 SQL 的标识符含控制字符或为空——镜像运行时 IdentifierSafety 拒绝范围
    // （ITM-584/593/608），此前 SqlGeneration.QuoteIdentifier 发射期 throw → CS8785。
    public static readonly DiagnosticDescriptor UnsafeIdentifierName = new(
        "PALORM043", "SQL identifier contains a control character or is empty",
        "{0} '{1}' on type '{2}' contains a control character (U+0000-U+001F, U+007F-U+009F) or is empty; generated SQL cannot embed it safely", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM044：[Computed] 表达式含 NUL 或括号不平衡——生成器静默跳过实体且
    // 此前编译期零反馈（运行期才报 not registered），现补定位诊断。
    public static readonly DiagnosticDescriptor InvalidComputedExpression = new(
        "PALORM044", "[Computed] expression is invalid",
        "[Computed] expression on property '{0}' of type '{1}' contains a NUL character or has unbalanced parentheses; the entity would be silently skipped by source generation", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM047：[DefaultValue] 与 [Computed]/[Timestamp]/自增 [Key] 互斥（R2，v6.0）——三方言均
    // 拒绝 GENERATED 列或自增列带 DEFAULT；[Timestamp] 已内建 DEFAULT CURRENT_TIMESTAMP，显式
    // 表达式会生成双 DEFAULT 非法 DDL。生成器侧（TableModel.FromContext）防御性跳过，此处定位
    // 报错（PALORM022 分工，与 PALORM042 同型）。
    public static readonly DiagnosticDescriptor DefaultValueConflicts = new(
        "PALORM047", "[DefaultValue] conflicts with [Computed]/[Timestamp]/auto-increment [Key]",
        "[DefaultValue] property '{0}' on type '{1}' also has {2}; a column cannot combine an explicit DEFAULT with GENERATED ALWAYS AS, the built-in DEFAULT CURRENT_TIMESTAMP, or an auto-increment key", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM047：[DefaultValue] 表达式含 NUL 或括号不平衡（R2，v6.0）——判定与 TableModel
    // 发射前快检共用 IsBalancedParentheses（单一真源），与 PALORM044 同型。
    public static readonly DiagnosticDescriptor InvalidDefaultValueExpression = new(
        "PALORM048", "[DefaultValue] expression is invalid",
        "[DefaultValue] expression on property '{0}' of type '{1}' contains a NUL character or has unbalanced parentheses; the entity would be silently skipped by source generation", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM049：[Projection] 与 [Table] 同标（R1，v6.0）——物化注册与实体注册语义冲突：
    // 双管线对同类型生成同 hint 的 RowFactory 源文件（CS8782 重复）。生成器侧防御性跳过。
    public static readonly DiagnosticDescriptor ProjectionTableConflict = new(
        "PALORM049", "[Projection] conflicts with [Table]",
        "Type '{0}' has both [Projection] and [Table]; a type cannot be both a mapped entity and a read-only projection", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM050：[Projection] 属性带 [OwnedJson]（R1，v6.0）——对象 OwnedJson 读路径引用实体
    // CommandFactory 的 JsonTypeInfo，投影不生成 CommandFactory（生成物 CS0104）。
    // 字符串属性接收原始 JSON 是投影侧替代形态。
    public static readonly DiagnosticDescriptor ProjectionOwnedJsonUnsupported = new(
        "PALORM050", "[OwnedJson] is not supported on [Projection] types",
        "Property '{0}' on projection type '{1}' has [OwnedJson]; object OwnedJson materialization depends on the entity CommandFactory's JsonTypeInfo, which projections do not generate. Use a string property to receive the raw JSON instead.", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM067（A-04，7.9.0）：[Projection] 无公有参数less构造时的构造器映射不可用——
    // 无可用构造器、多构造器歧义或参数未覆盖全部映射列。生成器侧防御性跳过并由 PALORM045 兜底。
    public static readonly DiagnosticDescriptor ProjectionConstructorInvalid = new(
        "PALORM067", "[Projection] constructor mapping is invalid",
        "Projection type '{0}' cannot be materialized without a public parameterless constructor: {1}", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM051：[Column] 架构参数值域与适用面（R3，v6.0）——负 Length/Precision、负 Scale、
    // Scale>Precision、空白 TypeName 会生成非法 DDL，编译期拦截（0 视为未设置，不报）；
    // Length 用于非 string/char 列、Precision/Scale 用于非 decimal 列时静默无效
    //（PALORM017 家族要消灭的形态），一并拦截。
    public static readonly DiagnosticDescriptor InvalidColumnSchemaArgs = new(
        "PALORM051", "[Column] schema arguments have invalid values",
        "[Column] schema arguments on property '{0}' of type '{1}' are invalid: Length/Precision/Scale must be non-negative (0 = unset), Scale must not be greater than Precision, TypeName must not be whitespace, Length applies to string/char columns only, and Precision/Scale apply to decimal columns only", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM052：索引名长度上限（ITM-874，r23；G06 2026-12-09 升级）——派生名 ux_{表}_{列}
    // 与显式 [Index] 名超过最严方言上限（PG NAMEDATALEN-1=63 **字节**，MySQL 64）时迁移期
    // 报 1059/截断撞名类错误（SQLite 无实际限制）。按 UTF-8 字节数判定（CJK 每字符 3 字节），
    // 诊断级别 Error——此前 Warning 时实体仍会生成并被服务端截断（静默危险）。
    // 不做自动截断（截断有撞名风险，显式化由用户裁决）。
    public static readonly DiagnosticDescriptor IndexNameTooLong = new(
        "PALORM052", "Index name exceeds the identifier length limit",
        "Index name '{0}' ({1} bytes) on type '{2}' exceeds the strictest supported limit of {3} bytes (PostgreSQL 63, MySQL 64) and CREATE INDEX fails or truncates at migration time on those dialects; use a shorter explicit [Index] name or shorter table/column names", "PalORM", DiagnosticSeverity.Error, true);

    /// <summary>索引名长度上限——最严方言口径（PG NAMEDATALEN-1）。ITM-874（r23）。
    /// 单一真源在 <see cref="SourceGenerationValidation.MaxIndexNameLength"/>（生成器自守卫共用，G-05）。</summary>
    internal const int MaxIndexNameLength = SourceGenerationValidation.MaxIndexNameLength;

    // PALORM053：[Column(StoreAs=…)] 适用面（ITM-553，v6.1）——StoreAs 参与读写双路径后，
    // 误用形态须编译期定位：非枚举属性（无从映射）、×[Converter]（converter 已独占 provider
    // 映射，双通道生成物语义未定义）、AsInt32 对底层宽于 int 的枚举（值截断写错数据）。
    public static readonly DiagnosticDescriptor StoreAsMisuse = new(
        "PALORM053", "[Column(StoreAs = ...)] is invalid on this property",
        "[Column(StoreAs = ...)] on property '{0}' of type '{1}' is invalid: {2}", "PalORM", DiagnosticSeverity.Error, true);

    // PALORM056（G-06，2026-12-04）：MySQL utf8mb4 单列索引键上限 3072 字节——[Column(Length)]
    // 使字符串列落 VARCHAR(n) 且被 [Index]/[Unique] 引用时，n×4 > 3072 的 CREATE INDEX 在迁移期
    // 报 1071（Specified key was too long）。仅当目标方言含 MySQL 时报告（PG/SQLite 无此限制）。
    public static readonly DiagnosticDescriptor MySqlIndexColumnTooLong = new(
        "PALORM056", "Indexed string column exceeds the MySQL index key limit",
        "Column '{0}' on type '{1}' is indexed with a string storage length of {2}; MySQL utf8mb4 limits an index key to 3072 bytes "
        + "(4 × {2} = {3}), so CREATE INDEX fails with error 1071. Reduce the declared length "
        + "(Length ≤ 768, or TypeName like VARCHAR(768)) or exclude the long column from the index.",
        "PalORM", DiagnosticSeverity.Error, true);

    // PALORM057（G-07，2026-12-04）：[Computed]（GENERATED ALWAYS AS）与自增 [Key]
    //（AUTO_INCREMENT/IDENTITY/AUTOINCREMENT）同标——同一列不能既是生成列又是自增列，
    // 三方言均拒绝该 DDL。生成器侧（TableModel.FromContext）防御性跳过，此处定位报错。
    public static readonly DiagnosticDescriptor ComputedAutoIncrementConflict = new(
        "PALORM057", "[Computed] conflicts with an auto-increment [Key]",
        "[Computed] property '{0}' on type '{1}' is also an auto-increment [Key]; a column cannot be both "
        + "GENERATED ALWAYS AS and auto-increment/IDENTITY",
        "PalORM", DiagnosticSeverity.Error, true);

    // PALORM058（F13，2026-12-04）：MySQL 上的索引/主键字符串列未声明 [Column(Length)]——
    // 生成器为满足 InnoDB 索引键约束把列落 VARCHAR(255)（隐式长度），超过 255 字符的值在
    // 写入时被截断/拒绝，而用户以为列是无界 TEXT。显式声明 Length 可消除该静默假设。
    // 仅当目标方言含 MySQL 且列被 [Key]/[Index]/[Unique] 引用时报告（PG/SQLite 无长度要求）。
    public static readonly DiagnosticDescriptor MySqlIndexColumnMissingLength = new(
        "PALORM058", "Indexed string column has no explicit Length on MySQL",
        "Column '{0}' on type '{1}' is indexed (or a primary key) with no [Column(Length = ...)]; "
        + "the MySQL DDL falls back to VARCHAR(255), so values longer than 255 characters are rejected or truncated. "
        + "Declare an explicit Length, or exclude the column from indexes.",
        // Info 级而非 Warning：本诊断在大量既有实体上命中（字符串主键/索引列的隐式 255
        // 是长期现状），Warning 级会让开启 TreatWarningsAsErrors 的项目升级即构建失败。
        // Info 仍随编译器详细日志与 IDE 展示，不阻断。
        "PalORM", DiagnosticSeverity.Info, true);

    // PALORM066（G06，2026-12-14 缺陷 19）：枚举列未声明 [Column(StoreAs = ...)]——默认按
    // 字符串存储（EnumStorageKind.AsString），DDL 落 VARCHAR 且读写走名称解析；显式声明可
    // 消除"以为存数值"的隐式假设。Info 级（与 PALORM058 同口径）：大量既有枚举列未声明，
    // Warning 会让开启 TreatWarningsAsErrors 的项目升级即构建失败；默认存储行为不变。
    public static readonly DiagnosticDescriptor EnumColumnMissingStoreAs = new(
        "PALORM066", "Enum column has no explicit StoreAs",
        "Enum column '{0}' on type '{1}' has no [Column(StoreAs = ...)]; the default storage is a string "
        + "(VARCHAR) with runtime name parsing. Declare StoreAs = AsInt32/AsInt64/AsString to make the storage explicit.",
        "PalORM", DiagnosticSeverity.Info, true);

    // PALORM059（API-02，2026-12-05；P1-4 B 语义定案后收窄判据）：QueryBuilder<T> 链式方法
    // 返回值作为语句丢弃且接收者是临时值（From<T>() 调用/new/条件/属性）——调用不生效，条件静默
    // 丢失；ExecuteDeleteAsync 等终结链可能退化为全表操作。变量/参数/字段/this 接收者上的调用
    // 按 ref 修改接收者，实际生效，不再误报（B 语义）。限定 ContainingAssembly == PalORM.Core
    //（用户自定义扩展方法豁免）。
    public static readonly DiagnosticDescriptor ChainedResultDiscarded = new(
        "PALORM059", "QueryBuilder chained result is discarded",
        "The return value of '{0}' is discarded; the receiver is a temporary value, so this call has no effect. "
        + "Assign the result or continue the chain.",
        "PalORM", DiagnosticSeverity.Warning, true);

    // PALORM060（API-02，2026-12-05）：Select 仅支持 ToSql/AsDryRun 预览，任何实体终结符
    // （ToListAsync/FirstAsync/...）都抛 NotSupportedException。PalORM033 只在"Select 后
    // 5 语句窗口内存在终端"时报错；本规则在 Select 调用点无条件提示能力边界，失败点前移。
    // Info 级而非 Warning（实施修正）：Select 的合法预览用法（ToSql/AsDryRun）与负向测试
    // 都会调用 Select，Warning 级在 TreatWarningsAsErrors 项目里升级即构建失败
    // （PALORM058 同口径先例）。Info 仍随 IDE 与详细日志展示，不阻断构建。
    public static readonly DiagnosticDescriptor SelectPreviewOnly = new(
        "PALORM060", "Select is preview-only",
        "Select only affects ToSql/AsDryRun preview; entity terminals (ToListAsync/FirstAsync/...) throw "
        + "NotSupportedException. Use QueryStructsAsync<T> with a [Projection] struct for projections.",
        "PalORM", DiagnosticSeverity.Info, true);

    // PALORM063（2026-12-07 方案 §5.5，T5a）：Compile<T> 字面量实参的 SQL 形态检查。
    // 用 SemanticModel.GetConstantValue 取常量（普通/逐字/原始字符串、const 字段与简单常量
    // 表达式一并覆盖；插值串与运行期变量不追）。与 [SqlFile] 共用 SQL 词法器 L1-L8。
    // Warning 级：Compile 的 SQL 可能来自跨方言共享常量，形态建议不应默认阻断构建
    // （方案 §6.1）。Provider 从 DataSession<TProvider> 的类型实参推断，自定义
    // IDbProvider 或无法解析时跳过（fail-open）。
    // PALORM063 → internal：方案 §7 要求公开 API 快照零变化，本描述符只供
    // SupportedDiagnostics 内部注册（规则 ID 与消息仍经编译器/IDE 公开）。其余历史描述符
    // 保持 public 是既有事实，不因新增一条而改动它们。
    internal static readonly DiagnosticDescriptor CompileSqlLiteralInvalid = new(
        "PALORM063", "Compile SQL literal is structurally invalid",
        "The SQL literal passed to Compile contains a structural error: {0}",
        "PalORM", DiagnosticSeverity.Warning, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [MissingPrimaryKey, ColumnNameMismatch, UnknownTable, MissingForeignKey,
         NPlusOneDetected, MissingOwnedJsonContext,
         InvalidOwnedJsonContext, UnsupportedOwnedJsonDeclaration,
         InvalidConcurrencyTokenType, MultipleConcurrencyTokens, MissingSoftDeleteColumn,
         UnsupportedEntityDeclaration, InvalidValueMapping,
         MissingTenantColumn, CompositePrimaryKey, InvalidIndexDeclaration, DuplicateColumnName,
         InvalidKeyDeclaration,
         NoInsertableColumns, NoUpdatableColumns, UnsupportedTimestampType, NotMappedConflict,
         ConverterOwnedJsonConflict,
         BulkUpdateBatchOnVersionedEntity, JoinReferencesUnregisteredEntity, SelectProjectionWithToList,
         SaveWithConcurrencyToken, SaveWithSecondaryUniqueIndex,
         KeyWithNonDefaultValue, ConcurrencyCheckWithIgnoreOnInsert, NullableContextDisabled,
         RequiredWithNullableAnnotation, TenantColumnNullable,
         TimestampComputedConflict, UnsafeIdentifierName, InvalidComputedExpression,
         DefaultValueConflicts, InvalidDefaultValueExpression,
         ProjectionTableConflict, ProjectionOwnedJsonUnsupported,
         InvalidColumnSchemaArgs,
         IndexNameTooLong, StoreAsMisuse, KeyPreventIdReuseWithoutAutoIncrement,
         MySqlIndexColumnTooLong, ComputedAutoIncrementConflict, MySqlIndexColumnMissingLength,
         ChainedResultDiscarded, SelectPreviewOnly, CompileSqlLiteralInvalid, UnknownForeignKeyColumn,
         EnumColumnMissingStoreAs, ProjectionConstructorInvalid];

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "Roslyn 分析器的 Initialize 是注册调度中心——多个 RegisterSymbolAction/SyntaxNodeAction "
            + "串行注册不可避免。每个 lambda 已被拆到独立静态方法（AnalyzeEntityDiagnostics 等）；"
            + "Initialize 体的复杂度来自诊断注册数量本身，进一步拆分会损害可读性。")]
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        // G-03（2026-12-04）：实体诊断的两个 NamedType 回调合并为单次遍历——原先
        // PALORM001 的独立 RegisterSymbolAction 与 CompilationStartAction 内的实体诊断
        // 各跑一遍类型检查（各取一次 [Table] 特性、各做一次 IsSupportedEntity）。
        // 现统一在下方 CompilationStartAction 回调内先分派类型级（PALORM001/019/022）
        // 再分派实体级诊断；诊断集合与严重度逐条不变。

        // R1（v6.0）：[Projection] 类型专属检查——PALORM049（×[Table] 互斥）与
        // PALORM050（属性 [OwnedJson] 禁止）。与实体诊断分离注册（投影无 [Table]，
        // 不进 AnalyzeEntityDiagnostics 的管线）。
        // E6-02（2026-11-24）：[Projection] 的 AttributeUsage 明示允许 Class | Struct，
        // 且 Core 有 [Projection] struct 的零堆物化路径（StructProjectionTests）——
        // 旧注册只取 TypeKind.Class，struct 投影的这两条诊断静默漏报。
        context.RegisterSymbolAction(ctx =>
        {
            if (ctx.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type
                || !type.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Projection)))
                return;
            CheckProjectionDiagnostics(ctx, type);
        }, SymbolKind.NamedType);

        // PALORM001/002/003/004/...：实体级验证
        // ITM-590: 通过 CompilationStartAction 注册，让 assemblyTables 缓存跨类型复用
        // （此前每类型 SymbolAction 各自 lazy 收集一次，O(N) 实体 × O(N) 扫描 = O(N²)）。
        context.RegisterCompilationStartAction(startContext =>
        {
            // 2026-10-22 终审 P2-7：列/表引用的名字比较按目标方言——PG 引号标识符大小写敏感，
            // 目标含 PG 时用 Ordinal；仅 MySQL/SQLite 时保持 OrdinalIgnoreCase（其标识符不敏感）。
            DialectSelection dialects = DialectSelection.Parse(
                startContext.Options.AnalyzerConfigOptionsProvider.GlobalOptions
                    .TryGetValue("build_property.PalORMTargetDialects", out string? configuredDialects)
                    ? configuredDialects : null);
            StringComparer identifierComparer = dialects.PostgreSql
                ? StringComparer.Ordinal
                : StringComparer.OrdinalIgnoreCase;
            HashSet<string>? assemblyTables = null;
            // G14：表名 → 列名集（外键被引用列校验；与 assemblyTables 同生命周期惰性构建）
            Dictionary<string, HashSet<string>>? assemblyColumns = null;
            // C04（2026-12-12 缺陷 8）：索引名 → 首个声明实体（跨实体重名检测的懒构建映射）
            Dictionary<string, string>? assemblyIndexOwners = null;
            // G11：属性级检查的编译级去重集合（闭包持有，随编译生命周期回收）
            var analyzedProperties = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            startContext.RegisterSymbolAction(ctx =>
            {
                if (ctx.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type) return;
                var tableAttribute = type.GetAttributes().FirstOrDefault(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));
                if (tableAttribute is null) return;
                // G-03：单次遍历——类型级诊断先行（原独立回调只对 IsSupportedEntity 为真的
                // 实体执行 AnalyzePrimaryKey，此处保持同一门控），随后实体级诊断（含
                // PALORM015 不支持声明的上报）。
                bool isSupported = SourceGenerationValidation.IsSupportedEntity(type);
                if (isSupported)
                {
                    AnalyzePrimaryKey(ctx, type);
                    CheckCrossEntityIndexNames(ctx, type, ref assemblyIndexOwners, identifierComparer);
                }
                AnalyzeEntityDiagnostics(ctx, type, isSupported, ref assemblyTables, ref assemblyColumns, identifierComparer, dialects, analyzedProperties);
            }, SymbolKind.NamedType);
        });

        // PALORM005 + PALORM031/032/Select 共用一次注册（审计 GEN-015：原两处对同一
        // SyntaxKind 各注册一个回调，全编译每个调用表达式跑两遍回调；名字集互斥，合并后
        // 单回调按方法名分派，行为不变——005 保持"语法圈检查先行"（ITM-634）口径）。
        context.RegisterSyntaxNodeAction(ctx =>
        {
            var invocation = (InvocationExpressionSyntax)ctx.Node;
            MemberAccessExpressionSyntax? ma;
            string methodName;
            if (invocation.Expression is MemberAccessExpressionSyntax access)
            {
                ma = access;
                methodName = access.Name.Identifier.Text;
            }
            else if (invocation.Expression is MemberBindingExpressionSyntax binding)
            {
                // 条件访问 session?.Compile<T>(...) 的表达式是 MemberBinding，不是 MemberAccess。
                // 此前整条回调直接返回，063 漏检；这里只补 Compile 的检查，其余诊断的既有
                // 条件访问漏报不在本次范围（避免把 null 接收者传进需要 ma 的检查方法）。
                ma = null;
                methodName = binding.Name.Identifier.Text;
            }
            else
            {
                return;
            }

            if (ma is null)
            {
                if (methodName == "Compile")
                    CheckCompileSqlLiteral(ctx, invocation);
                return;
            }

            // PALORM005: N+1 检测 — 循环中 From<T>() / ORM 调用
            // ITM-574：语义模型确认接收者/方法归属 PalORM 后才报（语法名匹配会误报
            // EF Core/MongoDB 等第三方库的同名方法，TreatWarningsAsErrors 项目直接阻断）。
            // ITM-634：绝大多数调用不在循环内——纯语法的循环检查先于昂贵的语义确认。
            if (IsPalORMQueryMethod(methodName))
            {
                // SaveAsync 同时属 N+1 白名单，而本分支末尾无条件 return——054 的检查必须放在这里，
                // 否则永远走不到下面的 switch。
                if (methodName == "SaveAsync")
                {
                    CheckSaveWithConcurrencyToken(ctx, ma, invocation);
                    CheckSaveWithSecondaryUniqueIndex(ctx, invocation);   // C02：PALORM065
                }

                if (TryFindEnclosingLoop(invocation) is { } loopLocation
                    && IsPalORMInvocation(ctx, invocation))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(NPlusOneDetected, loopLocation));
                }
                return;
            }

            // PALORM031: BulkUpdateSetBasedAsync<T> 对 [ConcurrencyCheck] 实体调用——必崩
            // PALORM032: Include/Join/ThenInclude 引用未注册实体
            switch (methodName)
            {
                case "BulkUpdateSetBasedAsync":
                    CheckBulkUpdateBatchConcurrency(ctx, ma, invocation);
                    break;
                case "Include" or "InnerJoin" or "LeftJoin" or "RightJoin" or "ThenInclude"
                    or "JoinRelated" or "ThenJoinRelated":
                    CheckJoinUnregisteredEntity(ctx, ma, invocation, methodName);
                    break;
                case "Select":
                    CheckSelectProjection(ctx, ma, invocation);
                    break;
                case "Compile":
                    CheckCompileSqlLiteral(ctx, invocation);
                    break;
            }
        }, SyntaxKind.InvocationExpression);

        // PALORM059/060（API-02）：链式返回值丢弃与 Select 预览语义。走操作树：
        // IExpressionStatementOperation 的父节点即"调用结果被丢弃"的精确判据，
        // 链式调用（父节点是 Invocation）天然不触发。两条规则都限定
        // ContainingAssembly == PalORM.Core——用户自定义的 QueryBuilder<T> 扩展方法
        // 不在本程序集，天然豁免（方案 §5.2 风险条款）。
        context.RegisterOperationAction(ctx =>
        {
            if (ctx.Operation is not IInvocationOperation invocation) return;
            IMethodSymbol method = invocation.TargetMethod;
            if (!IsCoreQueryBuilderChainMethod(method)) return;

            // Select 走 PALORM060 的专用消息；不重复报 059（同一调用点只出一条诊断）。
            if (method.Name == "Select")
            {
                ctx.ReportDiagnostic(Diagnostic.Create(SelectPreviewOnly, invocation.Syntax.GetLocation()));
                return;
            }

            // 语法层判据：只有真正的语句位置（InvocationExpressionSyntax.Parent ==
            // ExpressionStatementSyntax）才算丢弃。不用 IExpressionStatementOperation——
            // 实测表达式 lambda（如 Throws<T>(() => builder.ForUpdate())）会在操作树里
            // 被表示为隐式表达式语句，误报（AotTest/Program.cs 探针命中）。
            // B 语义判据（2026-12-05 A/B 实测定案）：接收者是变量/参数/字段/this 时，
            // 链式调用按 ref 修改接收者，语句实际生效（b.Where(x); 改变了 b）——不报；
            // 属性 getter 返回副本、临时表达式（From<T>() 调用/new/条件）不生效——报。
            if (invocation.Syntax.Parent is ExpressionStatementSyntax
                && !IsEffectiveReceiver(invocation.Instance))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    ChainedResultDiscarded, invocation.Syntax.GetLocation(), method.Name));
            }
        }, OperationKind.Invocation);
    }

    /// <summary>PALORM059 的有效接收者判定（B 语义）：变量/参数/字段/this 上的调用按引用传
    /// 接收者并实际生效；属性（getter 返回副本）与临时表达式不生效。
    /// <para>已知边界：<c>ref</c> 局部变量走 <see cref="ILocalReferenceOperation"/> 同样判为有效；
    /// 元组/解构产生的隐藏成员访问不在常见用法内，判为无效属于保守方向（宁可漏报不改语义）。</para></summary>
    private static bool IsEffectiveReceiver(IOperation? instance) => instance switch
    {
        ILocalReferenceOperation => true,
        IParameterReferenceOperation => true,
        IFieldReferenceOperation => true,
        IInstanceReferenceOperation => true,
        _ => false,
    };

    /// <summary>PALORM059/060 的目标判定：PalORM.Core 定义、返回 <c>PalORM.QueryBuilder&lt;T&gt;</c>
    /// 的公开实例方法。扩展方法（如 <c>ToSql</c>/终结符）返回类型不同，不在判定面内。</summary>
    private static bool IsCoreQueryBuilderChainMethod(IMethodSymbol method)
    {
        if (method.ContainingAssembly?.Name != "PalORM.Core") return false;
        return method.ReturnType is INamedTypeSymbol { Name: "QueryBuilder", Arity: 1 } named
            && named.ContainingNamespace?.ToDisplayString() == "PalORM";
    }

    /// <summary>PALORM031：BulkUpdateBatchAsync&lt;T&gt; 调用，T 含 [ConcurrencyCheck] 属性。</summary>
    private static void CheckBulkUpdateBatchConcurrency(
        SyntaxNodeAnalysisContext ctx, MemberAccessExpressionSyntax ma, InvocationExpressionSyntax invocation)
    {
        // ITM-716(r20)：补 PalORM 归属确认——原仅按方法名分派，消费者同时引用 EF Core/MongoDB
        // 时同名方法（如第三个库的 BulkUpdateBatchAsync）会误报。与 PALORM005/033 同口径
        //（`IsPalORMInvocation` 的中文语义即"排除同名外部方法"）。
        if (!IsPalORMInvocation(ctx, invocation)) return;
        // ITM-614：语义层取泛型实参（IMethodSymbol.TypeArguments）——推断式调用
        // （session.BulkUpdateBatchAsync(list)）的 ma.Name 是 IdentifierNameSyntax 而非
        // GenericNameSyntax，语法层判定漏报（探针实证，AnalyzerDiagnosticsTests 推断式用例）。
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol { IsGenericMethod: true } method)
            return;
        if (method.TypeArguments.Length < 1) return;
        if (method.TypeArguments[0] is not INamedTypeSymbol entityType) return;

        bool hasConcurrency = SourceGenerationValidation.EnumerateMappedProperties(entityType)
            .Any(p => p.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ConcurrencyCheck)));
        if (hasConcurrency)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(BulkUpdateBatchOnVersionedEntity,
                invocation.GetLocation(), entityType.Name));
        }
    }

    /// <summary>PALORM054：SaveAsync&lt;T&gt; 调用，T 含 [ConcurrencyCheck] 属性。
    /// <para>与 <see cref="CheckBulkUpdateBatchConcurrency"/> 同构：PalORM 归属确认 + 语义层取泛型实参
    /// （覆盖推断式调用）。差别在严重度——UPSERT 的乐观锁缺口在所有方言上都成立，取 Error。</para></summary>
    private static void CheckSaveWithConcurrencyToken(
        SyntaxNodeAnalysisContext ctx, MemberAccessExpressionSyntax ma, InvocationExpressionSyntax invocation)
    {
        if (!IsPalORMInvocation(ctx, invocation)) return;
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol { IsGenericMethod: true } method)
            return;
        if (method.TypeArguments.Length < 1) return;
        if (method.TypeArguments[0] is not INamedTypeSymbol entityType) return;

        bool hasConcurrency = SourceGenerationValidation.EnumerateMappedProperties(entityType)
            .Any(p => p.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ConcurrencyCheck)));
        if (hasConcurrency)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(
                SaveWithConcurrencyToken, invocation.GetLocation(), entityType.Name));
        }
    }

    /// <summary>C02（2026-12-12 全量重读审计缺陷 3）：SaveAsync 的 UPSERT 在实体带非主键唯一
    /// 索引时三方言语义分裂——MySQL 的 ON DUPLICATE KEY UPDATE 命中任意唯一键（更新主键不同的
    /// 既有行），PG/SQLite 只处理主键冲突并抛唯一约束异常。分析器无 Provider 信息，Warning 提示。
    /// <para>判定面：[Unique] 列（非 [Key]）与 [Index(..., Unique = true)]（列集不含主键列）。</para></summary>
    private static void CheckSaveWithSecondaryUniqueIndex(
        SyntaxNodeAnalysisContext ctx, InvocationExpressionSyntax invocation)
    {
        if (!IsPalORMInvocation(ctx, invocation)) return;
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol { IsGenericMethod: true } method)
            return;
        if (method.TypeArguments.Length < 1 || method.TypeArguments[0] is not INamedTypeSymbol entityType)
            return;

        var keyColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasSecondaryUniqueColumn = false;
        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(entityType))
        {
            bool isKey = property.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Key));
            if (isKey)
            {
                keyColumns.Add(GetMappedColumnName(property));
                continue;
            }
            if (property.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Unique)))
            {
                hasSecondaryUniqueColumn = true;
            }
        }
        bool hasSecondaryUniqueIndex = entityType.GetAttributes()
            .Where(attribute => SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Index))
            .Any(attribute => attribute.ConstructorArguments.Length >= 2
                && attribute.NamedArguments.Any(static na => na.Key == "Unique" && na.Value.Value is true)
                && attribute.ConstructorArguments[1].Values.Any(
                    static value => value.Value is string column && column.Length > 0)
                && attribute.ConstructorArguments[1].Values.Any(value =>
                    value.Value is string column && !keyColumns.Contains(column)));
        if (!hasSecondaryUniqueColumn && !hasSecondaryUniqueIndex) return;

        ctx.ReportDiagnostic(Diagnostic.Create(
            SaveWithSecondaryUniqueIndex, invocation.GetLocation(), entityType.Name));
    }

    /// <summary>C02：属性的映射列名——[Column] 首个构造参数优先，否则属性名（与生成器同口径）。</summary>
    private static string GetMappedColumnName(IPropertySymbol property)
    {
        AttributeData? columnAttribute = property.GetAttributes().FirstOrDefault(attribute =>
            SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Column));
        return columnAttribute is { ConstructorArguments.Length: >= 1 }
            && columnAttribute.ConstructorArguments[0].Value is string name && name.Length > 0
            ? name
            : property.Name;
    }

    /// <summary>C04（2026-12-12 全量重读审计缺陷 8）：跨实体索引名唯一性——PG 的索引名在
    /// schema 内唯一、SQLite 在库内唯一，两个实体声明同名索引时后建的 CREATE INDEX 被
    /// IsDuplicateSchemaObject 当幂等跳过，索引静默缺失（迁移本身返回成功）。MySQL 的索引名
    /// 只在表内唯一，跨表可重名——本诊断按最严格方言口径报 PALORM020，消息写明方言差异。
    /// <para>映射由闭包持有、首次检查时全编译懒构建（与 assemblyTables 同模式）；
    /// 同一实体内重名由既有 ValidateIndexAttributes 报告。</para></summary>
    private static void CheckCrossEntityIndexNames(
        SymbolAnalysisContext ctx, INamedTypeSymbol type,
        ref Dictionary<string, string>? owners, StringComparer comparer)
    {
        owners ??= BuildIndexOwnerMap(ctx.Compilation, comparer);
        string self = type.ToDisplayString();
        foreach (AttributeData indexAttr in type.GetAttributes().Where(attribute =>
            SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Index)))
        {
            if (indexAttr.ConstructorArguments.Length < 2
                || indexAttr.ConstructorArguments[0].Value is not string indexName
                || string.IsNullOrWhiteSpace(indexName))
            {
                continue;
            }
            if (!owners.TryGetValue(indexName, out string? owner)
                || string.Equals(owner, self, StringComparison.Ordinal))
            {
                continue;
            }
            var location = indexAttr.ApplicationSyntaxReference?.GetSyntax(ctx.CancellationToken).GetLocation()
                ?? type.Locations[0];
            ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration, location, type.Name,
                $"index name '{indexName}' is already declared on entity '{owner}'; PostgreSQL and SQLite "
                + "require schema-wide unique index names, so the later CREATE INDEX would be skipped as a "
                + "duplicate object (MySQL allows per-table reuse)"));
        }
    }

    /// <summary>C04：全编译索引名 → 首个声明实体（按目标方言比较器）。只收 [Index] 显式名；
    /// [Unique] 的派生名含表名（ux_{table}_{column}），跨实体天然唯一。</summary>
    private static Dictionary<string, string> BuildIndexOwnerMap(Compilation compilation, StringComparer comparer)
    {
        var owners = new Dictionary<string, string>(comparer);
        foreach (ISymbol symbol in compilation.GetSymbolsWithName(static _ => true, SymbolFilter.Type))
        {
            if (symbol is not INamedTypeSymbol entity)
            {
                continue;
            }
            if (!entity.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Table)))
            {
                continue;
            }
            string owner = entity.ToDisplayString();
            foreach (AttributeData indexAttr in entity.GetAttributes().Where(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Index)))
            {
                if (indexAttr.ConstructorArguments.Length < 2
                    || indexAttr.ConstructorArguments[0].Value is not string indexName
                    || string.IsNullOrWhiteSpace(indexName))
                {
                    continue;
                }
                if (!owners.ContainsKey(indexName))
                {
                    owners.Add(indexName, owner);
                }
            }
        }
        return owners;
    }

    /// <summary>PALORM032：Include&lt;TChild&gt;/InnerJoin&lt;TJoin&gt; 等引用未注册实体。</summary>
    private static void CheckJoinUnregisteredEntity(
        SyntaxNodeAnalysisContext ctx, MemberAccessExpressionSyntax ma,
        InvocationExpressionSyntax invocation, string methodName)
    {
        // ITM-716(r20)：补 PalORM 归属确认——EF Core 的 Include/ThenInclude 与 PalORM 同名，
        // 消费者同时引用两者时会对 EF Core 的 `db.Blogs.Include(b => b.Posts)` 误报
        //（Blog 无 [Table]）。与 PALORM005/033 同口径。
        if (!IsPalORMInvocation(ctx, invocation)) return;
        // ITM-614：同 CheckBulkUpdateBatchConcurrency——语义层 TypeArguments 覆盖推断式调用
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol { IsGenericMethod: true } method)
            return;
        if (method.TypeArguments.Length < 1) return;
        if (method.TypeArguments[0] is not INamedTypeSymbol entityType) return;

        bool hasTable = entityType.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));
        if (!hasTable)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(JoinReferencesUnregisteredEntity,
                invocation.GetLocation(), entityType.Name, methodName));
        }
    }

    /// <summary>PALORM033：Select(projection) 后接 ToListAsync/FirstAsync——运行期必崩。
    /// 策略：同一符号（ISymbol）的 builder 变量上 Select 后跟 To/First/Single 调用。
    /// <para><b>ITM-717(r20)</b>：原按"同名标识符 + 后 5 条语句"匹配，不识别重赋值——
    /// <c>b.Select(...); b = session.From&lt;E&gt;(); await b.ToListAsync();</c> 会对第二个
    /// builder（无投影、运行正常）误报 Error 阻断编译。现改为按符号比对，且区间内若发生
    /// 对同一符号的重赋值即放弃报告（无法确认终端调用属于同一 builder）。</para>
    /// <para>已知限制：仅覆盖多语句模式（builder.Select(...); builder.ToListAsync();），
    /// 链式调用（session.From&lt;T&gt;().Select(...).ToListAsync()）不报告——
    /// 因 ma.Expression 是 InvocationExpressionSyntax 不是 IdentifierNameSyntax。
    /// 链式追踪复杂度高且易误报，留作未来增强。</para></summary>
    private static void CheckSelectProjection(
        SyntaxNodeAnalysisContext ctx, MemberAccessExpressionSyntax ma, InvocationExpressionSyntax invocation)
    {
        // ITM-634：语法预筛先行（零成本）——GetSymbolInfo 语义查询原在其后，全项目每个
        // Select 调用（含 LINQ Select）都白付一次语义解析。
        if (ma.Expression is not IdentifierNameSyntax varRef) return;

        // E26（2026-10-12 审读重排）：纯语法终端扫描先行——绝大多数 Select 调用（LINQ）的
        // 5 语句窗口内不存在同标识符的 ToListAsync/FirstAsync/SingleAsync 终端，此前每个
        // Select 都先付 GetSymbolInfo(invocation) + 接收者符号解析。窗口内无文本级终端候选
        // 即返回（语义查询全程不发生）；命中候选后才做语义确认，诊断行为与原实现一致。

        // 向后扫描：同一语句块内后续是否存在同标识符的终端调用（文本级候选）
        SyntaxNode? parent = invocation.Parent;
        while (parent is not null and not BlockSyntax and not StatementSyntax)
            parent = parent.Parent;
        if (parent is not ExpressionStatementSyntax currentStmt) return;

        string receiverName = varRef.Identifier.Text;
        SyntaxNode? sibling = currentStmt;
        int scanned = 0;
        StatementSyntax? terminalStmt = null;
        bool reassignmentCandidate = false;
        while (sibling is not null && scanned < 5)
        {
            scanned++;
            sibling = sibling.Parent?.ChildNodes()
                .FirstOrDefault(n => n.SpanStart > sibling.SpanStart);
            if (sibling is null) break;
            // M14（2026-12-03）：遇 LocalDeclarationStatementSyntax（如 var rows = await q.ToListAsync();）
            // 同样扫描终端调用与重赋值，不再直接 break 漏报 PALORM033。
            if (sibling is not ExpressionStatementSyntax and not LocalDeclarationStatementSyntax) break;

            if (!reassignmentCandidate)
            {
                foreach (AssignmentExpressionSyntax assignment in sibling.DescendantNodes()
                             .OfType<AssignmentExpressionSyntax>())
                {
                    if (assignment.Left is IdentifierNameSyntax assigned
                        && assigned.Identifier.Text == receiverName)
                    {
                        reassignmentCandidate = true;
                        break;
                    }
                }
            }

            if (terminalStmt is null)
            {
                foreach (MemberAccessExpressionSyntax member in sibling.DescendantNodes()
                             .OfType<MemberAccessExpressionSyntax>())
                {
                    if (member.Expression is IdentifierNameSyntax id
                        && id.Identifier.Text == receiverName
                        && member.Name.Identifier.Text is "ToListAsync" or "FirstAsync" or "SingleAsync" or "ToPageAsync")
                    {
                        terminalStmt = sibling as StatementSyntax;
                        break;
                    }
                }
            }

            if (terminalStmt is not null) break;
        }

        // 窗口内无终端候选：与原实现同样不报告，但零语义查询（E26 的收益主体）
        if (terminalStmt is null) return;

        // ── 语义确认（仅候选存在时）──
        // Select 必须属于 PalORM——从 QueryBuilder<T> 类型
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol methodSymbol
            || methodSymbol.ContainingType?.Name is not ("QueryBuilder" or "QueryBuilder`1")
            || methodSymbol.ContainingNamespace?.ToDisplayString() is not { } ns
            || !(ns == "PalORM" || ns.StartsWith("PalORM.", StringComparison.Ordinal)))  // ITM-649(r4)：点边界，防 PalORMFoo 穿透（对齐同文件 032 判据）
            return;

        // ITM-717：按符号（非同名）追踪 Select 的接收者——变量重赋值后符号相同，
        // 故另需检测区间内重赋值（见下）。
        ISymbol? selectReceiver = ctx.SemanticModel.GetSymbolInfo(varRef, ctx.CancellationToken).Symbol;
        if (selectReceiver is null) return;

        // 重赋值确认：文本级候选（终端语句及之前）经符号级核实——同文本不同符号（遮蔽的
        // 同名局部变量）不构成放弃条件，与原实现的符号级判定一致。
        if (reassignmentCandidate)
        {
            for (SyntaxNode? node = currentStmt; node is not null;)
            {
                if (node is ExpressionStatementSyntax stmt)
                {
                    foreach (AssignmentExpressionSyntax assignment in stmt.DescendantNodes()
                                 .OfType<AssignmentExpressionSyntax>())
                    {
                        if (assignment.Left is IdentifierNameSyntax assigned
                            && SymbolEqualityComparer.Default.Equals(
                                ctx.SemanticModel.GetSymbolInfo(assigned, ctx.CancellationToken).Symbol,
                                selectReceiver))
                            return;
                    }
                }
                if (ReferenceEquals(node, terminalStmt)) break;
                node = node.Parent?.ChildNodes().FirstOrDefault(n => n.SpanStart > node.SpanStart);
            }
        }

        // 终端确认：候选语句内的终端调用标识符符号与接收者一致
        foreach (MemberAccessExpressionSyntax member in terminalStmt.DescendantNodes()
                     .OfType<MemberAccessExpressionSyntax>())
        {
            if (member.Expression is IdentifierNameSyntax id
                && member.Name.Identifier.Text is "ToListAsync" or "FirstAsync" or "SingleAsync" or "ToPageAsync"
                && SymbolEqualityComparer.Default.Equals(
                    ctx.SemanticModel.GetSymbolInfo(id, ctx.CancellationToken).Symbol, selectReceiver))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(SelectProjectionWithToList, invocation.GetLocation()));
                return;
            }
        }
    }

    /// <summary>PALORM063（方案 §5.5）：Compile&lt;T&gt; 第一个实参的常量 SQL 形态检查。
    /// 只认 PalORM.Core 的 DataSession&lt;TProvider&gt;.Compile&lt;T&gt;——扩展方法/同名方法
    /// 由 ContainingAssembly 与参数名双重限定。Provider 从类型实参推断；自定义 IDbProvider
    /// 或无法解析时跳过（fail-open），不对未知方言做判定。</summary>
    private static void CheckCompileSqlLiteral(
        SyntaxNodeAnalysisContext ctx, InvocationExpressionSyntax invocation)
    {
        if (invocation.ArgumentList.Arguments.Count == 0) return;
        if (!IsSqlChecksEnabled(ctx)) return;

        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
            is not IMethodSymbol method
            || method.Name != "Compile"
            || method.Arity != 1
            || method.ContainingAssembly?.Name != "PalORM.Core"
            || method.ContainingType is not { Name: "DataSession", Arity: 1 } containing
            || containing.TypeArguments.Length != 1
            || method.Parameters.Length == 0
            || method.Parameters[0].Name != "sql")
            return;

        string? provider = containing.TypeArguments[0] switch
        {
            { Name: "SqliteProvider", ContainingNamespace: { } ns } when ns.ToDisplayString() == "PalORM.Sqlite" => "sqlite",
            { Name: "MySqlProvider", ContainingNamespace: { } ns } when ns.ToDisplayString() == "PalORM.MySql" => "mysql",
            { Name: "PostgreSqlProvider", ContainingNamespace: { } ns } when ns.ToDisplayString() == "PalORM.PostgreSql" => "pg",
            _ => null,
        };
        if (provider is null) return;

        // 命名实参（sql: "..."）时按参数名定位；否则取第一个位置实参。
        ArgumentSyntax? sqlArgument = null;
        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
        {
            if (argument.NameColon is { } nameColon)
            {
                if (nameColon.Name.Identifier.Text == "sql")
                    sqlArgument = argument;
            }
            else
            {
                sqlArgument ??= argument;
            }
        }
        if (sqlArgument is null) return;

        Microsoft.CodeAnalysis.Optional<object?> constant =
            ctx.SemanticModel.GetConstantValue(sqlArgument.Expression, ctx.CancellationToken);
        if (!constant.HasValue || constant.Value is not string sql || sql.Length == 0)
            return;  // 插值串/运行期变量/空串：编译期不可知或 Core 运行期自会拒绝

        foreach (SqlLexicalValidator.SqlIssue issue in
            SqlLexicalValidator.Validate(sql, provider, lineMap: null))
        {
            string detail = "line " + (issue.SourceLine + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", column " + (issue.SourceColumn + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ": " + issue.Message;
            ctx.ReportDiagnostic(Diagnostic.Create(
                CompileSqlLiteralInvalid, sqlArgument.Expression.GetLocation(), detail));
        }
    }

    /// <summary>方案 §4.8：build_property.PalORMSqlChecks = off 时分析器侧同样关闭词法检查；
    /// 未声明或未知值按开启处理（拼错开关名不应静默关闭检查）。</summary>
    private static bool IsSqlChecksEnabled(SyntaxNodeAnalysisContext ctx)
        => !ctx.Options.AnalyzerConfigOptionsProvider.GlobalOptions
                .TryGetValue("build_property.PalORMSqlChecks", out string? value)
            || value is null
            || !string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>判断方法名是否为 PalORM N+1 检测目标的查询方法。
    /// F1 修复：原清单遗漏 Bulk/Save/Get——循环内 BulkInsertAsync/SaveAsync/GetAsync 是典型 N+1。
    /// 不加 BulkUpdateBatchAsync（本身批量，循环内分批合理）、SeedAsync（启动期一次性）。</summary>
    private static bool IsPalORMQueryMethod(string methodName)
        => methodName is "From" or "InsertAsync" or "UpdateAsync" or "DeleteAsync"
            or "ToListAsync" or "FirstAsync" or "SingleAsync"
            or "SaveAsync" or "GetAsync" or "GetAllAsync"
            or "BulkInsertAsync" or "BulkUpdateAsync" or "BulkDeleteAsync" or "BulkMergeAsync";

    /// <summary>语义模型确认方法归属 PalORM 命名空间（ITM-574：避免误报 EF Core/MongoDB 等同名方法）。</summary>
    private static bool IsPalORMInvocation(SyntaxNodeAnalysisContext ctx, InvocationExpressionSyntax invocation)
    {
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol
                is not IMethodSymbol methodSymbol
            || methodSymbol.ContainingNamespace?.ToDisplayString() is not { } containingNs)
            return false;
        return containingNs == "PalORM"
            || containingNs.StartsWith("PalORM.", StringComparison.Ordinal);
    }

    /// <summary>向上查找最近的循环语法节点；遇到函数边界（lambda/局部函数/匿名方法）停止。
    /// 返回循环内首次调用点的 Location；不在循环内返回 null。
    /// ITM-574：循环体内定义、循环外执行的 lambda/局部函数不是 N+1。</summary>
    private static Location? TryFindEnclosingLoop(InvocationExpressionSyntax invocation)
    {
        SyntaxNode? parent = invocation.Parent;
        while (parent is not null)
        {
            if (parent is LambdaExpressionSyntax or LocalFunctionStatementSyntax
                or AnonymousMethodExpressionSyntax)
                return null;  // 函数边界——非 N+1
            if (parent is ForStatementSyntax or ForEachStatementSyntax
                or WhileStatementSyntax or DoStatementSyntax)
                return invocation.GetLocation();
            parent = parent.Parent;
        }
        return null;
    }

    /// <summary>分类主键声明的合法性。返回 null 表示通过；否则返回诊断 reason（ITM-589）。
    /// 顺序优先级：setter 可写性 &gt; 类型非 Nullable &gt; 显式 AutoIncrement=true 的类型匹配。
    /// F03（2026-12-25）：第三分支只对显式 <c>AutoIncrement = true</c> 生效——裸 [Key] 非整型
    /// 主键由生成器真源按应用赋值键处理（<see cref="TableModel"/> 的 isAutoIncrement 仅 int/long）。</summary>
    private static string? ClassifyKeyValidity(IPropertySymbol key, bool explicitlyAutoIncrementTrue)
    {
        if (key.SetMethod is null or { IsInitOnly: true })
            return "has an init-only or missing setter (generated ID backfill requires a writable setter)";

        if (key.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return "is a nullable value type (generated key binding cannot compile)";

        if (explicitlyAutoIncrementTrue
            && key.Type.SpecialType is not (SpecialType.System_Int64 or SpecialType.System_Int32))
        {
            return $"declares [Key(AutoIncrement = true)] but type is '{key.Type.Name}' — "
                + "only int/long keys support auto-increment; "
                + "use [Key(AutoIncrement = false)] for application-assigned keys (snowflake/Guid/string)";
        }

        return null;
    }

    /// <summary>PALORM001/019/022 主键诊断调度。
    /// ITM-559：计数走基类链——只查声明成员会对"基类声明 [Key]"的实体误报"无 [Key]"。
    /// ITM-614：reason 链按 init-only → nullable value type → 显式 AutoIncrement=true 配非 int/long 三分支首中即报。
    /// F03（2026-12-25）：三态判定——仅显式 <c>AutoIncrement = true</c> 且非 int/long 才报；
    /// 裸 [Key] 的 Guid/string 主键不报（与生成器 TableModel.isAutoIncrement 真源一致）。</summary>
    private static void AnalyzePrimaryKey(SymbolAnalysisContext ctx, INamedTypeSymbol type)
    {
        List<IPropertySymbol> keyProperties = SourceGenerationValidation
            .EnumerateMappedProperties(type)
            .Where(static property => property.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Key)))  // ITM-512
            .ToList();

        if (keyProperties.Count == 0)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(MissingPrimaryKey, type.Locations[0], type.Name));
            return;
        }

        // PALORM019: 复合主键——BindDelete 单 key 语义无法表达，明确拒绝（ITM-311）
        if (keyProperties.Count > 1)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(CompositePrimaryKey, type.Locations[0], type.Name, keyProperties.Count));
            return;
        }

        // PALORM022（ITM-560/561）: 生成器 CanGenerateEntity 会静默跳过的主键形态在此定位报错。
        IPropertySymbol key = keyProperties[0];
        // ITM-589 → F03 三态：AutoIncrement 有「未写 / 显式 false / 显式 true」三态；
        // 用户显式要求自增（AutoIncrement = true）而类型非 int/long 时，TableModel.isAutoIncrement
        // 会静默忽略意图——编译期拒绝。未写的裸 [Key] 非整型键是合法应用赋值键，不报。
        AttributeData? keyAttr = key.GetAttributes()
            .FirstOrDefault(static a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        bool explicitlyAutoIncrementTrue = keyAttr?.NamedArguments
            .Any(static na => na.Key == "AutoIncrement" && na.Value.Value is true) is true;
        string? reason = ClassifyKeyValidity(key, explicitlyAutoIncrementTrue);
        if (reason is not null)
            ctx.ReportDiagnostic(Diagnostic.Create(InvalidKeyDeclaration,
                key.Locations.FirstOrDefault() ?? type.Locations[0], key.Name, type.Name, reason));
    }

    /// <summary>实体级诊断调度器——把原 CC 153 的巨型 lambda 拆分为按诊断规则分组的子方法。
    /// 子方法均为 static、各自处理一类诊断（PALORM002/003/004/014/017/018/019/020/021/022），
    /// 主方法只负责按"实体级 → 属性级"顺序调度。</summary>
    private static void AnalyzeEntityDiagnostics(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, bool isSupportedEntity,
        ref HashSet<string>? assemblyTables, ref Dictionary<string, HashSet<string>>? assemblyColumns,
        StringComparer identifierComparer,
        DialectSelection dialects, HashSet<ISymbol> analyzedProperties)
    {
        if (!isSupportedEntity)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(
                UnsupportedEntityDeclaration,
                type.Locations[0],
                type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            return;
        }

        // OPT-16（2026-12-03）：入口单次物化实体可映射属性列表与实体级特性列表，复用到所有子检查
        ImmutableArray<IPropertySymbol> mappedProperties =
            SourceGenerationValidation.EnumerateMappedProperties(type).ToImmutableArray();
        ImmutableArray<AttributeData> typeAttributes = type.GetAttributes();

        CheckIdentifierSafety(ctx, type);     // PALORM043（ITM-640 收口）
        CheckSoftDeleteColumn(ctx, type, mappedProperties);     // PALORM014
        CheckTenantColumn(ctx, type, mappedProperties);         // PALORM018
        CheckTenantColumnNullable(ctx, type, mappedProperties); // PALORM040
        ValidateIndexDeclarations(ctx, type, identifierComparer, dialects); // PALORM020/056
        CheckColumnUniqueness(ctx, type, mappedProperties);     // PALORM021
        CheckConcurrencyTokens(ctx, type, mappedProperties);    // PALORM013/012
        CheckInsertableColumns(ctx, type, mappedProperties);    // PALORM023
        CheckUpdatableColumns(ctx, type, mappedProperties);     // PALORM024
        CheckNullableContext(ctx, type, mappedProperties);      // PALORM036
        CheckEnumColumnStoreAs(ctx, type, mappedProperties);     // PALORM066
        CheckPropertyLevelDiagnostics(ctx, type, mappedProperties, ref assemblyTables, ref assemblyColumns, identifierComparer, analyzedProperties, dialects); // PALORM002/003/004/017/019/025/026/027/034/035/037
    }

    /// <summary>G06（2026-12-14 缺陷 19）：枚举列未声明 [Column(StoreAs = ...)]——默认字符串
    /// 存储（见 TableModel.TryResolveEnumStorage 的 `_ => AsString` 分支），提示显式声明。
    /// 可空枚举同判（UnwrapNullable）；无 [Column] 的属性由 PALORM002 处理，此处不重复。</summary>
    private static void CheckEnumColumnStoreAs(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        foreach (IPropertySymbol property in mappedProperties)
        {
            if (SourceGenerationValidation.UnwrapNullable(property.Type).TypeKind != TypeKind.Enum)
                continue;
            var columnAttr = property.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            if (columnAttr is null)
                continue;
            if (columnAttr.NamedArguments.Any(static na => na.Key == "StoreAs"))
                continue;
            ctx.ReportDiagnostic(Diagnostic.Create(
                EnumColumnMissingStoreAs,
                property.Locations.FirstOrDefault() ?? type.Locations[0],
                property.Name, type.Name));
        }
    }

    /// <summary>PALORM014：[SoftDelete] 实体必须映射 deleted_at 列。
    /// ITM-587：走基类链（与 TableModel.GetMappableProperties 口径一致）——派生类继承
    /// AuditBase 把 deleted_at 放基类时，type.GetMembers() 只查声明类型会误报。
    /// S-03：特性判定同样走基类链——基类标 [SoftDelete] 时派生实体必须过本检查
    /// （否则 TableModel 生成软删语义而分析器漏报缺列）。
    /// ITM-659：有效列名 = [Column] 值 ?? 属性名（与 TableModel.cs:52-53 同口径）——
    /// 属性名恰为 deleted_at 且无 [Column] 时同样满足运行时硬编码契约，不得误报。</summary>
    private static void CheckSoftDeleteColumn(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        bool isSoftDelete = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            type, PalORMAttributeNames.SoftDelete);
        if (!isSoftDelete) return;

        bool hasSoftDeleteColumn = mappedProperties.Any(property => HasColumnNamed(property, "deleted_at"));
        if (!hasSoftDeleteColumn)
            ctx.ReportDiagnostic(Diagnostic.Create(MissingSoftDeleteColumn, type.Locations[0], type.Name));
    }

    private static void CheckTenantColumn(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        // S-03：与 TableModel 同口径——基类标注 [TenantAware] 的派生实体同样要求 tenant_id 列。
        bool isTenantAware = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            type, PalORMAttributeNames.TenantAware);
        if (!isTenantAware) return;

        bool hasTenantColumn = mappedProperties.Any(property => HasColumnNamed(property, "tenant_id"));
        if (!hasTenantColumn)
            ctx.ReportDiagnostic(Diagnostic.Create(MissingTenantColumn, type.Locations[0], type.Name));
    }

    /// <summary>有效列名 = [Column] 显式名 ?? 属性名——与 TableModel.cs 的列名推导
    /// 单一口径（ITM-659：此前 PALORM014/018/040 只认 [Column] 显式名，属性名恰为
    /// deleted_at/tenant_id 时误报，且 PALORM040 安全守卫可被无 [Column] 形态绕过）。</summary>
    private static bool HasColumnNamed(IPropertySymbol property, string expected)
    {
        var columnAttr = property.GetAttributes().FirstOrDefault(attribute =>
            SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Column));  // ITM-512
        string effectiveColumnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
            ?? property.Name;
        return string.Equals(effectiveColumnName, expected, StringComparison.Ordinal);
    }

    /// <summary>PALORM040：[TenantAware] 实体的 tenant_id 列可空且无 [Required]。
    /// 租户隔离完全靠实体 tenant_id 值承载（DataSession.cs:356-359），NULL tenant_id 让跨租户数据可见。
    /// <para><b>ITM-718(r20) 判据收敛</b>：报告条件 = "该列在 DDL 层真的可为 NULL"，即
    /// <c>可空注解 &amp;&amp; 无 [Required]</c>。MigrationEmitter 的 NOT NULL 判据是
    /// <c>IsRequired || !IsNullable || IsPrimaryKey</c>——故非可空 NRT 的 <c>string</c> 与带
    /// <c>[Required]</c> 的可空列均落地 NOT NULL，DB 层不可能写入 NULL。原判据
    /// <c>可空注解 || (引用类型 &amp;&amp; 无 [Required])</c> 对"非可空 string 无 [Required]"
    /// 报 Error，与本方法注释及 MigrationEmitter 事实均矛盾（阻断合法代码）。</para></summary>
    private static void CheckTenantColumnNullable(
        SymbolAnalysisContext ctx, INamedTypeSymbol type,
        ImmutableArray<IPropertySymbol> mappedProperties)
    {
        // S-03：基类标注 [TenantAware] 的派生实体同口径过 NULL 守卫检查。
        bool isTenantAware = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            type, PalORMAttributeNames.TenantAware);
        if (!isTenantAware) return;

        foreach (IPropertySymbol property in mappedProperties)
        {
            // ITM-659：有效列名回退属性名——无 [Column] 的属性名 tenant_id 同样命中
            // PALORM040 判据，可空形态不得借"无显式 [Column]"绕过安全守卫。
            if (!HasColumnNamed(property, "tenant_id")) continue;

            // 可空注解：string?（Annotated）或 long?（Nullable<T>）——两者 DDL 才可能 NULL
            bool isNullableAnnotation = property.NullableAnnotation == NullableAnnotation.Annotated
                || property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
            bool hasRequired = property.GetAttributes().Any(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Required));

            // 仅当列真的可为 NULL（可空注解且无 [Required]）才报
            if (isNullableAnnotation && !hasRequired)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(TenantColumnNullable,
                    property.Locations.FirstOrDefault() ?? type.Locations[0],
                    property.Name, type.Name));
            }
            return;  // 只有一个 tenant_id 列
        }
    }

    /// <summary>PALORM036：实体处于 #nullable disable 上下文——RowFactoryEmitter 不生成 IsDBNull 守卫。
    /// 检测策略：编译期 Options.NullableContextOptions 未启用 Annotations 时报告（项目级注解上下文缺失）。
    /// 文件级 #nullable enable 在 SymbolAction 中无法可靠检测，退而检测项目级——绝大多数场景
    /// 项目级 NRT 状态决定文件级行为。</summary>
    private static void CheckNullableContext(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        if (ctx.Compilation is not CSharpCompilation csc) return;
        if ((csc.Options.NullableContextOptions & NullableContextOptions.Annotations) != 0) return;

        bool hasReferenceTypeProperty = mappedProperties.Any(static p => p.Type.IsReferenceType);
        if (!hasReferenceTypeProperty) return;

        ctx.ReportDiagnostic(Diagnostic.Create(NullableContextDisabled,
            type.Locations[0], type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void CheckInsertableColumns(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        bool hasInsertable = false;
        foreach (IPropertySymbol property in mappedProperties)
        {
            if (IsPropertyInsertable(property))
            {
                hasInsertable = true;
                break;
            }
        }
        // G10（2026-12-09，P2）：key-only 实体（全部映射属性都是主键）是产品有意支持的形态——
        // UPSERT 走幂等冲突分支、查询/批量读正常（TableModel 的 F14 实施结论）；无插入列
        // 不构成声明缺陷。R4 裁决 A：保留支持，PALORM023 放行；零列 INSERT 的运行期守卫保持。
        bool isKeyOnly = mappedProperties.Length > 0
            && mappedProperties.All(static property => IsPrimaryKey(property));
        if (!hasInsertable && !isKeyOnly)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(NoInsertableColumns,
                type.Locations[0], type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static void CheckUpdatableColumns(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        // S-03：基类标注 [TenantAware] 时租户列同样只读（与 TableModel 的列级 IsTenantColumn 同口径）。
        bool isTenantAware = SourceGenerationValidation.HasPalORMAttributeInHierarchy(
            type, PalORMAttributeNames.TenantAware);
        bool hasUpdatable = false;
        foreach (IPropertySymbol property in mappedProperties)
        {
            if (IsPrimaryKey(property)) continue;  // PK 是 WHERE 条件非 SET
            if (isTenantAware && HasColumnNamed(property, "tenant_id")) continue;  // 租户列只读
            if (IsPropertyUpdatable(property))
            {
                hasUpdatable = true;
                break;
            }
        }
        // G10（2026-12-09，P2）：key-only 实体放行（R4 裁决 A，理由同 CheckInsertableColumns）。
        bool isKeyOnly = mappedProperties.Length > 0
            && mappedProperties.All(static property => IsPrimaryKey(property));
        if (!hasUpdatable && !isKeyOnly)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(NoUpdatableColumns,
                type.Locations[0], type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    /// <summary>PALORM058（F13）：MySQL 上被 [Key]/[Index]/[Unique] 引用的 string/char 列
    /// 未声明 <c>[Column(Length = n)]</c>——生成器隐式落 <c>VARCHAR(255)</c>，超长值被拒/截断。
    /// 每列最多报一次；声明了 Length 的列由 PALORM056 负责（长度越限报错）。</summary>
    private static void ReportMySqlIndexColumnMissingLength(
        SymbolAnalysisContext ctx, INamedTypeSymbol type)
    {
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var attributes = property.GetAttributes();
            bool isKey = attributes.Any(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
            bool isIndexed = attributes.Any(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Unique)
                || SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Index));
            if (!isKey && !isIndexed)
                continue;
            var columnAttr = attributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            // 已声明 Length（> 0——ColumnAttribute.Length 是 int，0 = 未设置）：交给 PALORM056
            // 判越限，本条不再报。
            if (columnAttr is not null
                && columnAttr.NamedArguments.FirstOrDefault(static na => na.Key == "Length").Value.Value is int declaredLength
                && declaredLength > 0)
                continue;
            ITypeSymbol providerType = columnAttr is null
                ? property.Type
                : ResolveProviderType(property, columnAttr, ctx.Compilation);
            if (providerType.SpecialType is not (SpecialType.System_String or SpecialType.System_Char))
                continue;
            string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                ?? property.Name;
            if (!reported.Add(columnName))
                continue;
            ctx.ReportDiagnostic(Diagnostic.Create(MySqlIndexColumnMissingLength,
                property.Locations.FirstOrDefault() ?? type.Locations[0],
                columnName, type.Name));
        }
    }

    private static bool IsPrimaryKey(IPropertySymbol property)
        => property.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));

    private static bool IsPropertyInsertable(IPropertySymbol property)
    {
        bool ignoreOnInsert = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.IgnoreOnInsert));
        // Key 的 AutoIncrement 默认 true（Annotations.cs:60）——未显式设置时也视为 true
        var keyAttr = property.GetAttributes()
            .FirstOrDefault(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        bool isAutoIncrement = keyAttr is null
            ? false
            // ITM-782(r21)：补 int/long 类型限定（对齐 TableModel.FromContext 真源）——
            // Guid/string 键默认 AutoIncrement=true 但真源不视为自增（无法自增），
            // 原谓词分叉致 PALORM023 对 Guid 键实体多报一条 Error。
            : property.Type.SpecialType is not (SpecialType.System_Int64 or SpecialType.System_Int32)
                ? false
                : !keyAttr.NamedArguments.Any(na => na.Key == "AutoIncrement")  // 未显式设置→默认 true
                    || keyAttr.NamedArguments.Any(na => na.Key == "AutoIncrement" && na.Value.Value is true);
        bool hasComputed = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed));
        bool isTimestamp = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp));
        return !ignoreOnInsert && !isAutoIncrement && !hasComputed && !isTimestamp;
    }

    // r8-D-A：对齐生成器真源 IsUpdatableColumn（CommandFactoryEmitter——无 IgnoreOnInsert
    // 排除）。原谓词锚错到 UPSERT 形态（含 IgnoreOnInsert 排除）致"全部非 PK 列为
    // IgnoreOnInsert/Computed/Timestamp 且至少一个纯 IgnoreOnInsert"的实体被 PALORM024
    // Error 误报阻断编译（运行时 UPDATE 正常——真源不排除该列）。
    private static bool IsPropertyUpdatable(IPropertySymbol property)
    {
        bool isKey = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        bool isConcurrency = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ConcurrencyCheck));
        bool hasComputed = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed));
        bool isTimestamp = property.GetAttributes().Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp));
        return !isKey && !isConcurrency && !hasComputed && !isTimestamp;
    }

    /// <summary>PALORM021：列名大小写不敏感唯一性——重复 [Column] 生成 INSERT INTO t (x, x) 运行期才炸（ITM-409）。
    /// ITM-585 决策登记：大小写不敏感取最严方言口径（同 ITM-510 索引名）。
    /// ITM-601：走基类链（同 PALORM014/018）——派生类用 new 隐藏基类同名属性时，
    /// EnumerateMappedProperties 的 seen HashSet 会按"派生优先"自动跳过基类版本。</summary>
    private static void CheckColumnUniqueness(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        var columnOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in mappedProperties)
        {
            var colAttr = member.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));  // ITM-512
            string columnName = colAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? member.Name;
            if (columnOwners.TryGetValue(columnName, out string? firstOwner))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(DuplicateColumnName,
                    member.Locations.FirstOrDefault() ?? type.Locations[0],
                    firstOwner, member.Name, type.Name, columnName));
            }
            else
            {
                columnOwners.Add(columnName, member.Name);
            }
        }
    }

    /// <summary>PALORM022：[ConcurrencyCheck] 多令牌拒绝 + 类型/可空性校验。
    /// ITM-607：走基类链——派生类继承 AuditBase.Version（基类 [ConcurrencyCheck]）+ 自身
    /// RowVer 时，type.GetMembers() 只查声明类型会漏掉基类令牌。</summary>
    private static void CheckConcurrencyTokens(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties)
    {
        var concurrencyTokens = mappedProperties
            .Where(member => member.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.ConcurrencyCheck)))
            .ToArray();
        if (concurrencyTokens.Length > 1)
            ctx.ReportDiagnostic(Diagnostic.Create(MultipleConcurrencyTokens, type.Locations[0], type.Name));

        foreach (IPropertySymbol concurrencyToken in concurrencyTokens)
        {
            // R7 修复：init-only setter 的 [ConcurrencyCheck] 属性无法被 IncrementVersion emit 修改（CS8852）
            // ITM-780(r21)：①init-only 用 {1} 详情位而非把整句塞进"{0} 属性名"位（原文案渲染为
            // "property 'Name: init-only ...' must be non-nullable int or long"，自相矛盾）；
            // ②两分支 else if——init-only 且类型也不合规时原文双报同 ID。
            if (concurrencyToken.SetMethod?.IsInitOnly == true)
            {
                // ITM-634：setter 问题补消息上下文——描述符文案讲的是类型限制，
                // init-only 场景原文案误导（"must be non-nullable int or long"答非所问）
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidConcurrencyTokenType,
                    concurrencyToken.Locations.FirstOrDefault() ?? type.Locations[0],
                    concurrencyToken.Name,
                    "init-only setter cannot be modified by the generated increment — use a set accessor"));
            }
            else if (concurrencyToken.NullableAnnotation == NullableAnnotation.Annotated
                || concurrencyToken.Type.SpecialType is not SpecialType.System_Int32
                    and not SpecialType.System_Int64)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidConcurrencyTokenType,
                    concurrencyToken.Locations.FirstOrDefault() ?? type.Locations[0], concurrencyToken.Name,
                    "it must be a non-nullable int or long because the source generator emits '++' increment"));
            }
            else if (concurrencyToken.GetAttributes().Any(attribute =>
                SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Computed)))
            {
                // C06（2026-12-12 缺陷 15 核实结论）：[Computed] 列由数据库生成、不可写，而
                // 并发令牌由生成的 UPDATE 在 SQL 侧自增（SET token = token + 1）——同列声明在
                // 三方言均报"生成列不可更新"。PALORM024 只把 Computed 从可更新列里排除，
                // 此前不拦令牌组合（运行时才炸）。
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidConcurrencyTokenType,
                    concurrencyToken.Locations.FirstOrDefault() ?? type.Locations[0],
                    concurrencyToken.Name,
                    "a [Computed] column is database-generated and cannot host the concurrency token "
                    + "(the generated UPDATE increments it in SQL: SET token = token + 1)"));
            }
            else
            {
                AttributeData? columnAttribute = concurrencyToken.GetAttributes().FirstOrDefault(attribute =>
                    SourceGenerationValidation.IsPalORMAttribute(attribute, PalORMAttributeNames.Column));
                ITypeSymbol providerType = ResolveProviderType(concurrencyToken, columnAttribute, ctx.Compilation);
                if (providerType.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64))
                {
                    // C06：[Converter] 把 int/long 令牌映射到非数值 provider 类型时，SQL 侧
                    // token + 1 不可执行（如 string 列）——上方 CLR 类型检查看不到 provider 类型。
                    ctx.ReportDiagnostic(Diagnostic.Create(InvalidConcurrencyTokenType,
                        concurrencyToken.Locations.FirstOrDefault() ?? type.Locations[0],
                        concurrencyToken.Name,
                        "the [Converter] provider type '" + providerType.ToDisplayString()
                        + "' must be int or long because the generated UPDATE increments the token in SQL"));
                }
            }
        }
    }

    /// <summary>属性级诊断集合——PALORM002/003/004/017/019 单遍遍历检查。
    /// 表名集合按需惰性收集：全程序集遍历是 O(类型数)，对每个 [Table] 无条件执行即 O(N²)（ITM-321）；
    /// 仅在实体确有 [ForeignKey] 引用校验需求时触发。
    /// ITM-590：assemblyTables 由 CompilationStartAction 闭包持有——首次 FK 检查时填充，
    /// 后续所有类型共享同一份缓存（O(N) 而非 O(N²)）。
    /// ITM-607：走基类链（同 PALORM001/002/013/014/018/021）。
    /// v5.0：PALORM025/026/027/034/035/037 同遍加入，PALORM026 用 type.GetMembers() 在
    /// EnumerateMappedProperties 过滤前扫一遍（否则 [NotMapped] 被滤掉检测不到）。</summary>
    private static void CheckPropertyLevelDiagnostics(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, ImmutableArray<IPropertySymbol> mappedProperties,
        ref HashSet<string>? assemblyTables, ref Dictionary<string, HashSet<string>>? assemblyColumns,
        StringComparer identifierComparer,
        HashSet<ISymbol> analyzedProperties, DialectSelection dialects)
    {
        _ = dialects;
        CheckNotMappedConflicts(ctx, type);

        foreach (var member in mappedProperties)
        {
            // G11（2026-12-10，P2）：基类属性诊断去重——mappedProperties 沿基类链展开，
            // 同一基类属性会随每个派生实体重复进入本循环，其自身缺陷（类型/特性非法等）
            // 因此按派生实体数重复上报。同一编译内同一属性符号只做一次属性级检查。
            if (!TryBeginPropertyAnalysis(analyzedProperties, member))
                continue;
            var memberLocation = member.Locations.FirstOrDefault() ?? type.Locations[0];
            // G-01（2026-12-04）：每属性特性集单次物化并向下传参——此前下面 17 个 Check
            // 各自调用 member.GetAttributes()（合计 20 余次），每次都会重建特性数组视图。
            ImmutableArray<AttributeData> memberAttributes = member.GetAttributes();

            CheckOwnedJson(ctx, type, member, memberAttributes);                  // PALORM008/009/010（r11.5-D2 订正：019 是复合主键）
            CheckValueMapping(ctx, member, memberAttributes);                     // 值映射
            CheckColumnNameMismatch(ctx, member, type, memberAttributes);         // PALORM002
            CheckForeignKey(ctx, member, type, memberLocation, memberAttributes, ref assemblyTables, ref assemblyColumns, identifierComparer); // PALORM003/004/064
            CheckTimestampType(ctx, type, member, memberAttributes);              // PALORM025
            CheckTimestampComputedConflict(ctx, type, member, memberAttributes);  // PALORM042（ITM-640 收口）
            CheckComputedAutoIncrementConflict(ctx, type, member, memberAttributes); // PALORM057（G-07）
            CheckComputedExpressionValidity(ctx, type, member, memberAttributes); // PALORM044（ITM-640 收口）
            CheckDefaultValueConflicts(ctx, type, member, memberAttributes);      // PALORM047（R2，v6.0）
            CheckStoreAsUsage(ctx, type, member, memberAttributes);               // PALORM053（v6.1，ITM-553）
            CheckDefaultValueExpressionValidity(ctx, type, member, memberAttributes); // PALORM048（R2，v6.0）
            CheckColumnSchemaArgValidity(ctx, type, member, memberAttributes);    // PALORM051（R3，v6.0）
            CheckConverterOwnedJsonConflict(ctx, type, member, memberAttributes); // PALORM027
            CheckKeyNonDefaultValue(ctx, type, member, memberAttributes);         // PALORM034
            CheckKeyPreventIdReuseConflict(ctx, type, member, memberAttributes);  // PALORM055（P1-2）
            CheckConcurrencyCheckWithIgnoreOnInsert(ctx, type, member, memberAttributes); // PALORM035
            CheckRequiredWithNullableAnnotation(ctx, type, member, memberAttributes); // PALORM037
        }
    }

    /// <summary>PALORM026 互斥特性清单（ITM-744：提为静态字段，避免每属性分配数组）。</summary>
    private static readonly string[] NotMappedConflictAttributes =
        ["Key", "Column", "Required", "ForeignKey", "Unique", "Index",
         "ConcurrencyCheck", "Timestamp", "Computed", "OwnedJson",
         "Converter", "SensitiveData", "DefaultValue", "IgnoreOnInsert"];

    /// <summary>PALORM026：[NotMapped] 与映射特性互斥。
    /// 用 type.GetMembers()（非 EnumerateMappedProperties）——后者跳过 [NotMapped] 属性。
    /// 互斥清单见 <see cref="NotMappedConflictAttributes"/>（14 个）。</summary>
    /// <summary>G11（2026-12-10，P2）：属性级检查的编译级去重——集合由
    /// CompilationStartAction 闭包持有（分析器字段不得存 per-compilation 数据，RS1008），
    /// 同一属性符号（单编译内实例唯一）只分析一次：基类属性被 N 个派生实体映射时，
    /// 其自身缺陷此前按派生实体数重复上报。</summary>
    private static bool TryBeginPropertyAnalysis(HashSet<ISymbol> analyzed, IPropertySymbol member)
    {
        lock (analyzed)
            return analyzed.Add(member);
    }

    private static void CheckNotMappedConflicts(SymbolAnalysisContext ctx, INamedTypeSymbol type)    {
        // 走基类链，但用 GetMembers 而非 EnumerateMappedProperties——保留 [NotMapped] 属性
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            foreach (ISymbol member in current.GetMembers())
            {
                if (member is not IPropertySymbol property) continue;
                if (property.IsStatic || property.IsIndexer || property.IsImplicitlyDeclared) continue;
                if (!seen.Add(property.Name)) continue;

                bool isNotMapped = property.GetAttributes().Any(a =>
                    SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.NotMapped));
                if (!isNotMapped) continue;

                // 扫描 14 个互斥特性，命中第一个即报。
                // ITM-744(r20)：清单提为静态字段——原在循环内每属性分配一次 14 元素数组，
                // 且对每属性最多 14 次 GetAttributes() 全量扫描。提静态后分配归零；
                // 属性特性集只取一次（GetAttributes 每次调用都构造 ImmutableArray 迭代器）。
                ImmutableArray<AttributeData> attributes = property.GetAttributes();
                foreach (string attrName in NotMappedConflictAttributes)
                {
                    if (attributes.Any(a =>
                        SourceGenerationValidation.IsPalORMAttribute(a, attrName)))
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(NotMappedConflict,
                            property.Locations.FirstOrDefault() ?? type.Locations[0],
                            property.Name, attrName));
                        break;  // 同属性只报一次首个冲突
                    }
                }
            }
        }
    }

    /// <summary>PALORM025：[Timestamp] 标在非时间类型——仅 DateTime/DateTimeOffset 合法。</summary>
    private static void CheckTimestampType(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool isTimestamp = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp));
        if (!isTimestamp) return;

        // r14-S7：Nullable 时间类型（DateTime?/DateTimeOffset?）经 UnwrapNullable 判定——
        // 生成器全链路支持（IsDBNull 守卫+NOT NULL 豁免），ToDisplayString 含 ? 后缀曾致误报
        ITypeSymbol unwrapped = SourceGenerationValidation.UnwrapNullable(member.Type);
        string typeName = unwrapped.ToDisplayString();
        if (typeName is not "System.DateTime" and not "System.DateTimeOffset")
        {
            ctx.ReportDiagnostic(Diagnostic.Create(UnsupportedTimestampType,
                member.Locations.FirstOrDefault() ?? type.Locations[0],
                member.Name, type.Name, typeName));
        }
    }

    /// <summary>PALORM042：[Timestamp]+[Computed] 同标——GENERATED 列不得带 DEFAULT。
    /// ITM-640 收口：生成器侧（TableModel.FromContext）静默跳过，此处定位报错（PALORM022 分工）。</summary>
    private static void CheckTimestampComputedConflict(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasTimestamp = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp));
        if (!hasTimestamp) return;
        bool hasComputed = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed));
        if (!hasComputed) return;

        ctx.ReportDiagnostic(Diagnostic.Create(TimestampComputedConflict,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>PALORM057（G-07，2026-12-04）：[Computed] 与自增 [Key] 互斥——GENERATED 列
    /// 不得同时是 AUTO_INCREMENT/IDENTITY 列，三方言均拒绝该 DDL。自增判定复用
    /// <see cref="IsAutoIncrementKey"/>（与 TableModel.FromContext 的 isAutoIncrement 同口径）。</summary>
    private static void CheckComputedAutoIncrementConflict(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasComputed = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed));
        if (!hasComputed) return;
        if (!IsAutoIncrementKey(member, attributes)) return;

        ctx.ReportDiagnostic(Diagnostic.Create(ComputedAutoIncrementConflict,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>PALORM044：[Computed] 表达式含 NUL 或括号不平衡。
    /// 判定与 TableModel 发射前快检共用 SourceGenerationValidation.IsBalancedParentheses
    /// （单一真源）——生成器静默跳过实体，此处补编译期定位。</summary>
    private static void CheckComputedExpressionValidity(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var computedAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed));
        if (computedAttr is null) return;
        if (computedAttr.ConstructorArguments.FirstOrDefault().Value is not string expression) return;
        // P2-8：空串/纯空白同时通过 NUL 与括号平衡检查，会生成 "GENERATED ALWAYS AS ()"
        // 或 "DEFAULT " 到迁移期才失败。
        if (!string.IsNullOrWhiteSpace(expression)
            && !expression.Contains('\0')
            && SourceGenerationValidation.IsBalancedParentheses(expression))
            return;

        ctx.ReportDiagnostic(Diagnostic.Create(InvalidComputedExpression,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>PALORM047：[DefaultValue] 互斥三态（R2，v6.0）。自增键判定与 TableModel.FromContext
    /// 的 isAutoIncrement 组合（[Key] + AutoIncrement 非 false + int/long）保持同口径——
    /// [Key(AutoIncrement = false)] 与 Guid 主键允许 DEFAULT（应用侧默认值主键是合法用法）。
    /// 生成器侧防御性跳过，此处定位报错（PALORM022 分工）。</summary>
    private static void CheckDefaultValueConflicts(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var defaultValueAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.DefaultValue));
        if (defaultValueAttr is null) return;

        string? conflict =
            attributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Computed)) ? "[Computed]"
            : attributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Timestamp)) ? "[Timestamp]"
            : IsAutoIncrementKey(member, attributes) ? "an auto-increment [Key]"
            : null;
        if (conflict is null) return;

        ctx.ReportDiagnostic(Diagnostic.Create(DefaultValueConflicts,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name, conflict));
    }

    /// <summary>F03（2026-12-25）：自增候选主键的唯一判据——[Key] 存在、类型为 int/long、
    /// 且未显式 <c>AutoIncrement = false</c>（与 TableModel.isAutoIncrement 真源一致）。
    /// 裸 [Key] 的 Guid/string 等非整型主键返回 false（生成器按应用赋值键处理）。</summary>
    private static bool IsAutoIncrementKeyCandidate(IPropertySymbol key, AttributeData? keyAttr)
    {
        if (keyAttr is null) return false;
        if (key.Type.SpecialType is not (SpecialType.System_Int64 or SpecialType.System_Int32))
            return false;
        return keyAttr.NamedArguments.FirstOrDefault(static na => na.Key == "AutoIncrement").Value.Value is not false;
    }

    /// <summary>PALORM047 辅助：自增主键判定——委托 <see cref="IsAutoIncrementKeyCandidate"/>（单一真源）。</summary>
    private static bool IsAutoIncrementKey(
        IPropertySymbol member, ImmutableArray<AttributeData> attributes)
    {
        var keyAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        return IsAutoIncrementKeyCandidate(member, keyAttr);
    }

    /// <summary>PALORM055（P1-2，2026-11-26；F03 2026-12-25 扩判据）：[Key(PreventIdReuse = true)]
    /// 落在非自增候选键上时报告——<c>[Key(AutoIncrement = false)]</c> 或非 int/long 主键
    /// （Guid/string 等）不经 ROWID 分配，AUTOINCREMENT 无从生效，配置静默无效
    /// （生成器真源 preventIdReuse = isAutoIncrement &amp;&amp; ... 恒假）。</summary>
    private static void CheckKeyPreventIdReuseConflict(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var keyAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        if (keyAttr is null) return;
        if (keyAttr.NamedArguments.FirstOrDefault(static na => na.Key == "PreventIdReuse").Value.Value is not true)
            return;
        if (IsAutoIncrementKeyCandidate(member, keyAttr))
            return;
        ctx.ReportDiagnostic(Diagnostic.Create(
            KeyPreventIdReuseWithoutAutoIncrement,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>PALORM048：[DefaultValue] 表达式含 NUL 或括号不平衡（R2，v6.0）——与 PALORM044 同型。</summary>
    private static void CheckDefaultValueExpressionValidity(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var defaultValueAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.DefaultValue));
        if (defaultValueAttr is null) return;
        if (defaultValueAttr.ConstructorArguments.FirstOrDefault().Value is not string expression) return;
        if (!string.IsNullOrWhiteSpace(expression)
            && !expression.Contains('\0')
            && SourceGenerationValidation.IsBalancedParentheses(expression))
            return;

        ctx.ReportDiagnostic(Diagnostic.Create(InvalidDefaultValueExpression,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>R1（v6.0）：[Projection] 类型专属检查——PALORM049（×[Table] 互斥）与
    /// PALORM050（属性 [OwnedJson] 禁止）。生成器侧（ProjectionModel.FromContext）防御性跳过，
    /// 此处定位报错（PALORM022 分工）。</summary>
    private static void CheckProjectionDiagnostics(
        SymbolAnalysisContext ctx, INamedTypeSymbol type)
    {
        Location location = type.Locations.FirstOrDefault() ?? Location.None;
        if (type.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table)))
        {
            ctx.ReportDiagnostic(Diagnostic.Create(ProjectionTableConflict,
                location, type.Name));
        }
        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            if (!property.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.OwnedJson)))
                continue;
            ctx.ReportDiagnostic(Diagnostic.Create(ProjectionOwnedJsonUnsupported,
                property.Locations.FirstOrDefault() ?? location,
                property.Name, type.Name));
        }
        // A-04（7.9.0）：无公有参数less构造的类投影校验构造器映射（PALORM067）。
        if (type.TypeKind == TypeKind.Class
            && !type.IsGenericType && type.ContainingType is null && !type.IsAbstract && !type.IsStatic
            && !type.IsFileLocal)
        {
            List<IPropertySymbol> properties = SourceGenerationValidation
                .EnumerateMappedProperties(type).ToList();
            string[] columnNames = properties
                .Select(static p => p.GetAttributes().FirstOrDefault(a =>
                    SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column))?
                    .ConstructorArguments.FirstOrDefault().Value as string ?? p.Name)
                .ToArray();
            SourceGenerationValidation.ProjectionConstructorPlan? plan =
                SourceGenerationValidation.ResolveProjectionConstructor(type, properties, columnNames);
            if (plan is { Error: { } error })
            {
                ctx.ReportDiagnostic(Diagnostic.Create(ProjectionConstructorInvalid,
                    location, type.Name, error));
            }
        }
    }

    /// <summary>PALORM043：进入 SQL 的标识符含控制字符或为空。
    /// 扫描面与生成器 Quote 消费面对齐：表名 / 列名 / 索引名与索引列 / FK 引用表列；
    /// 拒绝范围与运行时 IdentifierSafety 一致（ITM-584/593/608），跨程序集一致性由
    /// IdentifierConsistencyTests 锁定。此前 SqlGeneration.QuoteIdentifier 发射期 throw → CS8785，
    /// ITM-640 收口后生成器静默跳过、此处定位报错。</summary>
    private static void CheckIdentifierSafety(SymbolAnalysisContext ctx, INamedTypeSymbol type)
    {
        var tableAttr = type.GetAttributes().FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));  // ITM-512
        string tableName = tableAttr?.ConstructorArguments.FirstOrDefault().Value as string
            ?? type.Name;
        // 表名兜底为类型名时不可能命中（C# 标识符无控制字符），统一扫描保持口径简单
        if (SourceGenerationValidation.HasUnsafeSqlIdentifier(tableName))
        {
            ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                type.Locations[0], "Table name", tableName, type.Name));
        }

        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var columnAttr = property.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));  // ITM-512
            string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                ?? property.Name;
            if (SourceGenerationValidation.HasUnsafeSqlIdentifier(columnName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                    property.Locations.FirstOrDefault() ?? type.Locations[0],
                    "Column name", columnName, type.Name));
            }
        }

        foreach (var indexAttr in type.GetAttributes().Where(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Index)))  // ITM-512
        {
            Location indexLocation = indexAttr.ApplicationSyntaxReference?.GetSyntax(ctx.CancellationToken).GetLocation()
                ?? type.Locations[0];
            if (indexAttr.ConstructorArguments.Length < 2) continue;
            if (indexAttr.ConstructorArguments[0].Value is string indexName
                && SourceGenerationValidation.HasUnsafeSqlIdentifier(indexName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                    indexLocation, "Index name", indexName, type.Name));
            }
            foreach (string? indexColumn in indexAttr.ConstructorArguments[1].Values
                .Select(static v => v.Value as string))
            {
                if (indexColumn is not null
                    && SourceGenerationValidation.HasUnsafeSqlIdentifier(indexColumn))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                        indexLocation, "Index column", indexColumn, type.Name));
                }
            }
        }

        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var fkAttr = property.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ForeignKey));  // ITM-512
            // 可空比较陷阱：fkAttr?.X < 2 在 fkAttr=null 时结果为 null、null<2=false——守卫失效致 NRE
            if (fkAttr is null || fkAttr.ConstructorArguments.Length < 2) continue;
            Location propertyLocation = property.Locations.FirstOrDefault() ?? type.Locations[0];
            if (fkAttr!.ConstructorArguments[0].Value is string referencedTable
                && SourceGenerationValidation.HasUnsafeSqlIdentifier(referencedTable))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                    propertyLocation, "Foreign key referenced table", referencedTable, type.Name));
            }
            if (fkAttr.ConstructorArguments[1].Value is string referencedColumn
                && SourceGenerationValidation.HasUnsafeSqlIdentifier(referencedColumn))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(UnsafeIdentifierName,
                    propertyLocation, "Foreign key referenced column", referencedColumn, type.Name));
            }
        }
    }

    /// <summary>PALORM027：[Converter] 与 [OwnedJson] 互斥。</summary>
    private static void CheckConverterOwnedJsonConflict(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasConverter = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Converter));
        bool hasOwnedJson = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.OwnedJson));
        if (hasConverter && hasOwnedJson)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(ConverterOwnedJsonConflict,
                member.Locations.FirstOrDefault() ?? type.Locations[0], member.Name));
        }
    }

    /// <summary>PALORM034：[Key] 属性有非默认初始值——SaveAsync 永远走 Update 分支。
    /// 例外：非自增候选键（显式 <c>AutoIncrement = false</c> 或裸 [Key] 的 Guid/string 等
    /// 非整型键）允许任意初值，不报告（F03 2026-12-25 用统一真源判据）。</summary>
    private static void CheckKeyNonDefaultValue(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var keyAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key));
        if (keyAttr is null) return;

        // F03：非自增候选键表示用户自定义 ID 生成策略，初值合法
        if (!IsAutoIncrementKeyCandidate(member, keyAttr)) return;

        // 检测属性声明是否有初始化器（= ...;）
        var propertyDecl = member.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax())
            .OfType<PropertyDeclarationSyntax>()
            .FirstOrDefault();
        if (propertyDecl?.Initializer is null) return;

        // 评审 2026-09-02：原"初始化器文本白名单"本质脆弱——0.0e0/1_000 等等价写法误报、
        // 变体拼写漏报。改用语义常量值判定（GetConstantValue 给出编译期真值，等价写法自然
        // 归一：0x0、default(long)!、带空格抑制后缀全部命中同一常量）。非常量初始化器
        // （new Guid(...)、DateTime.Now）按非默认值照报。
        // RS1030（评审 2026-09-02 局部抑制）：SymbolAnalysisContext 不暴露 SemanticModel；
        // 初始化器语法属于正被分析的同一符号同一语法树，此处 GetSemanticModel 无跨树误用。
#pragma warning disable RS1030
        SemanticModel semanticModel = ctx.Compilation.GetSemanticModel(propertyDecl.SyntaxTree);
        Optional<object?> constant = semanticModel.GetConstantValue(propertyDecl.Initializer.Value);
#pragma warning restore RS1030
        if (IsDefaultLikeKeyValue(semanticModel, propertyDecl.Initializer.Value, constant))
            return;

        ctx.ReportDiagnostic(Diagnostic.Create(KeyWithNonDefaultValue,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>PALORM034 辅助：初始值是否"等同默认"——null/空串/数值 0/false/'\0'/Guid.Empty，
    /// 以及既定哨兵例外 int.MinValue/long.MinValue（"未赋值"标记语义，ITM-634 口径保留）。
    /// <paramref name="constant"/> 无值（非常量）时仅放行语义可证等于 Guid.Empty 的成员访问
    /// （Guid.Empty 是 static readonly 字段而非编译期常量，GetConstantValue 取不到）。</summary>
    private static bool IsDefaultLikeKeyValue(
        SemanticModel semanticModel, ExpressionSyntax initializer, Optional<object?> constant)
    {
        if (!constant.HasValue)
        {
            return semanticModel.GetSymbolInfo(initializer).Symbol
                is IFieldSymbol { Name: "Empty" } field
                && field.ContainingType.ToDisplayString() == "System.Guid";
        }
        return constant.Value switch
        {
            null => true,
            string text => text.Length == 0,
            // ITM-898（r24）：C# 常量模式按类型精确匹配——装箱 short/byte/sbyte/ushort 的 0
            // 不命中 `0`（int 型模式）。原注释「int/short/byte/sbyte 等装箱 0」是错误认知，
            // 短整型键 = 0 会叠加 PALORM034 假阳 Warning。窄整型显式列全。
            0 => true,
            short and 0 or byte and 0 or sbyte and 0 or ushort and 0 => true,
            0L => true,
            0u => true,
            0UL => true,
            0f => true,
            0d => true,
            0m => true,
            false => true,
            '\0' => true,
            Guid guid => guid == Guid.Empty,
            int.MinValue => true,   // 哨兵例外（ITM-634 口径）
            long.MinValue => true,
            _ => false
        };
    }

    /// <summary>PALORM035：[ConcurrencyCheck] + [IgnoreOnInsert]——乐观锁基线为 0。</summary>
    private static void CheckConcurrencyCheckWithIgnoreOnInsert(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasConcurrency = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ConcurrencyCheck));
        bool hasIgnoreOnInsert = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.IgnoreOnInsert));
        if (hasConcurrency && hasIgnoreOnInsert)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(ConcurrencyCheckWithIgnoreOnInsert,
                member.Locations.FirstOrDefault() ?? type.Locations[0], member.Name));
        }
    }

    /// <summary>PALORM037：[Required] + 可空引用类型注解矛盾。</summary>
    private static void CheckRequiredWithNullableAnnotation(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasRequired = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Required));
        if (!hasRequired) return;

        bool isNullable = member.NullableAnnotation == NullableAnnotation.Annotated
            || member.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        if (isNullable)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(RequiredWithNullableAnnotation,
                member.Locations.FirstOrDefault() ?? type.Locations[0],
                member.Name, member.Type.ToDisplayString()));
        }
    }

    /// <summary>PALORM053（v6.1）：[Column(StoreAs=…)] 适用面三态——非枚举 / ×[Converter] /
    /// AsInt32 对底层宽于 int 的枚举（uint/long/ulong，值截断即静默错数据）均 Error 定位报错。
    /// 生成器侧（TableModel.TryResolveEnumStorage）对前两态防御性不覆写，与此处 Error 协同。</summary>
    private static void CheckStoreAsUsage(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        AttributeData? columnAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
        if (columnAttr is null
            || !columnAttr.NamedArguments.Any(static na => na.Key == "StoreAs"))
            return;
        Location location = member.Locations.FirstOrDefault() ?? type.Locations[0];
        ITypeSymbol unwrapped = SourceGenerationValidation.UnwrapNullable(member.Type);
        if (unwrapped.TypeKind != TypeKind.Enum)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(StoreAsMisuse, location,
                member.Name, member.Type.ToDisplayString(),
                "it requires an enum property (it selects the integer/string mapping for enum members)"));
            return;
        }
        if (SourceGenerationValidation.GetConverterAttribute(attributes) is not null)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(StoreAsMisuse, location,
                member.Name, member.Type.ToDisplayString(),
                "it cannot be combined with [Converter] because the converter already owns the provider mapping"));
            return;
        }
        int storeAs = columnAttr.NamedArguments
            .FirstOrDefault(static na => na.Key == "StoreAs").Value.Value as int? ?? 0;
        if (storeAs == 1  // StoreAs.AsInt32
            && unwrapped is INamedTypeSymbol { EnumUnderlyingType.SpecialType: SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64 })
        {
            ctx.ReportDiagnostic(Diagnostic.Create(StoreAsMisuse, location,
                member.Name, member.Type.ToDisplayString(),
                "AsInt32 would truncate values of an enum whose underlying type is wider than int; use AsInt64"));
        }
    }

    /// <summary>PALORM051：[Column] 架构参数值域（R3，v6.0）——负 Length/Precision、负 Scale、
    /// Scale>Precision、空白或含控制字符的 TypeName 会生成非法 DDL，编译期拦截
    /// （0 视为未设置，不报）。提取用 is int 模式（int? 属性在 v6.0 前是 CS0655 不可达面，
    /// 现为 int 默认 0）。G-06（2026-12-04）：TypeName 判据改用 HasUnsafeSqlIdentifier，
    /// 与生成器自守卫同一真源（控制字符/纯空白一律拒绝）。</summary>
    private static void CheckColumnSchemaArgValidity(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var columnAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
        if (columnAttr is null) return;

        int? length = columnAttr.NamedArguments
            .FirstOrDefault(static na => na.Key == "Length").Value.Value is int l && l != 0 ? l : null;
        int? precision = columnAttr.NamedArguments
            .FirstOrDefault(static na => na.Key == "Precision").Value.Value is int p && p != 0 ? p : null;
        int? scale = columnAttr.NamedArguments
            .FirstOrDefault(static na => na.Key == "Scale").Value.Value is int s && s != 0 ? s : null;
        string? typeName = columnAttr.NamedArguments
            .FirstOrDefault(static na => na.Key == "TypeName").Value.Value as string;

        // PALORM051（2026-10-22 终审 P1）：适用面按 provider 类型判定——可空 decimal/char
        // 的 SpecialType 是 Nullable<T>，必须 UnwrapNullable；[Converter] 映射后的 provider
        // 类型才是 DDL 类型（与 TableModel.FromContext 同口径）。
        // E9-01（2026-11-24）：enum 列的 provider 类型由 [Column(StoreAs)] 覆写（AsString→string /
        // AsInt32→int / AsInt64→long，默认 AsString），解析入口与 TableModel 同源。
        ITypeSymbol providerType = ResolveProviderType(member, columnAttr, ctx.Compilation);
        // C05（2026-12-12）+ M3（2026-12-15）：DDL 的 decimal 默认精度/小数位是 18/6——
        // 只给 Precision（如 4）时实际小数位取默认 6 同样越界（DECIMAL(4,6) 非法），
        // 判据与 MigrationEmitter 共用 ColumnSchemaDefaults 纯函数（单一真源）。
        bool invalid =
            (length is not null && length < 0)
            || (precision is not null && precision < 0)
            || (scale is not null && scale < 0)
            || ColumnSchemaDefaults.ScaleExceedsPrecision(precision, scale)
            || (typeName is not null && SourceGenerationValidation.HasUnsafeSqlIdentifier(typeName))
            // 适用面：Length 仅 string/char（VARCHAR(n)），Precision/Scale 仅 decimal——
            // 其他列类型标注静默无效（如 byte[] + Length），一并拦截
            || (length is not null && providerType.SpecialType
                is not (SpecialType.System_String or SpecialType.System_Char))
            || ((precision is not null || scale is not null) && providerType.SpecialType
                is not SpecialType.System_Decimal);
        if (!invalid) return;

        ctx.ReportDiagnostic(Diagnostic.Create(InvalidColumnSchemaArgs,
            member.Locations.FirstOrDefault() ?? type.Locations[0],
            member.Name, type.Name));
    }

    /// <summary>G-06（2026-12-04）：属性在 DDL 层的 provider 类型——[Converter] 映射目标优先，
    /// 其次 enum 的 [Column(StoreAs)] 覆写，否则原属性类型（剥 Nullable）。PALORM051 与
    /// PALORM056 共用同一解析口径。</summary>
    private static ITypeSymbol ResolveProviderType(
        IPropertySymbol member, AttributeData? columnAttr, Compilation compilation)
    {
        AttributeData? converterAttr = SourceGenerationValidation.GetConverterAttribute(member);
        if (converterAttr is not null
            && SourceGenerationValidation.TryGetConverterTypes(
                member, converterAttr, out _, out ITypeSymbol? mappedProviderType)
            && mappedProviderType is not null)
        {
            return SourceGenerationValidation.UnwrapNullable(mappedProviderType);
        }
        if (converterAttr is null
            && TableModel.TryResolveEnumStorage(member, columnAttr, compilation,
                out ITypeSymbol? enumProviderOverride, out _, out _, out _, out _)
            && enumProviderOverride is not null)
        {
            return SourceGenerationValidation.UnwrapNullable(enumProviderOverride);
        }
        return SourceGenerationValidation.UnwrapNullable(member.Type);
    }

    /// <summary>PALORM008/009/010：[OwnedJson] 必须是 string 属性（r11.5-D2 订正原 019 错标） + 有效的 JsonSerializerContext。
    /// 三种失败：声明位置不合法（泛型/嵌套）、缺少上下文、上下文无效。</summary>
    private static void CheckOwnedJson(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, IPropertySymbol member,
        ImmutableArray<AttributeData> attributes)
    {
        var ownedJsonAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.OwnedJson));  // ITM-512
        if (ownedJsonAttr is null || member.Type.SpecialType == SpecialType.System_String) return;

        var location = member.Locations.FirstOrDefault() ?? type.Locations[0];
        var contextType = ownedJsonAttr.ConstructorArguments.FirstOrDefault().Value as INamedTypeSymbol;

        if (type.IsGenericType || type.ContainingType is not null
            || contextType is { IsGenericType: true }
            || contextType?.ContainingType is not null)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(UnsupportedOwnedJsonDeclaration,
                location, member.Name, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
        else if (contextType is null)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(MissingOwnedJsonContext,
                location, member.Name,
                member.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
        else if (!SourceGenerationValidation.IsValidOwnedJsonContext(contextType, member.Type))
        {
            ctx.ReportDiagnostic(Diagnostic.Create(InvalidOwnedJsonContext,
                location,
                contextType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                member.Name,
                member.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    /// <summary>值映射校验：CLR 类型到 provider 类型的映射必须合法。</summary>
    private static void CheckValueMapping(
        SymbolAnalysisContext ctx, IPropertySymbol member, ImmutableArray<AttributeData> attributes)
    {
        if (SourceGenerationValidation.HasValidValueMapping(member, attributes)) return;

        ctx.ReportDiagnostic(Diagnostic.Create(
            InvalidValueMapping,
            member.Locations.FirstOrDefault() ?? member.ContainingType.Locations[0],
            member.Name,
            member.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    /// <summary>PALORM002：属性无 [Column] 注解时建议添加（除 Id 主键外）。</summary>
    private static void CheckColumnNameMismatch(
        SymbolAnalysisContext ctx, IPropertySymbol member, INamedTypeSymbol type,
        ImmutableArray<AttributeData> attributes)
    {
        bool hasColumn = attributes.Any(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));  // ITM-512
        if (!hasColumn && member.Name != "Id")
        {
            var loc = member.Locations.FirstOrDefault() ?? type.Locations[0];
            ctx.ReportDiagnostic(Diagnostic.Create(ColumnNameMismatch, loc, member.Name));
        }
    }

    /// <summary>PALORM003/004：[ForeignKey] 引用合法性 + OnDelete 必填。
    /// F3 修复：移除 FK 的 PALORM017 无条件报告——[ForeignKey] 在 QueryBuilder.Include 中
    /// 实际有效（JOIN 语义），不构成"静默无效"。PALORM003（引用表存在）+ PALORM004（OnDelete
    /// 缺失）保留——这两条有实际校验价值。
    /// ITM-612：Interlocked.CompareExchange 防重复<b>存储</b>（C# 实参在 CAS 前已求值，
    /// EnableConcurrentExecution 下各 symbol action 仍各自完成全程序集扫描——ITM-842 订正
    /// 原注释"避免重复调用"的失实表述；扫描幂等无正确性影响，仅并发下重复计算）。</summary>
    private static void CheckForeignKey(
        SymbolAnalysisContext ctx, IPropertySymbol member, INamedTypeSymbol type,
        Location memberLocation, ImmutableArray<AttributeData> attributes,
        ref HashSet<string>? assemblyTables, ref Dictionary<string, HashSet<string>>? assemblyColumns,
        StringComparer identifierComparer)
    {
        var fkAttr = attributes.FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.ForeignKey));  // ITM-512
        if (fkAttr is null) return;

        // PALORM003：引用不存在的表；G14：表存在但列不存在（1071 类 DDL 失败的编译期定位）
        if (fkAttr.ConstructorArguments.Length >= 2)
        {
            string? refTable = fkAttr.ConstructorArguments[0].Value as string;
            string? refColumn = fkAttr.ConstructorArguments[1].Value as string;
            if (assemblyTables is null)
                Interlocked.CompareExchange(
                    ref assemblyTables,
                    BuildAssemblyTableNames(type.ContainingAssembly, identifierComparer),
                    null);
            if (refTable is not null && !assemblyTables!.Contains(refTable))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(UnknownTable,
                    member.Locations.FirstOrDefault() ?? type.Locations[0], refTable));
            }
            else if (refTable is not null && refColumn is not null)
            {
                // G14（2026-12-10，P2）：被引用列交叉校验——列集取 [Column] 值 ?? 属性名
                //（与 TableModel 同一列名推导）；表在当前程序集内存在时按 Error 报告。
                if (assemblyColumns is null)
                    Interlocked.CompareExchange(
                        ref assemblyColumns,
                        BuildAssemblyColumnMap(type.ContainingAssembly, identifierComparer),
                        null);
                if (assemblyColumns!.TryGetValue(refTable, out HashSet<string>? columns)
                    && !columns.Contains(refColumn))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(UnknownForeignKeyColumn,
                        member.Locations.FirstOrDefault() ?? type.Locations[0],
                        type.Name, member.Name, refColumn, refTable));
                }
            }
        }

        // PALORM004：OnDelete 未显式设置
        if (fkAttr.NamedArguments.All(na => na.Key != "OnDelete"))
        {
            ctx.ReportDiagnostic(Diagnostic.Create(MissingForeignKey,
                member.Locations.FirstOrDefault() ?? type.Locations[0],
                member.Name, type.Name));
        }
    }

    /// <summary>PALORM020：空列 [Index]、同实体重名索引、[Unique] 派生名 ux_ 与显式 [Index] 名冲突。
    /// 跨实体同名索引（SQLite/PG schema 级命名空间下 IF NOT EXISTS 静默跳过）由运行时
    /// MigrateAsync 的重复告警日志兜底——Analyzer 按类型增量执行，跨实体聚合不可靠。</summary>
    private static void ValidateIndexDeclarations(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, StringComparer identifierComparer,
        DialectSelection dialects)
    {
        var tableAttr = type.GetAttributes().FirstOrDefault(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));  // ITM-512
        string tableName = tableAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? type.Name;

        // 索引名冲突按大小写不敏感判定（ITM-510）：MySQL 索引名大小写不敏感，
        // ix_Foo/ix_foo 迁移时报 1061 被 IsDuplicateSchemaObject 幂等吞掉→第二索引静默丢失。
        // 用最严格的方言口径统一，保证三方言下均无碰撞。
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ITM-565：索引列必须存在于实体列集（含 [Column] 重命名与基类链）——列名拼错
        // 此前编译期静默，MigrateAsync 运行期才报"列不存在"（1170 类错误不被幂等兜底吞）。
        var knownColumns = BuildKnownColumnNames(type, identifierComparer);

        // [Unique] 派生索引名先占位（与 TableModel 的 ux_{table}_{column} 命名一致）
        ReserveUniqueDerivedIndexNames(ctx, type, tableName, seenNames);

        ValidateIndexAttributes(ctx, type, seenNames, knownColumns);

        // G-06（2026-12-04）：MySQL utf8mb4 单列索引键 3072 字节上限——仅在目标方言含
        // MySQL 时报告（PG/SQLite 无此限制，避免对纯 SQLite/PG 项目误报）。
        if (dialects.MySql)
        {
            ReportMySqlIndexColumnLength(ctx, type);
            ReportMySqlIndexColumnMissingLength(ctx, type);
        }
    }

    /// <summary>G15（2026-12-10，P2）：从 <c>[Column(TypeName)]</c> 解析 MySQL 字符串列长度——
    /// <c>VARCHAR(n)</c>/<c>NVARCHAR(n)</c>/<c>CHAR(n)</c>/<c>NCHAR(n)</c> → n；
    /// TEXT 家族 → <see cref="int.MaxValue"/>（无界，视为超限）；其它类型返回 null（不参与检查）。</summary>
    private static int? TryParseMySqlStringTypeLength(string typeName)
    {
        string upper = typeName.Trim().ToUpperInvariant();
        if (upper is "TEXT" or "TINYTEXT" or "MEDIUMTEXT" or "LONGTEXT")
            return int.MaxValue;
        int open = upper.IndexOf('(');
        if (open <= 0) return null;
        string baseName = upper.Substring(0, open).Trim();   // netstandard2.0 无 Range
        if (baseName is not ("VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR"))
            return null;
        int close = upper.IndexOf(')', open + 1);
        if (close < 0) return null;
        string digits = upper.Substring(open + 1, close - open - 1).Trim();
        return int.TryParse(digits, out int length) && length > 0 ? length : null;
    }

    /// <summary>PALORM056（G-06）：MySQL utf8mb4 索引键上限 3072 字节——字符串/char 列声明
    /// <c>[Column(Length = n)]</c> 且被 [Index]/[Unique] 引用时，DDL 生成 <c>VARCHAR(n)</c>，
    /// <c>4×n &gt; 3072</c> 的 CREATE INDEX 在迁移期报 1071。每列最多报一次。</summary>
    private static void ReportMySqlIndexColumnLength(
        SymbolAnalysisContext ctx, INamedTypeSymbol type)
    {
        // 列名 → Length。Length 只在 provider 类型为 string/char 时参与 DDL
        //（PALORM051 保证），此处用同一 ResolveProviderType 判据，避免枚举/Converter 漂移。
        var stringLengths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var attributes = property.GetAttributes();
            var columnAttr = attributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            if (columnAttr is null) continue;
            // G15（2026-12-10，P2）：Length 未设时解析 [Column(TypeName)]——TypeName 直通路径
            // 此前绕过本检查（VARCHAR(4000) 索引列静默生成，迁移期 1071）。
            int? declaredLength = null;
            if (columnAttr.NamedArguments.FirstOrDefault(static na => na.Key == "Length").Value.Value
                is int explicitLength && explicitLength > 0)
            {
                declaredLength = explicitLength;
            }
            else if (columnAttr.NamedArguments.FirstOrDefault(static na => na.Key == "TypeName").Value.Value
                is string typeName && TryParseMySqlStringTypeLength(typeName) is { } parsedLength)
            {
                declaredLength = parsedLength;
            }
            if (declaredLength is not { } length)
                continue;
            ITypeSymbol providerType = ResolveProviderType(property, columnAttr, ctx.Compilation);
            if (providerType.SpecialType is not (SpecialType.System_String or SpecialType.System_Char))
                continue;
            string columnName = columnAttr.ConstructorArguments.FirstOrDefault().Value as string
                ?? property.Name;
            if (!stringLengths.ContainsKey(columnName))
                stringLengths.Add(columnName, length);
        }
        if (stringLengths.Count == 0) return;

        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // [Unique] 派生索引（ux_{table}_{column}）同样受 MySQL 索引键长度约束
        void CheckColumn(string columnName, Location location)
        {
            if (!stringLengths.TryGetValue(columnName, out int length)) return;
            if (!reported.Add(columnName)) return;
            long bytes = (long)length * 4;
            if (bytes <= 3072) return;
            ctx.ReportDiagnostic(Diagnostic.Create(MySqlIndexColumnTooLong,
                location, columnName, type.Name, length, bytes));
        }

        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var attributes = property.GetAttributes();
            // S03（2026-12-04，P2-30）：扫描面补 [Key]——字符串主键在 MySQL 上同样落 VARCHAR(n)，
            // 4×n > 3072 的建表（PK 隐含索引）同样报 1071；原实现只扫 [Unique]/[Index] 漏了主键。
            if (!attributes.Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Unique)
                || SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Key)))
                continue;
            var columnAttr = attributes.FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
            CheckColumn(columnAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name,
                property.Locations.FirstOrDefault() ?? type.Locations[0]);
        }

        foreach (var indexAttr in type.GetAttributes().Where(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Index)))  // ITM-512
        {
            if (indexAttr.ConstructorArguments.Length < 2) continue;
            Location location = indexAttr.ApplicationSyntaxReference?.GetSyntax(ctx.CancellationToken).GetLocation()
                ?? type.Locations[0];
            foreach (string? column in indexAttr.ConstructorArguments[1].Values
                .Select(static v => v.Value as string))
            {
                if (column is not null)
                    CheckColumn(column, location);
            }
        }
    }

    /// <summary>构建实体已知列名集（含 [Column] 重命名与基类链，ITM-607）。</summary>
    private static HashSet<string> BuildKnownColumnNames(INamedTypeSymbol type, StringComparer identifierComparer)
    {
        var knownColumns = new HashSet<string>(identifierComparer);
        foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            var propColumnAttr = property.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));  // ITM-512
            knownColumns.Add(propColumnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                ?? property.Name);
        }
        return knownColumns;
    }

    /// <summary>[Unique] 派生索引名占位——与 TableModel 的 ux_{table}_{column} 命名一致。
    /// ITM-607: 走基类链（同其他 PALORM 检查）——基类 [Unique] 属性同样需占位检查。</summary>
    private static void ReserveUniqueDerivedIndexNames(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, string tableName, HashSet<string> seenNames)
    {
        foreach (var member in SourceGenerationValidation.EnumerateMappedProperties(type))
        {
            if (!member.GetAttributes().Any(a => SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Unique)))  // ITM-512
                continue;
            var columnAttr = member.GetAttributes().FirstOrDefault(a =>
                SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));  // ITM-512
            string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? member.Name;
            string derivedName = $"ux_{tableName}_{columnName}";
            // ITM-874（r23）+ G06（2026-12-09）：派生名超长（UTF-8 字节数）——编译期报错
            // （不自动截断，防撞名）
            if (SourceGenerationValidation.ExceedsMaxIndexNameLength(derivedName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(IndexNameTooLong,
                    member.Locations.FirstOrDefault() ?? type.Locations[0],
                    derivedName, SourceGenerationValidation.Utf8ByteCount(derivedName),
                    type.Name, MaxIndexNameLength));
            }
            if (!seenNames.Add(derivedName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration,
                    member.Locations.FirstOrDefault() ?? type.Locations[0],
                    type.Name,
                    $"[Unique] on '{member.Name}' derives index name '{derivedName}', which is already used on this entity"));
            }
        }
    }

    /// <summary>验证所有 [Index] 属性——名称/列/已知列引用/同名冲突。</summary>
    private static void ValidateIndexAttributes(
        SymbolAnalysisContext ctx, INamedTypeSymbol type,
        HashSet<string> seenNames, HashSet<string> knownColumns)
    {
        foreach (var indexAttr in type.GetAttributes().Where(a =>
            SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Index)))  // ITM-512
        {
            var location = indexAttr.ApplicationSyntaxReference?.GetSyntax(ctx.CancellationToken).GetLocation()
                ?? type.Locations[0];

            if (indexAttr.ConstructorArguments.Length < 2
                || indexAttr.ConstructorArguments[0].Value is not string indexName
                || string.IsNullOrWhiteSpace(indexName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration, location,
                    type.Name,
                    "no valid name; declare [Index(\"name\", \"col1\", ...)]"));
                continue;
            }

            // ITM-874（r23）+ G06（2026-12-09）：显式名超长（UTF-8 字节数）——与派生名同型面一次覆盖
            if (SourceGenerationValidation.ExceedsMaxIndexNameLength(indexName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(IndexNameTooLong, location,
                    indexName, SourceGenerationValidation.Utf8ByteCount(indexName),
                    type.Name, MaxIndexNameLength));
            }

            if (!TryGetIndexColumns(indexAttr, out string[] columns))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration, location,
                    type.Name,
                    $"[Index(\"{indexName}\")] declares no columns; it would be silently dropped"));
                continue;
            }

            CheckIndexColumnReferences(ctx, type, location, indexName, columns, knownColumns);

            if (!seenNames.Add(indexName))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration, location,
                    type.Name,
                    $"index name '{indexName}' is declared more than once"));
            }
        }
    }

    /// <summary>提取 [Index] 的列名数组；返回 false 表示列名为空。</summary>
    private static bool TryGetIndexColumns(AttributeData indexAttr, out string[] columns)
    {
        columns = indexAttr.ConstructorArguments[1].Values
            .Select(static v => v.Value as string)
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Cast<string>()
            .ToArray();
        return columns.Length > 0;
    }

    /// <summary>校验索引引用的列都在 knownColumns 中（ITM-565）。</summary>
    private static void CheckIndexColumnReferences(
        SymbolAnalysisContext ctx, INamedTypeSymbol type, Location location,
        string indexName, string[] columns, HashSet<string> knownColumns)
    {
        foreach (string column in columns)
        {
            if (!knownColumns.Contains(column))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidIndexDeclaration, location,
                    type.Name,
                    $"[Index(\"{indexName}\")] references column '{column}' " +
                    "which does not exist on the entity; CREATE INDEX would fail at MigrateAsync"));
            }
        }
    }

    // ITM-590: 跨类型共享程序集表名缓存——此前 GetAssemblyTableNames 每类型独立扫描整个
    // 程序集（O(N×M)），大型项目编译期可感知。改为编译期内通过 CompilationStartAction
    // 注册的局部缓存（由 Roslyn 管理生命周期，符合 RS1008：不存储编译期符号到分析器字段）。
    private static HashSet<string> BuildAssemblyTableNames(IAssemblySymbol assembly, StringComparer identifierComparer)
    {
        // 2026-10-22 终审 P2-7：比较器按目标方言——PG 引号标识符大小写敏感（Ordinal），
        // 仅 MySQL/SQLite 时保持 OrdinalIgnoreCase（其表名不敏感）。
        var names = new HashSet<string>(identifierComparer);
        foreach (var module in assembly.Modules)
        {
            foreach (var type in GetAllTypes(module.GlobalNamespace))
            {
                var tableAttr = type.GetAttributes().FirstOrDefault(a =>
                    SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));  // ITM-512
                // r19/ITM-685：无显式表名时默认表名 = 类型名（与 TableModel.cs:38-39、
                // ValidateIndexDeclarations L1061 同口径）——此前只登记显式名，
                // [ForeignKey("TypeName",…)] 指向裸 [Table] 实体时 PALORM003 误报。
                if (tableAttr is null) continue;
                string name = tableAttr.ConstructorArguments.FirstOrDefault().Value as string
                    ?? type.Name;
                names.Add(name);
            }
        }
        return names;
    }

    /// <summary>G14（2026-12-10，P2）：表名 → 列名集合（当前程序集内全部 [Table] 实体）——
    /// 列名推导 = <c>[Column] 值 ?? 属性名</c>（与 TableModel 单一口径），走基类链。
    /// 同表名多实体（运行时 Registry 会拒绝重复注册）时列集合并，校验只做宽松超集判定。</summary>
    private static Dictionary<string, HashSet<string>> BuildAssemblyColumnMap(
        IAssemblySymbol assembly, StringComparer identifierComparer)
    {
        var map = new Dictionary<string, HashSet<string>>(identifierComparer);
        foreach (var module in assembly.Modules)
        {
            foreach (var type in GetAllTypes(module.GlobalNamespace))
            {
                var tableAttr = type.GetAttributes().FirstOrDefault(a =>
                    SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Table));
                if (tableAttr is null) continue;
                string tableName = tableAttr.ConstructorArguments.FirstOrDefault().Value as string
                    ?? type.Name;
                if (!map.TryGetValue(tableName, out HashSet<string>? columns))
                {
                    columns = new HashSet<string>(identifierComparer);
                    map.Add(tableName, columns);
                }
                foreach (IPropertySymbol property in SourceGenerationValidation.EnumerateMappedProperties(type))
                {
                    var columnAttr = property.GetAttributes().FirstOrDefault(a =>
                        SourceGenerationValidation.IsPalORMAttribute(a, PalORMAttributeNames.Column));
                    string columnName = columnAttr?.ConstructorArguments.FirstOrDefault().Value as string
                        ?? property.Name;
                    columns.Add(columnName);
                }
            }
        }
        return map;
    }

    private static IEnumerable<INamedTypeSymbol> GetAllTypes(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
            yield return type;
        foreach (var childNs in ns.GetNamespaceMembers())
            foreach (var type in GetAllTypes(childNs))
                yield return type;
    }
}
