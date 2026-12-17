# ADR-AA：移除熔断与查询结果缓存

- 状态：**已采纳**（2026-12-17，按 `docs/PalORM优化方案-2026-12-16.md` §3 实施，7.8.0）
- 关联：`docs/PalORM优化方案-2026-12-16.md` §1、§2.2、§3 · `docs/发布规范.md` §1.4 ·
  `bench/baselines/semver-exceptions.json` · ADR-C（CacheStore 进程级静态缓存）·
  ADR-L（多租户缓存结构性隔离）· ADR-O（查询缓存写联动失效）
- 代码真源：`src/PalORM.Core/Resilience.cs`、`src/PalORM.Core/DbOptions.cs`、
  `src/PalORM.Core/DataSession.cs`、`src/PalORM.Core/QueryBuilder.cs`、`src/PalORM.Core/Exceptions.cs`

## 背景与理由

PalORM 内置的熔断与查询结果缓存属于基础设施能力，不属于微 ORM 的职责边界。

- **熔断**：服务可用性机制，与 SQL 无关。进程级共享状态按 (Provider, 连接串, 阈值, 冷却) 累计
  失败，一个业务面的故障会熔断同连接串的其他请求；与重试叠加会放大失败计数；默认开启
  （`CircuitBreakerThreshold = 5`，`Production()` 预设 10）。主流 ORM（EF Core、Dapper、SeaORM）
  均无内置熔断，EF Core 只提供连接弹性重试（execution strategy）。
- **查询结果缓存**：一致性责任错位。ORM 不知道一次写影响哪些 key，只能做 TTL 最终一致，
  写后需显式调用 `EvictQueryCache`，忘调即读旧数据；进程内缓存跨实例无法同步失效；同 key
  类型冲突、无 single-flight 穿透保护，且默认实例 `ScopedQueryCache.Default` 进程级存在。
  EF Core、Dapper、SeaORM 均无查询结果缓存。
- **默认值倒挂**：语义类能力（多租户、软删、乐观锁）注解 opt-in 默认关，基础设施类（熔断、
  结果缓存）却默认开启。移除后核心只剩 opt-in 的语义能力与显式调用的重试。

**保留项**：重试（`MaxRetries`、`RetryBackoff`、`OverallDeadline`、`CommandTimeout` 超时包装与
瞬时判定）保留，因其依赖方言瞬时错误码分类（PG 40001/40P01、MySQL 1213/1205、SQLite
BUSY/LOCKED），用户自建门槛高，属驱动语义层。`ResilienceExecutor` 保留但去掉熔断分支。
五个内部缓存（`SqlShapeCache`、`ParameterNameCache`、`CapabilityProbeCache`、`DataSessionCache`、
`EntityInfoCache`）是内部性能机制，不是用户功能，不随本次移除受影响。

## 决策

按 7.8.0 一次删干净，不做 `[Obsolete]` 过渡（与 7.2.0、7.7.0 先例一致）。

### 删除范围

| 类别 | 删除项 |
| --- | --- |
| 类型 | `CircuitBreaker`（internal）、`CircuitBreakerRegistry`（internal）、`CircuitBreakerScope`（public 枚举）、`CircuitBreakerOpenException`（public 类型）、`IQueryCache`（public 接口）、`BoundedQueryCache`（public 类型）、`ScopedQueryCache`（internal） |
| `DbOptions` | `CircuitBreakerThreshold`、`CircuitBreakerResetAfter`、`CircuitBreakerScope`、`QueryCache`；三个预设（`Development`/`Production`/`Testing`）里的熔断赋值与注释；`FromEnvironment` 的 `PALORM_CIRCUIT_BREAKER_THRESHOLD`；`Validate` 的熔断范围校验；copy constructor 与 `ToString()` 中的对应字段 |
| `DataSession` | `WithCircuitBreaker`、`EvictQueryCache`；`ResilienceConfigured` 的熔断项；`DirectFirstReadAllowed` 的熔断/进程级作用域判定 |
| `QueryBuilder` | `WithCache`；`_cacheKey`/`_cacheTtl`/`_cacheTenantScope`/`_queryCache`/`_cacheScopeKey` 及全部缓存键组装、读写、截断防护 |
| 弹性执行器 | `_circuitBreaker` 字段与 `Enter`/`RecordSuccess`/`ReleaseCancelledProbe`/`RecordFinalFailure`/`CountsTowardCircuit` 调用；`CircuitClosed`、`RecordDirectFailure`、构造参数的 `providerType`；保留重试、退避、超时、总预算、瞬时判定 |
| 指标 | `palorm.cache.requests`、`palorm.cache.evictions`、`palorm.cache.entries`、`palorm.cache.estimated_size` 与静态实例弱引用台账（`BoundedQueryCache` 内） |
| 源文件 | `src/PalORM.Core/CircuitBreaker.cs`、`CircuitBreakerRegistry.cs`、`CacheStore.cs` |

### 行为变化

- 不再有 `CircuitBreakerOpenException`：瞬时故障按 `MaxRetries + 1` 次执行（默认 4 次）后
  抛出最终异常，不再快速失败。
- 不再有查询结果缓存：`WithCache` 调用移除后每次查询按正常路径执行。
- `Production()` 预设的熔断赋值删除，`MaxRetries = 5` 与其他超时设置不变；
  `Development()` / `Testing()` 的 `MaxRetries` 与其他设置不变。

## 影响面

- 公共 API：删除 3 个类型（`CircuitBreakerScope`、`CircuitBreakerOpenException`、`IQueryCache`、
  `BoundedQueryCache`，其中 `IQueryCache`/`BoundedQueryCache` 为接口与实现）与
  `DbOptions` 4 个属性、`DataSession.WithCircuitBreaker`、`DataSession.EvictQueryCache`、
  `QueryBuilder.WithCache` 等成员。`PalORM.Core` 的 public surface 分片与
  `internal-contract-types.txt` 同步更新。
- Package Validation：成员删除触发 `CP0001`/`CP0002`，按 `docs/发布规范.md` §1.4 生成并提交
  `src/PalORM.Core/CompatibilitySuppressions.xml`；发版后删除该文件并推进
  `PackageValidationBaselineVersion`。
- 测试：熔断引用 38 个文件、缓存引用 23 个文件（大部分是夹具设 `CircuitBreakerThreshold = 0`
  或 `WithCache` 专用测试），随源码删除同步清理。
- 文档：README、`docs/功能特性.md` §10 与 §12、`docs/API参考.md`、`docs/升级指南.md`、
  `CHANGELOG.md` 破坏性段同步。

## 替代方案与迁移指引

不新建替代包，能力放回应用层：

- **熔断**：在应用层使用 Polly（或等价库）配置熔断策略与作用域，包在 PalORM 会话调用外侧。
  PalORM 的重试仍负责瞬时错误判定与退避。
- **查询结果缓存**：放应用层用 `IMemoryCache` 或 Redis，由业务在写入点掌握失效时机；
  需要跨实例一致性时使用集中式缓存并在写路径主动失效。

**迁移步骤**：

1. 删除 `CircuitBreakerThreshold` / `CircuitBreakerResetAfter` / `CircuitBreakerScope` 赋值；
   若代码以 `MaxRetries = 0, CircuitBreakerThreshold = 0` 表达 SQLite 直通，改为仅 `MaxRetries = 0`。
2. 删除 `WithCircuitBreaker(...)` 调用；`ExecuteWithResilience` 保留重试与超时语义。
3. 删除 `WithCache(key, ttl)` 调用与 `EvictQueryCache()` 调用；改由应用层缓存包装查询。
4. 捕获 `CircuitBreakerOpenException` 的 catch 分支删除。
5. 删除 `DbOptions.QueryCache` 注入与 `IQueryCache` / `BoundedQueryCache` 实现引用。
6. 环境变量 `PALORM_CIRCUIT_BREAKER_THRESHOLD` 不再读取，移除部署配置。
7. 依赖 `palorm.cache.*` 指标（requests/evictions/entries/estimated_size）的看板与告警删除。

## SemVer 例外说明

破坏性 API 移除按 `docs/发布规范.md` §1.2 与 §1.4 属 MAJOR；7.8.0 按 MINOR 发布，在
`bench/baselines/semver-exceptions.json` 登记 MINOR→MAJOR 例外（`declared: MINOR`、
`required: MAJOR`、`approvedBy: 用户（项目所有者）`、`approvedAt: 2026-12-17`、`reason` 写明
移除范围：熔断与查询结果缓存），由 `scripts/semver-bump-check.cs` 校验。先例：7.2.0 的
"删除清单提前到 7.2.0"与 7.7.0 的生成器契约重构。回退口径（仅当发布评审否决 7.8 带破坏性
删除时启用）：7.8 只把 `CircuitBreakerThreshold` 默认值改为 0，`WithCache` /
`EvictQueryCache` / `DbOptions.QueryCache` 标 `[Obsolete]`，删除移到下一 MAJOR。

## 验证

- 全仓 0 警告 0 错误；测试引用清零（`CircuitBreakerOpenException` 期望清零）。
- `grep -r CircuitBreaker src/` 与 `grep -r ScopedQueryCache src/` 为 0；
  `grep -r "palorm.cache.requests\|palorm.cache.evictions\|palorm.cache.entries\|palorm.cache.estimated_size" src/` 为 0。
- 行为回归：瞬时错误按 `MaxRetries + 1` 次执行，非瞬时错误 1 次直接抛出；
  `Production()` 预设不再含熔断字段。
- 公共 API 基线、`PublicApiConventionTests`、`internal-contract-types.txt`、`doc-consistency-check`
  全绿；`dotnet pack` 产出抑制条目并通过 Package Validation。
- 三方言 AOT 发布通过。
