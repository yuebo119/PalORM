# PalORM API 设计规范

> 版本：v1.0（2026-12-05，API 设计审计落地的准入标准）。
> 适用范围：`src/` 下全部公开类型与成员（含 Provider 程序集与 SourceGen 诊断描述符）。
> 与 `docs/编码规范.md` 的分工：编码规范管实现形态（命名大小写/异步纪律/性能），本文件管**API 表面**（该不该暴露、怎么暴露、暴露后承担什么契约）。

---

## 1. 分层

公开成员分四层，新增 public 成员必须声明所属层（PR 模板 checklist 强制）。

| 层 | 判据 | 例子 | 兼容义务 |
|---|---|---|---|
| **用户 API** | 调用方可直接完成业务操作 | `DataSession<T>`、`QueryBuilder<T>`、`DbOptions`、注解 | SemVer 全量约束；XML doc 必须完整（首行说明能力边界） |
| **Provider 扩展点** | 第三方 Provider 实现方言时需要覆写 | `IDbProvider` 及其 `static virtual` 默认 | 只增不改；默认实现必须可用（漏覆写不等于编译错） |
| **内部契约** | 生成代码与运行时共享，用户不应调用 | `CrudMetadata`、`RegistryFragment`、`CommandSqlSet`、`MigrationRegistry` 等 24 类型（名单 `bench/baselines/public-api/internal-contract-types.txt`） | `[EditorBrowsable(Never)]` + doc 首行 `Internal contract: ...`；**加法**（新增可选成员）进 internal 分片、不触发 MINOR；**减法/改形**（删除/改名/改类型/改构造签名/新增 `required`）按 MAJOR 判定，且必须递增 `PalORM_Runtime.ContractApiVersion`（ADR-Y / 不变量 I8） |
| **非发布 API** | 不随包发布 | `PalORM.Testing`（`IsPackable=false`） | 不纳入快照与 SemVer；变更不通知 |

为什么内部契约不迁 `internal`：SourceGen 生成的注册代码在**用户程序集**编译，必须引用这些类型；`InternalsVisibleTo` 无法对"所有用户程序集"开口子。分层靠标注与快照分片，不靠可见性。

内部契约的三种审查面（缺一即漏判）：

1. **快照分片**：`public-api-snapshot --split` 按名单分流；`semver-bump-check` 读 internal 分片，删除/改形判 MAJOR。
2. **发射面扫描**：`scripts/internal-contract-scan.cs` 校验生成器发射的类型 ⊆ 名单 ∪ 用户 API 白名单（pre-commit 契约段）。
3. **版本握手**：`RegistryFragment.ApiVersion` 由生成器写入、`Register` 校验，`ContractApiVersionTests` 锁定两处常量一致。

## 2. 命名

三条规则，按优先级：

1. **能力动词 + 风险语义**：方法名必须让用户能判断"会不会过滤/会不会抛"。读入口区分 `Get*`（按主键/实体）与 `Query*`（原始 SQL）；更新终结符 `ExecuteUpdateAsync`/`ExecuteDeleteAsync` 对称；`Set` 只用于 UPDATE 赋值。
2. **方言能力写进名字或文档**：全方言都支持的不标注；单方言独有的（`BulkInsertReturningAsync` 的 MySQL 拒绝、`StoredProc` 的 SQLite 拒绝）必须在 XML doc 首行声明，且在不支持方言的**入口**抛 `NotSupportedException`（不是等驱动报底层错）。
3. **禁用借用他库语义的名字**：`Include`/`ThenInclude`/`AsSplitQuery` 因 EF Core 语义借用已改名（`JoinRelated`/`ThenJoinRelated`/`SplitJoinQuery`）；新增命名不得假设调用方读过 EF 文档。

反例（历史）：`BulkUpdateBatchAsync` 的 Batch 指 SQL 形态而非批宽，用户按名字选错入口——已改名 `BulkUpdateSetBasedAsync`。判定规则：**只有"用户按名字会选错调用"的命名才值得改**，纯优雅性不改。

## 3. 返回形态

| 场景 | 形态 | 理由 |
|---|---|---|
| 一切可等待操作 | `ValueTask<T>` / `ValueTask` | 热路径绝大多数同步完成；`Task` 会多一次分配 |
| 列表查询 | `ValueTask<List<T>>`（不返回 `IReadOnlyList`） | 调用方通常需要索引与计数；接口返回值阻止调用方拿具体类型做零分配优化 |
| 标量聚合 | 直接 `long`/`decimal`/`double`/`TValue?` | `SumAsync` 空集返回 0、`Max/Min` 返回 null——与 SQL 语义对齐并在文档声明 |
| 受影响行数 | `ValueTask<int>` / `ValueTask<long>` | 批量族用 long（行数可能超 int） |
| builder 链式方法 | 返回 `QueryBuilder<T>`（`this`）+ `[MustUseReturnValue]` | 可变 struct：方法修改接收者并返回 this；单独成句在变量接收者上实际生效，在临时接收者（`From<T>()`/new/条件/属性）上无效——PALORM059 只拦后者 |

约束：

- builder 值语义按「明确可变」定案（2026-12-05 P1-4 A/B 实测）：不可变副本方案构建路径回退 22.5%（门槛 10%），端到端无可测差异、分配持平，故被否。可变语义的三条后果由 `QueryBuilderMutableSemanticsTests` 锁定并在 `QueryBuilder<T>` 类文档声明：单独成句在变量接收者上生效；显式复制（`var fork = root`）后各自调用互不污染；`var fork = root.Where(x)` 同时修改 `root`。需要独立分支时从源头重建。
- 公开 async 方法名以 `Async` 结尾（`IDbProvider` 的源码生成器约定方法除外）。既有例外：
  `WithTransaction` / `WithTransactionRetry` 是事务作用域 API（语义是"在事务内执行委托"），
  `ExecuteWithResilience` 是弹性执行器入口；三者改名属 MAJOR，新 API 不得效仿。
- 不为"好看"把标量包进 `record`；需要多值返回时用元组（`(List<T> Rows, long Total)`）。
- `ValueTask` 只能消费一次——文档对可重复等待的场景显式说明 `AsTask()`。

## 4. 异常契约

| 异常 | 使用场景 | 例子 |
|---|---|---|
| `ArgumentNullException` / `ArgumentException` / `ArgumentOutOfRangeException` | 调用方输入非法，**入口即抛**（构建期，不发 SQL） | `Where(null)`、`Take(0)`、`bulkDelete` 空键 |
| `InvalidOperationException` | 对象状态不允许该操作 | 未初始化 builder（`default(QueryBuilder<T>)`）、缺 `Set` 的 UPDATE、已释放的 GridReader、缺方言注册 |
| `NotSupportedException` | 当前方言/实体形态不支持，且不可能静默降级 | SQLite 的 `ForUpdate`/`StoredProc`、并发令牌实体的 set-based 批量更新、builder 聚合带 GroupBy |
| `TimeoutException` / 驱动异常 | 数据库执行层 | 不包装、不转译（保留驱动原名与 SQLState） |

非协商项：

- 每个"不支持"组合必须在**入口**失败，且消息包含方言名与替代入口（错误定位在调用点）。
- 禁止用异常做正常流程（`TryGet` 形态优先）；重抛用 `throw;`。
- 内部契约类型抛出的异常属于实现细节，不得进公共文档的异常表。

## 5. 准入流程

新增 public 成员前依次过五问：

1. **分层**：属于哪一层？内部契约必须标注 `[EditorBrowsable(Never)]` 且 doc 首行写 `Internal contract: not a public API.`；同时把类型加入 `internal-contract-types.txt` 并重录分片（`--split`）。
2. **已有入口**：能否用既有 API 组合完成？同一语义的入口数超过 3 个时，新入口必须给出"为什么既有入口不可替代"。收敛原则：同一能力的有效入口不超过 2（全局默认 + 单次覆盖），超过的并入或进 ADR-M 删除清单。
3. **方言能力**：全方言支持 / 部分支持（列出拒绝方言与入口守卫）/ 单方言独有（名字或 doc 必须体现）。
4. **文档三件**：XML doc 首行声明能力与过滤语义；`docs/API参考.md` 对应表格条目；`CHANGELOG.md` 变更要点（新增 API 一行）。三方不一致由 `doc-consistency-check`（D12）与快照门禁拦截。
5. **快照重录**：新增或修改任何 public 成员，**同提交**运行 `public-api-snapshot -- --update --split` 并提交基线变更。pre-commit 第十二段在暂存含 `src/` 变更时自动跑 `--check`（本地不重录即被拦），解决"推送才红"的滞后（不变量 I7）。

### XML doc 三种标准模板

**原始 SQL 入口（过滤语义在第一句）**：

```csharp
/// <summary>原始 SQL 入口，<b>不应用默认过滤</b>（[SoftDelete]/[TenantAware] 不适用）：
/// 租户会话可读到全部租户与已软删数据。
```

**内部契约类型（类型 doc 第一行）**：

```csharp
/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
```

**能力受限入口（能力边界在第一句）**：

```csharp
/// <summary>仅用于 ToSql/AsDryRun 预览；实体执行入口会抛 NotSupportedException。
```

### 门禁对照

| 门禁 | 覆盖的规范条款 |
|---|---|
| `public-api-snapshot --check` | 分层：全量签名变化报红（含内部契约，强制变更走显式审查） |
| `public-api-snapshot --split` + `semver-bump-check` | 分层：surface 分片判定 MINOR，内部契约变更不触发段位 |
| PALORM059/060 | 命名与返回形态：链式返回值丢弃、Select 预览语义 |
| `PublicApiConventionTests` | 返回形态（44+ 链式方法 100% `[MustUseReturnValue]`）与 18 内部契约类型 EditorBrowsable |
| `doc-consistency-check` D12/D18 | 文档三件与控制字符 |
| `agents-md-reality-check` T13 | 月度报表：成员数、分层占比、覆盖率、Obsolete 到期提醒 |

季度审计入口：复跑 `docs/API设计审计与优化方案-2026-12-05.md` §3 的问题清单，新问题按本规范第 5 节四问判定。
