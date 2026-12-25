# PalORM API 参考

> v7.8.0 · .NET 10 · C# 14 · 源生成器驱动 · 零运行时反射
> 测试: 全仓库 2577 项 `[Test]` 声明（Core + SourceGen + Integration；外部 DB 测试标注 `Category=ExternalDatabase` 不计入 badge，B14 口径）
> 构建: 0 警告 / 0 错误（SonarAnalyzer P0+P1 全 error）
> Native AOT: 三 Provider publish + 原生运行通过

---

## P0 — 核心功能

### Schema & 迁移 (5/5)

| # | API | 实现位置 | 说明 |
|---|------|------|------|
| M1 | `MigrateAsync()` | `DataSession.Schema.cs` | 从 `CreateTableSqlByDialect` 选择方言 DDL；拒绝旧无方言片段；建表/索引 DDL 与漂移检测期间持库级迁移锁（`EnableMigrationLock`，默认开；PG advisory lock / MySQL `GET_LOCK`，SQLite 无原语自动跳过） |
| M2 | `SeedAsync<T>(IEnumerable<T>)` | `DataSession_Bulk.cs` | 非默认稳定主键，事务内 Upsert 幂等 |
| M3 | `ValidateSchemaAsync<T>()` → `List<string>` | `DataSession.Schema.cs` | `ConfigureSchemaCommand()` 配置安全命令 |
| M6 | `MigrationResult.SchemaDrift` + `DbOptions.ValidateMigrationDrift` | `DataSession.Schema.cs` / `DbOptions.cs` | 迁移后漂移检测（默认开启，ADR-W）：检出「实体声明了而库内不存在」的列与缺失表，写入结果对象并记 Warning。PostgreSQL/MySQL 一次 `information_schema` 查询取全部表列，SQLite 逐表 `PRAGMA table_xinfo`（含 `[Computed]` 生成列） |
| M4 | `[Unique]` / `[Index]` | `Annotations.cs` | 三方言索引 DDL（ADR-B） |
| M5 | `[Index(name,cols,unique)]` | `Annotations.cs` | 复合索引 |

### 版本化迁移工具链（7.8.0，M1；设计见 [M1 设计说明](M1-迁移工具链-设计说明-2026-12-17.md)）

| API | 说明 |
|------|------|
| `new MigrationRunner<TProvider>(session)` | 版本化迁移执行器；脚本来自 `[SqlFile("Migrations/…")]` 编译期嵌入清单（版本名取文件名、down 为 `{version}.down.sql`、checksum 编译期 SHA-256 固化）。版本命名推荐固定宽度补零数字前缀（`0001_init.sql`）；未补零的纯数字前缀按自然序执行（`1` < `2` < `10`，target 过滤同口径）；仅大小写不同的版本名（如 `V1_a` 与 `v1_a`）会在执行任何脚本前被拒绝（MySQL 版本表主键不区分大小写） |
| `runner.MigrateUpAsync(ct?)` / `MigrateUpAsync(targetVersion, ct?)` | 自举 `__PalORM_Migrations` 版本表（version/name/checksum/applied_at），按版本升序执行 up（已执行版本比对 checksum，篡改/变更拒绝并报版本号；重复执行无副作用）；全程复用迁移锁（SQLite/PG 单事务，SQLite Serializable → BEGIN IMMEDIATE） |
| `runner.MigrateDownAsync(targetVersion, ct?)` / `MigrateDownAsync(ct?)` | 按版本降序回退已执行且 `version > targetVersion` 的版本（空 = 全部）；缺 down 脚本在预检阶段拒绝并列出缺失版本号；down 只保证结构回退、不保证数据回退 |
| `new SchemaScriptGenerator<TProvider>(session)` | schema 差异脚本生成器（只产出文本、不执行） |
| `generator.GenerateAsync<T>(ct?)` / `GenerateAsync(ct?)` | 对照实体元数据与库内列/索引，产出建表、`ALTER TABLE … ADD COLUMN …`、`CREATE INDEX`、`CREATE UNIQUE INDEX` 文本；表结构与库内一致时返回空列表 |
| `MigrateAsync` 互斥 | 检测到 `__PalORM_Migrations` 版本表时 `MigrateAsync` 抛 `InvalidOperationException`（消息含表名与 `MigrationRunner` 替代入口）；空库上两者均可启动，两套机制不混用 |

### 编译时验证 — 58 条 PALORM 诊断（53 条分析器 + 5 条生成器：PALORM041/045/046/061/062）
> P3-18 边界说明：`PalORM.SourceGen` 的公开 `DiagnosticDescriptor` 构成公开面（规则 ID 与
> 描述文本供测试、抑制配置与 IDE 引用），但生成器/分析器类型本身不承诺 API 兼容；诊断 ID 永不复用。
> PALORM006/007 已删除（006 由 SqlFileEmitter Obsolete-error 机制承担，007 占位移除）；
> PALORM011 随 `[Schema]`/`[Database]` 属性在 7.2.0 删除（限定名配置已无可用写法）。
> PALORM017 已删除（r24，ITM-899）：v6.1 起 StoreAs 参与读写双路径后停报，描述符与
> 空方法为死残留——ID 永不复用（诊断编号历史保留记录）。
> v5.0 扩充（2026-07-26）：PALORM023-027（实体级硬规则）+ PALORM031-033（调用级 API 误用）+ PALORM034-037/040（防静默错误）。
> v7.2 扩充（2026-08-26，ITM-640 收口）：PALORM042-044——生成器 throw/静默跳过的编译期定位面（分工同 022：分析器定位报错，生成器防御性跳过）。
> v6.0 扩充（R2）：PALORM047/048——[DefaultValue] DDL 落地的编译期契约（互斥三态 + 表达式快检），
> PALORM017 对 [DefaultValue] 停报（已参与 DDL）。
> v6.0 扩充（R1）：PALORM049/050——[Projection] DTO 投影的编译期契约（×[Table] 互斥 +
> [OwnedJson] 禁止）。
> v6.0 扩充（R3）：PALORM051——[Column] 架构参数值域；PALORM017 对 Length/Precision/Scale/
> TypeName 停报（已参与 DDL），仅 StoreAs 仍告警。
> 评审批次（2026-09-02）：新增 PALORM045（生成器 transform 失败面兜底 Warning——分析器规则被
> .editorconfig/ruleset 抑制时实体静默跳过的唯一编译期线索）；PALORM003 因带已知多程序集误报、
> 默认严重度由 Error 复议为 Warning；PALORM041 category 归一为 "PalORM"；PALORM020 消息改为
> 真实格式模板（"Invalid [Index] declaration on type '{0}': {1}"）。
> 评审批次（2026-09-10，r21）：新增 PALORM041（[SqlTemplate] 同命名空间重名）与 PALORM046
> （[SqlTemplate] 声明形状/生成类名冲突）；PALORM031 由 Error 降为 Warning——SQLite 方言回退
> 逐条路径使其在该方言合法可用，而分析器无 Provider 信息（ITM-752）。
> v7.3 扩充（2026-12-08）：PALORM061（SqlFile 结构不完整）、PALORM062（SqlFile 占位符形态）
> 与 PALORM063（Compile 字面量结构）——061/062 由生成器报告并定位到 .sql 文件，063 由分析器
> 报告并定位到 Compile 调用的字面量实参。关闭方式按通道区分：063 可用
> `dotnet_diagnostic.PALORM063.severity = none`；061/062 是生成器诊断，Roslyn 不把生成器诊断
> 纳入 .editorconfig 严重度配置（2026-12-08 真实 MSBuild 探针确认），逐条关闭用
> `<NoWarn>$(NoWarn);PALORM061</NoWarn>`，整体关闭用 `<PalORMSqlChecks>off</PalORMSqlChecks>`。
> 价值分层：P0 防崩溃（throw）/ P1 防静默错误（不 throw 但数据错/安全绕过）/ P2 风格。
> 下表按五组展示（实体建模 / 列映射 / 查询调用 / SQL 资产 / 生成器契约），组内按编号升序；
> 修复列给出可直接执行的下一步，由文档门禁 D20 机械校验 ID 集合、区间展开、动作词与分组覆盖。

#### 实体建模（31 条）

| 规则 | 说明 | 层级 | 修复 |
|------|------|------|------|
| PALORM001 | [Table] 实体必须有 [Key] | P0 | 在实体上补 `[Key]`；主键须唯一且 setter 非 init |
| PALORM003 | [ForeignKey] 引用表不存在（默认 Warning——多程序集场景可误报，ADR-D 已裁决 D3） | P1 | 补被引用实体的 `[Table]` 与列映射；跨程序集误报可按项目降级 |
| PALORM064 | [ForeignKey] 被引用列在目标表不存在（表在当前程序集内存在） | P0 | 修正 `[ForeignKey]` 的列名，或补目标实体对应列的 `[Column]` 映射 |
| PALORM004 | [ForeignKey] 缺 OnDelete | P2 | 在 `[ForeignKey]` 上补 `OnDelete = DeleteAction.NO ACTION` 或明确的级联策略 |
| PALORM008 | Object OwnedJson 需要源生成的 JSON 上下文 | P0 | 补 `[JsonSerializable(typeof(T))]` 的 partial `JsonSerializerContext` 并传入 `[OwnedJson(typeof(Ctx))]` |
| PALORM009 | OwnedJson 上下文与属性类型不匹配 | P0 | 改用覆盖该属性类型的上下文，或在上下文类上补 `[JsonSerializable]` 声明 |
| PALORM010 | OwnedJson 声明不受源生成支持 | P0 | 改用顶层具名上下文类型；泛型或嵌套上下文改为非泛型顶层 partial 类 |
| PALORM012 | 并发令牌类型不支持 | P0 | 把令牌属性改为非可空 `int`/`long`，且 setter 可写、非 init |
| PALORM013 | 多个并发令牌 | P0 | 只保留一个 `[ConcurrencyCheck]` 属性，其余删除该特性 |
| PALORM014 | [SoftDelete] 必须有 deleted_at 列 | P0 | 补 `[Column("deleted_at")]` 属性，或删除 `[SoftDelete]` |
| PALORM015 | 实体形状不受源生成支持 | P0 | 改为非泛型、非抽象、非静态、有公共无参构造的 class/struct |
| PALORM016 | 属性值映射不支持 | P0 | 改为白名单类型，或补 `[Converter]` 显式转换 |
| PALORM018 | [TenantAware] 必须有 tenant_id 列 | P0 | 补 `[Column("tenant_id")]` 属性，或删除 `[TenantAware]` |
| PALORM019 | 复合主键不支持 | P0 | 只保留一个 `[Key]`；其余主键列改普通列并补唯一索引 |
| PALORM022 | 主键声明不受源生成支持 | P0 | 主键改为非可空单属性、setter 非 init，并使用白名单键类型 |
| PALORM023 | 实体无可插入列 | P0 | 移除全部列的 `[IgnoreOnInsert]`，或补至少一个可写列 |
| PALORM024 | 实体无可更新列 | P0 | 移除全部列的 `[IgnoreOnUpdate]`/`[Computed]`，或补至少一个可写非主键列 |
| PALORM025 | [Timestamp] 标在非时间类型 | P0 | 把属性改为 `DateTime`/`DateTimeOffset` 等受支持时间类型 |
| PALORM026 | [NotMapped] 与映射特性互斥 | P0 | 删除 `[NotMapped]`，或删除同属性上的 `[Column]`/`[OwnedJson]` 等映射特性 |
| PALORM027 | [Converter] 与 [OwnedJson] 互斥 | P0 | 二选一：保留 `[Converter]` 或 `[OwnedJson]`，删除另一个 |
| PALORM034 | [Key] 非默认初值让 SaveAsync 永远走 Update | P1 | 去掉主键属性初始化器（`= ...`），改由插入或自增赋值 |
| PALORM035 | [ConcurrencyCheck]+[IgnoreOnInsert] 乐观锁基线为 0 | P1 | 删除 `[IgnoreOnInsert]`，让插入写入初始令牌值 |
| PALORM037 | [Required] + 可空注解矛盾 | P1 | 去掉属性类型的 `?`，或改用可空类型并移除 `[Required]` |
| PALORM040 | [TenantAware] 租户列可空（跨租户数据可见） | P1 | 把 tenant_id 属性改为非可空类型并补 NOT NULL |
| PALORM042 | [Timestamp]+[Computed] 同标（GENERATED 列不得带 DEFAULT） | P0 | 二选一：删除 `[Computed]`，或删除 `[Timestamp]` |
| PALORM049 | [Projection] 与 [Table] 同标 | P0 | 删除其中一个特性：实体用 `[Table]`，只读投影用 `[Projection]` |
| PALORM050 | [Projection] 属性带 [OwnedJson] | P0 | 投影属性改为 `string` 接收原始 JSON，或移除 `[OwnedJson]` |
| PALORM067 | [Projection] 构造器映射不可用（无公有参数less构造且无可用构造器、多可用构造器歧义或参数未覆盖全部映射列） | P0 | 补公有参数less构造；或让唯一公有构造器的参数按名称/类型覆盖全部映射列（`[Column]` 映射名） |
| PALORM054 | SaveAsync 对 [ConcurrencyCheck] 实体必抛（UPSERT 无法遵守乐观锁） | P1 | 改用 `InsertAsync` 或 `UpdateAsync` |
| PALORM055 | [Key(PreventIdReuse = true)] 与 AutoIncrement = false 并存 | P1 | 删除 `PreventIdReuse = true`，或把 `AutoIncrement` 改为 true |
| PALORM057 | [Computed] 与自增 [Key] 同标 | P0 | 删除 `[Computed]`，或把主键改为 `AutoIncrement = false` |

#### 列映射（13 条）

| 规则 | 说明 | 层级 | 修复 |
|------|------|------|------|
| PALORM002 | 属性无 [Column] 建议添加 | P2 | 补 `[Column("column_name")]` 显式声明列名 |
| PALORM020 | 索引声明非法或冲突 | P0 | 修正 `[Index]` 的名称/列集合/唯一性；同名索引合并为一条声明 |
| PALORM021 | 多属性映射同一列名 | P0 | 改其中一个属性的 `[Column]` 名称，或删除重复映射 |
| PALORM043 | SQL 标识符含控制字符或为空（表/列/索引/FK 名） | P0 | 把标识符改为非空且不含 C0/C1/DEL 的字面量 |
| PALORM044 | [Computed] 表达式 NUL 或括号不平衡 | P1 | 修正表达式中的 NUL 或括号不平衡，或改为普通列 |
| PALORM047 | [DefaultValue] 与 [Computed]/[Timestamp]/自增 [Key] 互斥 | P0 | 删除 `[DefaultValue]`，或删除冲突的 `[Computed]`/`[Timestamp]`/自增配置 |
| PALORM048 | [DefaultValue] 表达式 NUL 或括号不平衡 | P1 | 修正表达式中的 NUL 或括号不平衡，或改用常量默认值 |
| PALORM051 | [Column] 架构参数值域非法 | P0 | 把 Length/Precision/Scale 改为非负且 Scale≤Precision；TypeName 去空白与控制字符 |
| PALORM052 | 索引名超最严方言上限（7.5.0 起 Error——此前 Warning 时实体照常生成并被服务端截断） | P0 | 把索引名改短到 PG NAMEDATALEN-1（63 **字节**，CJK 每字符 3 字节）以内；派生名 `ux_{表}_{列}` 同样受检 |
| PALORM053 | [Column(StoreAs)] 适用面非法 | P1 | 只在枚举属性上用 StoreAs；移除与 `[Converter]` 的重复通道；宽枚举改用 AsInt64 |
| PALORM056 | MySQL 索引键超 3072 字节 | P0 | 降低 `[Column(Length)]` 使 4×Length≤3072，或把列移出索引 |
| PALORM058 | MySQL 索引字符串列未显式声明 Length（回退 VARCHAR(255)） | P1 | 补 `[Column(Length = n)]` 显式声明，或把列移出索引与主键 |
| PALORM066 | 枚举列未声明 `[Column(StoreAs = ...)]`（默认按字符串存储，Info 级） | P2 | 按存储意图补 `StoreAs = AsInt32/AsInt64/AsString` 显式声明 |

#### 查询调用（9 条）

| 规则 | 说明 | 层级 | 修复 |
|------|------|------|------|
| PALORM005 | N+1 查询检测（循环内 From/Insert/Bulk/Save 等） | P0 | 把查询移出循环；批量场景改用 `WhereIn` 或 `BulkInsertAsync` 等批量 API |
| PALORM031 | BulkUpdateSetBasedAsync 对 [ConcurrencyCheck] 实体调用 | P1 | 改用 `BulkUpdateAsync` 或逐行 `UpdateAsync` |
| PALORM032 | Join/Include 引用未注册实体 | P0 | 给被引用类型补 `[Table]` 并确保参与生成 |
| PALORM033 | Select(projection) 后接终端调用必崩 | P0 | 改用 `QueryAsync<T>`/`QueryStructsAsync<T>` 物化投影 |
| PALORM036 | #nullable disable 下引用类型不生成 IsDBNull 守卫 | P1 | 把文件或项目改为 `#nullable enable`，或显式标注可空性 |
| PALORM059 | QueryBuilder 链式返回值被丢弃（临时接收者上无效果） | P1 | 把结果赋值给变量或继续链式调用，避免丢弃返回值 |
| PALORM060 | Select 仅影响 ToSql/AsDryRun 预览 | P2 | 预览用 `ToSql`/`AsDryRun`；物化投影改用 `QueryStructsAsync<T>` 配 `[Projection]` |
| PALORM063 | Compile 字面量 SQL 结构不完整 | P1 | 按诊断给出的 SQL 行列补全注释/引号/括号，或修正 `@` 占位符形态 |
| PALORM065 | SaveAsync 对带非主键唯一索引的实体：MySQL 按任意唯一键冲突更新（可能更新主键不同的行），PG/SQLite 抛唯一约束异常 | P1 | 按冲突语义改用 `InsertAsync`/`UpdateAsync`，或确认 MySQL 的更新目标符合预期 |

#### SQL 资产（3 条）

| 规则 | 说明 | 层级 | 修复 |
|------|------|------|------|
| PALORM041 | [SqlTemplate] 同命名空间内模板名重复 | P1 | 把模板名改为命名空间内唯一，或合并为一个模板 |
| PALORM061 | SqlFile 结构不完整（注释、引号、括号、美元引号、控制字符） | P0 | 按诊断给出的 .sql 行列补全定界符，或删除控制字符 |
| PALORM062 | SqlFile 占位符形态非法 | P2 | 把 `@` 后的参数名改为字母或下划线开头的 `@pN` |

#### 生成器契约（2 条）

| 规则 | 说明 | 层级 | 修复 |
|------|------|------|------|
| PALORM045 | 生成器兜底：实体被跳过且无对应分析器诊断时的编译期提示 | P1 | 补同实体上其他 PALORM 诊断指出的声明；规则被抑制时恢复对应规则 |
| PALORM046 | [SqlTemplate] 声明形状非法或生成类名冲突 | P1 | 改为 public/static/无参/非泛型方法，宿主类改 partial，名字避开关键字 |

### 基础注解 (21 个)

`[Table]` `[Column]` `[Key]` `[NotMapped]` `[ForeignKey]`（随 `CREATE TABLE` 内联生成三方言表级 FK 子句，`OnDelete` 显式必填、默认 NO ACTION；引用表/列名为字面 DDL 名，须与被引用实体实际映射列名逐字对齐——PG 引号标识符大小写敏感；SQLite 引擎强制需连接级 `PRAGMA foreign_keys=ON`，已建表不补齐属迁移幂等新建口径） `[ConcurrencyCheck]` `[IgnoreOnInsert]` `[Required]` `[DefaultValue]` `[Timestamp]` `[Computed]` `[SensitiveData]` `[Converter]` `[SoftDelete]` `[TenantAware]` `[OwnedJson]` `[Index]` `[Unique]` `[SqlFile]` `[SqlTemplate]` `[Projection]`（v6.0 R1：DTO 投影物化——`QueryAsync<T>`/`GridReader.Read<T>`/存储过程结果集直接映射到非表类型，ordinal 契约同 ADR-A；不生成写命令与迁移 DDL；当前开发线起支持 `readonly struct` 投影，配合 `QueryStructsAsync<T>` 零每行堆分配）

### 查询构建器 (struct QueryBuilder&lt;T&gt;)

| API | 说明 |
|------|------|
| `From<T>()` | 返回 struct（值类型，copy-on-write） |
| `.Where(FormattableString)` / `.OrWhere(...)` | 编译时参数化；传条件本体，勿带 `AND`/`OR` 前缀（链式调用自动补 `AND`，OR 组合用 `.OrWhere(...)`，带前缀抛 `ArgumentException`）；混合链按调用顺序左结合（`Where(A).Where(B).OrWhere(C)` = `(A AND B) OR C`） |
| `.WhereIn(expr, values)` / `.WhereNotIn(...)` | 自动分批（参数上限钳制） |
| `.OrderBy(expr)` / `.OrderByDescending` / `.ThenBy` / `.ThenByDescending` | 表达式排序 |
| `.Select(expr[])` | 源生成列映射投影（仅 DryRun/ToSql） |
| `.Take(n)` / `.Skip(n)` | 分页 |
| `.GroupBy(expr)` / `.Having(FormattableString)` | 聚合 |
| `.InnerJoin<T>()` / `.LeftJoin` / `.RightJoin` | JOIN。**每个参与实体的默认过滤都生效**（7.6.1）：主实体的软删/租户条件按主表名限定，被连接实体的条件注入 ON（`LEFT JOIN` 保留左行）；`IgnoreFilters()` 对全部参与实体生效。`RIGHT JOIN` 任一侧有默认过滤时抛 `NotSupportedException`（ON 无法过滤保留侧，请改用 `LEFT JOIN`）；`IgnoreFilters()` 下 RIGHT JOIN 不注入保留侧过滤，结果可能包含软删或跨租户行 |
| `.JoinRelated<TChild>(fk,pk)` / `.ThenJoinRelated<TGC,TP>(gk,pk)` | 多级导航 JOIN（原 `Include` / `ThenInclude`，7.2.0 更名） |
| `.Set(expr, value)` | UPDATE SET |
| `.With("cte", subquery)` | CTE |
| `.UnsafeWindowOver(func, over)` | 窗口函数 |
| `.SplitJoinQuery()` | 根查询模式（不执行导航装配） |
| `BulkInsertAsync(rows)` | 批量插入，走各方言最快形态（PG Binary COPY / MySQL LOAD DATA 或多值 INSERT / SQLite 行预编译）；**不回填自增主键** |
| `BulkInsertReturningAsync(rows)` | 批量插入并**回填自增主键**：PG/SQLite 走多行 `INSERT ... RETURNING`；MySQL 不支持，调用即抛 `NotSupportedException`。返回值为输入行数（7.5.0 只修正文档措辞，实际语义未变） |
| 批量原子性 | `BulkInsertAsync` 与 `BulkMergeAsync` 都包整段事务：任一批失败时已成功的批次同样回滚，**不留下已提交前缀**（2026-10-31 三方言实测，见 `BulkAtomicityTests`）。`BulkMergeAsync` 的重复主键按方言与语句边界分别定义：SQLite/MySQL 同批与跨批重复均为后写覆盖（last-wins）；PostgreSQL 同一语句内重复键报服务端错误（`ON CONFLICT DO UPDATE` 不能二次影响同一行），跨批重复按输入顺序覆盖；存在重复主键时请先去重。输入顺序与批间顺序保持，不重排或删除输入；唯一约束冲突才会失败并整段回滚 |
| `.ForUpdate()` / `.ForShare()` | 悲观锁（PostgreSQL / MySQL；SQLite 无行级锁，构建期抛 `NotSupportedException`） |
| `.Raw(string)` | 原始 SQL 逃生舱 |
| `.Tag("name")` / `.TagWithCaller()` | SQL 注释标签 |
| `.ForRead()` / `.ForWrite()` | 读写路由意图 |
| `.WithCommandTimeout(TimeSpan)` | 命令超时 |
| `.AsPrepared()` | DbCommand.PrepareAsync 预编译 |
| `.WithTransaction(tran)` | 显式事务绑定 |
| `.WithTracing()` / `.WithMetrics(name)` | ActivitySource + Meter（P3-22：仅按查询开启；全局开启用拦截器 AddInterceptor 统一埋点，或经 OTel 订阅 `PalORM` ActivitySource/Meter） |
| `.AsDryRun()` → `DryRunResult` | SQL + 参数预览 |
| `.ForEachAsync(action, ct?)` | 流式消费——逐行回调不物化列表（大结果集省整表 List 分配；语义契约见 XML doc） |
| `CreateBatch().Append(...)` 后 `.ExecuteNonQueryAsync()` | 显式批量——N 条非查询语句一次往返（PG 实测 3.4×/10 语句；MySQL 驱动批；SQLite 回退顺序执行）；自动绑定活跃事务 |

> **性能提示（表达式类构建器）**：上表中标注 `expr` 的方法接收 `Expression<Func<T, ...>>`。
> C# 在调用点构造表达式树，库无法缓存，每次调用都重建，实测每棵树 512 字节加 0.5~1.6 µs。
> 热路径上把 lambda 提到 `static readonly` 字段即可消除（`UPDATE`+`Set` 分配 −18%，
> 单行查询 + `OrderBy` 分配 −12%）。`Where` / `OrWhere` / `Having` 收 `FormattableString`，
> 不受影响。同一提示见 [最佳实践 · 边界与陷阱](最佳实践.md#10-边界与陷阱)。

### 执行方法 (QueryBuilderExtensions)

| API | 说明 |
|------|------|
| `.ToListAsync(ct)` | 全量物化 |
| `.FirstAsync(ct)` / `.FirstOrDefaultAsync(ct)` | LIMIT 1 |
| `.SingleAsync(ct)` / `.SingleOrDefaultAsync(ct)` | LIMIT 2 + 行数断言 |
| `.ToPageAsync(size, orderBy, lastValue?, descending?)` / `.ToPageAsync(size, orderBy, tieBreaker, cursor?, descending?)` | Keyset 游标分页 → `(rows, total)`；单键重载要求排序列唯一非空，双键重载以主键 tie-breaker 构成稳定全序（防同值组切开漏行，拒绝可空排序列与非主键 tie-breaker） |
| `.ToKeysetPageAsync(size, orderBy, lastValue?, descending?)` / `.ToKeysetPageAsync(size, orderBy, tieBreaker, cursor?, descending?)` | 仅续页 keyset 分页 → `(rows, hasMore)`：取 `pageSize+1` 行判 `HasMore`，不查询总数；排序键约束同 `ToPageAsync` 双键重载 |
| `.ExecuteUpdateAsync(ct)` | UPDATE 执行（要求 `Set` 子句） |
| `.ExecuteDeleteAsync(ct)` | DELETE 执行（要求至少一个用户 `Where`；`[SoftDelete]` 实体改写成 `UPDATE deleted_at`；`Set`/`Take`/`Skip`/`Join`/`OrderBy`/`GroupBy`/`Having`/`Lock`/`Window`/CTE 构建期拒绝） |
| `.QueryMultipleAsync(sql)` → `GridReader` | 多结果集（单活动读取）；builder 旧宿主已于 7.2.0 删除，唯一入口是 `session.QueryMultipleAsync<T>(sql, readFromReplica, ct)` |

### 直查 / CRUD

| API | 实现 |
|------|------|
| `QueryAsync<T>(FormattableString)` | 源生成 RowFactory 物化 |
| `QueryFirstAsync<T>(...)` / `QuerySingleAsync<T>(...)` | 限制行数 |
| `ScalarAsync<T>(FormattableString)` | 标量 |
| `GetAsync<T>(object key)` | 按主键 |
| `GetByKeyManyAsync<T>(IReadOnlyList<object> keys)` | 多键点读：SQLite 单参数 `json_each`、PostgreSQL `= ANY(数组)`、MySQL 单参数 `JSON_TABLE`（8.0.4+；更低版本与 Guid/byte[] 等键形态回退分批 `IN`）。软删/租户过滤照常适用；缺键静默跳过、空集合不发 SQL、返回顺序不承诺输入序。实测比逐键 `GetAsync` 快 5.0~7.8 倍、内存低 3.2~3.5 倍（`bench/crossbench/ReadManyProbe`，2026-11-05）；MySQL `JSON_TABLE` 对 20K 键比 `IN` 分批快 2.1 倍（`tmp/probe-json-table`，2026-12-06） |
| `GetAllAsync<T>()` | 全表 |
| `DiagnoseBulkUpdateConflictsAsync<T, TKey>(keys, expectedVersions)` | 版本化批量更新的行级冲突诊断（ADR-P v2）：返回 `Missing`（删除/已软删/跨租户，与更新同视角）与 `VersionMismatch`（库内版本）。按输入序；空列表=无冲突；只读、不上更新热路径、不替代乐观锁判定。整型与字符串主键 |
| `InsertAsync<T>(T)` → `T` | PG/SQLite RETURNING / MySQL LAST_INSERT_ID |
| `UpdateAsync<T>(T)` | 乐观锁自动检查；[TenantAware] 的 tenant_id 不在 SET 内 |
| `UpdateColumnsAsync<T>(T, [columns])` | 列子集更新：只 SET 选中列，未选列保持库内值；版本列照常 `+1`/冲突检测；租户谓词自动追加（宽表大值列只发被改列） |
| `QueryStructsAsync<T>(FormattableString)` | `[Projection] struct` 直查——每行零堆对象、`List<T>` 连续结构体数组（报表/大结果集） |
| `DeleteAsync<T>(object key)` | SoftDelete 更新 deleted_at / 物理删除 |
| `HardDeleteAsync<T>(object key)` | 绕过 `[SoftDelete]` 的物理删除（数据清理与合规删除）；租户条件照常追加；与非软删实体的 `DeleteAsync` 逐指令等价 |
| `RestoreAsync<T>(object key)` | 软删行恢复：`UPDATE deleted_at = NULL WHERE pk = @p0 AND deleted_at IS NOT NULL`；仅 `[SoftDelete]` 实体（否则抛 `NotSupportedException`）；重复恢复返回 0 |
| `SaveAsync<T>(T)` | UPSERT（默认键 Insert / 非默认键 Upsert）；冲突更新不改 tenant_id。**三方言差异（7.6.1）**：实体带非主键唯一索引时，MySQL 的 `ON DUPLICATE KEY UPDATE` 对任意唯一键冲突生效（可能更新主键不同的既有行），PG/SQLite 只处理主键冲突并抛唯一约束异常；分析器报 PALORM065 |
| `ExecuteAsync(FormattableString)` → `int` | DDL/DML 直执 |

### 原生 SQL 参数增强（7.9.0）

| API | 实现 |
|------|------|
| `SqlIn.Values(IEnumerable<T>)` | 插值洞内展开为 `@p0, @p1, …` 占位符列表（三方言）；调用时快照为类型化数组；空集合抛 `ArgumentException`，展开后参数总量超方言上限在格式化阶段抛；不进入 4096 形状缓存、不走复用命令槽 |
| `SqlAny.Of(IEnumerable<T>)` | 仅 PostgreSQL：生成单个 `@pN` 并绑定类型化数组（`= ANY(@p0)`），SQL 文本与列表长度无关；非 PG 抛 `NotSupportedException`，元素类型不在 Provider 数组白名单时抛 `NotSupportedException` |
| `SqlParam.WithDbType<T>(value, DbType)` | 单参数显式设置通用 `DbType`（三方言） |
| `SqlParam.WithProviderType<T>(value, providerType)` | 单参数 Provider 私有类型提示：PG 支持 `jsonb`/`json`/`uuid`/`bytea`/`text`/`timestamptz`（未知名称抛 `ArgumentException` 并列出支持项）；MySQL/SQLite 抛带方言提示的 `NotSupportedException` |
| `StoredProcBuilder.WithInputOutputParam<T>(name, value)` | 绑定 `ParameterDirection.InputOutput`，执行后经 `GetOutputValue<T>` 读取 |
| `StoredProcBuilder.WithOutputParam<T>(name, Action<T?>)` | 输出参数完成回调：命令成功且读取器释放后调用一次，`DBNull` 转 `default(T)`，回调异常向上传播；`QueryAsync<T>` 与 `ExecuteAsync` 均触发 |
| `DbOptions.MapQueryColumnsByName` | 默认 `false`；开启后原生 SQL/存储过程结果集按映射列名（`OrdinalIgnoreCase`）解析下标（任意列序/别名；缺列与重名列抛 `InvalidOperationException`；多余列忽略；空结果集不解析） |
| `[Projection]` 构造器物化 | 无公有参数less构造的类投影按唯一可用公有构造器物化（参数按映射列名匹配、类型一致、覆盖全部映射列）；位置 `record class` 与只读构造类可用 |

> 包装类型不参与敏感列掩码登记：`SqlIn` / `SqlAny` / `SqlParam` 的实参按手写 SQL 实参处理，不进入 `QueryContext.SensitiveParameterMasks`（该表仅登记 builder `Set(member, value)` 与批量写路径的 `[SensitiveData]` 列）。

### 写入 / 批量

| API | 实现 |
|------|------|
| `BulkInsertAsync<T>(items, batchSize)` | PG Binary COPY / SQLite+MySQL 多值 INSERT；显式批宽只能收紧（参数上限与行数上限双约束，超限在计划层拒绝） |
| `BulkUpdateAsync<T>(items, batchSize)` | 单事务 + 乐观锁；PG/MySQL 版本化实体走单语句（能力不全回退 DbBatch 逐条）；租户列不在 SET 内；PG UNNEST 数组/版本化数组路径的显式批宽 7.5.0 起生效（此前静默硬编码 20000） |
| `BulkUpdateSetBasedAsync<T>(items, ct)` | 强制单语句多行 SET（PG `FROM VALUES`/UNNEST、MySQL `JOIN VALUES ROW`、SQLite 回退逐条）；结果计数为驱动受影响行数 |
| `DiagnoseBulkUpdateConflictsAsync<T, TKey>(keys, expectedVersions, ct)` | 批量更新冲突后的行级诊断（ADR-P v2）：只读、固定读主连接、与更新同视角（软删 + 租户过滤）；返回 `BulkUpdateConflict<TKey>` 序列（`Key` / `Kind`（枚举 `BulkUpdateConflictKind`：`Missing` \| `VersionMismatch`）/ `CurrentVersion`）；调用形状 `.DiagnoseBulkUpdateConflictsAsync(keys, expectedVersions)` |
| `BulkMergeAsync<T>(items, batchSize)` | 逐项 UPSERT；混合输入按连续段分批（默认键段/既有键段各自批量），段间保持调用方传入顺序（7.5.0，此前默认键行全部前置）；UNNEST UPSERT 路径的显式批宽同 7.5.0 起生效 |
| `BulkDeleteAsync<T>(keys)` | 500/批 IN 子句 |

批量公共前置检查：单行参数数超过方言参数上限时（如 SQLite 每行 >999 参数）在计划层抛 `InvalidOperationException`，消息含实际列数与上限（7.5.0，原在协议层失败不可归因）。

### 聚合

| API | 说明 |
|------|------|
| `CountAsync<T>(where?)` → `long` | 软删除自动过滤 |
| `AnyAsync<T>(where?)` → `bool` | 存在性判断：`SELECT 1 … LIMIT 1`，命中首行即短路，不做聚合计数、不物化整行；过滤与 `CountAsync` 同源；标量为 null 是合法结果（无匹配行） |
| `SumAsync<T>(expr)` → `decimal` | |
| `MaxAsync<T,TValue>(expr)` → `TValue?` | |
| `MinAsync<T,TValue>(expr)` → `TValue?` | |
| `AvgAsync<T>(expr)` → `double` | |

### 事务

| API | 说明 |
|------|------|
| `BeginTransactionAsync()` | 创建事务。手动事务回滚后内存实体的自增 ID / 版本号不会自动还原，复用该实例前请重新查询 |
| `UseTransaction(tran)` | 绑定外部事务 |
| `IsInTransaction` | 当前是否有活动事务（含自开与外部设入）。事务级语义 API 的前置自查点 |
| `WithTransaction(action)` / `WithTransaction<T>(func)` | 自动 Commit/Rollback + 异常保留 |
| `WithTransactionResult<T>(func, ct?)` → `TransactionResult<T>` | 事务结果双分支（7.8.0，M2）：四态 `TransactionOutcome`——`Committed`（`Value` 非空、`Error` null）/ `CallbackFailed`（回调抛出且事务已回滚）/ `CommitFailed`（提交阶段失败，回滚裁决成功或已终结；超时保留 `Data["PalORM.InfrastructureTimeout"]` 标记）/ `RolledBack`（回调失败或提交失败后回滚也失败，服务端事务状态未知；`Error` 为回滚失败 `PalORMException`，原失败异常在 `InnerException`，回滚异常本体在 `Error.Data["PalORM.RollbackException"]`）。调用方取消仍抛 `OperationCanceledException`；提交成功后的本地回填失败保留 `PalORM.CommittedWithPostCommitFailure` 标记并抛出。无返回值场景用 `ValueTask<TransactionResult<bool>>` 表达，不新增无返回值重载 |
| `SavepointAsync(tran, name)` / `RollbackToAsync(tran, name)` | 保存点 |
| `WithIsolationLevel(level)` | 隔离级别 |

### 会话池（DataSessionPool，v6.5）

| API | 说明 |
|------|------|
| `DataSessionPool<TProvider>.Create(options, maxIdleSize = 16)` | 创建会话池。`options` 为池基准配置（租期内的 With* 覆写在归还时复位回此形态；拦截器清单为池级共享且由调用方持有，会话归还释放租期加项） |
| `RentAsync()` | 租出会话——空闲复用（连接不健康的闲置项丢弃重建），无空闲新建。`await using` 消费，`DisposeAsync` 即归还 |
| `IdleCount` | 空闲会话数（诊断观测） |
| `IDataSessionFactory<TProvider>` | 池的 DI 友好抽象（`IdleCount` + `RentAsync`）；`DataSessionPool<TProvider>` 自身实现本接口，直接注册单例即可。`DataSessionFactory<TProvider>` 纯转发壳已在 7.2.0 删除 |

归还语义：瞬态状态（`WithTenant`/`IgnoreFilters`/`WithIsolationLevel`/`WithTimeout`/`WithRetry` 覆写、`AddInterceptor` 加项）全部复位（租期加项释放）；**复用槽（命令/参数池）、读连接、物化容量启发保留**——跨租期存活是池化的核心收益（单行 CRUD/查询命令复用槽在"一请求一会话"形态下不经池化永不激活）。归还门禁：活动事务、未消费的流式枚举器、并行读作用域未收口时 `DisposeAsync` 抛出。空闲上限：满员归还的会话真实释放（不放大物理连接占用）。SQLite 本地实测（探针）：GetByKey per-op 会话 45.5µs → 池化 3.3µs（13.8×），与长会话（2.5µs）只差约 1µs 租还成本。租出时对脏会话按 `IDbProvider.SessionResetStrategy` 分派连接态复位：SQLite 为 `None`（`PRAGMA` 由句柄登记在初始化期重置，脏句柄只重设 `foreign_keys`）；PostgreSQL 为 `ResetCommand`（`RESET ALL; RESET ROLE`）；MySQL 为 `CloseAndReopen`（关闭重开——`COM_RESET_CONNECTION` 释放服务端语句而驱动客户端预编译映射不清，池复用连接会携带过期映射，下一会话 Prepare 撞 1243）。复位后重放池基准 `SessionSetupSql`——修复上一租期原生 SQL 改写的 GUC/角色/会话变量带入下一租期。释放路径对脏会话同样按策略分派（`CloseAndReopen`/`DriverPoolReset` 直接清驱动池，其余走原地复位；复位失败时 `ClearPool` 销毁脏物理连接，防其被下一会话取用）。空闲超过 `PoolConnectionValidationInterval`（默认 30s，0=关闭）的会话租出时先执行 `SELECT 1` 探活（PG/MySQL），失败由池丢弃并换新。

### 调用形态选择判据

| 场景 | 形态 | 依据（PerfHub 实测，2,000 档，2026-11-05） |
|------|------|------|
| 会话寿命跨多个操作（同一请求内多次读写、报表批次） | 长会话：单 `DataSession` 复用 | 逐键读比 per-op 省 41%（SQLite）时延与 67% 内存；写省 20%~31% 时延 |
| 每请求一会话（Web/服务端典型形状） | `DataSessionPool` 租还 | 收益接近长会话（PG 读省 16%），且不必在业务代码里传会话对象 |
| 一次性或低频调用 | per-op：`CreateAsync` | 池化只多一次租还 |
| 单次大调用（整批批量插入） | per-op，不要池化 | 租还开销摊在单次调用上：SQLite/PostgreSQL 实测慢 7%~8%，MySQL 持平 |

实际数字与复现命令见 README「调用形态对照」。

### 入口选择矩阵（先看过滤语义）

PalORM 的两类读入口在**默认过滤**上行为不同：实体入口自动附加 `[SoftDelete]`/`[TenantAware]` 条件；原始 SQL 入口逐字执行 SQL，**不应用任何默认过滤**（租户会话可读到全部租户与已软删数据）。

| 目标 | 推荐入口 | 默认过滤 |
|------|----------|----------|
| 按主键/条件读实体（常规） | `GetAsync` / `From<T>().Where(...).ToListAsync()` | 自动（软删 + 租户） |
| 按主键集合读实体 | `GetByKeyManyAsync(keys)`（按主键集合，顺序不承诺） | 自动 |
| 全表/条件聚合 | `CountAsync` / `AnyAsync` / `SumAsync` / `MaxAsync` / `MinAsync` / `AvgAsync` | 自动 |
| 原始 SQL 读实体 | `QueryAsync<T>(sql)` / `QueryFirstAsync` / `QuerySingleAsync` | **不应用**（SQL 自带条件） |
| 原始 SQL 结构体投影 | `QueryStructsAsync<T>(sql)`（`[Projection] struct`） | **不应用** |
| 原始 SQL 流式 | `QueryAsyncEnumerable<T>(sql)` | **不应用** |
| 原始 SQL 标量 | `ScalarAsync<T>(sql)` | **不应用** |
| 原始 SQL DDL/DML | `ExecuteAsync(sql)` | **不应用** |
| 多结果集（会话级） | `QueryMultipleAsync<T>(sql)` | **不应用** |

写入口：`InsertAsync` / `UpdateAsync` / `SaveAsync`（UPSERT）/ `UpdateColumnsAsync`（部分列）。删除入口：`DeleteAsync`（软删）/ `HardDeleteAsync` / `ExecuteDeleteAsync`（按条件）/ `BulkDeleteAsync`。批量族：`BulkInsertAsync` / `BulkUpdateAsync`（能力支持时自动路由到版本化单语句）/ `BulkUpdateSetBasedAsync`（强制单语句）/ `BulkMergeAsync` / `SeedAsync`。

更新终结符：`From<T>().Set(...).ExecuteUpdateAsync()`；需要 builder 级修饰（`WithMetrics`/`WithTracing`/`WithCommandTimeout`）时在 builder 上设置后调用同一终结符。

事务双入口：`session.UseTransaction(tran)` 是会话级绑定（后续所有操作复用，`null` 清除）；`builder.WithTransaction(tran)` 是单查询级绑定（事务须属于 builder 主连接）。EF Core 用户可对照其 `UseTransaction` 与查询级 `Transaction` 参数。

会话创建三形态：per-op `DataSession.CreateAsync`、per-request `DataSessionPool.Create`、DI 抽象 `IDataSessionFactory<TProvider>`（由池直接实现）。选择判据见上一节。

#### 部分列更新：UpdateColumnsAsync 与 Set + ExecuteUpdateAsync

| 场景 | 推荐入口 | 依据 |
|------|----------|------|
| 有实体对象、按主键更新若干列 | `UpdateColumnsAsync(entity, columns)` | 单命令；列名表达式编译期校验；未选列不进 SET |
| 高频小更新（1~2 列、实体已加载） | `UpdateColumnsAsync(entity, ReadOnlySpan<string>)` | 列名重载零装箱；≤64 列全程零额外堆分配 |
| 按非主键条件更新（动态 WHERE） | `From<T>().Set(...).Where(...).ExecuteUpdateAsync()` | `UpdateColumnsAsync` 只按主键定位 |
| 多行同值更新（条件批量） | `From<T>().Set(...).Where(...).ExecuteUpdateAsync()` 或 `BulkUpdateAsync` | 后者走实体批量并自动路由版本化单语句 |
| 并发令牌实体（version 自增 + 冲突检测） | `UpdateColumnsAsync` / `UpdateAsync` / `BulkUpdateAsync` | builder 的 Set 路径不承载 `[ConcurrencyCheck]` 自增 |
| 需要 builder 级修饰（`WithMetrics`/`WithCommandTimeout`） | `From<T>().Set(...).WithMetrics(...).ExecuteUpdateAsync()` | `UpdateColumnsAsync` 没有 builder 修饰面 |

两端共同点：WHERE 自动含软删与租户过滤；写操作恒走主连接；返回值都是受影响行数。

### 查询管道（QueryPipeline，请求级单往返）

把多条彼此独立的**只读**查询合并为一次数据库往返。PostgreSQL 走 `NpgsqlBatch`（本机实测 4 条单键查询 249µs → 72~79µs/条，约 3.2~3.4×），MySQL 走 `MySqlBatch`（本机执行耗时时与顺序持平，WAN 下省 RTT）；SQLite 回退顺序执行（语义一致、无往返收益）。

| API | 说明 |
|------|------|
| `session.CreatePipeline()` | 创建管道。单次使用；`ExecuteAsync` 前可继续入队 |
| `pipeline.Query(builder)` → `PipelineQuery<T, TProvider>` | 入队实体列表查询；执行后 `.Value` 为 `List<T>` |
| `pipeline.QueryFirst(builder)` → `PipelineFirst<T, TProvider>` | 入队首行查询（自动 `Take(1)`）；执行后 `.Value` 为 `T?` |
| `pipeline.Count(builder)` → `PipelineScalar<TProvider>` | 入队 COUNT；执行后 `.Value` 为 `long` |
| `pipeline.QueryStructs<T>(sql)` → `PipelineStructQuery<T, TProvider>` | 入队原始 SQL 的结构体投影查询（`[Projection] struct`，每行零堆对象）；执行后 `.Value` 为 `List<T>` |
| `pipeline.ExecuteAsync(ct)` | 执行整批。活动事务自动绑定；各结果按入队顺序存放 |
| `pipeline.Dispose()` | 释放句柄（结果随之失效） |

契约：builder 入队即视为被消费（参数对象挂到批命令上，不得再次执行）；`AsPrepared`/`ForRead`/builder 级 `WithTransaction` 入队时明确拒绝；`WithTracing`/`WithMetrics` 受支持——各入队 builder 的开关合并为批级开关，由执行内核发射一份批级观测（7.2.0）；与并行读作用域互斥；拦截器按逻辑查询逐个 OnBefore/OnAfter，整批失败时 OnError 覆盖全部逻辑查询。

### 弹性配置

| API | 说明 |
|------|------|
| `.WithRetry(max, backoff?)` | 指数退避重试瞬时故障。v5.4 起覆盖连接建立与只读查询内置管线（From\<T\>() SELECT 族/GetAsync/GetAllAsync/聚合）；写入与事务内查询不自动重试。7.8.0 起熔断已移除，弹性仅由重试与超时承担 |
| `.WithTimeout(TimeSpan)` | 命令超时。到期后统一以 `TimeoutException` 呈现（驱动形态各异，见「方言差异与注意事项」）；覆盖 `ScalarAsync` / `GetAsync` / `GetAllAsync` 与查询管线（`ToListAsync` / `FirstOrDefaultAsync` / `ForEachAsync` / `ToPageAsync`） |
| `ExecuteWithResilience(operation)` | 手动弹性执行入口——任意操作（含非幂等写）的显式弹性通道 |

### 横切关注点

| API | 说明 |
|------|------|
| `[SoftDelete]` + `deleted_at` | 查询自动过滤 |
| `[TenantAware]` + `tenant_id` | 查询自动隔离；Update/BulkUpdate/UPSERT 冲突更新不写 tenant_id（Insert 由实体承载） |
| `[ConcurrencyCheck]` + Version | 乐观锁自动检查 |
| `IgnoreFilters()` | 显式跳过全局过滤；对本会话之后创建的查询构建器生效（已创建的 builder 保持 `From<T>()` 时的过滤快照，之后调用不改变它，执行时检测到状态漂移抛 `InvalidOperationException`）；作用面含主实体与被连接实体（JOIN 的 ON 条件同样跳过）；会话内无复位 API，管理查询后换会话（池化归还重租即可） |
| `WithTenant(id)` | 切换租户 |
| `AddInterceptor(IQueryInterceptor)` | OnBefore/OnAfter/OnError + 优先级（7.2.0 起接口标 `[Obsolete]`、v9 删除）；回调参数 `QueryContext`（`Sql` / `Parameters` / `SensitiveParameterMasks`） |
| `.AddCommandInterceptor(ICommandInterceptor)` | 命令级拦截：覆盖全部执行路径（S2，2026-12-05；`AuditCommandInterceptor` 为现成实现） |
| `.OnExecuting(in CommandContext)` / `.OnExecuted(in CommandContext, in CommandResult)` / `.OnFailed(in CommandContext, Exception)` | `ICommandInterceptor` 的三个回调（接口默认无实现，必须全部实现）；`CommandContext` 携带 SQL / `Parameters` / `Kind`（`CommandKind`）/ `Dialect`（`SqlDialect`）/ `InTransaction` / `IsReadRoute` / `SensitiveParameterMasks`；`CommandResult` 携带 `Elapsed`（执行耗时）与 `Rows`（受影响行数或物化行数，无法确定时 null） |
| `StoredProc("name").WithParam().WithOutputParam().ExecuteAsync()` | 存储过程（链式构建器类型 `StoredProcBuilder`） |
| `QueryAsyncEnumerable<T>(sql)` → `IAsyncEnumerable<T>` | 流式读取 |
| `HealthCheckAsync()` → `HealthResult` | SELECT 1 探活 |
| `GetRawConnection()` → `DbConnection` | 逃生舱 |

#### 拦截器与观测覆盖矩阵（2026-12-06）

两套拦截器分工：`IQueryInterceptor` 是查询语义钩子（既有覆盖面，7.2.0 标 `[Obsolete]`、v9 删除），`ICommandInterceptor` 是命令审计入口（全路径，唯一推荐入口）。同时注册会产生两份事件，且 `Priority` 不跨接口比较、重试语义相反（查询拦截器在重试核之外，命令拦截器按每次尝试触发），不要叠加。命令观测由 `DbOptions.EnableCommandTracing` / `EnableCommandMetrics` 开启（会话级默认）；builder 的 `WithTracing()` / `WithMetrics()` 是逐查询开关，两者是**合并**关系（任一开启即观测，同一命令只发一份样本）。

| 入口 | `IQueryInterceptor` | `ICommandInterceptor` | 命令级 Activity/Meter | 敏感参数掩码 |
|---|:--:|:--:|:--:|:--:|
| builder 读终结符（ToList/First/Single/ForEach/ToPage） | 是 | 是 | 开关开启时 | 无（读路径无 SET 掩码） |
| builder 写终结符（ExecuteUpdate/ExecuteDelete） | 是 | 是 | 开关开启时 | **有**（`Set` 写 `[SensitiveData]` 列时登记） |
| builder 聚合（Count/Any/Sum/Max/Min/Avg） | 否 | 是 | 开关开启时 | 无 |
| `GetAsync` / `GetAllAsync` / `GetByKeyManyAsync` | 否 | 是 | 开关开启时 | 无（实体属性路径无列掩码映射） |
| 会话原始 SQL 读（Query/First/Single/Scalar/Structs/Enumerable） | 否 | 是 | 开关开启时 | 无 |
| 会话聚合（Count/Any/Sum/Max/Min/Avg） | 否 | 是 | 开关开启时 | 无 |
| 单行写（Insert/Update/UpdateColumns/Delete/HardDelete/Restore/Save） | 否 | 是 | 开关开启时 | 无（同上，掩码表只随 `Set` 产生） |
| 批量族（BulkInsert/BulkUpdate/BulkDelete/BulkMerge/Seed） | 否 | 是（按批命令计数；Provider 内部 COPY 骨架除外） | 开关开启时 | 无（同上） |
| `StoredProc` | 否 | 是 | 开关开启时 | 无 |
| `SessionBatch`（用户语句） | 否 | 是（`CommandKind.Raw`） | 开关开启时 | 无 |
| `QueryPipeline` | 是（读项） | 是 | builder 或会话开关（合并） | 各入队 builder 掩码取并集 |
| `CompiledQuery` | 否 | 是 | 开关开启时 | 无 |
| `GridReader` 流式多结果集 | 否（流式契约不接查询拦截器） | 是（查询时 `OnExecuting`；行数/失败在 `DisposeAsync` 回填，Q12） | 开关开启时 | 无 |
| 迁移 DDL（建表/索引） | 否 | 仅 `InterceptInternalCommands=true`（`CommandKind.Ddl`） | 仅开关开启时 | 无 |
| 会话 setup / 健康检查 | 否 | 仅 `InterceptInternalCommands=true`（`Setup`/`HealthCheck`） | 仅开关开启时 | 无 |

数据由 `CommandInterceptorCoverageTests`（8 组入口族）与 `CommandInterceptorCoreTests`（内核语义 6 条）机械锁定；矩阵变更须同步测试。失败路径（读阶段）：列表、首行、流式、编译计划、查询管道、批量回填与 `GridReader` 在物化/逐行读取抛异常时均触发 `OnFailed` 并以 `error` 结束观测，连接类故障同时置判死（Q01a-c、Q12，`ReaderMaterializeCompletionTests`、`BulkFaultTests` 与 `QueryMultipleKernelCompletionTests` 锁定）。`CommandKind` 分类规则：builder 的 `ExecuteDeleteAsync` 报 `Delete`、聚合报 `Aggregate`、`SessionBatch`/`ExecuteAsync` 报 `Raw`（映射到 `raw` 操作名）——新增枚举值缺映射会抛异常（`CommandKindSingleSourceTests`）。

### 横切注解

| 注解 | 说明 |
|------|------|
| `[Column(StoreAs=...)]` | 存储格式。`AsString` 写入值不在枚举定义集时抛 `InvalidOperationException`（7.5.0，原静默 `ToString()` 写入）；`[Flags]` 组合值改用 `AsInt32`/`AsInt64` |
| `[Computed("SQL")]` | GENERATED ALWAYS AS ... STORED |
| `[SensitiveData]` | 标记敏感字段——`Set()` 写入该列的参数值在审计日志中以 `Mask`（默认 `***MASKED***`）替代（Where 手写 SQL 洞值为脱敏边界） |
| `[Converter(typeof(T))]` | 自定义值转换器，实现 `IValueConverter<TIn,TOut>` |
| `[OwnedJson]` / `[OwnedJson(typeof(Context))]` | JSON 序列化列 |
| `[SqlFile("path.sql")]` | 编译时嵌入 SQL 文件 |
| `[SqlTemplate("name")]` | 提取 FormattableString 为常量 |

---

## DbOptions

| 属性 | 说明 |
|------|------|
| `ConnectionString` / `ReadConnectionString` | 主库 / 只读副本（支持 `$ENV:VAR`） |
| `CommandTimeout` / `ConnectionTimeout` | TimeSpan。默认值基准见 `DbOptions.DefaultCommandTimeout`（30s 公开静态常量） |
| `OverallDeadline` | 整次操作总预算（默认 `TimeSpan.Zero` = 不设）。到期停止重试并抛带 `PalORM.InfrastructureTimeout` 标记的 `TimeoutException`（可与取消区分）；应大于 `CommandTimeout`，否则首次尝试即被总预算掐断 |
| `MaxRetries` / `RetryBackoff` | 重试策略 |
| `MaxPoolSize` / `MinPoolSize` | 连接池上限（默认 100）/ 空闲保留下限（默认 0 = 驱动默认；PG/MySQL 透传） |
| `PoolIdleTimeoutSeconds` / `PoolLifetimeMinutes` | 空闲回收秒数 / 连接最大存活分钟（默认 60） |
| `PoolConnectionValidationInterval` | 池空闲会话租出探活间隔（默认 30s，`TimeSpan.Zero` = 关闭）；超过间隔的租出先 `SELECT 1`，失败换新 |
| `SessionSetupSql` / `ReadSessionSetupSql` | 主连接 / 读副本连接首次激活后执行的一次性会话 SQL（分号分隔多语句，方言正确性由调用方保证；池化连接会据此重初始化，定制不带入不设本项的会话） |
| `Interceptors` | `List<IQueryInterceptor>`——查询级钩子（既有覆盖面） |
| `CommandInterceptors` | `List<ICommandInterceptor>`——命令级审计入口（全路径，S2 2026-12-05） |
| `InterceptInternalCommands` | 内部命令（Ddl/Setup/HealthCheck）是否也触发命令拦截器（默认 false） |
| `EnableCommandTracing` / `EnableCommandMetrics` | 命令级 Activity / Meter 观测（默认 false；builder 的 WithTracing/WithMetrics 是逐查询开关）。订阅源名用 `PalORMMetrics.ActivitySourceName` / `PalORMMetrics.MeterName`（均为 `"PalORM"`） |
| `LoggerFactory` | `ILoggerFactory?` |
| `ValidateQueryColumnOrder` | ADR-A 列序契约 |
| `MapQueryColumnsByName` | 7.9.0 原生 SQL 按列名映射（默认 false）：不要求列序与声明一致，首行前按 `OrdinalIgnoreCase` 解析；开启后由存在性检查替代列序校验（缺失/重名列抛 `InvalidOperationException`，多余列忽略，空结果集不解析）。仅作用于原生 SQL/存储过程，`From<T>()` 始终 ordinal |
| `ValidateMigrationDrift` | 迁移后 schema 漂移检测（默认 **true**，ADR-W）。`MigrateWithResultAsync` 比对实体声明列与库内实际列，结果写入 `MigrationResult.SchemaDrift` 并记 Warning。PostgreSQL/MySQL 一次 `information_schema` 查询，SQLite 逐表 `PRAGMA table_xinfo`；不需要的部署可显式关闭 |
| `IgnoreSoftDeleteOnUpdate` | 允许 `UpdateAsync`/`UpdateColumnsAsync`/`SaveAsync`/批量 UPSERT 改写已软删行（默认 **false**）。默认追加 `deleted_at IS NULL`（PG/SQLite UPSERT 冲突更新追加 WHERE，MySQL 逐赋值项 `IF(...)`）；逃生口只放行更新、不恢复行，恢复用 `RestoreAsync`。参与 UPDATE SQL 形状缓存键 |
| `EnableMigrationLock` | 迁移锁（默认 **true**）：`MigrateAsync` 在 DDL 期间持有数据库级命名锁，防并发迁移元数据锁死锁（PG 两级 advisory lock / MySQL `GET_LOCK`；SQLite 无原语自动跳过）。覆盖建表/索引 DDL 与漂移检测，`ANALYZE`/`PRAGMA optimize` 在锁外；手工 DDL 不受保护。连接断开时锁由服务端回收 |
| `MigrationLockTimeout` | 迁移锁等待上限（默认 30s）。`TimeSpan.Zero` 立即失败，`Timeout.InfiniteTimeSpan` 无限等待；超时抛 `MigrationLockTimeoutException`（DDL 未执行，重试安全） |
| `UseSynchronousRowRead` | 全量物化逐行读走同步 `Read()`（MySQL 需开启；SQLite 恒同步；默认 false）。MySQL 实测约 998 vs 1846~2043 ns/行；流式 API 始终异步 |
| `PrepareCacheSize` / `PrepareThreshold` | PG `AutoPrepare` 缓存容量（默认 100，0 = 禁用）/ 同一 SQL 使用多少次后自动预编译（默认 2，最小 1）；映射连接串 `Max Auto Prepare` 与 `Auto Prepare Min Usages`，连接串显式给出时不覆盖；其余方言忽略 |

---

## 结果与异常类型

### 迁移与健康检查结果

| 类型 / 成员 | 说明 |
|------|------|
| `MigrationResult` | `MigrateWithResultAsync()` 返回值（成功与失败共用） |
| `MigrationResult.Tables` | 本次迁移涉及的实体表名（DDL 已提交执行；MySQL 上可能部分已提交） |
| `MigrationResult.CreatedIndexes` / `SkippedIndexes` / `FailedIndexes` | 成功执行的索引 DDL / 重名对象幂等跳过的索引 DDL / 失败项（`MigrationFailure` 序列） |
| `MigrationResult.Transactional` / `RolledBack` | 该方言是否走事务 DDL（PG/SQLite 为 true）/ 失败路径是否已回滚（MySQL 恒 false） |
| `MigrationResult.SchemaDrift` | 漂移清单（仅 `ValidateMigrationDrift` 开启时填充，默认空集合）；非空不代表迁移失败，`MigrateAsync` 只建不改，加列需外部迁移工具 |
| `MigrationFailure` | `Statement`（失败索引 DDL 原文）+ `ErrorType`（异常类型名，不透传 Message，避免拓扑信息泄露） |
| `DataSession.LastMigrationResult` / `LastMigrationSkippedIndexes` | 最近一次迁移的 `MigrationResult` / 幂等跳过的索引 DDL；默认会话（无日志）也可见的可观测面 |
| `HealthResult` | `HealthCheckAsync()` 返回值：`IsHealthy` / `Latency` / `Error` |

### 异常族

均继承 `PalORMException`：

| 异常 | 触发 |
|------|------|
| `PalORMException` | 库异常基类 |
| `ConcurrencyConflictException` | 乐观锁版本冲突（`[ConcurrencyCheck]` 实体更新 0 行，或批量版本化更新检测到冲突） |
| `UniqueConstraintViolationException` | 唯一约束冲突，驱动错误经 `IsUniqueViolation` 归一；原始驱动异常在 `InnerException` |
| `MigrationLockTimeoutException` | 迁移锁等待超时（消息含锁键、方言、超时与已等待时长；DDL 未执行，重试安全） |

另有非 `PalORMException` 的两类失败形态：`TimeoutException`（命令超时与 `OverallDeadline`，已归一，不按驱动异常类型分支）与 `InvalidOperationException`（构建期守卫、批量计划层拒绝与事务外咨询锁调用）。

---

## 方言差异与注意事项

以下行为来自引擎或驱动的客观限制，PalORM 不做隐藏。跨方言迁移或选型前请对照。

| 场景 | 行为 | 建议 |
|---|---|---|
| `ToPageAsync` / `ToKeysetPageAsync` 的默认排序 | `descending` 默认 **`true`**（从最大值续页，适合"最新在前"） | 需要升序时显式传 `descending: false`。builder 上带 `Skip()` 会抛 `InvalidOperationException`（键集分页以 `lastValue` 续页，OFFSET 会被丢弃）；`Take()` 被 `pageSize` 覆写。单键重载要求排序列唯一非空；非唯一列改用带主键 `tieBreaker` 的双键重载（可空排序列与非主键 tie-breaker 构建期拒绝，游标 `null` 表示首页） |
| `Take(0)` | 抛 `ArgumentOutOfRangeException`（要求正数） | 需要空集时不要追加 `Take`，或写 `Where("1 = 0")` |
| `FormattableString` 用于表名或列名 | 插值会被参数化，SQL 结构位置（表名、列名、DDL 片段）不能接受 | 结构片段用 `FormattableStringFactory.Create` 传纯文本，或走 `Raw()` 与原生 DDL 入口 |
| `DateTime` 在 PostgreSQL | 列型 `timestamptz`，表示 UTC 时刻；写入非 `Utc` 抛 `ArgumentException`；读回 Kind=`Utc` | 用 `DateTime.UtcNow`；需要墙钟语义请用 `string` 或 `DateTimeOffset` |
| `DateTime` 在 MySQL / SQLite | 按墙钟存取，读回 Kind=`Unspecified`，Kind 不参与存储 | 与 PG 语义不同，跨方言迁移时分别处理 |
| `DateTimeOffset` | SQLite 保留 offset（文本存储）；PostgreSQL 只接受 offset 0（UTC）；MySQL 归一为 UTC 后写 `DATETIME(6)`——瞬时保留、offset 丢失，读回恒为 `+00:00` | 需要 offset 语义时优先 SQLite；MySQL 上不要依赖 offset |
| `decimal` 在 SQLite | 无真实 `DECIMAL` 类型，按 NUMERIC 亲和存为 REAL，精度可能在存储层损失 | 金额等精确小数用 PostgreSQL 或 MySQL；SQLite 只用于测试或非金额数据 |
| 行锁 `ForUpdate` / `ForShare` | SQLite 无行级锁，构建期抛 `NotSupportedException` | 用 PostgreSQL / MySQL，或用写事务 `BEGIN IMMEDIATE` 做写串行化 |
| 命令超时在 MySQL | 驱动不保证抛异常：标量路径中断查询后返回部分结果，列表路径抛 `MySqlException`（`ErrorCode=CommandTimeoutExpired`，内层 `QueryInterrupted` 1317） | 按 `TimeoutException` 捕获即可——PalORM 按耗时判定后归一，不要按驱动异常类型分支 |

### 类型保真矩阵（2026-10-31 三方言实测）

对应测试：`test/PalORM.Integration.Tests/TypeFidelityMatrixTests.cs`。每格两种合法结果：精确往返，或本表登记的方言损失（损失格由测试显式断言，不静默接受）。

| 类型与边界 | SQLite | PostgreSQL | MySQL | 依据 |
|---|---|---|---|---|
| `DateTime` 亚微秒（`AddTicks(1)`、`AddTicks(1234567)`） | 精确（TEXT 存 7 位小数） | 截断到微秒 | 截断到微秒（`DATETIME(6)`） | 引擎列型精度 |
| `DateTime` 的 `MinValue`/`MaxValue` | 精确 | 精确（Npgsql 映射为 `-infinity`/`infinity`，读回 Kind=`Unspecified`） | 精确 | 驱动哨兵语义 |
| `DateTime` 的 Kind | 恒 `Unspecified` | 只接受 `Utc`，其余抛 `ArgumentException`；读回 `Utc` | 恒 `Unspecified` | 列型语义 |
| `DateTimeOffset` 非零 offset | 保留（含 `+14:00`/`-08:00`） | 拒绝（`ArgumentException`，只收 UTC） | 归一到 UTC，offset 丢失 | 列型语义 |
| `DateOnly` `0001-01-01`/`9999-12-31` | 精确 | 精确 | 精确 | 实测 |
| `TimeOnly` 亚微秒 | 精确（7 位小数） | 截断到微秒 | 截断到微秒（`TIME(6)`） | 引擎列型精度 |
| `decimal`（`DECIMAL(18,6)`） | 按 REAL 存读：最多 17 位有效数字，`decimal.MaxValue` 读回抛 `OverflowException` | 18 位内精确；scale 7 四舍五入；超 18 位报 `22003 numeric field overflow` | 同 PG（`Out of range value`） | 列型精度 |
| `double` `NaN`/±`Infinity` | `NaN` 驱动拒绝；±`Infinity` 支持 | 全部支持 | 全部拒绝（驱动发未加引号字面量） | 驱动限制 |
| `double` `-0.0` | 归一 `+0` | 保留 `-0` | 归一 `+0` | 实测 |
| `float` `NaN`/`MaxValue` | `NaN` 拒绝；`MaxValue` 精确 | 精确 | `NaN` 拒绝；`MaxValue`/`MinValue` 读回抛 `InvalidCastException`（REAL=FLOAT 4 字节） | 驱动限制 |
| `Guid`（含 `Empty`、全 `FF`） | 精确 | 精确（`UUID`） | 精确（`CHAR(36)`） | 实测 |
| `byte[]`（空数组、`null`、含 `0x00`、1 MB） | 精确 | 精确（`BYTEA`） | 精确（`LONGBLOB`） | 实测 |
| `char` `''` | 精确 | 拒绝（UTF8 不含 0x00，`22021`） | 精确 | 列型语义 |
| `char` 非 ASCII | 精确 | 精确 | 精确 | 实测 |
| `string` 孤立代理项 | 静默替换为 U+FFFD | 编码器拒绝（`EncoderFallbackException`） | 静默替换为 U+FFFD | 驱动编码器 |
| `string` 100k 字符 | 精确 | 精确（`TEXT`） | 拒绝（`TEXT` 上限 65535 字节，`Data too long`） | 列型上限 |
| `string` 其余（`null`/空串/emoji/ZWJ/CJK/组合字符/尾随空格） | 精确 | 精确 | 精确 | 实测 |
| 枚举（负值、`long` 底层、`[Flags]`） | 精确 | 精确 | 精确 | 实测 |
| `ulong`（大于 `long.MaxValue`） | 不支持 | 不支持 | 不支持 | PALORM016 白名单不含 `ulong`；需 `[Converter]` 转受支持类型 |

## PostgreSQL 专有

| API | 说明 |
|------|------|
| `WhereJson(column, path, value)` | `PostgreSqlExtensions` 扩展：JSONB 路径条件 `"col"->>@p0 = @p1` |
| `PgSql.Jsonb/Json/Uuid/Bytea/Text/Timestamptz(value)` | 7.9.0 PostgreSQL 参数类型提示强类型辅助，返回 `SqlParamValue<T>`（内部 `SqlParam.WithProviderType`，Core 不引用 Npgsql 类型） |
| `PgNotificationListener` | NOTIFY/LISTEN 异步监听（自动重连 + `SELECT 1` 心跳探针 + 订阅者隔离）。7.5.0 起 `StartAsync(ct)` 的 `ct` 只取消启动等待、不管理监听生命周期（停止用 `StopAsync` / `DisposeAsync`）；断线重连成功触发 `Reconnected` 事件（重连窗口内到达的 NOTIFY 会丢失，业务据此对账补偿；首次连接不触发；回调异常被吞掉，不终止监听） |
| `PgNotificationListener.OnNotification` → `PgNotificationEventArgs` | 收到 NOTIFY：`Channel`（channel 名）/ `Payload`（未指定时为空白字符串） |
| `PgNotificationListener.OnError` → `PgNotificationErrorEventArgs` | 后台监听因非取消异常终止：`Exception`；未订阅时经 `Logger` 记录。`LastError` 属性暴露最近一次失败（成功启动后清零） |
| `AcquireXactLockAsync(key)` / `AcquireXactLockAsync(key1, key2)` | `AdvisoryLockExtensions` 事务级咨询锁（阻塞至获取；事务结束自动释放；单 `long` 键与双 `int` 键锁空间独立）。事务外调用抛 `InvalidOperationException`（隐式事务边界会立即释放，静默失效） |
| `TryAcquireXactLockAsync(key)` / `TryAcquireXactLockAsync(key1, key2)` | 非阻塞版本：true = 获取成功，false = 已被占用；同样要求活动事务 |
| `VectorText.Of(values, expectedDim)` | pgvector 文本字面量 `"[v1,v2,...]"`；维度与列声明 `vector(n)` 不符即抛（错误前移到生成行）。`TryParse` 为反向解析（含维度溢出防护） |
| `NotifyAsync(connectionString, channel, payload)` | 发送 NOTIFY（`pg_notify()` 参数化） |

---

## Provider 扩展 (IDbProvider)

内置 Provider 类型（`DataSession<TProvider>` 的泛型实参）：`PostgreSqlProvider` / `MySqlProvider` / `SqliteProvider`。方言标识枚举 `SqlDialect`（`PostgreSql` / `MySql` / `Sqlite`）见 `IDbProvider.Dialect` 与 `CommandContext.Dialect`。

| 成员 | 类型 | 说明 |
|------|------|------|
| `Name` / `Dialect` | static abstract | Provider 标识 |
| `CreateConnection(cs, options)` | static abstract | 连接池映射 |
| `QuoteIdentifier(id)` / `QuoteQualifiedIdentifier(schema, id)` | static abstract | 标识符引用 |
| `GetParameterPlaceholder(index)` | static virtual | `@p{N}`（默认实现） |
| `CreateParameter(name, value)` | static abstract | DbParameter 创建 |
| `ApplyParameterTypeHint(parameter, providerType)` | static virtual | 7.9.0 Provider 私有参数类型提示钩子（默认抛 `NotSupportedException`，不破坏第三方 Provider 编译；PG 支持 jsonb/json/uuid/bytea/text/timestamptz；MySQL/SQLite 覆写为带方言提示的拒绝） |
| `SupportsReturningClause` | static abstract | PG/SQLite true / MySQL false |
| `CurrentTimestampExpression` | static abstract | `CURRENT_TIMESTAMP` |
| `IsTransient(exception)` | static virtual | 瞬时故障判定 |
| `InitializeConnectionAsync(conn, ct)` | static virtual | SQLite PRAGMA 初始化：整组调优每物理连接一次；干净句柄后续会话零往返，脏句柄只重设 `foreign_keys` |
| `InvalidateConnectionInitialization(conn)` | static virtual | 会话 SQL 执行前作废物理连接的已初始化登记（下次走完整初始化；默认无操作） |
| `MarkConnectionStateUnknown(conn)` | static virtual | 原生 SQL/DDL/裸连接执行后通知连接态不可信（SQLite 标脏；网络驱动默认 no-op） |
| `SessionResetStrategy` | static virtual | 连接态复位策略的单一动作声明（`None` / `ResetCommand` / `CloseAndReopen` / `DriverPoolReset`；默认 `ResetCommand`）。SQLite 覆写 `None`（PRAGMA 由句柄登记重置）、MySQL 覆写 `CloseAndReopen`（复位释放服务端语句而驱动映射不清）；第三方 Provider 不覆写即走原地复位 |
| `ResetConnectionStateAsync(conn, timeoutSeconds, ct)` | static virtual | 原地命令复位——仅 `SessionResetStrategy = ResetCommand` 时被租出/释放两条路径调用。PG `RESET ALL; RESET ROLE` 并重放连接串会话参数；默认无操作。7.5.0 起 MySQL 弃用（`[Obsolete]`，8.0.0 删除）：原地 `COM_RESET_CONNECTION` 释放服务端语句而驱动池复用连接对象携带过期映射（P0-01），MySQL 改走关闭重开 |
| `PreservesPreparedStatementsOnReset` | static virtual | 复位后驱动客户端预编译映射是否仍与服务端一致（默认 true；MySQL 覆写 false——复位释放服务端语句而客户端映射不清，改走关闭重开） |
| `ClearPool(conn)` | static virtual | 丢弃与该连接关联的驱动连接池（释放路径复位失败时使用，防脏物理连接被下一会话取用；默认无操作） |
| `SupportsSynchronousRowRead` | static virtual | 全量物化是否可用同步逐行读（MySQL/SQLite true；默认 false） |
| `PrepareReusedCommands` | static virtual | 复用命令晋升时是否服务端预编译（MySQL true；PG 由 AutoPrepare 代劳；默认 false） |
| `SupportsQueryPipeline` / `MaxPipelineCommands` | static virtual | 是否支持批查询管道及其语句上限（PG/MySQL true/64；默认 false/0） |
| `IsUniqueViolation(exception)` | static virtual | 唯一约束错误码 |
| `IsDuplicateSchemaObject(exception)` | static virtual | 架构对象已存在 |
| `SupportsMigrationLock` | static virtual | 是否实现迁移锁原语（PG/MySQL true；SQLite 默认 false） |
| `GetMigrationLockKey(conn)` | static virtual | 迁移锁键（PG 返回库名；MySQL 返回 `palorm:migrate:{database}`） |
| `TryAcquireMigrationLockAsync(conn, tx, key, timeout, ct)` | static virtual | 获取迁移锁：false = 超时，异常 = 原语失败（默认恒 true；tx 为调用方活动事务，事务内迁移必须传入） |
| `ReleaseMigrationLockAsync(conn, tx, key, ct)` | static virtual | 释放迁移锁（连接已断开时静默；unlock 返回值异常时抛出，由 Core 记 Warning；默认无操作） |
| `BulkInsertAsync(...)` | static virtual | Provider 原生批量 |
| `ConfigureSchemaCommand(cmd, table, schema?)` | static abstract | 列信息查询 |

---

## 运行时元数据注册

源生成器为每个模型程序集生成 `RegistryFragment`，通过 `PalORM_Runtime.Register(fragment)` 注册。运行时一次发布不可变快照（FrozenDictionary），外部只读。

17 个注册字典：RowFactories / TableNames / CommandSqls（legacy 兼容载荷——运行时不消费，
当前生成器不再发射，仅为旧版本生成器片段保留可选注册）/ CommandSqlsByDialect（v5.6 起按方言族只发射会被读到的字段，跨族与本族无关字段为空串）/ BindInsert / BindUpdate / BindDelete / PkColumns / ColumnNames / PropertyToColumn / CreateTableSql（legacy 兼容载荷——同 CommandSqls，ADR-J）/ CreateTableSqlByDialect / CreateIndexSqlByDialect / SetIdDelegates / CrudMetadatas / EntityFeatures / SensitiveColumnMasks（`[SensitiveData]` 脱敏掩码，v5.5.0 起）。

**分块构建**（v5.6）：注册条目按**估算 IL 预算**切成若干 `AddChunk{N}` 方法，块内写一个可变
`RegistryDraft`，最后仍是一次 `Register`。原因：注册代码原先全落在单个 `[ModuleInitializer]
Initialize()` 里，IL 随实体数线性增长——实测 500 实体（4 列）即**单方法 611,449 B IL**，
且把同一份 IL 摊到 22 个方法后，全部方法的 JIT 编译耗时中位数从 1299.2 ms 降到 376.8 ms
（−71%，3 样本/侧）：超大方法的 JIT 代价是超线性的。按估算切块而非固定实体数，是因为单实体
IL 随列数增长（4 列 ≈1032 B、30 列 ≈2392 B）——固定"每块 N 个实体"在宽表上会重新撑破方法体。

**触达时机契约**：各模型程序集的 `ModuleInitializer` 在其模块首次被触达（任一成员被调用、
类型被实例化、静态字段被访问）时执行——引用了库程序集但从未触达其中任何类型时，该程序集
实体不会注册，运行期表现为 "not registered"。跨程序集消费方请确保实体类型被真实引用后再使用会话。

---

## 完整方法索引（API-36，2026-12-05）

按域列出用户 API 的完整方法面；参数细节见各节表格与 XML doc。Provider 扩展面（`WithParam`/`WithOutputParam`/`SetParameterValue` 等）与内部辅助不进本索引（分层规则见 `docs/API设计规范.md`）。

### 会话与生命周期

| 类别 | 方法 |
|------|------|
| 会话创建 | `.CreateAsync(` `.RentAsync(` |
| 版本化迁移（`MigrationRunner<TProvider>`） | `.MigrateUpAsync(` `.MigrateDownAsync(` |
| Schema 差异脚本（`SchemaScriptGenerator<TProvider>`） | `.GenerateAsync(` |
| 配置 | `.WithTenant(` `.WithIsolationLevel(` `.WithTimeout(` `.WithRetry(` `.IgnoreFilters(` `.AddInterceptor(` `.WithPool(` |
| 事务 | `.BeginTransactionAsync(` `.WithTransaction(` `.WithTransactionRetry(` `.WithTransactionResult(` `.UseTransaction(` `.SavepointAsync(` `.RollbackToAsync(` |
| 流式/管道/计划 | `.CreateBatch(` `.CreatePipeline(` `.ForParallelReads(` `.Compile(` |
| Schema/诊断 | `.MigrateAsync(` `.MigrateWithResultAsync(` `.ValidateSchemaAsync(` `.HealthCheckAsync(` `.GetRawConnection(` `.PreWarmAsync(` `.StoredProc(` |

### 查询与聚合

| 类别 | 方法 |
|------|------|
| 读入口 | `.From(` `.GetAsync(` `.GetAllAsync(` `.GetByKeyManyAsync(` `.QueryAsync(` `.QueryFirstAsync(` `.QuerySingleAsync(` `.ScalarAsync(` `.QueryStructsAsync(` `.QueryAsyncEnumerable(` `.QueryMultipleAsync(` `.ExecuteAsync(` |
| 聚合 | `.CountAsync(` `.AnyAsync(` `.SumAsync(` `.MaxAsync(` `.MinAsync(` `.AvgAsync(` |
| 链式子句 | `.Where(` `.OrWhere(` `.OrderBy(` `.OrderByDescending(` `.ThenBy(` `.ThenByDescending(` `.Take(` `.Skip(` `.Select(` `.WhereIn(` `.WhereNotIn(` `.GroupBy(` `.Having(` `.Set(` `.InnerJoin(` `.LeftJoin(` `.RightJoin(` `.JoinRelated(` `.ThenJoinRelated(` `.SplitJoinQuery(` `.With(` `.Raw(` `.Tag(` `.AsPrepared(` `.ForUpdate(` `.ForShare(` `.WithTracing(` `.WithMetrics(` `.WithCommandTimeout(` `.UnsafeWindowOver(` `.ForRead(` `.ForWrite(` `.ToSql(` `.AsDryRun(` |
| 结果读取 | `.ToListAsync(` `.FirstAsync(` `.FirstOrDefaultAsync(` `.SingleAsync(` `.SingleOrDefaultAsync(` `.ToPageAsync(` `.ToKeysetPageAsync(` `.ForEachAsync(` `.ReadAsync(` `.ReadFirstAsync(` |

### 写入、批量与执行

| 类别 | 方法 |
|------|------|
| 单行写 | `.InsertAsync(` `.UpdateAsync(` `.DeleteAsync(` `.HardDeleteAsync(` `.RestoreAsync(` `.SaveAsync(` `.UpdateColumnsAsync(` |
| 批量 | `.BulkInsertAsync(` `.BulkInsertReturningAsync(` `.BulkUpdateAsync(` `.BulkUpdateSetBasedAsync(` `.BulkMergeAsync(` `.BulkDeleteAsync(` `.SeedAsync(` |
| 条件终结符 | `.ExecuteUpdateAsync(` `.ExecuteDeleteAsync(` |

---

## 设计决策记录

| 决策 | 理由 |
|------|------|
| struct QueryBuilder | 值类型避免堆分配；链式方法修改接收者并返回 this（明确可变，2026-12-05 A/B 实测定案）；需要独立分支时从源头重建 |
| static abstract Provider | 编译时分发，零虚调用，AOT 友好 |
| ValueStringBuilder | 栈分配 + ArrayPool 兜底，消除热路径 GC 压力 |
| FrozenDictionary 注册表 | 不可变快照，读无锁，AOT 友好 |
| CrudMetadata 聚合 | 单次 TryGetValue 替代四次独立查找 |
| UPSERT 单次往返 | ON CONFLICT / ON DUPLICATE KEY |
| BulkOperationFramework | 三 Provider 共享 probe + cleanup 骨架 |
| LoggerMessage 源生成 | 零装箱 + 零字符串格式化开销 |
| FormattableString 参数化 | 编译时提取参数值，杜绝 SQL 注入 |

---

## v8 删除清单（ADR-M，已在 7.2.0 执行）

以下成员已于 7.2.0 删除（原计划 v8.0，用户裁决提前执行；后备清理项同版执行）。迁移按「替代入口」列改名；限定名配置写法报 CS0117/CS0246。完整执行记录与签名变化见 [ADR-M](adr/ADR-M-弃用清单与移除窗口.md)。

| 已删除（7.2.0） | 替代入口 | 删除理由 |
|---|---|---|
| `QueryBuilder<T>.Include<TChild>` | `JoinRelated<TChild>` | 名称暗示导航装配，实际只生成 JOIN |
| `QueryBuilder<T>.ThenInclude<TGrandChild, TParent>` | `ThenJoinRelated<TGrandChild, TParent>` | 同上 |
| `QueryBuilder<T>.AsSplitQuery()` | `SplitJoinQuery()` | 同上（不装配导航） |
| `BulkUpdateBatchAsync<T>` | `BulkUpdateSetBasedAsync<T>` | Batch 指 SQL 形态而非批宽，按名选错入口 |
| `ExecuteNonQueryAsync`（builder 条件终结符） | `ExecuteUpdateAsync` | 与 ADO.NET 同名异义 |
| builder 版 `QueryMultipleAsync` | `DataSession.QueryMultipleAsync<T>` | builder 版本拒收任何子句，宿主语义错位 |
| `CacheStore`（静态类 `Set`/`TryGet`/`Clear`） | 无（查询结果缓存已于 7.8.0 整体移除，见 ADR-AA） | 全局可变状态（ADR-C）；且静态入口读共享单桶，与连接分桶**不共享存储** |
| `DataSessionFactory<T>` | `DataSessionPool<T>`（实现 `IDataSessionFactory<T>`） | 四个成员全是转发 |
| `ScopedQueryCache`（public 形态） | 无（查询结果缓存已于 7.8.0 整体移除，见 ADR-AA） | 接口方法只读写共享桶，`Resolve` 是 internal，外部 new 永远拿不到分桶 |
| `[Schema]` / `[Database]` 特性与 `Table.Schema` / `Table.Database` | 无（限定名从未被支持） | API-04 终态：属性与特性删除，PALORM011 同步移除（诊断 58 = 53 + 5） |
| `PalORM_Runtime.CommandSqls` / `CreateTableSql`（公共只读视图） | `CommandSqlsByDialect` / `CreateTableSqlByDialect` | API-26：运行时内部字段保留，旧生成物注册兼容不受影响 |
| `CrudMetadata.Sqls` 与 legacy 6 参构造（内部契约） | 方言 SQL（`CommandSqlsByDialect`） | 契约协议版本升至 2；旧模型程序集与新 Core 混用由版本握手拦为可读异常 |

同版签名变化（原计划不在删除清单，属 API-23/F20 的有意变更）：

| 成员 | 7.1.0 → 7.2.0 | 迁移动作 |
|---|---|---|
| `BulkUpdateAsync` / `BulkMergeAsync` | `(entities, ct)` → `(entities, int batchSize = 0, ct)` | 位置调用补中间实参 `0` 或改命名实参 |
| `BulkContext` 构造 / `Deconstruct` | 6 参 → 7 参（新增 `NormalizeCommandParameters`） | 直接构造补 `null`；解构补末位变量 |

## v8 废弃 → v9 删除（ADR-M）

| 成员 | 7.2.0 处置 | v8 处置 | v9 处置 | 替代入口 |
|---|---|---|---|---|
| `IQueryInterceptor` | **已标 `[Obsolete]`**（消息指向 `ICommandInterceptor`） | 保持标注 | 删除 | `ICommandInterceptor`（全路径） |
| `AuditInterceptor` | **已标 `[Obsolete]`** | 保持标注 | 删除 | `AuditCommandInterceptor`（唯一审计实现，含敏感列掩码脱敏） |
| `DbOptions.Interceptors` | **已标 `[Obsolete]`** | 保持标注 | 删除 | `DbOptions.CommandInterceptors` |

窗口依据见 ADR-M 与方案 §5.6：替代接口 `ICommandInterceptor` 已在 7.2.0 引入并覆盖全部执行路径，v9 删除旧接口。

7.5.0 新增弃用（窗口独立于上表）：`MySqlProvider.ResetConnectionStateAsync` 标 `[Obsolete]`（8.0.0 删除）——会话复位改走 `SessionResetStrategy.CloseAndReopen`，直接调用仍可用，但原地 `COM_RESET_CONNECTION` 与驱动池复用连接对象的组合会产生过期 prepared 映射（P0-01），不应再依赖它复位。

## 7.8.0 移除清单（ADR-AA）

熔断与查询结果缓存已于 7.8.0 移除（不做 `[Obsolete]` 过渡）；迁移见 [升级指南](升级指南.md) 的 7.8.0 节与 [ADR-AA](adr/ADR-AA-移除熔断与查询结果缓存.md)。

| 已删除 | 替代 |
|---|---|
| `DbOptions.CircuitBreakerThreshold` / `CircuitBreakerResetAfter` / `CircuitBreakerScope` | 应用层策略（如 Polly）；`MaxRetries` 重试保留 |
| `DataSession.WithCircuitBreaker` | 同上；`ExecuteWithResilience` 保留重试与超时语义 |
| `CircuitBreakerOpenException` | 无（不再有快速失败异常） |
| `DbOptions.QueryCache` / `IQueryCache` / `BoundedQueryCache` / `DataSession.EvictQueryCache` | 应用层缓存（`IMemoryCache` / Redis），失效点由业务掌握 |
| `QueryBuilder<T>.WithCache` | 同上 |

## 前缀语义（P3-1/P3-2）

`As*`/`For*`/`With*` 各自承担多类语义，完整表见 [架构不变量](架构不变量.md)「前缀语义表」。要点：`AsDryRun` 是唯一返回非 builder 的 `As*`（终结符，返回 `DryRunResult`）；`ForRead`/`ForWrite` 是连接路由，`ForUpdate`/`ForShare` 是行锁。本轮不改名——误用会在编译期暴露（`DryRunResult` 没有链式方法）。

legacy 载荷 `RegistryFragment.CommandSqls` / `CreateTableSql` 按 ADR-I/ADR-J 同窗口删除（非公共 API，不列上表）。

<!-- B190-PROBE: dirty-tree marker must survive full verify -->
