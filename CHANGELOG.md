# PalORM 变更日志

本项目遵循 [Semantic Versioning 2.0.0](https://semver.org/lang/zh-CN) 规范。


## [Unreleased]

本轮按 2026-12-25 全量审计方案（F01-F10 / P01-P06）实施。

### 破坏性/行为变更

- **MySQL 非自增主键实体插入语义修正（F07）**：非自增主键实体（含 `[IgnoreOnInsert]`/`[Timestamp]`/`[Converter]` 等非插入列）在 MySQL 上改为纯 INSERT 并校验恰 1 行，不再拼 `INSERT ...; SELECT LAST_INSERT_ID()`（MySQL 对非自增 INSERT 返回 0 或会话残留旧表自增值，原行为会抛 `INSERT failed` 或依赖前一条 SQL 误报成功/失败）。PostgreSQL/SQLite 仍走 RETURNING 整行物化，DB 默认值列照常按库内真源回读。升级动作：无需改动（原行为属缺陷）。
- **超时归一收口执行内核（F08）**：Insert/Save 与原始 SQL 入口（`QueryAsync`/`QueryStructsAsync`/`QueryAsyncEnumerable`/`QueryMultiple`/`ExecuteAsync`）补齐 PG 驱动超时解包（D4）与 MySQL 耗时越线判定（D7）；PG/MySQL 命令超时在全部入口统一抛带 `PalORM.InfrastructureTimeout` 标记的 `TimeoutException`，`ICommandInterceptor.OnFailed` 与调用方收到同一异常；MySQL 成功返回但越过截止线时按失败收尾（触发 `OnFailed`，不触发 `OnExecuted`）。升级动作：原按驱动原生异常类型捕获超时的调用方可统一按 `TimeoutException` + 标记判定。
- **编译期主键诊断口径修正（F03）**：裸 `[Key]` 的 Guid/string 主键不再误报 `PALORM022` Error（与生成器「仅 int/long 自增」真源一致）；仅显式 `[Key(AutoIncrement = true)]` 配非 int/long 报 Error；非自增候选键带初值不再报 `PALORM034` Warning；`PreventIdReuse = true` 落在非自增主键上报 `PALORM055` Error。升级动作：依赖旧误报屏蔽问题主键的工程可清理原 `[Key(AutoIncrement = false)]` 冗余写法（非必需）。
- **迁移版本自然序与大小写碰撞前置拒绝（F09）**：`MigrationRunner` 版本排序与 `targetVersion` 过滤改为自然序（`1_init` < `2_add` < `10_idx`，未补零存量项目继续可用）；仅大小写不同的版本名（如 `V1_a` 与 `v1_a`）在执行任何脚本前抛 `InvalidOperationException`（MySQL 版本表主键大小写不敏感）。升级动作：推荐 `0001_init.sql` 补零命名；存在大小写碰撞时重命名其一。
- **`DbOptions` `with` 保留迁移锁配置（F01）**：删除私有 `_validated` 缓存与手写 copy ctor，`with` 表达式不再静默丢失 `EnableMigrationLock`（原会变 false）与 `MigrationLockTimeout`（原归零），record 相等性不再受 `Validate()` 调用状态影响；`Validate()` 改为无状态纯函数（约 250 ns/次，仅会话/池创建路径调用）。

### 修复

- **PG 泛型参数传 null 崩溃（F02）**：`PostgreSqlProvider.SetParameterValue<T>` 对 `NpgsqlParameter<T>` 的 null 写 `TypedValue`（映射 SQL NULL）而非 `DBNull.Value`，补 `DateTime?` 对称 UTC 归一；修复 `Compile` 计划首次非 null、第二次 null 抛 `InvalidCastException`。
- **只读 SELECT 的会话副作用置脏（F04）**：`RawSqlClassifier` 词法扫描只读语句中的 `set_config`/`pg_advisory_lock(_shared)`/`GET_LOCK`/`RELEASE_LOCK`/`RELEASE_ALL_LOCKS` 函数调用与 MySQL 用户变量赋值 `:=`，置脏使池化归还/再租出复位；普通 `SELECT` 保持不置脏。
- **CRUD 物化异常收口（F05）**：11 处手写物化路径迁入统一物化内核（`ExecuteReaderMaterializeWithPoisonAsync`）——物化阶段抛异常时触发 `OnFailed` 一次、观测/判死收尾一致；`Upsert ... RETURNING` 物化先于 `Complete`，不再物化失败却先记成功。
- **并行读连接被错误销毁（F06）**：`ReadManyRowsAsync`/`AppendRowsAsync` 删除 `ReadCommandLease` 形参（async 方法不可 `ref`），14 处调用方在 `await` 成功后 `lease.MarkHealthy()`，`GetByKeyManyAsync` 并行读的池连接正常归还复用。
- **池清理日志、异常栈与 JOIN 列名（F10）**：`DataSessionPool.RentAfterPrepareFailureAsync` 清理失败走 `LogCleanupFailed`；提交后本地失败与取消路径用 `ExceptionDispatchInfo` 保留原始异常栈；JOIN 默认过滤的软删/租户列名改取被连接实体 `TJoin` 映射（原错用主表 `T`）；收敛 `EntityInfoCache`/`MemberResolver` 属性→列冗余缓存；`GetByKeySqlSlot` 并入 `SqlSlots<T>` 第 23 槽；合并 `CountAsync` 重复初始化检查。`docs/API参考.md` 补手动事务回滚不回滚内存 ID/版本号的提醒。

### 性能

- **多租户 CRUD 命令复用（P01）**：解除 `tenantFiltered` 一刀切排除——Upsert/Update/GetByKey/Delete/SoftDelete 五槽支持「行/键参数 + 末位 `@__tenant0`」固定布局复用，`WithTenant` 切换租户或租户值类型时 Dispose 并清空全部 CRUD 槽。
- **PG 参数归一零装箱（P02）**：按精确泛型类型读写 `TypedValue`（`NpgsqlParameter<DateTime>`/`<DateTime?>`/`<DateTime[]>`/`<DateTime?[]>`），不再读 `.Value` 装箱；本机 Release 实测 20K 混合泛型参数 241,200 B/op → 0 B/op、0.253 ms → 0.092 ms。
- **PG UNNEST 批量写持久参数（P04）**：循环外以 `CreateTypedArrayParameter` 建持久参数（`Array | element` 类型提示保留），循环内非 byte 列直接引用赋值、byte/byte? 列保留每批拓宽；每批每列临时参数对象消除。
- **多键读追加读取同步/异步分流（P05）**：`AppendRows` 按 `PreferSynchronousRowRead` 分流 `Read`/`IsDBNull`，两条路径共用同一去重规则（一致性收口，未单列性能指标）；`ResultListReader` 异步溢出循环入口补显式取消检查。
- **SourceGen 建模单次物化（P06）不实施**：本机 Release 200 实体基准（生成器 ~55 ms / 41 MB，分析器 ~45 ms；重复 `EnumerateMappedProperties` 10 次仅 3.8 ms / 768 KB）显示收益上限 <10%，按条件门槛不实施，仅留结论。

### 内部

- **测试计数**：Core `passed` 1383→1432、SourceGen 490→493（均为本机全量实测）；Integration 855→859（+4 条真库用例，本机 wslc 端口转发失效未执行，待 CI Verify 据实验证）；声明口径 `[Test]` 标记 2536→2554。
- **未验证边界**：本机 `wslc` 端口转发失效（127.0.0.1:5432/3306 SYN 超时），PG/MySQL 真库端到端用例（F02 真库读写、F04 池化复位闭环、F07 MySQL 插入、F08 真库超时、P02/P04 真库执行）未本机执行，全部已入 CI 需验证。

## [7.9.0] - 2026-12-24

原生 SQL 按列名映射与参数增强，会话租期与迁移边界收紧。

### 破坏性/行为变更

- **旧 builder/批/管道/存储过程跨租期复用被拒**：这些对象只在创建它们的租期有效，跨租期（含池化归还后再租出）执行抛 `InvalidOperationException`，克隆也不重新授权。升级动作：每个租期重新创建 `From<T>()`/`CreateBatch()`/`CreatePipeline()`/`StoredProcBuilder`，不要跨租期缓存；原实现会直接在新租期连接上执行，可能越过租户与过滤边界。
- **已完成事务的派生任务被拒**：事务回调内派生的任务在事务结束后再使用会话抛 `InvalidOperationException`，事务结束后原调用方仍可正常使用会话。升级动作：在事务回调内等待派生任务完成；原实现可在会话空闲时绕过事务自动提交写入。
- **参数预算与未初始化包装值显式拒绝**：最终语句绑定参数数超方言上限时一律抛 `ArgumentException`（`WhereIn` 与 `Take`/`Skip` 的调用顺序不再影响判定），`default(SqlInValue<T>)`/`default(SqlAnyValue<T>)` 同样抛 `ArgumentException`。升级动作：确保包装值已初始化，最终语句参数数不超过方言预算（SQLite 999）；原实现可构造超限语句或抛 `NullReferenceException`。
- **迁移声明无法解析改为编译期 Error**：`Migrations/` 前缀下声明缺失、SQL 无法解析或声明无效时直接报 `PALORM061` Error，且不再发布残缺迁移清单。升级动作：补齐或修正迁移声明与文件后再构建；原实现可静默跳过缺失文件并继续登记后续版本。
- **迁移方言段名归一化改变既有正文**：`-- @pg`/`@postgresql`、`-- @my`/`@mysql`、`-- @sq`/`@sqlite` 与 `Provider` 属性共用归一化规则（`@all` 单独保留），此前被忽略的别名段现在会选中对应正文。升级动作：已部署版本先用旧版产物、版本表与实际表结构三方核对，需向前修复版本而非覆盖旧记录或跳过 checksum；只改已选段时 SQL 与校验和随之变化。
- **差异脚本生成需会话空闲**：`SchemaScriptGenerator` 的单实体与全量入口现在取得会话操作租约，存在未释放的 reader 或活动操作时抛 `InvalidOperationException`。升级动作：释放 reader 或结束活动操作后再生成差异脚本。

### 新功能

- **原生 SQL 按列名映射（A）**：`DbOptions.MapQueryColumnsByName`（默认 false）让原生 SQL 与存储过程结果集按映射列名（`OrdinalIgnoreCase`）解析下标，任意列序/别名可用；缺失列与重名列抛 `InvalidOperationException`（消息含类型与列名），多余列忽略，空结果集不解析，解析结果为 `0..N-1` 时复用 ordinal 快路径；覆盖 `QueryAsync`/`QueryFirstAsync`/`QuerySingleAsync`/`QueryAsyncEnumerable`/`QueryStructsAsync`/`QueryMultiple`/`GridReader`/`StoredProc`/`Compile`/`QueryPipeline.QueryStructs`，`From<T>()` 生成 SQL 始终 ordinal。开启后列序断言由按名存在性检查替代。
- **`[Projection]` 构造器物化**：无公有无参构造的类投影按唯一可用公有构造器物化（参数按映射列名匹配、类型一致、覆盖全部映射列），支持位置 `record class` 与只读构造类；无可用/歧义构造器编译期报 `PALORM067`（Error）；`record struct` 路径不变。raw SQL 查询族泛型约束 `where T : class, new()` 放宽为 `where T : class`。
- **原生 SQL 参数增强（B）**：`SqlIn.Values(ids)` 展开 `IN (@p0, @p1, …)`（三方言，空集/超方言参数上限在格式化阶段抛 `ArgumentException`）；`SqlAny.Of(ids)`（仅 PG）生成单个 `= ANY(@p0)` 数组参数；`SqlParam.WithDbType` / `SqlParam.WithProviderType` 单参数类型提示；PG 支持 jsonb/json/uuid/bytea/text/timestamptz 并提供 `PgSql.Jsonb` 等辅助；`IDbProvider` 新增默认抛 `NotSupportedException` 的静态虚方法 `ApplyParameterTypeHint`。含包装类型的 SQL 不进入 4096 形状缓存且不走复用命令槽，默认路径零变化。
- **存储过程输出绑定（D）**：`StoredProcBuilder.WithInputOutputParam<T>(name, value)` 与 `WithOutputParam<T>(name, Action<T?>)` 完成回调（命令成功且读取器释放后调用一次，`DBNull` 转 `default(T)`，回调异常传播；`QueryAsync<T>` 与 `ExecuteAsync` 均触发）。

### 修复

- **连接配置改写缓存跨配置串值**：MySQL/PostgreSQL 的连接串改写缓存键改为 `ConnectionRewriteKey` 强类型完整快照（连接串指纹 + Provider + 策略版本 + 池/预编译默认旋钮 + `ConnectionStringTuning` 全部字段与 null 状态），同连接串先后使用不同调优配置时各自生效；新增键完整性测试（`ConnectionStringTuning` 新增字段漏同步即红）。
- **改写缓存不再长期持有明文凭据**：缓存值改为结构化改写计划——无敏感键时缓存完整改写串，含敏感键时只保存非敏感键值对与敏感键名，创建连接时从调用方本次传入的原始连接串提取凭据；日志去重键复用完整键，日志只输出字段名与非敏感值。
- **连接字段改写在缓存命中后保持保真**：MySQL/PostgreSQL 改写计划以驱动解析结果为真源，保留引号、空白、转义、别名与重复键等边界输入；简单敏感值从本次输入回填无凭据模板快路径。原实现等号后带空格再跟带分隔符的引号值会在缓存命中后变值。
- **SQLite `PRAGMA optimize` 五态状态机**：句柄初始化与库级优化调度分离为 `Pending`/`InProgress`/`Succeeded`/`RetryableFailure`/`PermanentSkip` 五态，BUSY/LOCKED 指数退避后重试、READONLY 永久跳过、并发首开互斥、取消与未分类异常释放执行权并原样传播；暴露执行与失败计数。原实现失败后可能停留在执行中状态且干净句柄不再检查退避。
- **SQLite 连接判死不再只依赖英文消息**：以 `SqliteException` 连接级错误码（10/11/14/21/26）与 `ObjectDisposedException` 为主判据，`InvalidOperationException` 消息文本仅作兼容回退并计数。
- **会话池配置档案生命周期**：`DataSessionPool` 持有池专属配置副本与独立改写计划缓存（弱表绑定 `DbOptions`），`with` 产生的新配置不复用旧档案，会话内 `WithTimeout`/`WithRetry` 延续同连接配置档案。
- **并行读逻辑操作只占一次名额**：`ForParallelReads` 已有 7 个持有中的流式读时，普通查询与第 8 个流式读均可成功，第 9 个并发逻辑操作抛 `InvalidOperationException`，取消与回调异常不泄漏名额。原实现普通查询因重复占用名额被提前拒绝。
- **判死连接在事务与批入口前重建**：连接被判死后，下一次事务开始、批执行与查询管道执行前按需重建主连接，活动事务不换连接，提交结果未知不自动重放。原实现标量入口可恢复而事务入口继续抛 `ObjectDisposedException`。
- **查询结果按名映射逐 reader 首行解析**：编译查询与按名映射入口改为每个结果集在首行惰性解析列映射，空结果集不解析，同一 `Compile` 计划换列序后重新解析，不再沿用旧列序导致字段静默交换。
- **参数类型提示不污染后续复用**：参数绑定的提示来源（`HasExplicitHint`）纳入命令复用判定，带 `SqlParam.WithDbType`/`WithProviderType` 提示的绑定使用独立命令槽，普通与提示双向切换的实际绑定与新建命令一致。原实现提示会留在复用命令里影响后续普通查询。
- **SQLite 实体迁移互斥检查移入写事务**：`MigrateAsync` 的版本表存在性判定移入承载实体 DDL 的同一 `BEGIN IMMEDIATE` 写事务，并发版本化迁移与实体迁移不再绕过互斥；另两方言继续使用迁移锁。
- **列定义拆分保留默认值分隔符**：`SchemaScriptGenerator` 解析既有列定义时识别单引号字符串及其双写转义，保留默认表达式中的逗号与括号（如 `DEFAULT 'a,b'`）。脚本执行后默认值正确且二次生成幂等，原实现会截断带分隔符的默认值。

### 性能

- **原生 SQL 集合展开减少分配**：`SqlIn.Values` 等集合展开先按实参数量与数组长度预扫、再一次性定宽分配；仓库外 Release 探针实测 `FormatCommandSql` n=999 分配 159,888→14,008 B（−91.2%）、`ScalarAsync<int>` n=999 344,093→222,182 B（−35.4%），超限拒绝路径恒定 1,144 B（非正式性能批，仅作量级记录）。
- **按名映射首行解析降低分配**：按名解析成功路径不再创建缺失/重名错误列表与逐列 `StringBuilder`，宽列集改用按实体列名列表缓存的索引；探针实测 128 列解析 14,960→536 B（−96.4%），同序与逆序一致（非正式性能批）。
- **含敏感字段建连减少重复解析**：连接改写计划缓存不含凭据的最终串模板，简单敏感值从本次输入回填；探针实测 MySQL 含敏感字段建连 3,400→648 B（−80.9%）、PostgreSQL 8,384→736 B（−91.2%），无敏感字段路径不变（非正式性能批）。

### 内部

- **源码门禁输入边界**：`scripts/tech-debt-scan.cs` 及源码门禁默认只读取 `git ls-files` 已纳管集合（`--ci`/`--tracked` 默认、`--working-tree` 人工模式），未跟踪 vendored 源码/临时探针不再改变门禁结果。〔内部〕
- **形状缓存完整性防线**：`ShapeFieldsCompletenessTests`（12 字段属性清单 + 同桶逐字段变异）；V17d 新增 `tech-debt#2`/`tech-debt#2-untracked` 探针。〔内部〕
- **性能门禁与测量工具**：PerfHub 三臂 `DeleteWhere` 统一为软删语义并增加写效果预检；`PerfResultEnvelope` 增加矩阵版本/运行编号/状态，正式批次过滤由 `PerfResultMatrix` 统一供索引与报告；`PerfCli compare` 与 A/B 报告强制唯一实验与逐轮配对；D16c 只读取已纳管完整批次。〔内部〕
- **实施报告与基线**：`docs/PalORM-全新全量审计与极致性能优化方案-实施报告-2026-12-21.md`、`docs/perf/基线报告-2026-12-21.md`、`docs/PalORM-全局复审与极致性能优化方案-实施报告-2026-12-23.md`。〔内部〕

### 文档与门禁

- **SemVer 与发布口径**：本版按 MINOR 发布，新增 API 与默认关闭选项为主，同版行为变更见「破坏性/行为变更」段；无破坏性 API 移除、不登记 SemVer 例外，发版前 `PackageValidationBaselineVersion` 保持 7.8.0。
- **诊断与基线同步**：诊断计数 58 条（53 分析器 + 5 生成器，新增 `PALORM067`）；公共 API 基线、内部契约名单、测试计数与文档同步。

## [7.8.0] - 2026-12-17

移除熔断与查询结果缓存（破坏性 API 移除，MINOR→MAJOR 例外登记），新增迁移工具链与事务结果双分支。

### 破坏性/行为变更

- **移除熔断**：删除 `DbOptions.CircuitBreakerThreshold` / `CircuitBreakerResetAfter` / `CircuitBreakerScope`、`DataSession.WithCircuitBreaker`、`CircuitBreakerOpenException`、`PALORM_CIRCUIT_BREAKER_THRESHOLD` 环境变量与三个预设的熔断赋值；`ResilienceExecutor` 保留重试/退避/超时/总预算与瞬时判定，不再有快速失败异常。迁移：删除上述配置与调用；需要熔断时在应用层使用 Polly。ADR-AA。
- **移除查询结果缓存**：删除 `DbOptions.QueryCache`、`IQueryCache`、`BoundedQueryCache`、`QueryBuilder<T>.WithCache`、`DataSession.EvictQueryCache` 与 4 个 `palorm.cache.*` 指标（requests/evictions/entries/estimated_size）。迁移：在应用层使用 `IMemoryCache` / Redis，由业务掌握写后失效。ADR-AA。
- **SemVer 例外**：上述 API 移除按 SemVer 属 MAJOR；7.8.0 按 MINOR 发布，在 `bench/baselines/semver-exceptions.json` 登记例外（先例 7.2.0、7.7.0）；`src/PalORM.Core/CompatibilitySuppressions.xml` 为 Package Validation 抑制记录（发版后删除并推进基线）。详见 [升级指南](docs/升级指南.md) 7.8.0 节与 [ADR-AA](docs/adr/ADR-AA-移除熔断与查询结果缓存.md)。
- **`Where`/`Having` 条件禁止关键字前缀**：条件本体以 `AND`/`OR`/`WHERE`/`HAVING` 开头时构建期抛 `ArgumentException`。此前会生成 `(AND x)` 类无效 SQL；去掉前缀即可，OR 组合改用 `OrWhere`，内部出现的关键字不受影响。
- **`IgnoreFilters()` 仅影响之后创建的 builder**：已创建 builder 保持 `From<T>()` 时的过滤快照，之后调用 `IgnoreFilters()` 再执行旧 builder 抛 `InvalidOperationException`。原实现静默带回软删/跨租户行；升级动作是把 `IgnoreFilters()` 移到 `From<T>()` 之前或重建 builder。
- **列序校验覆盖编译查询与查询管道**：`ValidateQueryColumnOrder`（默认开）现在也校验 `Compile` 计划、`QueryPipeline` 与多结果集的后续结果集。使用别名列或自定义 SQL 换序的调用方修正列序，或显式设 `ValidateQueryColumnOrder = false`。
- **管道拒绝 `Take`/`Skip`/`Lock` 构建器**：`QueryPipeline` 入队含 `Take`/`Skip`/`Lock` 的构建器会在执行前抛 `NotSupportedException`。单行断言 `SingleAsync`/`SingleOrDefaultAsync` 改为按 `min(Take, 2)` 上界读取（`Take(1).SingleAsync` 不再误报多行）；移除管道内无定义的分页/锁修饰符。
- **枚举与转换器列成员查询按存储值执行**：`WhereIn`/`WhereNotIn`/`Set`/键集分页等成员查询对 `StoreAs` 枚举与 `[Converter]` 列改用存储值转换。原实现按 CLR 值比较导致漏查或错查；字符串存储枚举的 `Max`/`Min` 执行前拒绝。
- **`WithTransactionRetry` 不重放已确认提交**：提交确认后的本地回填异常打 `PalORM.CommittedWithPostCommitFailure` 标记并原样抛出，不再当瞬时错误重放整笔事务。回调含外部副作用时不再有重复执行风险；调用方按该标记判定已提交。
- **自增整数主键越界抛 `OverflowException`**：自增主键超出 `int`/`long` 可表示范围时显式抛 `OverflowException`，不再回填负数。内存实体保持默认值；事务内整笔回滚，自动提交形态库内行已写入需按异常处置。

### 新功能

- **迁移工具链（M1）**：`MigrationRunner` 基于 `[SqlFile("Migrations/…")]` 编译期嵌入脚本（`0001_init.sql` / `0001_init.down.sql`）与 `__PalORM_Migrations` 版本表提供可逆版本执行（up 升序、down 倒序、全程迁移锁、checksum 编译期固化并运行期比对）；`SchemaScriptGenerator` 产出建表/加列/加索引/加唯一约束四类 DDL 文本（只产出不执行）；检测到版本表时 `MigrateAsync` 抛明确异常（两套机制不混用）。
- **事务结果双分支（M2）**：`WithTransactionResult<T>` 返回 `TransactionResult<T>`（`Value` / `Outcome` / `Error`），`TransactionOutcome` 四态 `Committed` / `CallbackFailed` / `CommitFailed` / `RolledBack`。`RolledBack` 覆盖回调或提交失败后回滚也失败的未知状态（`Error` 为回滚失败包装、原失败异常在 `InnerException`）；既有 `WithTransaction` 行为不变。
- **键集分页新增完整排序键重载**：新增 `ToPageAsync(orderBy, tieBreaker, cursor)` 与 `ToKeysetPageAsync` 双键重载，以及只续页不查总数的 `ToKeysetPageAsync`。非唯一排序列由主键 tie-breaker 构成稳定全序（防同值组切开漏行）；双键重载拒绝可空排序列与非主键 tie-breaker，`ToKeysetPageAsync` 用 `pageSize+1` 判 `HasMore`。

### 变更要点

- **保留内部缓存**：`SqlShapeCache`、`ParameterNameCache`、`CapabilityProbeCache`、`DataSessionCache`、`EntityInfoCache` 是内部性能机制，不随查询结果缓存移除。
- **弹性回归锁定**：瞬时错误按 `MaxRetries + 1` 次执行、非瞬时错误直接抛出、`Production()` 预设不再含熔断字段。
- **文档与门禁**：公共 API 基线与分片重录、`internal-contract-types.txt` 与 `PublicApiConventionTests` 同步、`doc-consistency-check` 全绿；诊断条数不变（57）。
- **事务回滚还原乐观锁版本号**：回滚后恢复实体内存中的 `[ConcurrencyCheck]` 版本为进入事务前的值，重试不再误报版本冲突（T3）。提交后清空版本日志。
- **嵌套事务拒绝不再关闭外层延迟回填**：外层事务中嵌套 `WithTransaction` 被拒后，外层新增实体的自增 ID 仍在提交后回填（T1）。
- **旧事务子任务不能跨事务使用会话**：两次事务不再共享异步流身份，旧事务派生的任务在新事务进行中或结束后使用会话抛 `InvalidOperationException`（T2）。
- **读取命令完成通知唯一终态**：`ICommandInterceptor` 的 `OnExecuted`/`OnFailed` 互斥且只触发一次，覆盖 `GridReader` 与提前停止的流式枚举器（R2）。
- **多次 `Having` 条件按整体加括号**：`Having(A OR B).Having(B)` 生成 `HAVING (A OR B) AND (B)`，修复 `OR`/`AND` 优先级导致的不符合条件行（Q2）。
- **重复键多键读取结果稳定**：`GetByKeyManyAsync` 多批读取按数据库返回的实际主键去重并保序，20000/20001 批边界结果一致（K1）。
- **字符串主键批量诊断按数据库相等规则**：批量诊断 SQL 改为按输入位置 `UNION ALL` 由数据库比较，`COLLATE NOCASE` 等规则下 `VersionMismatch` 定位正确（K2）。
- **MySQL 多行默认键回填按可证明条件选择**：`BulkMerge` 仅在 `auto_increment_increment=1` 且表无触发器时批量推算自增 ID，否则逐行回读真实值（D1）。
- **批量合并重复键语义文档按方言对齐**：API 参考按方言与语句边界说明重复主键行为（SQLite/MySQL 后写覆盖，PG 同语句报错、跨批覆盖）（D2）。
- **SQL 形状缓存淘汰后可重新加入**：修复满员淘汰保留空桶导致后续重新填充可能卡住的缺陷（C1）；容量上界与命中零分配路径不变。
- **列表预分配服从查询上界**：有 `Take` 时预分配容量取 `min(Take, 4096)`，无上界才用历史提示（P1）。
- **多键读取按命中规模增长**：多批读取共用单一结果收集器并按命中规模增长预分配，空结果延迟分配（P4）。
- **混合 `BulkMerge` 按段零复制**：批量合并混合输入改用零复制段视图，命令数不变（P3 第一步；远程按序批量发送未实施）。
- **依赖升级**：`SQLite3MC.PCLRaw.bundle` 2.7.1→2.8.0（SQLite 引擎小版本，原生库更新）、TUnit/TUnit.Assertions 1.91.0→1.94.1（测试框架）、OpenTelemetry.Extensions.Hosting 1.21.0→1.22.0（测试依赖图）。
- **性能门禁 L0 覆盖校验与分配三态**：〔内部〕`record-index`/`check-index` 增加 18 键完整性逐键校验与缺项/重复/无效值拦截；分配列区分未测/已测/确认零并统一窗口口径（G1/G2）。
- **对比测试依赖改为构建期注入**：〔内部〕移除本地 BenchmarkDotNet fork，对比库改由 MSBuild 构建期从 NuGet 动态注入，源码不再声明 `PackageReference`/`PackageVersion`。
- **形状基准采样量提升与基线重录**：〔内部〕`ShapeBenchmarks` 12 项加入 `InvocationCount`（GetByKey 256 / GetAll 16 / Insert 128）消除短测噪声门禁假红，并按新口径重录 `bench/baselines/perf-baseline.json`（40 项，门禁 40/40）。
- **性能全量批入库**：〔内部〕2026-12-17 7.8.0 开发树 PerfHub 三方言 560 项与 BDN 门禁同参集入库（结果库 213 项比对 0 失败）。
- **EPSL v1.11 与脚本加固**：〔内部〕性能系统六查接入与 17 个门禁脚本 `stderr` 异步排空。

## [7.7.0] - 2026-12-14

JOIN 过滤修复堵跨租户读，连接与弹性多项行为变更，生成器契约升 4。

### 破坏性/行为变更

- **JOIN 默认过滤修复（安全）**：软删/租户条件改为按表限定并注入 JOIN 子句 ON；RIGHT JOIN 任一侧有默认过滤时抛 `NotSupportedException`（改用 LEFT JOIN 或显式 `IgnoreFilters()`）。依赖 JOIN SQL 文本做审计的调用方按新文本调整；单表查询与更新/删除的 SQL 文本不变；被连接的 `[SoftDelete]` 实体已删行与 `[TenantAware]` 实体跨租户行不再经 JOIN 可见，两个带过滤实体 JOIN 原报 `ambiguous column` 的现在可用，`IgnoreFilters()` 对全部参与实体生效，租户参数复用同一参数名 `@__tenant0`，往返次数不增加，条件幂等。
- **MySQL BulkCopy 默认连接串不再自动可用**：三处语义旋钮不再默认改写，MySQL BulkCopy 默认连接串走多值 INSERT；需要 LOAD DATA 加速的显式设 `AllowLocalInfile=true`（连接串键或 `DbOptions.ConnectionStringTuning`）。`Auto Enlist`、`Allow Load Local Infile` 与 PG `Enlist` 保留驱动默认。
- **回滚超时不再无限等待**：`RollbackPreservingAsync` 把命令超时 0/负值归一为独立默认上界 30 秒。依赖「0 = 无限回滚」的调用方显式给正的命令超时。
- **熔断器默认作用域改为进程级**：`CircuitBreakerScope` 默认由 `Session` 改为 `Process`；需要会话隔离的显式设 `CircuitBreakerScope.Session`。跨会话按 (Provider, 连接串指纹, 阈值, 冷却) 累计失败。
- **生成器契约升到 ApiVersion 4**：旧版生成器编译的模型程序集需用 7.7.0 生成器重新构建（模块初始化期拒绝并给出指引）。本版 `CrudBindings` 八个委托成员改非空并删两个兼容构造（B06）、UPSERT 改发射结构化切段描述（G01）、`CrudMetadata` 的 25 个委托字段收为 `Bindings` 聚合（G05）。这两个类型标 `[EditorBrowsable(Never)]`、不进公共文档、不保证兼容，本版按 MINOR 发布（例外登记见 `bench/baselines/semver-exceptions.json`）。

### 变更要点

- **PG 批量插入回退路径参数归一**：Binary COPY 回退多值 INSERT 时补转发参数归一，DateTime Kind 归一对该路径生效，与直连路径语义一致。C01，Binary COPY 因列类型 Unknown 回退多值 INSERT 时，`ctx.NormalizeParameters` 未从 `ExecuteAsync` 转发到批次执行器——`DateTime` 的 Kind=Unspecified 归一对该回退路径失效（Npgsql 实测拒绝写入 timestamptz）。现已转发，回退路径与直连路径的归一语义一致。
- **PG 迁移后 ANALYZE 收敛**：只在确有新建表时执行 ANALYZE 且只分析新表与新建索引所在表，幂等重迁不再付出全库采样成本。C08，不再每次迁移后执行全库 `ANALYZE;`——只在本次确有新建表时执行，且只分析新建表与新建索引所在表；幂等重迁（零 DDL）不再付出大表采样成本。
- **保存点走统一内核**：保存点与回滚到保存点改经执行内核，补齐判死标记、拦截器与观测，断连后会话可自愈。C09，`SavepointAsync`/`RollbackToAsync` 改经内核（判死标记、拦截器与观测），断连后会话可自愈。
- **同名表多 schema 漂移误判**：PG 漂移检测按 search_path 取每张表首个命中 schema 的列集，不再跨 schema 合并导致误判。C07，PG 漂移检测按 `search_path` 优先取每张表首个命中 schema 的列集，不再跨 schema 合并（B11 的多 schema 覆盖保留）。
- **池清理与重连回调吞异常**：池清理与重连回调的两处静默吞异常改为记录，配置 LoggerFactory 或 Logger 时可见。C12，两处改为记录（配置 LoggerFactory/Logger 时可见），不再完全静默。
- **原始 SQL 片段放行换行与制表符**：片段防线统一到格式化入口，换行与制表符按合法 SQL 空白放行，NUL 与其余控制字符仍拒绝。Q03，`Raw`/`UnsafeWindowOver`/`Where`/`Having`/`With`/`AddJoin` 的片段防线统一到格式化入口，换行、回车与制表符作为合法 SQL 空白放行（多行片段可用）；NUL、其余 C0、DEL 与 C1 仍拒绝（驱动 C 层截断/定界向量）。
- **后置拦截器异常归位**：OnAfter 抛异常时观测记 interceptor_after_error 而非 success，异常照常传播且不触发 OnError。Q10，`IQueryInterceptor.OnAfter` 抛异常时观测记 `interceptor_after_error` 而非 `success`（原实现 outcome 已置 success，异常绕过 catch-when 过滤器，观测误记成功且 OnError 不触发）；异常照常传播，不触发 OnError。
- **能力探测统一底座**：引擎能力探测改由统一入口按连接串指纹键控，失败进 10 秒负窗口并计入失败指标。C10，json_each 与 JSON_TABLE 引擎探测改由 `CapabilityProbes` 统一入口——能力位按**连接串指纹**键控（同一进程连不同 SQLite 文件 / MySQL 服务器不再共享结论），连接级失败进 10s 负窗口（窗口内降级、到期重试），失败计入 `palorm.capability.probe_failures` 指标；探测函数为静态、只捕获值参数，静态槽不再持有会话实例。
- **读阶段失败的收尾与判死**：列表、流式、编译计划、查询管道与批量回填在物化期抛异常时补齐 OnFailed、观测 error 与判死标记。Q01a/Q01b/Q01c，builder 的列表、首行、流式入口，`CompiledQuery`，`QueryPipeline`（含 PG/MySQL 真批路径）与批量回填（`BulkInsertReturningAsync` / `BulkMerge` 默认键段）在物化（含逐行读取）阶段抛异常时，`ICommandInterceptor.OnFailed` 现在会被调用、命令观测 Activity 以 `error` 结束、连接类故障置判死标记——原实现把异常直接抛给调用方，三个收尾全部落空（全仓 `Completion.Fail` 此前只有存储过程一处调用）。流式入口的用户回调异常保持既有语义：命令按成功收尾（`Rows` = 完成回调的行数），失败由查询拦截器 `OnError` 通知。
- **`WHERE` 过滤值脱敏**：敏感列掩码登记下沉到参数绑定，WhereIn 与 keyset 续页比较在审计日志中不再输出明文过滤值。Q02，敏感列掩码登记下沉到参数绑定构造——`WhereIn`/`WhereNotIn`（占位符与 PG 数组两种形态）与 keyset 分页的续页比较此前不登记 `[SensitiveData]` 列掩码，命令审计在 `logParameters: true` 下会输出明文的过滤值。现与 `Set` 走同一登记点（写时复制的分叉隔离语义不变）。
- **读入口超时归一**：PG 读查询超时也做驱动异常解包并标记基础设施超时，D4 解包收敛到单一实现点。Q04，直通配置（`MaxRetries=0` 且 `CircuitBreakerThreshold=0`）下 PG 读查询超时原样抛出 `NpgsqlException`——调用方按 `TimeoutException` 捕获与熔断判定（`PalORM.InfrastructureTimeout`）全部落空；超时窗口原只对 MySQL 启用。现在设置命令超时时 PG 读入口也做驱动异常解包（SQLite 保持零开销、MySQL 的耗时判定行为不变）；D4 解包收敛到 `UnwrapDriverTimeout` 单一实现点，会话标量直调路径的解包补上此前缺失的 `PalORM.InfrastructureTimeout` 标记。
- **SQL 缓存满员改 LRU**：两个进程级 SQL 缓存满员后由永久拒写改为近似 LRU 淘汰，命中路径零分配与新形状逐次重建问题一并解决。Q05，两个进程级 SQL 缓存（`SqlShapeCache` 与 `FormattableSqlFormatter`）满员后由「永久拒写」改为近似 LRU 淘汰——命中路径记录访问时间（一次 Volatile 写，无锁无分配），满员时新形状淘汰最久未访问条目后入缓存。原实现一旦填满，此后所有新形状（动态 `Tag`/`Raw` 值等）逐次重建且 `palorm.cache.*.rejections` 单调增长，缓存退化为只服务最早插入的一批形状。容量上界与「命中路径零分配」纪律不变。
- **批分页接入拦截器与观测**：PG 单往返分页与 MySQL 事务内分页不再因拦截器、观测或预编译回退经典路径，单次分页一次往返。Q06，PG 单往返分页与 MySQL 事务内批分页的门禁不再因注册拦截器、开启 `WithTracing`/`WithMetrics` 或 `AsPrepared` 而回退经典路径——原实现这些场景下单次分页两次往返。查询拦截器的 `OnBefore`/`OnAfter`（行数 = 页行数）/`OnError` 与命令级事件、批级观测在批路径内补齐；批读阶段失败同样触发 `OnFailed` 与判死。门禁保留方言、外部事务与隔离级别（快照一致性）条件。
- **聚合接入弹性编排**：聚合与列表入口共用重试编排，瞬时故障不再立即失败；事务内聚合保持直通不重试。Q07，builder 聚合（`Count`/`Any`/`Sum`/`Max`/`Min`/`Avg`）与列表入口共用重试编排——原实现直接执行一次，配置了 `MaxRetries` 时瞬时故障（SQLITE_BUSY/LOCKED、连接抖动）仍立即失败。事务内聚合仍直通不重试（事务不可重放）。
- **连接串指纹缓存到会话**：连接串指纹在建会话与重建连接时计算一次，会话内多次查询不再重复 FNV-1a。Q11，`From<T>()` 构造不再每次对连接串做 FNV-1a 计算缓存作用域键——会话建立与重建连接时算一次（重建后刷新），无会话的 builder 直连形态保持现算。会话内 N 次查询的指纹计算从 N 次降为 1 次。
- **`QueryMultiple` 走执行内核**：多结果集读取由会话内核打开 reader，命令拦截、观测与判死生效，释放时回填累计行数或失败收尾。Q12，`GridReader` 的 reader 由会话内核打开——命令级 `OnExecuting`、观测与判死在查询时触发，不再直读裸 reader；`GridReader` 持有收尾对象，释放时回填多结果集累计行数（`OnExecuted`）或失败收尾（`OnFailed`）。观测（Activity/指标）在租约获取之后创建——租约获取失败时不再产生悬挂的 Activity。查询级拦截器契约不变（流式多结果集不接 `IQueryInterceptor`）。
- **聚合与写入 builder 投影**：聚合与写入入口在同步段把 builder 投影为执行状态，async 段不再按值持有整个构建器，拷贝与状态机体积下降。Q08，`ExecuteAggregateScalarAsync` 与 `ExecuteWriteCoreAsync` 在同步段把 builder 投影为执行状态（聚合复用 `QueryExecutionState<T>`，写入用专属状态包），async 段不再按值持有整个 `QueryBuilder<T>` 值——状态机体积与每调用拷贝随之下降。连接获取、复用槽、参数绑定、观测与判空语义逐位保持；分配面经同夹具单变量 A/B 与 M06 批次核对，六项（Count/Any/TenantCount/TenantCountWhere/Update/PooledUpdate）× 三方言 Δ 在 ±0.5% 内。
- **连接串调优旋钮显式化**：新增 ConnectionStringTuning 以 14 个可空属性覆盖连接串改写策略，首次建连打印实际生效清单。S01，新增 `DbOptions.ConnectionStringTuning`，以 14 个可空属性列出两个 Provider 改写函数涉及的全部旋钮（池参数、预编译、缓冲、取消超时、环境事务、连接复位、LOAD DATA、服务端重定向）。三态语义：属性为 `null` 时按推荐策略改写（连接串显式键优先），非 `null` 时用户显式值覆盖策略与连接串内嵌值；首次建连时经 `LoggerFactory` 打印一次实际生效的改写清单（按连接串指纹去重）。`ConnectionStringFingerprint` 注释补明文边界：改写缓存的值仍是含凭据的连接串，明文常驻量由缓存上限（256 条）约束，指纹化不能消除该边界。
- **LOAD DATA 权限保持显式**：MySqlBulkCopy 没有按操作的本地文件开关，策略定为默认多值插入、需要加速时显式开启。S03，`MySqlBulkCopy` 无按操作的本地文件开关（`AllowLocalInfile` 只在建连接时生效），"按操作启用"需临时连接并放弃事务绑定，不采纳。策略确定：默认连接串走多值 INSERT，需要 LOAD DATA 加速时显式开启；驱动 API 面由 `BulkCopyApiSurfaceTests` 机械锁定（未来新增开关即红，届时改为按操作启用），默认连接串的多值回退由 MySQL 真库用例验证。〔内部〕
- **原始 SQL 标脏精确化**：原始 SQL 按首关键字分类，只读语句不再置连接脏标记，池化租出少付一次复位往返。S04，`QueryAsync`/`QueryStructsAsync`/`ScalarAsync`/`ExecuteAsync`/`QueryMultipleAsync`/`CompiledQuery`/`QueryPipeline` 的原始 SQL 入口按语句首关键字分类（`RawSqlClassifier`）：明确只读的语句（`SELECT`/`VALUES`/`SHOW`/`EXPLAIN`/只读 `WITH` 且无多语句）不再置连接态脏标记，写入、DDL、会话命令（`SET`/`PRAGMA` 等）、多语句与无法判定一律置脏（保守面）。效果：只读原始 SQL 不再让下一次池化租出多付一次复位往返。对抗面覆盖注释前缀、CTE 主语句判定与多语句，编译计划在构造期分类一次。
- **PG 池化复位补临时对象**：复位命令补齐临时对象、监听订阅与会话级 advisory 锁，三类状态不再随池化连接泄漏给下一租客。S05，复位命令在 `RESET ALL; RESET ROLE` 之外补 `DISCARD TEMP`（临时表与临时对象）、`UNLISTEN *`（LISTEN 订阅）与 `pg_advisory_unlock_all()`（会话级 advisory lock）——原实现只清 GUC 与角色，这三类状态随池化连接泄漏给下一个租客。PG 真库用例锁定复位前后的临时表、锁、订阅三项对比。
- **MySQL 释放清池的范围说明**：驱动无单连接丢弃入口，非池化脏会话只能整池清理；改为仅关闭会把脏态带进驱动池。S06，驱动没有「丢弃单物理连接」的公开入口（只有 `ClearPool` 整池与 `Close`/`Dispose` 归还池并复用），非池化脏会话释放只能整池清理。毒化半径=同连接串的池化连接，且只在非池化脏会话释放时发生；改为仅 `Close` 会把脏态（会话变量、`sql_mode`、临时表）带进驱动池并被下一逻辑会话继承。按方案 §7.6 的前提机制降级为保留整池清理加文档声明；驱动 API 面由 `BulkCopyApiSurfaceTests` 机械锁定（未来新增单连接丢弃 API 时用例变红，届时收窄）。〔内部〕
- **PG 迁移锁事务级化**：事务内迁移改用事务级 advisory 锁，锁随提交或回滚自动释放，回滚后 pg_locks 无残留。S07，调用方事务内迁移时锁改用 `pg_try_advisory_xact_lock`——锁随事务提交/回滚自动释放；原实现用会话级锁，事务回滚后锁仍留在池化连接上（直到 lease 释放或连接断开）。无事务路径与会话级语义不变，MySQL 的 `GET_LOCK` 不受影响；lease 只对会话级锁显式释放。PG 真库用例锁定「事务内迁移 → 回滚 → `pg_locks` 无 advisory 行」，既有迁移锁并发用例 17/17 通过。
- **连接判死与瞬时错误分离**：判死改为驱动错误码优先，序列化失败与锁等待超时不再被误判为连接故障触发重建。S08，PG/MySQL 的 `IsConnectionFailure` 去掉首条 `DbException { IsTransient: true }`——驱动瞬态（PG 序列化失败 40001、MySQL 锁等待超时 1205/1213）不再被判成连接故障而触发不必要的连接重建。判死改为驱动错误码优先（PG 的 08xx/57P0x、MySQL 的 1053/2006/2013/2055），消息子串仅作无错误码形态的末位兜底；SQLite 无错误码面，消息判定保留。断连自愈由既有用例覆盖（Core 1280/1280、PG 断连 3/3）。
- **SQLite 迁移写锁语义显式化**：迁移事务显式要求 Serializable，驱动映射为立即取写锁，配合 busy_timeout 串行化并发迁移。S11，SQLite 没有迁移锁原语（`SupportsMigrationLock=false`），多进程/多连接并发迁移同一文件由 SQLite 写锁串行化。迁移事务现显式要求 `IsolationLevel.Serializable`——Microsoft.Data.Sqlite 对非 deferred 事务（`deferred` 缺省 false）把 Serializable 映射 `BEGIN IMMEDIATE`，事务开始即取写锁；配合连接初始化已有的 `busy_timeout=5000`，后到者在引擎内等待首个迁移提交，而不是在首条 DDL 才从读事务升级写锁（deferred 升级失败需整事务重试）。新增两会话并发迁移同一文件库的回归用例：两个迁移均成功，第三个会话立即迁移并写入验证无残留锁。
- **PG 数组形态 `byte` 列类型错配**：UNNEST 数组形态把 byte 元素拓宽为 short 按 SMALLINT 绑定，修复驱动 bytea 句柄覆盖导致的 42883 失败。G02，`BulkUpdate`/`BulkMerge` 的 UNNEST 数组形态对 `byte` 列把 CLR `byte[]` 直接交给驱动——Npgsql 对 `byte[]` 有 bytea 专用句柄，会覆盖显式设置的 `NpgsqlDbType.Array | Smallint`，真库报 `function pg_catalog.unnest(bytea) does not exist`（42883），整条批量写失败（缺陷 18）。数组参数创建现把 `byte` 元素数组拓宽为 `short` 元素数组（可空 `byte?[]` 同步拓宽为 `short?[]`），按 SMALLINT 线类型绑定（PG 的 `byte` 列 DDL 本就是 SMALLINT）；单值参数路径不变。新增 PG 真库用例（`byte`、`byte?`、`byte[]` 同表，批量插入后批量更新并读回），移除拓宽后该用例复现 42883。
- **软删/租户列名进模型**：生成器把软删与租户列名发射进注册表，默认过滤、软删更新、批量与 UPSERT 守卫全部消费注册表列名。G04，生成器把软删列名与租户列名发射进注册表（`RegistryFragment.SoftDeleteColumns`/`TenantColumns`），运行时的默认过滤、软删 UPDATE、恢复、批量删除/更新、UPSERT 守卫与 JOIN 过滤全部改为消费注册表列名（`PalORM_Runtime.SoftDeleteColumnOrDefault`/`TenantColumnOrDefault`）；Core 内 `"deleted_at"`/`"tenant_id"` 硬编码清零（仅保留两处约定名回退，供注册表缺键的旧片段与手工夹具）。过滤片段缓存键并入列名，避免不同实体列名互相串用。
- **枚举列 StoreAs 提示**：新增 PALORM066 对未声明存储形态的枚举列给 Info 提示，默认行为不变，诊断总数 57。G06，新增 PALORM066（Info 级）：枚举列（含可空枚举）未声明 `[Column(StoreAs = ...)]` 时提示显式声明存储形态（默认按字符串存储并在读写时做名称解析）；默认行为不变，Info 级不阻断既有实体构建。诊断总数 57（52 分析器 + 5 生成器），README 中英文与 API 参考同步。
- **读路径直通改按熔断闭合**：直通判定从尚无执行器改为熔断器闭合，四个读入口合并为单点编排，进程级熔断与总预算仍强制经执行器。B05，`DirectFirstReadAllowed` 从「尚无执行器（`_resilience is null`）」改为「熔断器闭合」——原判定使执行器一经创建（首次瞬时失败或任一弹性读触发）即永久失去零开销直路；会话级熔断闭合时继续走首发直路，进程级熔断与总预算仍强制经执行器（必须先查共享开闸状态）。新增锁定用例并做反向验证（恢复旧判定即红）。GetByKey / GetAll / GetByKeyMany（对象与类型化两族）/ 聚合标量四处同构编排进一步合为泛型 `ExecuteReadWithResilienceAsync` 单点（静态 lambda + 值元组状态，零闭包）；聚合标量的直调超时解包经 `unwrapTimeout` 注入，行为逐位不变。六个 `TryAcquire*Command` 的同构晋升尾部（计数→阈值→新建绑定→发布→淘汰释放→needsPrepare）再合为 `PromoteReusableCrudCommand` + `ReusablePromotionContext` 单点（净减约 164 行），各入口门禁与 Acquire 快路径不变；槽位互换回归断言改为对账各入口传参与公共体的 `context.Slot.Clear()`。
- **MySQL 默认键段合并集合化**：默认键段改走一条多值插入加 LAST_INSERT_ID 推算回填，每批两次往返与行数无关。B03，`BulkMerge` 的默认键段在 MySQL 上不再逐行 `SaveCoreAsync`（往返次数随行数线性增长）——自增主键实体改走一条多值 INSERT + `SELECT LAST_INSERT_ID()` 推算回填，每批两次往返、与行数无关。前提是单列无转换器主键；MySQL 对行数已知的 simple insert 保证块内连续分配（含 `innodb_autoinc_lock_mode=2`），首 ID 加行序的推算成立；回填经 TX-004 延迟回放，与 RETURNING 方言同语义。
- **MySQL 自增 UPSERT 去空结果集**：生成器不再追加空结果集查询，运行时改非查询执行，每行少一次往返，回填语义不变。B04，生成器不再在 ODKU 语句后追加 `; SELECT LAST_INSERT_ID()`——非默认键 UPSERT 的实体键由入参确定、消费端不回填（租户护栏假分支下该值是这个会话的上一个自增值，不能作为实体键）；运行时改为 `ExecuteNonQuery` 执行，每行少一个空结果集。`LAST_INSERT_ID(pk)` 赋值项保留（更新已有行时 ODKU 语义不变），自增主键回填用例不变。
- **单语句批量删除跳过事务**：单批删除只有一条语句，不再自开事务，往返从 3 降到 1，存在活动事务时仍复用。B02b，键集不超过一批的批量删除只有一条 DML，语句级原子性已足够，`BulkDeleteAsync` 不再自开 BEGIN/COMMIT（往返从 3 降到 1）；存在活动事务时仍复用调用方事务，多批形态保持原事务语义（全有或全无）。新增「单批删除零 BEGIN」用例锁定。〔内部〕
- **事务收尾状态机合一**：四份提交与回滚标志组合收敛为单一状态机，必须为引用类型，否则 async 实例方法写回丢失。B02a，`WithTransaction`、`RunInTransactionScopeAsync`、`RunInOwnedTransactionAsync` 与 PG/MySQL 批量写路径的五份「提交尝试 / 提交成功 / 是否回滚」标志组合收敛为 `TransactionCompletionState`（提交、回滚、`ShouldRollback`、`RollbackSucceeded` 单点）；Provider 两处内联裁决改经 `BulkOperationFramework.ShouldRollbackAfterFailure`。语义逐位不变：服务端返回错误的 COMMIT 跳过回滚、连接类失败照常回滚、回滚不受调用方取消影响。状态机必须是引用类型——`CommitAsync`/`RollbackAsync` 是 async 实例方法，struct 上 `this` 会被复制进状态机，标志位写不回调用方变量（实测表现为「本应跳过的回滚仍被发起」且 COMMIT 超时后的回填重放被丢弃，PG 提交失败用例转红）。〔内部〕
- **批量删除键集执行骨架合一**：六份批循环合并为单一执行体，命令与参数循环外建一次，批间只写值以维持不变量。B01a/B01b，对象键与类型化键两条路径的数组（PG `ANY`）、json_each（SQLite）、JSON_TABLE（MySQL）六份批循环合并为 `ExecuteSingleParameterDeleteBatchesAsync` 单一执行体——命令与参数对象在循环外建一次、批间只写 `Value` 的 R-UNNESTB 纪律由单点保证（不 Clear、不换参数实例，避免 auto-prepare 缓存旧对象导致后续批静默重发前一批键）。IN 占位符形态因参数集合复用与末批短语句语义不同保留独立实现。行为与批宽不变，三方言删除用例全绿。〔内部〕
- **编译期诊断收紧**：新增 PALORM065 提示唯一索引冲突的方言差异，020/012/051 三条扩面到跨实体重名、补偿令牌与精度。C02/C04/C05/C06，新增 PALORM065（`SaveAsync` 对带非主键唯一索引的实体：MySQL 按任意唯一键冲突更新、PG/SQLite 抛唯一约束异常，Warning，总数 56 = 51 分析器 + 5 生成器）；PALORM020 扩面到跨实体索引重名（PG/SQLite 索引名 schema 级唯一，后建索引会被静默跳过）；PALORM012 扩面到 `[Computed]` 令牌与 `[Converter]` 映射到非数值 provider 类型的令牌；PALORM051 在只给 `Scale` 时与默认精度 18 比较（拒绝 `DECIMAL(18,20)` 形态）。
- **智能体文本审计与 D21 门禁**：AGENTS.md 压缩到 4279 字节，新增 D21 对体量、版本、诊断条数与引用路径机械对账，修三处滞后声明。AGENTS.md 由 9432 压到 4279 字节，删除与 `.ai/README.md`、`docs/性能基准规范.md`、`TableGen.cs`、pre-commit 重复的段落，保留项目事实、启动命令与不可约简的跑测纪律；`doc-consistency-check.cs` 新增 D21，对 AGENTS.md 体量（≤6144 字节）、版本/TFM/诊断条数、引用路径、D 编号范围声明做机械对账，内嵌四类坏输入自检；同步 `scripts/README.md`、`docs/编码规范.md`、`.ai/README.md` 三处滞后的 D 范围声明，并修正 `TableGen.cs` 与 `docs/性能报告模板.md` 的「色标六档」文案（实际七项）。〔内部〕

## [7.6.0] - 2026-12-11

迁移锁：`MigrateAsync` 在 DDL 执行期间持有数据库级命名锁，多实例/多测试并发迁移由串行化取代竞态兜底。

### 新增

- **迁移锁（`DbOptions.EnableMigrationLock`，默认开启）**：`MigrateAsync` / `MigrateWithResultAsync` 在执行迁移 DDL 期间持有连接级命名锁，防止并发迁移撞元数据锁（MySQL 1213 死锁）与交错建表。PostgreSQL 用两级 `pg_try_advisory_lock`（classid 固定魔数 + `hashtext(current_database())`，库级隔离，100ms 轮询响应取消）；MySQL 用 `GET_LOCK('palorm:migrate:{database}')`（服务器级命名空间，键含库名，超时由服务端控制）；SQLite 无跨进程锁原语，Provider 声明不支持时自动跳过。锁在物理连接断开时由服务端回收。
  - **覆盖范围**：建表/索引 DDL 与迁移后漂移检测。`ANALYZE` / `PRAGMA optimize` 在锁外执行，大表统计采样不阻塞其他实例的迁移。锁只覆盖 `MigrateAsync` 自身的 DDL，并发手工 DDL（`ExecuteAsync("ALTER ...")`）需要外部协调；与 Flyway/Liquibase 等外部迁移工具的锁键不同、互不感知，共存时由外部工具负责串行化。
  - **事务内迁移**：调用方已有事务时锁命令挂在该事务上（Npgsql 拒绝事务内执行未挂事务的命令），DDL 复用同一事务；advisory lock / `GET_LOCK` 本身不受事务回滚影响。
  - **超时语义**：MySQL 的锁等待由服务端 `GET_LOCK` 控制，驱动 `CommandTimeout` 自动设为服务端超时 +5 秒（默认 30 秒下限），避免用户拿到驱动通用超时而非 `MigrationLockTimeoutException`；PG 的轮询单次查询设 30 秒上限。
  - **启动迁移的部署建议**：并发部署时后启动实例会在超时后抛 `MigrationLockTimeoutException`（此时 DDL 未执行，重试安全）。启动路径应捕获该异常并重试，或在编排层把迁移拆成独立步骤先行执行（EF Core 9+ 官方文档同样推荐高可用场景使用独立迁移步骤）。
- **`DbOptions.MigrationLockTimeout`（默认 30 秒）**：等待上限。`TimeSpan.Zero` 立即失败，`Timeout.InfiniteTimeSpan` 无限等待。超时抛 `MigrationLockTimeoutException`（携带 `LockKey` / `Dialect` / `Waited`）；此时迁移 DDL 未执行，重试安全。等待超过 1 秒记 Information（`LoggerFactory` 配置时），释放失败记 Warning。
- **Provider 扩展点（均有默认实现，第三方 Provider 不受影响）**：`IDbProvider.SupportsMigrationLock`、`GetMigrationLockKey`、`TryAcquireMigrationLockAsync`、`ReleaseMigrationLockAsync`。SQLite 保持默认 false。

### 优化

- **依赖补丁轮（2026-12-10）**：`Microsoft.Data.Sqlite.Core` 11.0.0→11.0.1、`Microsoft.Extensions.Logging.Abstractions` 11.0.0→11.0.1、`TUnit` 1.90.6→1.91.0、`System.*` 与其余 `Microsoft.Extensions.*` 10.0.15→10.0.16（均为 net10 线最新补丁，与 net10 共享框架程序集版本同轨）、`Microsoft.DiaSymReader` 3.0.0→3.0.1、`OpenTelemetry.PersistentStorage.FileSystem` 1.2.0→1.3.0。产品代码零改动。受约束不升：`Microsoft.CodeAnalysis` 保持 5.9.0（.NET 10 SDK 自带 Roslyn 同版，5.12 会触发 CS9057）；横评 EF Core 臂保持 10 线（EF Core 11 与 Npgsql.EntityFrameworkCore.PostgreSQL 11 的包只声明 net11.0，net10.0 项目无法引用）。

## [7.5.0] - 2026-12-10

连接态管理修复与执行骨架统一：池化会话的复位不再破坏预编译语句，五个执行入口共用一份编排模板，批量路径的批宽与事务骨架收敛为单一真源。

### 💔 破坏性/行为变更

- **脏会话连接态复位（P0-02）**：池化租出与释放路径对脏连接执行复位。MySQL 池化会话改用「关闭重开」（驱动 prepared 缓存与服务端语句同时归零——原地 `COM_RESET_CONNECTION` 后驱动池复用的连接对象携带过期语句映射，下一会话 Prepare 会撞 1243）；PG 执行 `RESET ALL; RESET ROLE` 并重放连接串会话参数；SQLite 维持进程内无复位的语义。跨会话的 `search_path`/临时表不再泄漏；相对 7.4.0，每会话多一次复位往返（仅脏连接）。
- **枚举字符串写入拒绝未定义值（G07）**：`[Column(StoreAs = AsString)]` 属性写入值不在枚举定义集时抛 `InvalidOperationException`（原静默 `ToString()` 写入）。`[Flags]` 组合值请改用 `AsInt32`/`AsInt64`。
- **索引名超限诊断升级（G06）**：PALORM052 从 Warning 升为 Error（UTF-8 字节数超 63）。存量项目如有超长索引名需先改名或抑制。
- **`WithCache` 事务与读路由守卫（F10）**：事务内与 `ForRead()` 查询不再读写共享缓存（原可读到回滚前的脏结果或污染主库缓存）。
- **`PgNotificationListener.StartAsync(ct)` 语义变更（D08）**：`ct` 只取消启动等待，不再管理监听生命周期（原终止 ct 会使监听永久停止且不自愈）。监听断开后经新增的 `Reconnected` 事件通知调用方；停止请用返回句柄/`Dispose`。
- **`MySqlBulkCopy` 告警分级（D12）**：只有 Error 级 Warning 中止批量复制，Note/Warning 级不再失败；`RowsWritten` 上界按当前批已写入数上报。
- **`BulkMergeAsync` 混合输入的执行顺序（R1）**：按输入连续段分批（段内默认键行/既有键行各自批量），段间保持调用方传入顺序；7.4.0 及更早把全部默认键行前置、既有键行后置。
- **`batchSize` 在三条路径上生效（R2）**：`BulkUpdateAsync` 的 PG UNNEST 数组/版本化数组路径与 `BulkMergeAsync` 的 UNNEST UPSERT 路径此前静默忽略显式批宽（硬编码 20000），现按调用方值切分（只能收紧，不能突破方言上限）。
- **超宽实体批量写提前拒绝**：单行参数数超过方言参数上限时（如 SQLite 每行 >999 参数）在计划层抛 `InvalidOperationException` 并给出列数与上限（原在协议层失败，错误不可归因）。
- **`MySqlProvider.ResetConnectionStateAsync` 弃用**：标记 `[Obsolete]`（8.0.0 删除）。策略改为关闭重开后该方法在会话复位流程中不再被调用，直接调用仍可用，但 `COM_RESET_CONNECTION` 与驱动池复用连接对象的组合会产生过期 prepared 映射（P0-01），不应再依赖它复位。

### 变更要点

- **连接态管理**：`IDbProvider` 新增 `SessionResetStrategy`（None/ResetCommand/CloseAndReopen/DriverPoolReset）与 `PreservesPreparedStatementsOnReset` 能力声明（均有默认实现，第三方 Provider 不必改动）；三方言 × 池化/逐操作 × 干净/脏 的矩阵由池、泄漏与复位后旧语句用例锁定。
- **执行骨架统一（S01）**：ToList/ForEach/First·Single（Rows）/聚合/写五个入口共用 `ExecutionTemplate` 编排（租约、拦截器三段式、观测收尾、连接判死与读连接失效、超时归一）。行为面：聚合入口补齐操作租约、读连接归还与拦截器事件（此前并发聚合与 ToList 可撞 "already open DataReader"、池连接不归还）；写路径的拦截器 OnBefore 前移到复用槽准备之前（OnBefore 抛出时不再有半建命令）。
- **批量计划器（S05）**：批宽计算单一真源（参数上限/行数上限双约束、`Clamp` 只收紧、超宽显式拒绝）；`MultiValueBulkInsert` 与 `RowPreparedBulkInsert` 的事务骨架合一（提交裁决、跳过回滚方言、保留清理一份实现）；`BulkInsertReturningAsync` 返回值文档修正为输入行数（返回值的实际语义未变）。批量 15 个循环中 6 类驱动原生/强类型形态登记为例外（PG Binary COPY、MySQL LOAD DATA、DbBatch 打包、UNNEST 强类型数组、类型化删除、RETURNING 结果集消费）。
- **缓存与注册代际（S02/S03/S04/S08a）**：批量 SQL 静态缓存键并入注册代际（热重载后不命中旧列集）；形状/格式化缓存满员先淘汰过期再拒写（原整体清空），拒写次数经 `palorm.cache.*.rejections` 指标可观测；COUNT/聚合/Any 接入形状缓存（`BuildKind` 维度隔离）；能力探测缓存满员拒绝新写、熔断登记改软上限。
- **异常保留（S06）**：`SessionBatch`/`GridReader` 的清理异常不再覆盖在飞主异常（首异常为主、清理异常挂 `Data`）。
- **生成器判别 14 项（G01-G17）**：枚举 `AsString` 值与字段类型精确匹配、`required` 非映射成员拒绝（PALORM022）、file-local 类型拒绝、索引名 UTF-8 字节判定、`[SqlFile]` 段名白名单与 partial 校验、`[SqlTemplate]` using 收集与非法模板名、词法括号状态、外键被引用列交叉校验（新增 PALORM064，诊断总数 55 = 50 分析器 + 5 生成器）、基类属性诊断去重、key-only 实体放行。
- **方言 Provider（D 系列）**：PG `CreateTypedParameter` 全分支强类型（null 走 null 而非 DBNull）、`IsConnectionFailure` 并入驱动 `IsTransient`、连接校验超时上限 5s、`VectorText.TryParse` 维度溢出防护、`CreateConnection(null)` 统一参数异常；MySQL `IsUniqueViolation` 覆盖 1169/1586；SQLite `file::memory:?cache=shared` 识别为内存库、`PRAGMA optimize` 降为每数据库文件一次、连接模式缓存改指纹键。
- **可复现探针**〔内部〕：批量绑定层与锁成本两个探针转 `scripts/` 参数化脚本，产品对照探针落 `bench/crossbench/BulkProductProbe`。
- **门禁与文档**〔内部〕：V11 执行入口注册表（门禁 + 模板双判据）、V03 防御检查、V01/V05 归档与不做项入账本、V08 独立验收；测试地板随本版更新（Core 1166 / SourceGen 459 / Integration 797 + external 302）。

## [7.4.0] - 2026-12-09

最低支持 .NET 10（`net10.0` 单目标构建，LTS 基线），向上兼容 .NET 11，net11 线退役。

### 🏗️ 最低支持 .NET 10（`net10.0` 单目标构建）

> 7.4.0 起最低支持 .NET 10（`net10.0` 单目标构建，LTS 基线，SDK 钉 `10.0.401`，`rollForward: latestFeature`），
> 向上兼容 .NET 11 及更高版本：同一个包在 .NET 10 与 .NET 11 运行时均可用（`verify.yml` 的
> `net11-consumer-smoke` 在 .NET 11 运行时实测加载并建会话），原 net11 线退役。
> 以下适配项在 `net10` 分支完成并随本次合并进入主线。

- **目标框架**：最低 .NET 10（`net10.0` 单目标构建）；移除 `runtime-async=on`（.NET 11 编译器专属，net10.0 下 SYSLIB5007/CA2252 报错）。
- **依赖版本**：`Microsoft.Data.Sqlite.Core` 11.0.0、`Npgsql` 11.0.0、`MySqlConnector` 3.0.0、`SQLite3MC.PCLRaw.bundle` 2.7.1（nuget 依赖组均声明 `net10.0` 或 netstandard2.0，net10.0 目标直接消费）；横评对照臂 EF Core 11 → 10 线（EF Core 11 包只声明 net11.0，net10.0 无法引用；Sqlite 10.0.15 / Npgsql provider 10.0.4 / MySql 10.0.12）；`System.*` 与其余 `Microsoft.Extensions.*` 统一钉 10.0.15（与 net10 共享框架程序集版本同轨）；`Microsoft.Extensions.Logging.Abstractions` 钉 11.0.0（与 Npgsql 传递依赖同轨，net10.0 资产实测可用）；`Microsoft.CodeAnalysis` 5.9.0（与 .NET 10 SDK 自带 Roslyn 同版，5.12 会触发 CS9057）。
- **Core 显式引用 Logging.Abstractions**：`Microsoft.Extensions.Logging.Abstractions` 11.0.0（net10.0 不由共享框架提供；版本与 Npgsql 11.0.0 的传递依赖同轨，net10.0 资产实测可用）。
- **.NET 11 专属 API 适配**：`Type.GetNullableUnderlyingType()` → `Nullable.GetUnderlyingType()`（stored proc 与聚合标量两处）；`StartsWith`/`EndsWith(char, StringComparison)` 与三参数 `IndexOf(char, startIndex, StringComparison)` → char 重载（char 搜索天然序数）。`Contains`/`IndexOf(char, StringComparison)` 两参数形态在 net10.0 已存在，保持不变。
- **脚本与工具 TFM 同步**：AotProbe 变体工程、`public-api-snapshot`、`doc-consistency-check`、`verify-diagnostic-channels` 的 `net11.0` 硬编码改为 `net10.0`。
- **基准工程依赖面**：`bench/PalORM.DapperSuite` 退出 CPM（BDN fork 要求 `Microsoft.CodeAnalysis.CSharp >= 5.12.0` 与 `Microsoft.Bcl.AsyncInterfaces >= 11.0.0`，与 net10 线钉版 5.9.0 / 10.0.15 冲突触发 NU1109），四个包显式版本与 CPM 同值；`bench/PalORM.Benchmarks` 沿用同一裁决。
- **验证**：SDK 10.0.404，2026-12-09 复测。`PalORM.ci.slnf` Debug `--no-incremental` 0 警告 0 错误；`PalORM.slnx` 全绿（含 Benchmarks/DapperSuite）；Core 1126/1126 · SourceGen 452/452 · Integration 786 通过 + 5 跳过 + 0 失败；51 个 file-based 脚本编译全部通过；Native AOT（win-x64 + SQLite）publish 后运行 PASSED；verify 25/25 · gate 32/32 · doc-consistency 15/15 · 公开 API 快照 5 程序集零变更。

## [7.3.0] - 2026-12-08

SQL 资产编译期校验落地：新增词法检查与三条诊断，SQL 错误在编译期直接定位到 `.sql` 原始行列。

### 💔 破坏性/行为变更

- **`[SqlFile]` 词法错误编译期报错（PALORM061）**：`.sql` 含未闭合字符串或注释、非法转义、非法标识符等词法错误时构建失败。升级动作：先以 `PalORMSqlChecks=off`（MSBuild 属性）或 `<NoWarn>PALORM061</NoWarn>` 过渡，修正 SQL 后移除。`NoWarn` 同时抑制大文件降级产生的同 ID Info 级提示。
- **`Skip(0)` 改为 no-op**：此前单次 `Skip(0)` 会输出 `OFFSET 0`，并禁用 SQLite `First`/`Single` 的 `LIMIT` 快路径。`.Skip(5).Skip(0)` 仍跳过 5 行（不清除链上已有 Skip）。

### 变更要点

- **三条编译期诊断**：PALORM061（Error，词法 L1-L7）、PALORM062（Warning，L8 占位符与参数形态）、PALORM063（Warning，`Compile<T>` 字面量 SQL）。诊断定位到 `.sql` 原始行列（CRLF 文件偏移正确回算）；同一文件被多个 `[SqlFile]` 引用时按位置去重，跨 Provider 的不同问题保留。
- **三方言词法语义**：SQLite / PostgreSQL / MySQL 各自处理引号与占位符规则——MySQL 引号用户变量（`@'x'`/`@"x"`/`` @`x` ``）、PG `@` 前缀运算符（`@5`/`@(-5)`/`@"col"`）、MySQL 默认模式双引号反斜杠转义均不误报。
- **总开关与降级**：`PalORMSqlChecks=off|lexical|full`（默认 `lexical`；`full` 当前等价 `lexical`）。超 256KB 的 SQL 只跑 L1/L2/L7 并出一 Info 级 `SqlChecksDegraded` 提示。检查器异常 fail-open，不阻断构建。
- **软删护栏覆盖补齐**：`BulkUpdateSetBasedAsync`、`BulkMergeAsync`、fluent `ExecuteUpdateAsync`/`ExecuteDeleteAsync` 与单行同口径排除已软删行；批量 UPSERT 的 PG/SQLite `WHERE` 与 MySQL 逐赋值项 `IF(...)` 形态经三方言真库用例锁定，`IgnoreFilters()` 仍为唯一逃生口。
- **测试与对抗资产**〔内部〕：新增 84 合法/26 非法词法矩阵、固定种子 fuzz（确定性、lineMap、大文件模式不变量）、分析器/生成器崩溃防线（AD0001/CS8785 不再被负向用例读成"未误报"）、每诊断 ID 双方法引用与同行负向断言两类门禁；实测 SourceGen 452 / Core 1126 / Integration 786 全绿（5 项 nightly 跳过），`[Test]` 声明 2219。
- **真实通道探针**〔内部〕：`scripts/verify-diagnostic-channels.cs` 用 6 个临时 MSBuild 项目锁定 061/062/063 的开关通道——生成器诊断只认 `<NoWarn>` 与总开关（`.editorconfig` 不生效），063 作为分析器诊断走 `.editorconfig`。
- **变异锚点门禁**〔内部〕：68 条手写变异规则的 `Original` 片段纳入 pre-commit 第 13 段（`--verify-anchors`），并设 `minimumRules: 68` 防删规则；夜间回放此前会静默 SKIP 失配规则。
- **文档与门禁**〔内部〕：API 参考诊断表扩为 54 行单 ID 四列（五分组、修复动作列）；D17/D20 改为逐行剥离 `//` 与 `/* */` 注释后计数，D20 新增分组条数对账与 `\|` 转义解析；`docs/测试体系规范.md` 增补对抗测试分层标准。

## [7.2.0] - 2026-12-06

处置 52 条审查缺陷并完成两轮 API 审计：删除九项旧名与遗留类型，新增命令拦截器与三条编译期诊断。

### 💔 破坏性/行为变更

- **软删更新护栏默认开启**：单行、批量与 UPSERT 排除已软删行。带并发令牌时抛 `ConcurrencyConflictException`；需要更新或复活软删行改用 `RestoreAsync`，或对单次操作开 `IgnoreFilters()` / 全局开 `DbOptions.IgnoreSoftDeleteOnUpdate = true`。UPSERT 的 MySQL 形态用逐赋值项 `IF(...)` 包装（ODKU 无 WHERE，与既有租户守卫同机制）。
- **批量 UPSERT 返回驱动受影响行数**：原返回输入实体数。MySQL 对更新行计 2、租户守卫未命中计 0；对账与进度改用 `entities.Count` 自行记账。
- **`SaveAsync` 哨兵键改走 INSERT**：`int`/`long.MinValue` 与 `""` 不再视为有键。以哨兵值表示未赋键的代码改用 `0` / `null`，或改用 `InsertAsync` / `UpdateAsync` 显式表达意图。
- **校验收紧**：分页前 `OrderBy()`、`maxRetries > 10`、主键空集与索引超限等改为编译期或启动期失败。逐项迁移动作见[升级指南](docs/升级指南.md)。
- **特性沿基类链继承**：基类特性作用于派生实体。派生实体若缺 `deleted_at` / `tenant_id` 列，补列或改标到具体实体。
- **拦截器所有权统一**：`OnBefore` 每调用触发一次，`DbOptions.*Interceptors` 归调用方。`Add*Interceptor` 加项由会话释放（修非池化路径的漏释放与误释放）；按尝试计数的埋点改为按调用计数。
- **API 表面收敛**：六个旧名与 `CacheStore`/`DataSessionFactory<T>`/`[Schema]`/`[Database]` 删除，`IQueryInterceptor` 标 Obsolete。同版删除 `PalORM_Runtime.CommandSqls`/`CreateTableSql` 公共视图与 `CrudMetadata.Sqls`、契约版本升至 2；按 `docs/API参考.md` 替换表迁移。版本号经用户裁决保持 7.2.0（例外登记见 `bench/baselines/semver-exceptions.json`）。
- **批量与 `BulkContext` 签名变化**：新增 `batchSize` 与归一回调。位置调用 `(entities, ct)` 改 `(entities, 0, ct)`，解构补末位变量。
- **多结果集观测入口移除**：GridReader 无 `WithMetrics`/`WithTracing`。需要观测的调用方改在会话或连接外层埋点（命令拦截器按 ITM-548 不覆盖流式集）。
- **`Select` 能力边界**：仅 `ToSql`/`AsDryRun` 可用，实体终结符抛 `NotSupportedException`。投影查询改用 `QueryStructsAsync<T>` + `[Projection] struct`；调用点出现 PALORM060（Info 级）。
- **`WithCache` 契约收紧**：空 key 抛 `ArgumentException`。key 必须唯一标识全部参数值；复用同 key 于不同参数值会 false hit 返回旧结果。
- **混合 Where/OrWhere 链改为标准左结合**：`Where(A).Where(B).OrWhere(C)` 由 `A AND (B OR C)` 改为 `(A AND B) OR C`。**混合链查询结果可能变化**，迁移见升级指南。
- **引号内数字花括号显式失败**：引号内 `{0}` 抛 `FormatException`（原透传但插值参数仍被绑定，洞值静默丢失）。JSON 文本与非数字花括号继续透传，字面 `{0}` 用 `{{0}}` 转义。
- **SQLite 脏句柄完整重初始化**：执行过原始 SQL 的句柄下次取用重跑整组 PRAGMA（原只重设 `foreign_keys`，其余调优项跨租期泄漏）。

### 变更要点

- **零装箱 API**：`CompiledQuery.ExecuteAsync` 0 至 4 参强类型重载（零 `object?[]` 分配）；`GetByKeyManyAsync<T,TKey>` 泛型重载（SQLite `json_each` / PG `= ANY` 零装箱）；`UpdateColumnsAsync(T, ReadOnlySpan<string>)` 列名重载；`ToPageAsync` 可空游标重载（修复 `lastValue = 0` 被判空游标导致的翻页死循环）；`IDbProvider` 三个 `static virtual` 成员（第三方 Provider 可选覆写零装箱参数创建）；`DbOptions.IgnoreSoftDeleteOnUpdate` 逃生口。
- **Critical 修复**：多行批量参数池按行初始化 `DbType`；UNNEST 跨批复用数组补 null 覆盖；`BulkDeleteAsync` 拦截 null 键（SQLite `json_each` 此前会误删 `id = 0`）；复用槽首发类型快照封堵 `string → null → int` 穿透；`SessionOperationState` 单字原子化；外部共享连接不自建重建；PG LISTEN 改用原生 `WaitAsync` 保活；`GridReader` 补齐连接归还与读阶段判死。
- **性能**：SQLite 每连接页缓存从 64MB 下调为引擎默认 2MB（mmap 256MB 保留）——C4 双轴实测单连接吞吐无显著差、32 连接 WorkingSet 增量由 ~103MB 降至 ~14MB。MySQL 多键读与批量删除（含软删与类型化重载）改为单参数 `JSON_TABLE` 键集，20K 键探针 0.48×（快 2.1 倍）、驱动侧分配 0.8 KB → 0；MySQL < 8.0.4 与 Guid/byte[] 等键形态自动回退分批 `IN`。`FormattableString` 格式化段级快路径（六种 SQL 形状 +19.0%~+46.1%，BDN 长期基线 454.3 ns / 608 B）；`GetByKeyMany` 类型化快路径与弹性解耦（20K 键分配 −55.2%）；`SessionOperationState.Exit` 按位 CAS 快路径；`DataSessionPool` 干净暖会话同步零分配租出。三条候选（`QueryBuilderTemplate` 拆结构、UNNEST `ReadOnlySpan` 填充、`PgCopyRowSink` 泛型化）探针测得 0.81% / 2.93% / 0.004%，低于 5% 行动线，已登记 `perf-ledger` 勿重开表。
- **命令观测与分类修正**：开关由叠加改为合并，同一命令只发一份样本。`CommandKind` 分类与操作名同步修正（`ExecuteDeleteAsync` 报 `Delete`、聚合报 `Aggregate`、原始 SQL 报 `raw`），provider 标签统一小写方言名。〔内部〕
- **52 条审查缺陷处置闭环**：2026-12-03 全量审查的 52 条全部落地（此前登记为「低优未修」或「契约裁决」的 8 条经用户裁决按最优方案修复，其中三条行为变更见上段），逐条证据见 `docs/全量代码审查报告-2026-12-03.md` 附录。〔内部〕
- **测试与地板**：两轮审计新增锁定测试（拦截器矩阵、契约对称、快照门禁、例外登记）；本次实测（Release，2026-12-06）Core 1004 / SourceGen 318 / Integration 761 全绿，全仓 `[Test]` 声明 1962，地板随发布同步。〔内部〕
- **命名收敛**：`DataSession.QueryMultipleAsync<T>(sql, readFromReplica, ct)`；`JoinRelated`/`ThenJoinRelated`/`SplitJoinQuery`/`BulkUpdateSetBasedAsync`/`ExecuteUpdateAsync`。
- **新增诊断**：PALORM059（链式返回值作为语句丢弃，Warning）、PALORM060（Select 预览语义，Info）；两条都限定 PalORM.Core 程序集，用户扩展方法豁免。
- **防误用**：44 个 `QueryBuilder<T>` 链式方法加 `[MustUseReturnValue]`（Core 内 internal polyfill，net11.0 BCL 无该类型），反射测试锁 44/44 覆盖。
- **治理**：`public-api-snapshot --split` 把 5 个程序集快照分为 surface/internal 两分片（`semver-bump-check` 只读 surface 判定 MINOR）；18 个内部契约类型补 `[EditorBrowsable(Never)]` 与统一 doc 标记；`doc-consistency-check` 新增 D18 文档控制字符检查（`docs/API参考.md` 的 NUL 已清除）。〔内部〕
- **命令拦截器**：`ICommandInterceptor`（`OnExecuting`/`OnExecuted`/`OnFailed`，`CommandContext`/`CommandResult`/`CommandKind`）+ `AuditCommandInterceptor`；注册面 `DbOptions.CommandInterceptors` / `DataSession.AddCommandInterceptor`；覆盖读、写、批量、存储过程、原始 SQL、聚合（Provider 内部 COPY 骨架与 GridReader 流式集除外，见 API 参考覆盖矩阵）。`DbOptions` 新增 `InterceptInternalCommands` / `EnableCommandTracing` / `EnableCommandMetrics`。`IQueryInterceptor` 定位改为查询语义钩子，行为不变。
- **命令级脱敏**：`CommandContext` 新增 `SensitiveParameterMasks`；`AuditCommandInterceptor(logParameters: true)` 命中 `[SensitiveData]` 掩码的参数以掩码输出（原会写明文）；builder 五条执行管线把构建期掩码带入内核。
- **门禁前移**：`public-api-snapshot --check` 进 pre-commit 第十二段（暂存含 `src/` 变更即比对 Debug 产物）；测试地板滞后改为提交时告警、CI 精确比对。〔内部〕
- **契约治理**：`RegistryFragment.ApiVersion` 与 `PalORM_Runtime.ContractApiVersion` 版本握手（混用版本抛可读异常）；`scripts/internal-contract-scan.cs` 校验生成器发射面 ⊆ 名单 ∪ 用户 API 白名单；`semver-bump-check` 读 internal 分片，删除/改形判 MAJOR；名单扩至 20 类型（`ParameterNameCache`/`EntityFeatures` 归位）。〔内部〕
- **批量更新行级诊断**：新增 `DiagnoseBulkUpdateConflictsAsync<T, TKey>`，冲突后返回 `Missing` / `VersionMismatch` 与库内版本；与更新同视角（软删 + 租户过滤）、只读、不改变 `BulkUpdateAsync` 的计数级契约，也不在更新热路径产生成本。
- **长期不变量成文**：新增 `docs/架构不变量.md`（I1-I8 与可执行载体索引、`As*`/`For*` 前缀语义表）。
- **审查遗留收口**：`SessionBatch` 释放标记改 `volatile`（跨线程可见性）；`EntityDataReader` 的 `IsClosed` 反映关闭态、`GetOrdinal` 精确命中后按忽略大小写回退（+2 锁定用例）；`BulkOperationFramework` 元数据与表名改单次注册表快照；`GridReader` 两处与 `StoredProcBuilder` 复用 `EntityInfoCache` 强类型行工厂槽；AutoTagging 关闭态的语法遍历登记为 Roslyn 增量管道下限（语义成本已归零）。〔内部〕
- **行为修正**：QueryBuilder 值语义定案为「明确可变」并写入文档与测试（不可变副本方案构建路径实测回退 22.5% 被否）；PALORM059 判据收窄为只拦临时接收者（变量/字段/this 上的单独调用实际生效，不再误报）。缓存租户键加入类型名（`int 1` 与 `string "1"` 不再共享命名空间）；`CompiledQuery` 与 `QueryPipeline.QueryStructs` 执行原始 SQL 前标脏连接态；`QueryPipeline` 启动失败不再消耗一次性语义。

## [7.1.0] - 2026-11-26

修复 MySQL 预编译与批处理的相互抵消，收紧物化容量启发，SQLite 自增主键去掉 `AUTOINCREMENT` 改为显式 opt-in。

### 💔 破坏性/行为变更

- **SQLite 主键默认不生成 `AUTOINCREMENT`**：默认 DDL 由 `INTEGER PRIMARY KEY AUTOINCREMENT` 改为 `INTEGER PRIMARY KEY`，顺序插入实测快 43%（20 万行 202.1 → 141.2 ms）。语义差异：不带该关键字时物理删除最大 ROWID 行后新行可能复用该值，且新 ROWID 不再严格升序。仅影响 SQLite、`[Key]` 自增主键、新建表（`MigrateAsync` 只建不改）。**升级动作**：只追加或只软删的表无需改动；会物理删最大行且对外暴露 ID 或按 `Id` 做 keyset 分页的表加 `[Key(PreventIdReuse = true)]`。该组合与 `AutoIncrement = false` 并存时由新增的 `PALORM055` 编译期报错。详见[升级指南](docs/升级指南.md)未发布段。

### 变更要点

- **MySQL 批命令文本适配**：热查询晋升服务端预编译后，含相同文本的 `DbBatch` 会被 MySqlConnector 从单包拼接降级为逐条 `COM_QUERY`，连接池让预编译状态跨请求存活，触发面覆盖查询管道、显式批与事务内批分页。修法为 MySQL 批命令文本追加一个尾随空格使预编译缓存文本失配，批保持单包；5 个写入点全接入并由静态扫描测试守住漏接。实测同场景 6.30 → 1.74 ms，管道由落后逐条 21% 变为领先 3.06 倍。PG 不加空格（Npgsql 自动预编译以 SQL 文本为缓存键），SQLite 不走 `DbBatch`。
- **物化容量提示自适应收缩**：此前按实体类型记忆「上次超过 16 行的结果行数」，小结果集沿用大值且只升不降，大查询后的单行查询分配从 1.2 KB 涨到 16.7 KB。改为超过当前值即上调、当前值超过本次规模 4 倍即下调到本次规模（下限 16）；阈值 4 让行数正常波动不触发反复改写。实测回到 1.2 KB，现有容量用例语义不变。
- **文档补充会话形态推荐**：配置参考 §2.1 明确服务端一请求一会话默认用 `DataSessionPool.RentAsync`，`CreateAsync` 留给脚本与一次性场景；池化单键读实测 8.16 µs / 754 B，对每操作新建会话 15.5 µs / 2.2 KB。
- **测试与地板**：新增测试使 CI 实测由 Core 818 / SourceGen 273 增至 Core 824 / SourceGen 278（分别净增 6 与 5 条，地板同步），Integration 727 不变；全仓 `[Test]` 声明 1718。

## [7.0.0] - 2026-11-24

主版本跃迁：修复批分页自愈与投影守卫缺口，收紧元数据缓存并发可见性与熔断冷却契约，三条调用方可观察的行为变更由 💔 段列明，另修四项边界缺陷。

### 💔 破坏性/行为变更

- **Select+ToPage 改为抛异常**：此前该组合在 PostgreSQL 默认批分页路径静默返回全列实体，与「Select 投影必抛 NotSupportedException」契约分叉；改用 `QueryAsync<T>` 投影类型。PALORM033 诊断同步覆盖 ToPageAsync 终端。
- **UPDATE 拒绝三类修饰符**：Select/WithCache/AsSplitQuery 此前在 UPDATE 构建路径静默丢弃，用户误以为生效；改为构建期抛 NotSupportedException，与 ExecuteDeleteAsync 同口径。移除相应修饰符即用。
- **批分页连接故障后自愈**：PostgreSQL 默认单往返批分页此前无判死置位，外部终止连接后该入口持续用坏连接；现在失败即标脏、下一次调用自动重连。调用方只需容忍一次失败。

### 变更要点

- **元数据缓存原子化**：MemberResolver 列映射与 ColumnOrderValidator 列序快照的「值+代际」合并为单个 volatile 不可变引用，与上一版 EntityInfoCache 同型，消除注册表代际切换时的撕裂读。
- **熔断写读序对齐**：CircuitBreaker.Open 的写序恢复为 RES-001 声明的「先 flag 后 generation」，与 Enter 读序配对，避免非探针成功记录抹掉开闸冷却期。
- **共享连接所有权**：连接判死重建时仅在本会话拥有物理连接的前提下释放旧连接，不再误释放外部传入的共享连接。
- **首行读同步分流**：GridReader.ReadFirstAsync 与 ReadAsync 同口径，按 Provider 能力走同步行读叶子。
- **存储过程同步叶子判死**：StoredProcBuilder 的同步 reader 分支补连接失败回调，与异步分支对称。
- **诊断版本对齐**：API参考版本头由 v6.8.0 更正为与真源一致的 v6.9.0（本版随升版至 7.0.0）。
- **测试与地板**：新增 11 条测试（含 CI 门禁修复的 4 条覆盖补强），全仓 `[Test]` 声明 1706；Core 818 / SourceGen 273 / Integration 727。性能 A/B 三 SQLite 轮次确认本版改动无可测性能影响（分配 1.0000×、端到端时延噪声内）。

## [6.9.0] - 2026-11-23

批量写入与时间类型默认行为向 PG 对齐，两处静默失败改调用期抛错；新增生命周期与存在性 API、迁移漂移检测与编译期诊断 PALORM054。

### 💔 破坏性/行为变更

- **MySQL 批插默认整段单批**：`BulkInsertAsync(entities)`（不带 `batchSize` 的重载）的默认批宽由 1000 行/批改为整段单批，与 PostgreSQL 一致，单次 LOAD DATA、一次列 schema 查询与一次隐式提交取代 N 次。需要限制单次 LOAD DATA 持锁行数时改用带 `batchSize` 的重载；`local_infile=OFF` 的多值回退路径仍按 1000 行/语句钳制。依据：同批基准实测 P/ADO 1.34→0.97（基准臂原本即整段配置，产品默认停在 1000 使报告数字不能由默认 API 复现）。
- **PG `DateTime` 列改 `timestamptz`**：列类型由无时区的 `timestamp` 改为 `timestamptz`，与参数侧 `DbType.DateTime` 的 Npgsql 映射对齐，统一后 `DateTime` 在 PG 上表示 UTC 时刻。已有库需手工 `ALTER TABLE ... ALTER COLUMN ... TYPE timestamptz`（`MigrateAsync` 只建不改），否则「读回再写回」会抛 `ArgumentException`。
- **`ToPageAsync` 遇 `Skip()` 抛异常**：builder 上已设的 `Skip()` 由静默忽略改为抛 `InvalidOperationException`。键集分页以 `lastValue` 锚点续页，OFFSET 语义不适用，静默丢弃用户显式设置的子句会让分页结果与预期不符。
- **SQLite 行锁 API 构建期抛异常**：`ForUpdate()` / `ForShare()` 由执行期数据库报 `near "UPDATE": syntax error` 提前到构建期抛 `NotSupportedException`。SQLite 没有行级锁，这两个 API 在该方言上从来不可用，本次把失败提前到调用点。

### 变更要点

- **新增诊断 PALORM054**：`SaveAsync<T>` 且 `T` 带 `[ConcurrencyCheck]` 时报错（UPSERT 无条件覆盖、无法遵守乐观锁，产品在所有方言上显式抛 `NotSupportedException`）。诊断总数 45 增至 46。
- **MySQL 超时按耗时判定**：该驱动对超时没有统一形态，标量路径中断查询后不抛异常、返回部分结果（实测 `SELECT SLEEP(5)` 在 1 秒后返回 1），列表路径抛 `MySqlException`（`ErrorCode=CommandTimeoutExpired`，内层 `QueryInterrupted` 1317）。因此 PalORM 在 MySQL 且设置了命令超时时，成功返回与抛出异常两条路都先看是否越过截止线，越过即抛 `TimeoutException`（无分配计时），覆盖 `ScalarAsync` / `GetAsync` / `GetAllAsync` 与查询管线（`ToListAsync` / `FirstOrDefaultAsync` / `ForEachAsync`）。
- **MySQL 超时归一补 50ms 容差**：驱动侧取消定时器比调用方观测的截止线早 7~12 ms 触发（实测 1 秒超时下 0.988~0.993 秒抛 1317，`Stopwatch` 与驱动定时器无共同起点），严格 `>=` 判定会把「驱动已中断」当成真实 SQL 错误原样上抛，超时契约在边界上不可靠（单跑 3/3 绿、全量 2/2 红）。容差 50 ms 远小于任何有意义的超时值（最小单位 1 秒），全量跑恢复稳定。〔内部〕
- **超时统一为 `TimeoutException`**：驱动把超时包在自身异常里（`NpgsqlException` 内层为超时异常），现在在三个位置解包：弹性执行器出口、三处直调分支的兜底 catch、`ScalarAsync` 公开入口（覆盖未配置弹性的直接分支）。熔断计数仍按原异常计算。
- **新增 `BulkInsertReturningAsync`**：PG 与 SQLite 走多行 `INSERT ... RETURNING` 并按行序回填自增主键；MySQL 因 `LAST_INSERT_ID` 只保证首值而明确抛 `NotSupportedException`。原 `BulkInsertAsync` 保持最快的写入形态（不回填），两者分工写进 API 参考。
- **新增迁移漂移检测（默认开启）**：`DbOptions.ValidateMigrationDrift` 默认 true，`MigrateWithResultAsync` 在 ANALYZE 之后比对实体声明列与库内实际列，检出项写入 `MigrationResult.SchemaDrift` 并记 Warning。动机是"只建不改"的迁移在实体加列后仍返回成功，错误推迟到首次写入。默认开启的成本被形态压到一次往返：PostgreSQL/MySQL 一次 `information_schema` 查询取回全部表列，SQLite 逐表 `PRAGMA table_xinfo`（本地无网络往返）；确认不需要的部署可显式关闭（ADR-W）。同批修复 SQLite 的 `ConfigureSchemaCommand`：`PRAGMA table_info` 改为 `table_xinfo`，前者不返回 `[Computed]` 生成的 STORED 列，导致 `ValidateSchemaAsync` 对计算列长期误报缺失。
- **PerfHub 新增五项生命周期与存在性对照**：`Any`（对照 `Count`）、`DeleteWhere`（对照 `Update`）、`SoftDelete` / `Restore` / `HardDelete`（软删三项互相对照），三方言三组各 15 项测量；新增 `perf_soft` 基准表（列名全小写，规避 PostgreSQL 标识符大小写敏感）。实测（PG/2000，子集批次）：`Any` 时延 0.86× `Count`；分配 0.94× 不构成收益，探针实测两者客户端路径结构等价（长会话下均为 400 B/op，差额 0 B），原判据 0.5× 不可达（Any 的目标值低于单次会话固定成本），收益只在时延。`HardDelete` 与 `Restore` 相对 `SoftDelete` 均为 1.00~1.01×；`DeleteWhere` 1.09× `Update`（条件列无索引走全表扫描，非 API 开销）。〔内部〕
- **PG DateTime 往返回归测试**：`PostgreSql_DateTimeRoundTrip_ReadThenWriteBackSucceeds` 锁定列型修复；方言对称性差异表登记 PG 侧 `TIMESTAMPTZ`。〔内部〕
- **新增四项生命周期与存在性 API**：`RestoreAsync`（软删行恢复，`WHERE deleted_at IS NOT NULL` 使重复恢复返回 0，与软删删除的幂等语义对称）、`HardDeleteAsync`（绕过软删改写的物理删除，与非软删实体的 `DeleteAsync` 走同一条路径）、`AnyAsync`（`SELECT 1 … LIMIT 1` 命中即短路，过滤与 `CountAsync` 同源，标量 null 视为无匹配行）、`ExecuteDeleteAsync`（条件删除：要求至少一个用户 `Where`，软删实体改写成 `UPDATE deleted_at` 以保持与 `DeleteAsync` 同语义，`Set`/`Take`/`Skip`/`Join`/`OrderBy`/`GroupBy`/`Having`/`Lock`/`Window`/CTE 构建期拒绝）。`ExecuteNonQueryAsync` 的语义收窄为 UPDATE 专用，与 DELETE 共用同一执行内核（复用槽、参数池、拦截器、观测性只实现一次）。
- **行锁子句形态断言移到 PG**：`PostgreSql_LockClause_AppearsAfterLimit`，SQLite 侧只断言构建期拒绝。〔内部〕
- **连接判死自愈完善**：判死标记覆盖写路径（Insert/Update/Delete）与批量/裸连接族（`QueryPipeline`/`SessionBatch`/`CompiledQuery`/`StoredProcBuilder`）——此前这些路径的异步异常不进任何 catch，标记从不置位，外部关连接后不会自愈。SQLite 判死消息按实测修正（原精确匹配 `"Connection is not open"` 是死代码，真实形态为 `…can only be called when the connection is open.`）。连接重建改为先清空复用命令再换连接（清空失败时 `_conn` 仍指向旧连接，无中间态），`created.Dispose` 与逐槽清空均包异常保护。同批补齐 LINQ 栈（`From<T>()` 管线）：该栈用裸连接建命令、不经会话的命令工厂，判死置位与重建此前两条路都断，且 builder 缓存的连接快照在重建后指向已释放连接；现经内部接口取会话现值连接（已判死则先重建），覆盖 `ToListAsync`/`FirstOrDefaultAsync`/`ForEachAsync`/`ToPageAsync`/`QueryMultipleAsync`/`ExecuteNonQueryAsync`/`ExecuteDeleteAsync`。行为变化：外部终止连接后，上述入口的下一次调用自动重连成功（此前需换会话）。
- **并发读租约双计修复**：`EnterReadOnly` 保留入参 owner，内层重入短路生效（原硬编码 null 致双计，并发上限实际为 4 而非契约的 8）。同批：注册表代际自增改 `Interlocked.Increment`（防并发 Register/RestoreState 丢失自增）。
- **批量参数工厂统一与 PG DateTime 类型显式化**（数据正确性）：`CreateBatch().Append(...)` 的实参原由驱动工厂创建后逐个写值，绕过 `IDbProvider.CreateParameter` 的方言归一，导致 PostgreSQL 上同一 `Kind=Local` 的 `DateTime` 在单条写入路径被归一到 UTC、在事务批内不归一并直接抛 `InvalidCastException`。现统一走 Provider 工厂（工厂内完成归一与建对象），并移除随之无用途的 scratch 命令（每条批量少一次命令分配）。同批把 PG 的 `DateTime` 参数类型由 `DbType.DateTime`（timestamp 无时区）改为显式 `NpgsqlDbType.TimestampTz`：本仓 PG 的 `DateTime` 列恒为 `timestamptz`，旧映射只能靠服务端隐式转换工作，而该转换按会话时区解释无偏移文本，非 UTC 时区的部署会静默偏移；`DbBatch` 下该转换不可用。行为变化：批内写 `Kind=Local` 的 `DateTime` 在 PG 上不再抛错，按 UTC 时刻入库；`UpsertBatch` 参数池改为同一 Provider 工厂。已知尚未覆盖：所有**批量池**（含单条 `UpdateAsync` 的池）在建池时值未知，创建期归一对它们不生效，`Kind=Local` 值仍会抛错，修法需生成物提供 DateTime 列槽位元数据后绑定归一。**已同批补齐**：写入执行叶子在命令执行前按方言归一已绑定参数（`IDbProvider.NormalizeCommandParameters`，PG 覆盖为 `DateTime` 与 `DateTime[]`，幂等；其他方言默认空实现、闭式泛型下不产生调用；新增公开接口成员带默认实现，对既有第三方 Provider 向后兼容，属 MINOR 级新增），覆盖「生成 binder 用驱动工厂建参」与「参数池先建后填」两类绕开通路。行为变化：`Kind=Local` 与 `Kind=Unspecified` 的 `DateTime` 在 PG 上对**所有**写入路径统一归一为 UTC 时刻（此前池路径或抛 `InvalidCastException`、或按墙钟静默写入）；类型保真矩阵的 PG 期望同步改为「接受并归一为同一时刻」。
- **列子集更新去文本反解 + 批量版本化内核合一**（内部重构，行为等价）：`UpdateColumnsAsync` 的 WHERE 子句改由注册表元数据（主键与并发令牌列）结构化构造，不再从生成的全列 UPDATE 文本里用 `LastIndexOf` 反解并正则重编号参数；复合主键与旧生成器程序集保留原反解路径。批量 UPDATE 的两组「版本化」内核（数组形态与 VALUES 形态）并入各自本体（可选版本槽），删除约 130 行逐字同构代码；顺带修掉版本化 VALUES 内核的漂移——它此前直接解引用 `BindUpdateValues`，旧生成器程序集的 probe 回退路径不可达。新增三条门禁/锁定：批宽算式只允许经 `BatchPlan`、反解点按棘轮常量计数（新增即失败）、版本化形态的参数槽位计数（PG 每列一个、MySQL 每行一个）。
- **构建期守卫补齐**：数组形态 `WhereIn` 补绑定参数上限守卫（与 `AddInClause` 同型）；`DELETE` 复用 `HasIgnoredExecutionModifiers`，拒绝 `Select`/`WithCache`/`AsSplitQuery`（原只查 Take/Skip，这三个会被静默丢弃并扩大影响面）。
- **超时归一异常打基础设施标记**：归一化的 `TimeoutException` 带 `PalORM.InfrastructureTimeout` 标记，调用方据此归入熔断；超时解包不再误伤 `OperationCanceledException`（取消异常保持原类型传播）。
- **`ExecuteDeleteAsync` 软删条件恒保留**：`IgnoreFilters` 下与 `DeleteAsync` 同语义（软删实体改写为 `UPDATE deleted_at`）。
- **依赖升级**：SDK 11.0.100 GA、Npgsql 11.0.0、MySqlConnector 3.0.0（MAJOR）、Microsoft.Data.Sqlite.Core 11.0.0 GA、SQLite3MC 2.7.1（引擎 3.54.0→3.54.1）、Roslyn 5.12.0、TUnit 1.87.12、SonarAnalyzer 10.37、SourceLink 11.0.100、Dapper 2.1.100。产品代码零改动——两个驱动 MAJOR 的破坏性变更经源码与官方 release notes 逐条核实对本仓不触及（MySqlConnector 3.0：BulkCopy 内部包装走 `GetValue` 拉行、事务为自管理 `DbTransaction` 且 `AutoEnlist=false` 无 XA 路径、`information_schema` 只读 string 列；Npgsql 11：不用 DataSourceBuilder/DI、未启用 multiplexing、无大对象 API）。唯一适配在测试层：Npgsql 11 把绑定期拒绝（非 UTC DateTime、非法 DateTimeOffset、编码失败）由裸 `ArgumentException`/`EncoderFallbackException` 改为包 `InvalidCastException` 抛出（内层异常保留），三处测试断言与类型保真矩阵的 marker 匹配随之穿透一层内层异常。〔内部〕

## [6.8.0] - 2026-10-26

### 💔 破坏性/行为变更

- SQLite 上 `batchSize` 不再决定语句形状（≤0 仍拒绝），批内重复主键改为后行覆盖前行。

### 变更要点

- 项目协议自本版起由 AGPL-3.0-only 改为 Apache-2.0（v6.7.0 及以前发布物仍为 AGPL-3.0-only）。
- SQLite `BulkInsertAsync`/`BulkMergeAsync` 改为行预编译形态，批插 3.5~3.9×、批 upsert 2.4~3.1×。
- SQLite `BulkDeleteAsync` 改为 json_each 单参数形态，比参数化 IN 快 15 倍以上；Guid、ulong 主键与旧引擎回退 IN。
- 批删混合类型键在 JSON 构建期抛 `FormatException`，事务提交前全有或全无。

## [6.7.0] - 2026-10-23

### 💔 破坏性/行为变更

- `[TenantAware]` 租户列不再进入更新 SET；查询缓存租户键加长度前缀，`IgnoreFilters` 走独立命名空间；超时与退避上限 49.7 天。

### 变更要点

- 新增请求级查询管道 `CreatePipeline()`，PG 走 `NpgsqlBatch` 单往返，本机 4 条单键查询 3.2~3.4×。
- 新增 `UpdateColumnsAsync` 列子集更新，以及 `[Projection] readonly struct` 与 `QueryStructsAsync` 结构体投影。
- MySQL 复用命令晋升时自动预编译，重复单键读约 −10~18%；BulkCopy 部分写入失败改为透传原异常。
- 修复 OR/AND 链式括号不配对生成的非法 SQL、MySQL 非默认键 UPSERT 回填陈旧 `LAST_INSERT_ID`、CTE 后列引用未重限定等缺陷。

## [6.6.0] - 2026-10-20

### 💔 破坏性/行为变更

- `BulkInsertAsync(entities)` 在 PG 上默认单次 COPY（原 1000 行/批），需要限制单次行数时改用带 `batchSize` 的重载。

### 变更要点

- 版本化实体（`[ConcurrencyCheck]`）的 `BulkUpdateAsync` 在 PG UNNEST 与 MySQL 8.0.19+ 自动走单语句，SQLite 与低版本 MySQL 回退逐条。
- PG 版本化批量更新 18.6ms → 7.2ms，MySQL 52.4ms → 20.9ms（1000 行）。
- 新增 `DataSessionFactory<TProvider>`，以及 MySQL 事务内 DbBatch 分页（COUNT 与页 SELECT 同批）。
- 热路径收敛（SQLite 2000 档）：GetByKey 分配 −15.2%、Count −21.1%。

## [6.5.0] - 2026-10-14

### 💔 破坏性/行为变更

- 修复 `Where(A).OrWhere(B).Where(C)` 的运算符优先级（现生成 `((A) OR (B)) AND (C)`，查询结果可能变化）；引号内花括号改为原样透传。

### 变更要点

- 新增会话池 `DataSessionPool<TProvider>`，归还时复位瞬态状态；GetByKey 每操作会话 45.5µs → 3.3µs（13.8×）。
- 修复 `BeginTransaction` 预热门槛旁路造成的 AsyncLocal 泄漏，TxSingleInsert 每事务泄漏量 96924 → 4157 B。
- 修复非 async 入口让 AsyncLocal 写逃逸，SQLite 并发饱和循环 20× 塌方，相关入口改回 async。
- PG UNNEST 批宽上限 5000 → 20000，BulkUpdate/20000 批内耗时 −58%。

## [6.4.1] - 2026-10-11

- GetByKey 复用槽不再持有探针命令，晋升后每次读省一次参数创建与两次集合操作。
- IN 形态 BulkDelete 的后续满批不再为每个键建参数（20K 键约省 1.9 万个）。
- local_infile 与 MySQL 版本探测缓存改为连接串键控，per-op 会话每会话约省 0.5~0.65ms。
- AutoTagging 的语义工作改为输出段门控，关闭态下 300 个同名调用编译从 11.5ms 降至 1.9ms。
- 依赖升级 TUnit 1.73.5 → 1.73.19。

## [6.4.0] - 2026-10-11

### 💔 破坏性/行为变更

- `DbOptions.Production` 预设的熔断作用域由 Session 改为 Process，短会话下熔断真正生效；租户隔离可用独立连接串或显式回退 Session。

### 变更要点

- 修复 GridReader 释放路径缺少 `ConfigureAwait(false)` 的同步上下文死锁风险。

## [6.3.1] - 2026-10-07

- 修复多值 INSERT 分多批时 stackalloc 缓冲跨 await，Release 下第二批起可能抛 `NullReferenceException`。
- IN 形态 BulkDelete 恢复满批池化，SQLite 20000 键 66.8ms → 38.6ms。
- 修复并行读作用域内 GetAllAsync、CountAsync、聚合、ScalarAsync 与原始 SQL 未走读路由导致的 already open DataReader。
- 修复 PG 并发 `MigrateAsync` 竞态，42P07 纳入幂等兜底。
- PALORM046/041 诊断携带声明位置，PALORM017 死规则删除（诊断总数 46→45）。

## [6.3.0] - 2026-10-06

### 💔 破坏性/行为变更

- PG 批量 UPDATE 与 UPSERT 单批上限降为 1000 行，BulkUpdate/PG/2000 约快 2.8×。

### 变更要点

- 修复 PG auto-prepare 与命令复用槽组合导致的静默错数（同会话第 4 次起变键 GetAsync 返回旧行），5.7.0~6.2.0 受影响，临时可用 `MaxAutoPrepare=0` 规避。
- PG `BulkDeleteAsync` 改 `pk = ANY(@ids)` 单参数数组形态，时延 −52%、客户端分配 −99%。
- PG `BulkUpdate`/`BulkMerge` 同步切 UNNEST 数组形态。
- SQLite 池化连接初始化改为每个物理句柄只完整执行一次，`CreateAsync+DisposeAsync` 9.19µs → 1.80µs。

## [6.2.0] - 2026-09-30

- 新增 `DataSession.EvictQueryCache()`，写后可显式失效本会话查询缓存。
- FK DDL 随 `CREATE TABLE` 内联，OnDelete 支持 NO ACTION、CASCADE、SET NULL、RESTRICT；建表按 FK 依赖拓扑排序。
- 直查族 7 个只读入口接入读租约，`ForParallelReads` 作用域内可并发只读；GetByKey 复用槽在作用域内禁用。
- 新增 `PalORM.PostgreSql.VectorText`（pgvector 文本字面量）与 pgvector 探针。
- 15 个 `.sh` 与 1 个 `.mjs` 脚本迁移为 C#，并加脚本语言白名单门禁。

## [6.1.0] - 2026-09-29

- 枚举属性开箱支持，`[Column(StoreAs)]` 提供成员名 TEXT、AsInt32、AsInt64 三形态，缺省与旧映射一致。
- 新增 PALORM053，诊断总数 45→46。
- 参数池 DbType 发射统一为可空列与 byte[] 列，修 DBNull 落 Unknown 的慢路径。
- 通知监听器把空闲期断线的 IOException 与 ObjectDisposedException 包为 transient，避免永久终止。

## [6.0.1] - 2026-09-28

- 修复并行读作用域连接池无锁访问，避免同一连接发给两个 reader；池集合操作全部持锁。
- 修复 ForEachAsync 不归还池连接、OpenAsync 失败泄漏句柄、作用域重复 Dispose 提前释放外层池。
- 修复 `WithTransaction`/`UseTransaction` 与在飞只读租约并存，击穿读写互斥。
- 修复 SQL 形状缓存跨实体串列、查询缓存计数漂移、租户缓存作用域交错、提交成功后回滚已提交事务。
- 新增 PALORM052（索引名超方言上限告警），诊断总数 44→45。

## [6.0.0] - 2026-09-28

### 💔 破坏性/行为变更

- 删除 `IRowFactory<T>`、`DiffAsync<T>`、`DbOptions.NamingConvention`、`DbOptions.PoolExplicitlyConfigured`；`ColumnAttribute` 的 Length/Precision/Scale 由 `int?` 改为 `int`。

### 变更要点

- 新增 `[Projection]` DTO 投影，QueryAsync、QueryFirstAsync、QuerySingleAsync、GridReader.Read 可直接映射非表类型。
- 新增 `[DefaultValue]` DDL 与 `[Column]` 的 Length/Precision/Scale/TypeName 类型细化。
- 新增 `UniqueConstraintViolationException` 统一包装插入撞唯一约束；`WithMetrics(name)` 的名称转为 tag `palorm.query.name`。
- 诊断总数 39→44，注解 22→23。

## [5.9.0] - 2026-09-27

- MySQL 批量 UPDATE 由 CASE WHEN 改为 UPDATE JOIN VALUES ROW（8.0.19+），20000 行 8.75×，低版本自动回退。
- MySQL 乐观锁逐条 UPDATE 改 DbBatch 打包（100 命令一次往返，3.55×）。
- PG 同机制平移，逐条 118.7ms → 15.1ms（7.85×）；SQLite 实测无收益不移植。
- `MigrateAsync` 收尾在 PG 执行 ANALYZE，与 SQLite 的 `PRAGMA optimize` 同构。

## [5.8.0] - 2026-09-27

- 修复 PG 可空列读慢路径：显式 DbType 避免每次读重新推断，null 列 261.5ms → 6.6ms。
- PG 20000 档批量分配 BulkInsert −38%、BulkDelete −34%，时延 BulkInsert −13.8%、BulkDelete −11.0%。
- 参数占位符改预建表取用、BulkDelete 参数按批转移复用，消除每键新字符串与参数对象。
- `CreateConnection` 改写结果缓存，12µs → 0.53µs；每操作 `CreateAsync` 25.1µs → 2.67µs。
- PerfHub 新增租户、OwnedJson、SessionBatch 夹具族。

## [5.7.0] - 2026-09-26

- SQLite 新增 busy_timeout=5000、journal_size_limit、analysis_limit 三项 PRAGMA；`MigrateAsync` 收尾执行 `PRAGMA optimize`。
- GetByKey 单行读接入命令复用（第 3 次起）。
- SessionBatch 的 SQLite 回退把全无参语句合并为单次多语句往返。
- OwnedJson 读路径回退 GetString，UTF-8 Span 解析在 MySqlConnector 的 TEXT 列抛 `InvalidCastException`。
- 实测证伪把 SQLite 参数上限提到 32766（批量劣化最高 15.8×），维持 999。

## [5.6.0] - 2026-09-25

### 💔 破坏性/行为变更

- 池空闲超时默认值 30 秒改为 0（不覆盖驱动默认），显式需要回收时用 `WithPool` 指定。

### 变更要点

- 单行插入在非自增主键且全列可插入时走纯 INSERT 不回读，单条写 5.79µs → 2.72µs，返回传入实体同一引用。
- BulkMerge 改参数池直写，分配 982 → 789 B/行；UpsertBatch 分配相对 ADO 由 +32%/+41% 转为 −4%/0%。
- 单行 CRUD 命令与参数跨调用复用（第 3 次起），逐条 UPDATE 参数池化 −41~62%。
- 新增 SessionBatch（事务内 N 语句一次往返，PG 3.4×）、`BulkMergeAsync` 集合化（远程 8~10×）、`BulkUpdateAsync` 自动路由批量。

## [5.5.1] - 2026-09-11

- 依赖升级：Roslyn 5.9.0、Microsoft.Data.Sqlite.Core 11.0.0-rc.1、SonarAnalyzer 10.34、TUnit 1.66.27、SourceLink 10.0.401、RepoDb 1.16.0。
- bench 的 SQLitePCLRaw 高危漏洞 GHSA-2m69-gcr7-jv3q 随升级消除。

## [5.5.0] - 2026-09-11

### 💔 破坏性/行为变更

- `[SensitiveData]` 脱敏改为运行时注册表传递掩码，端到端覆盖真实执行路径；空白 Mask 归一为默认掩码。
- 外部事务被外部释放后改为持续失败，不再静默自动提交。

### 变更要点

- 回退上一轮对 MySQL 1061 的过度修复，恢复正常二次迁移的警告并跳过。
- 修复只读 SQLite 连接设置 WAL 抛 Error 8、WhereJson 方言守卫、ConnectionTimeout 缺上限等。
- 括号平衡检查补齐 MySQL 反斜杠转义、方括号标识符、PG dollar-quoting 三类词法；PALORM031 降为 Warning，诊断总数 37→39。

## [5.4.0] - 2026-09-02

### 💔 破坏性/行为变更

- 弹性策略接入只读查询内置管线，默认配置下只读瞬时故障自动重试并计入熔断。
- 外部事务被外部释放后改为响亮失败，不再静默降级为自动提交；`QuerySingleAsync` 改为流式精确单行。
- 移除 legacy 无方言 CommandSqls 与 CreateTableSql 生成段，重编译模型程序集须同步升级 Core 与 Provider 包。

### 变更要点

- 新增 PALORM042-045 编译期诊断，生成器 transform 失败不再崩溃或静默跳过。
- `[SqlFile]` 的 `.sql` 内容进入增量缓存键，仅编辑 `.sql` 也触发重新生成。

## [5.3.0] - 2026-08-22

- `byte[]` 一维数组列原生支持，DDL 映射 PG BYTEA、SQLite BLOB、MySQL LONGBLOB，主键与索引列用 VARBINARY(255)。
- 绑定显式发射 `DbType.Binary`，等值过滤可参数化直通（含 0x00 字节）。
- Scaffold 反向工程支持 BLOB、bytea、varbinary，可空引用列补 `?` 与 IsDBNull 守卫。
- 64KB 二进制列基准：原生 BLOB 相比 Base64 TEXT 延迟 2.3 倍、分配 6.3 倍优势。

## [5.2.0] - 2026-08-17

### 💔 破坏性/行为变更

- `CrudColumns` 构造由 2 参改为 3 参（新增 update 列集）；`IDbProvider.BulkInsertAsync` 新增 `IsolationLevel` 参数。

### 变更要点

- `[Table]` 支持 record 类型，位置参数 record 与 init-only `[Key]` 给出定位诊断。
- 新增 `CrudColumns.Update` 列集，批量 UPDATE 直接消费编译期元数据；`WithIsolationLevel` 在 ToPageAsync 与全部批量、Seed 路径生效。
- SqlTemplate 生成物补 `global using System`，无 ImplicitUsings 的项目不再 CS0246。
- 修复 MySQL Upsert 自增主键不回填、Raw 分页 Total 虚高、PG `WhereJson<bool>` 恒空、审计关闭参数记录仍泄露 PII 等。

## [5.1.0] - 2026-07-30

- 新增 opt-in 的 Auto Tagging Interceptor，csproj 设 `PalORMAutoTagging` 为 true 后为 6 个查询终态调用自动注入源码位置注释。
- 路径归一为相对工作目录，Native AOT 下可用。

## [5.0.0] - 2026-07-27

- 依赖升级：Npgsql 10.0.3、MySqlConnector 2.6.1（含安全修复）、TUnit 1.61.15、BenchmarkDotNet 0.15.8，移除 Microsoft.NET.Test.Sdk。
- 连接串与 PRAGMA 默认调优：PG 开 MaxAutoPrepare=100、NoResetOnClose=true，SQLite 设 synchronous=NORMAL、cache_size 64MB、mmap_size 256MB（仅文件库）。
- MySQL BulkInsert 由行数阈值改为 local_infile 能力检测，ON 走 MySqlBulkCopy，OFF 走多值 INSERT。
- 新增 SessionSetupSql、AuditInterceptor、PG 事务级 advisory lock、`BulkUpdateBatchAsync` 单语句批量。
- 诊断补至 PALORM001-040，Scaffold 扩到 SQLite、PostgreSQL、MySQL 三 Provider。

## [4.6.0] - 2026-07-24

- 25 项以上分配优化，GetByKey 分配 −14%、Update −10%、BulkInsert 10K −53%。
- BulkInsert 10K 分配 4.97MB，优于 Dapper 62%。
- 参数名缓存、软删与租户片段缓存、CRUD SQL 预构建、BulkInsert 参数池跨批复用、HasClause 位掩码等。

## [4.0.0] - 2026-07-22

- CommandFactory 的 Converter 改为类级 static readonly 单例，与 RowFactory 对齐。
- CRUD 路径的三次 Volatile.Read 合并为单次 CurrentState 快照；结果 List 起步容量 16。
- `DiffAsync<T>` 标记 `[Obsolete]`。
- AOT 文档补充聚合与标量查询注意事项。

## [3.1.0] - 2026-07-21

- `IRowFactory<T>` 改为 `Func<DbDataReader,T>` 委托，接口保留兼容；QueryAll 10K 时延 −22%、GetByKey −60%。
- Converter 改为 static readonly 单例，消除每行每列一次 Gen0 分配。
- Runtime 状态读取合并为单次快照，Stopwatch 仅在开启 Tracing、Metrics、拦截器时创建，空拦截器列表跳过。

## [3.0.0] - 2026-07-21

### 💔 破坏性/行为变更

- 移除 `DataSession.ForRead()`/`ForWrite()`（改用 `From<T>()`）、`CrudMetadata` 旧 9 参构造、`QueryBuilder.ThenInclude` 单参重载。
- 删除 8 个 Obsolete 公共 API。

### 变更要点

- DataSession 拆为 Crud、Query、Transactions、Schema 四个 partial，熔断状态机独立，抽取 BulkOperationFramework。
- 集成 SonarAnalyzer.CSharp 10.29.0，P0 安全与 P1 设计规则为 error。

## [2.0.1] - 2026-07-15

- 初始发布：Core、SQLite/PostgreSQL/MySQL 三 Provider、SourceGen、Testing。
- 面向 Native AOT（IsAotCompatible + IsTrimmable），源生成器 6 条管线。
- 编译期诊断 PALORM001-040（33 条）、弹性执行器、批量操作、查询 DSL、软删与多租户与乐观锁、PG NOTIFY/LISTEN。
