# ADR-M：弃用清单与移除窗口

- 状态：**已修订**（2026-12-06，第三轮长期稳定性审计扩容；前次 2026-09-28）
- 历史：已采纳（2026-09-20，独立审计 M2-6 裁决）；原文移除窗口写"3.0"系版本号笔误
  （裁决时项目已是 5.5.x，3.0 为已过去的历史版本），实际移除窗口即 **v6.0**。
- 关联：`docs/v6.0-requirements.md`（R5/R6）· `docs/v6.0-tasks.md`（Phase 3/5）·
  `docs/架构与API长期稳定性方案-2026-12-06.md` §5.4/§5.6 · `docs/架构不变量.md` I7/I8

## v7.x → v8 → v9 扩容（2026-12-06）

| 成员 | v7.x 处置 | v8 处置 | v9 处置 | 替代 |
|------|-----------|---------|---------|------|
| `CacheStore`（静态类，`Set`/`TryGet`/`Clear`） | `[Obsolete]` | 删除 | — | 注入 `DbOptions.QueryCache`。消息注明与默认缓存**不共享存储**（静态入口读共享单桶，builder 走连接分桶） |
| `DataSessionFactory<T>` | `[Obsolete]` | 删除 | — | `DataSessionPool<T>`（v7.3 起实现 `IDataSessionFactory<T>`） |
| `ScopedQueryCache`（public 形态） | `[Obsolete]` | 改 internal | — | 默认实例由 `CacheStore.Default` 内部持有；外部注入请用 `DbOptions.QueryCache` |
| `IQueryInterceptor` + `AuditInterceptor` | 不标（v8 才标） | `[Obsolete]` | 删除 | `ICommandInterceptor` + `AuditCommandInterceptor`（覆盖全部执行路径） |
| `ParameterNameCache` / `EntityFeatures` | 列入内部契约名单 + `[EditorBrowsable(Never)]` + doc 首行 | 保持 public | 保持 public | 无（生成代码的二进制依赖，改 internal 会破坏旧生成物） |
| 既有六项（`ExecuteNonQueryAsync`、旧 Upsert 族等） | 已 `[Obsolete]` | 删除 | — | 已文档化（见各成员 XML doc） |

窗口依据（`IQueryInterceptor` 选 v8 标 v9 删）：替代接口 `ICommandInterceptor` 在 7.3 才引入，
用户必须先升级才能迁移；v8 已承载六项删除与两个兼容壳，同一 MAJOR 再删接口会把升级变成一次性
大迁移。该裁决的完整论证见方案 §5.6。

版本判定：v7.x 的 `[Obsolete]` 标注属 MINOR（行为不变）；v8 的删除与 `ScopedQueryCache` 改
internal 属 MAJOR；v9 删除 `IQueryInterceptor`/`AuditInterceptor` 属 MAJOR。

**v8 执行预演（2026-12-06 实测）**：把 `ScopedQueryCache` 临时改为 `internal` 后
`PalORM.ci.slnf` 全量 Debug 构建零错误——改可见性没有代码阻塞（唯一内部使用点是
`CacheStore.Default` 与 `QueryBuilder` 经 `IQueryCache` 接口的消费）。v8 执行时只需要：
改可见性 → 删 `PalORM.Core.surface.txt` 的 6 行（`T:` / `I:` / `.ctor()` / `TryGet` / `Set` / `Clear`）
→ 重录全量与分片 → `semver-bump-check` 自然判 MAJOR。`DeprecationContractTests` 锁定三项
v7.x 标注与消息中的替代入口，`CommandInterceptorExceptionRegistryTests` 锁定 I2 的例外清单。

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
