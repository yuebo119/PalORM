# ADR-M：弃用清单与移除窗口

- 状态：**已执行**（2026-12-06 二次修订：v8 删除清单提前到 7.2.0 执行；前次 2026-12-06 第三轮长期稳定性审计扩容）
- 历史：已采纳（2026-09-20，独立审计 M2-6 裁决）；原文移除窗口写"3.0"系版本号笔误
  （裁决时项目已是 5.5.x，3.0 为已过去的历史版本），实际移除窗口即 **v6.0**。
- 关联：`docs/架构与API长期稳定性方案-2026-12-06.md` §5.4/§5.6 · `docs/架构不变量.md` I7/I8 ·
  `src/PalORM.Core/CompatibilitySuppressions.xml`（本版破坏的书面记录）·
  `bench/baselines/semver-exceptions.json`（版本号不升 MAJOR 的用户裁决留痕）

## 7.2.0 执行记录（2026-12-06，用户裁决）

原计划 v8 删除的九项清单**提前到 7.2.0 执行**，版本号经用户裁决保持 7.2.0（MINOR 声明，
承载 MAJOR 语义；规范例外登记在 `bench/baselines/semver-exceptions.json`，机制由
`scripts/semver-bump-check.cs --exception` 校验）。

| 成员 | 7.2.0 前状态 | 7.2.0 处置 | 替代 |
|------|-------------|-----------|------|
| `QueryBuilder<T>.Include<TChild>` | `[Obsolete]`（API-09） | **删除** | `JoinRelated<TChild>`（只生成 JOIN，不装配导航） |
| `QueryBuilder<T>.ThenInclude<TGrandChild,TParent>` | `[Obsolete]`（API-09） | **删除** | `ThenJoinRelated<TGrandChild,TParent>` |
| `QueryBuilder<T>.AsSplitQuery()` | `[Obsolete]`（API-09） | **删除** | `SplitJoinQuery()` |
| `DataSession<T>.BulkUpdateBatchAsync<T>` | `[Obsolete]`（API-11） | **删除** | `BulkUpdateSetBasedAsync<T>`（含 `batchSize` 参数） |
| builder `ExecuteNonQueryAsync<T>` | `[Obsolete]`（API-12） | **删除** | `ExecuteUpdateAsync<T>` |
| builder `QueryMultipleAsync<T>` | `[Obsolete]`（API-10） | **删除** | `DataSession<TProvider>.QueryMultipleAsync<T>(sql, readFromReplica, ct)` |
| `CacheStore`（静态类，`Set`/`TryGet`/`Clear`） | `[Obsolete]` | **删除** | 注入 `DbOptions.QueryCache`；默认实例为 internal `ScopedQueryCache.Default` |
| `DataSessionFactory<T>` | `[Obsolete]` | **删除** | `DataSessionPool<T>`（实现 `IDataSessionFactory<T>`） |
| `ScopedQueryCache`（public 形态） | `[Obsolete]` | **改 internal** | 默认实例由 `ScopedQueryCache.Default` 内部持有；外部注入 `DbOptions.QueryCache` |
| `[Schema]` / `[Database]` 特性与 `Table.Schema` / `Table.Database` | `Obsolete(error: true)`（API-04） | **删除**（含 PALORM011；诊断 51 = 48 + 3） | 无（限定名从未被支持）；写这些形态报 CS0117/CS0246 |
| `PalORM_Runtime.CommandSqls` / `CreateTableSql` | `[Obsolete]`（API-26） | **删除公共只读视图**（内部字段保留，旧生成物注册兼容） | `CommandSqlsByDialect` / `CreateTableSqlByDialect` |
| `CrudMetadata.Sqls` + legacy 6 参构造（内部契约） | 仅旧生成器兼容保留 | **删除**；`ContractApiVersion` 1→2 | 方言 SQL（`CommandSqlsByDialect`）；旧模型程序集混用由版本握手拦为可读异常 |

同版承载的签名变化（API-23 批宽参数与 F20 归一回调，均有意）：

| 成员 | 7.1.0 形态 | 7.2.0 形态 | 迁移动作 |
|------|-----------|-----------|---------|
| `BulkUpdateAsync` / `BulkMergeAsync` | `(entities, ct)` | `(entities, int batchSize = 0, ct)` | 位置调用 `(entities, ct)` 改为 `(entities, 0, ct)` 或命名实参 |
| `BulkContext` 构造 / `Deconstruct` | 6 参 | 7 参（新增 `NormalizeCommandParameters`） | 直接构造场景补 `null`；解构调用补末位变量 |

破坏清单与 Package Validation 抑制：`src/PalORM.Core/CompatibilitySuppressions.xml`（CP0001 ×4
类型删除 + CP0002 ×18 成员删除/签名变化，共 22 条）。**发版后删除该文件并把
`PackageValidationBaselineVersion` 推进到 7.2.0。**

**连带能力变化**：builder 旧宿主删除后，多结果集（GridReader）不再有 `WithMetrics`/`WithTracing`
入口——观测开关随 builders 版移除，命令拦截器按 ITM-548 也不覆盖流式集。需要多结果集观测的
调用方改在会话/连接外层埋点。该损失登记于 CHANGELOG 7.2.0 段。

## v9 窗口（未执行）

| 成员 | v7.2.0 处置 | v8 处置 | v9 处置 | 替代 |
|------|-------------|---------|---------|------|
| `IQueryInterceptor` + `AuditInterceptor` + `DbOptions.Interceptors` | **已标 `[Obsolete]`**（消息指向命令拦截器） | 保持标注 | 删除 | `ICommandInterceptor` + `AuditCommandInterceptor`（全路径，含敏感列掩码脱敏） |

窗口依据：替代接口 `ICommandInterceptor` 已在 7.2.0 引入并覆盖全部执行路径；`IQueryInterceptor`
在 v8 标 Obsolete 给用户一个 MINOR 周期迁移，v9 删除。`DeprecationContractTests` 锁定
「旧名已删除不回归」与「ADR-M 记录 7.2.0 执行 + v9 窗口」，`CommandInterceptorExceptionRegistryTests`
锁定 I2 的例外清单。

## 版本判定

- 7.2.0 的删除与签名变化属 **MAJOR 语义**；经用户裁决以 MINOR 号发布，例外登记见文首。
- v8 的 `IQueryInterceptor` 标注属 MINOR（行为不变）；v9 删除属 MAJOR。

## v6.0 处置定案（2026-09-28 用户逐项裁决）

| 成员 | 处置 | 依据（2026-09-28 复核证据） |
|------|------|------|
| `DbOptions.NamingConvention`（属性 + `ApplyNaming` + `ToSnakeCase` + 枚举） | **v6.0 直接删除** | 设置后静默无效：`ApplyNaming` 有完整实现但全仓零消费方（生成器编译期按注解映射，运行时选项从不参与）。未预警破坏（从未标 Obsolete）由 README 迁移指南补偿说明：删除该设置即可，行为从未生效过 |
| `DbOptions.PoolExplicitlyConfigured` | **v6.0 直接删除** | 零读方死字段：仅 `WithPool` 两处置位，无任何读取方（`SqliteProvider` 历史消费方"见标记即抛"已移除，仅存注释）。连带删除置位行与历史注释段 |
| `QueryBuilder.WithMetrics(string name)` 的 name 参数 | **转正不移除** | 原文"若补 label 支持则保留"条款命中：v6.0 将 name 透传为 metrics tag（`palorm.query.name`），参数从"校验后丢弃"变为消费；XML doc 载明低基数警示（name 应为静态业务名，禁止拼接动态值） |

## 保留（有 ADR 依据）

| 成员 | 依据 |
|------|------|
| `RegistryFragment.CommandSqls` / `CreateTableSql` | ADR-I / ADR-J（legacy 生成段已提前移除，属性放宽为可选的既成事实保留） |
| `IRowFactory<T>` | 按 ADR-H 在 v6.0 移除（PALORM900 预告已满一纪元），执行见 v6.0 任务 T5.1 |

## 与 CHANGELOG 的关系

v6.0 发布时本清单处置转入 CHANGELOG 的 breaking changes 段与 Features 段；
本文件与 `docs/v6.0-requirements.md` §R6 共同构成删除项真源。
