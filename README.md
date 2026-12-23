<div align="center">

# PalORM

**面向 Native AOT 的 .NET 10 微 ORM：实体 CRUD 编译时生成，运行时零反射**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/PalORM.Core)](https://www.nuget.org/packages/PalORM.Core)
[![CI](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

[![Native AOT](https://img.shields.io/badge/Native_AOT-3_dialects_verified-512BD4)](docs/AOT部署指南.md)
[![Diagnostics](https://img.shields.io/badge/Compile--time_diagnostics-58_rules-512BD4)](docs/API参考.md)
[![Dialects](https://img.shields.io/badge/Dialects-PostgreSQL_·_MySQL_·_SQLite-512BD4)](#数据库兼容性)

简体中文 | [English](README.en.md)

*AOT 原生、编译期可验证、SQL 可控的微 ORM*

</div>

Roslyn 源生成器在编译期产出实体 CRUD 的 SQL、参数绑定、对象映射与迁移 DDL，运行时零反射、零 IL Emit；链式查询的 SQL 在运行期按形状构建（仍参数化，仍零反射）。支持 PostgreSQL / MySQL / SQLite 三方言，多租户、乐观锁、软删除、审计、咨询锁、版本化迁移工具链与事务结果分类等企业级特性开箱即用。

---

深度文档：[最佳实践](docs/最佳实践.md) · [功能特性](docs/功能特性.md) · [API 参考](docs/API参考.md) · [配置参考](docs/配置参考.md) · [AOT 部署指南](docs/AOT部署指南.md) · [架构设计](docs/架构设计.md) · [性能基准规范](docs/性能基准规范.md) · [编码规范](docs/编码规范.md) · [发布规范](docs/发布规范.md) · [升级指南](docs/升级指南.md) · [ADR](docs/adr/) · [贡献指南](CONTRIBUTING.md) · [变更日志](CHANGELOG.md)

---

## ✨ 特性

- **编译期生成**：Roslyn 源生成器为每个 `[Table]` 实体生成 RowFactory、CommandFactory 与三方言 Migration DDL，为 `[Projection]` DTO 生成物化委托（类投影无公有无参构造时按可匹配构造器物化），运行时零反射、零 IL Emit。
- **编译期安全网**：58 条 Roslyn 诊断覆盖缺主键、租户列可空绕过隔离、乐观锁基线为 0、循环内 N+1 等形态。缺主键与租户列两项为 Error 级默认阻断，N+1 与乐观锁基线为 Warning 级（本项目开启 `TreatWarningsAsErrors`，构建期同样拦截）；除生成器跳过实体（无位置）与大文件降级提示（只到文件级）2 条外均可定位到声明或 `.sql` 出错行列（PALORM061/062）。
- **全链路 Native AOT**：SQLite / PostgreSQL / MySQL 三方言 AOT 发布与原生运行全部通过，消费方不需要 TrimmerRootAssembly。
- **基准级性能**：单行 CRUD 与 ADO.NET 手写基准同量级，批量写按方言自动选择 PG Binary COPY、MySQL LOAD DATA、SQLite 行预编译与 json_each 批删，Web 一请求一会话形态内置会话池。
- **企业级横切**：多租户列隔离、乐观锁、软删除、审计拦截器、读写分离、咨询锁、弹性重试（重试/退避/超时/总预算）开箱即用。
- **SQL 资产编译期管理**：`[SqlFile]` 嵌入并校验 .sql，`[SqlTemplate]` 把插值 SQL 常量化，AutoTagging（`PalORMAutoTagging=true` opt-in）自动注入“文件:行号 成员”定位注释。
- **原生 SQL 增强**：`MapQueryColumnsByName` 按列名映射结果集（默认关闭）；`SqlIn.Values` / `SqlAny.Of` 展开 `IN` 列表与 PG 数组参数；`SqlParam.WithDbType` / `WithProviderType` 指定单参数类型提示；`StoredProcBuilder` 支持 InputOutput 参数与输出完成回调。
- **运维与可观测**：健康检查、跨方言统一异常族、OpenTelemetry tracing 与 metrics 内置。
- **方言专属能力**：PG 的 UNNEST、咨询锁、LISTEN/NOTIFY、pgvector 文本边界（`VectorText` + `::vector` cast）与 JSONB 路径查询，MySQL 的 local_infile 降级与 UPDATE JOIN，SQLite 的驱动层 AES-256 静态加密与 PRAGMA 自动调优。
- **Schema 与种子**：`MigrateAsync` 按外键拓扑序执行三方言幂等 DDL，DDL 与漂移检测期间默认持库级命名锁（PG advisory lock / MySQL `GET_LOCK`，SQLite 自动跳过；并发迁移串行化）；检测到 `__PalORM_Migrations` 版本表时拒绝执行（改用 `MigrationRunner`）；`SeedAsync` 事务内幂等种子，`ValidateSchemaAsync` 对照实体返回缺失列。
- **版本化迁移工具链**：`MigrationRunner<TProvider>` 读取 `[SqlFile("Migrations/…")]` 编译期嵌入脚本（版本名取文件名，down 脚本为 `{version}.down.sql`），维护 `__PalORM_Migrations` 版本表（version/name/checksum/applied_at）：up 按版本升序、down 按版本倒序，全程复用迁移锁；checksum 在 emit 阶段固化并在运行期比对，篡改或缺失 down 脚本即拒绝并报版本号；迁移声明缺失或无法解析在构建期报 `PALORM061` 且不发布残缺清单；`SchemaScriptGenerator<TProvider>` 对照实体与库内结构产出建表/加列/加索引/加唯一约束的三方言 DDL 文本（只产出不执行）；`MigrateAsync` 检测到版本表时与 `MigrationRunner` 互斥。
- **事务结果双分支**：`WithTransactionResult<T>` 返回 `TransactionResult<T>`（`Value`/`Outcome`/`Error`），`TransactionOutcome` 四态 `Committed` / `CallbackFailed` / `CommitFailed` / `RolledBack` 区分回调失败、提交失败与回滚失败（回调或提交失败后回滚也失败归 `RolledBack`，服务端状态未知）；既有 `WithTransaction` 行为不变。
- **零依赖核心**：PalORM.Core 无第三方运行时依赖，代码只用 BCL、ADO.NET 抽象与共享框架内的日志抽象；构建期仅 SonarAnalyzer（`PrivateAssets=all`，不进消费方依赖；SourceLink 由 .NET 10 SDK 内置，无显式包引用）。

## 🆚 与主流 ORM 对比

> 版本（2026-12-24 核对）：PalORM 7.9.0 · Dapper 2.1.100 + Dapper.AOT 1.1.0 · EF Core 10.0.15 · RepoDb 1.17.1。

| 特性                    | **PalORM**                                                      | Dapper                                                               | EF Core                                                         | RepoDb                                       |
| ----------------------- |:---------------------------------------------------------------:|:--------------------------------------------------------------------:|:---------------------------------------------------------------:|:--------------------------------------------:|
| **AOT 与生成时机**      | ✓ 实体 CRUD 的 SQL / 参数绑定 / 映射 / DDL 全部编译期生成；链式查询运行期构建 SQL，运行时零反射 | △ 手写 SQL；Dapper.AOT 可选（拦截器式源生成）                        | △ 运行时表达式树 + 模型构建；AOT 须 Compiled Model + 预编译查询 | △ 运行时反射 + 表达式编译，AOT 靠裁剪注解    |
| **编译时类型诊断**      | ✓ 58 条（53 分析器 + 5 生成器），可跳转声明或 .sql 行列        | ❌ 运行时失败                                                         | △ 迁移检查（设计时）                                            | ❌ 运行时失败                                 |
| **SQL 注入面**          | △ 主查询族统一 `FormattableString`；`Compile<T>(string sql)`、`Raw(string)`、`UnsafeWindowOver` 为显式裸串入口      | △ `string` + 匿名对象参数（反射绑定）                                | △ LINQ 参数化，`FromSqlRaw` 存裸串形态                          | △ 值进运行时表达式树                         |
| **查询书写范式**        | ✓ 链式构建器（SQL 显式可见）+ `FormattableString`               | △ 手写 SQL                                                           | ✓ LINQ 强类型翻译                                               | △ QueryBuilder                               |
| **三方言批量策略**      | ✓ COPY / BulkCopy / 行预编译 / `= ANY`；键集按方言参数上限分批（查询 `WhereIn` 超 500 值自动分段）  | ❌ 手写多值 SQL 与 IN 拼串                                            | △ 按 Provider 而异                                              | △ Bulk 扩展包覆盖 17 个 Provider，无自动分批 |
| **单语句多行 UPDATE**   | ✓ FROM VALUES / JOIN VALUES ROW / CASE WHEN                     | ❌                                                                    | ❌ `ExecuteUpdate` 仅按 WHERE 单值                               | ❌                                            |
| **批量 UPSERT**         | ✓ `BulkMergeAsync`（冲突更新限定本租户）                        | ❌ 手写                                                               | ❌ 需 raw SQL                                                    | △ `Merge` 在核心包                           |
| **乐观锁**              | ✓ `[ConcurrencyCheck]`；批量走版本化单语句                      | ❌ 手写                                                               | ✓ `RowVersion` 自动                                             | ❌ 手写                                       |
| **软删除**              | ✓ `[SoftDelete]` 自动过滤（批量删转 UPDATE）                    | ❌                                                                    | ✓ 全局过滤器                                                    | ❌                                            |
| **多租户隔离**          | ✓ `[TenantAware]` 编译期列隔离 + 跨租户写入护栏                 | ❌                                                                    | △ 需手动实现                                                    | ❌                                            |
| **Schema 迁移**         | ✓ `MigrateAsync`（外键拓扑序 + 迁移锁）+ `MigrationRunner`（版本化 up/down、checksum） | ❌ 无迁移系统                                                         | ✓ Migrations（最全）                                            | ❌                                            |
| **JSON 列**             | ✓ `[OwnedJson]` 源生成；PG `WhereJson` 路径查询                 | △ PropertyHandler（AOT 需 `JsonTypeInfo`）                           | ✓ EF7+ 映射 + 路径查询                                          | △ PropertyHandler，无路径查询                |
| **导航装配**            | △ `JoinRelated` 出 JOIN 不装配（按父分组自行配对）              | △ multi-mapping 手写                                                 | ✓ 完整装配 + 变更追踪                                           | ❌                                            |
| **变更追踪 / 工作单元** | ❌ 无状态设计（零追踪开销）                                      | ❌                                                                    | ✓ ChangeTracker                                                 | ❌                                            |
| **流式消费**            | ✓ `QueryAsyncEnumerable` / `ForEachAsync`（O(1) 内存）          | △ 手写 CommandBehavior                                               | ✓ `AsAsyncEnumerable`                                           | ❌                                            |
| **覆盖广度与依赖**      | 三方言深度调优；核心零第三方运行时依赖；`net10.0` 单目标；Apache-2.0  | 任意 ADO.NET；多目标（netstandard2.0 / net8.0 / net10.0 / net461）；Apache-2.0 | Provider 矩阵；多包依赖重；`net10.0`；MIT                       | 22 个 Provider 包；核心多目标；Apache-2.0    |

### 裸串入口与安全用法

三个入口接受调用方 SQL 文本（`Compile<T>(string sql)`、`Raw(string)`、`UnsafeWindowOver(string func, string over)`），
不转义、不参数化；`Raw` 与 `UnsafeWindowOver` 仅拒绝控制字符，引号与关键字平衡不在防线内。

| 场景 | 不安全写法 | 安全写法 |
|------|------------|----------|
| 排序列 | 拼接用户传入的字符串 | 枚举映射到固定列名 |
| 表名 | 拼接字符串 | 白名单字典校验 |
| 窗口函数 | 拼接 `func` 与 `over` | 只接受预定义常量 |
| 过滤值 | 拼进 SQL 文本 | 用 `@p0` 参数化（`Where` / `FormattableString`） |

`Compile<T>` 与 `[SqlFile]` 的结构性错误在构建期由 PALORM061/063 提示（未闭合引号、括号、占位符形态）；
消费项目可设 `PalORMSqlChecks=off` 关闭该检查。

### AOT 实现路线对比（PalORM / Dapper.AOT / RepoDb / EF Core / FreeSql）

AOT 选型的核心变量是各库对运行时反射的替代策略：**编译期源生成**（PalORM、Dapper.AOT）、**表达式解释 + 裁剪注解**（RepoDb）、**运行时构建 + 可选预生成**（EF Core）、**运行时反射无适配**（FreeSql）。

| 选型维度             | PalORM 7.9.0                                                                    | Dapper.AOT 1.1.0                                                                    | RepoDb 1.17.1                                              | EF Core 10.0.15                                      | FreeSql 3.5.312                                                                  |
| -------------------- | ------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------- | ---------------------------------------------------------- | --------------------------------------------------- | -------------------------------------------------------------------------------- |
| **实现路线**         | 实体 CRUD 编译期源生成，链式查询运行期构建；运行时零反射                          | 源生成 + 拦截器替换调用点                                                           | 运行时表达式树，AOT 下解释执行                             | 运行时表达式树编译 + 模型构建                       | 运行时反射，无 AOT 适配                                                          |
| **AOT 支持程度**     | ✅ **完全支持**：三方言发布通过，零 IL 告警，5 平台 CI 矩阵                        | 🟦 **高**：核心 API 生成实现，须显式启用                                             | 🟨 **中**：常规实体与 LINQ 可用                             | 🟧 **低**：Compiled Model + 预编译查询，实验性       | 🟥 **不支持**：零注解、无 AOT CI，默认发布 9 项中 7 项失败                        |
| **缺陷与失败模式**   | 多数不支持形态编译期诊断；`BulkUpdateSetBasedAsync`+`[ConcurrencyCheck]` 仅 Warning，`WhereJson` 非 PG 与 SQLite `ForUpdate/ForShare` 等在运行期抛 `NotSupportedException` | 未覆盖 API 回退反射（不安全）；Contrib 与非泛型 `typeof` 不支持；拦截器配错静默失效 | dynamic / Expando 标注不安全；仅 SQLite 冒烟；解释执行降速 | 预编译查询与模型须手写并随模型维护；能力为 JIT 子集 | 须 TrimmerRootAssembly 保根；开分析器 212 条 IL 警告；执行期崩溃（构造函数被裁） |
| **AOT 下性能**       | AOT 无分层编译与动态 PGO，稳态吞吐与 JIT 存在部署形态差异；跨形态只比同批同形态比值 | 绕开反射，官方定位 AOT 安全                                                         | 单查询高于 JIT                                             | 依赖预编译，无性能承诺                              | 解释降级 + 首次元数据构建成本                                                    |
| **集成约束**         | `[Table]` / `[Projection]` 注解 + 公共无参构造或可匹配构造器；生成器随包分发      | 存量调用零改写；显式 opt-in；TypeHandler 声明式注册                                 | 开箱即用；AOT 下规避动态 API                               | 须预编译查询 + Compiled Model                       | 须 TrimmerRootAssembly + 逐项原生冒烟                                            |
| **逃生舱与功能边界** | `FormattableString` / `[SqlFile]` 是 AOT 安全出口；无动态实体、无完整 LINQ 翻译 | 未覆盖调用只能改写形态；与主包允许细微行为差异                                      | 无安全出口；JIT 下 API 面宽，22 个 Provider                | 无逃生舱承诺；JIT 功能最全                          | 无逃生舱；功能面最广，AOT 责任在使用方                                           |

> 色标（AOT 下）：✅ 完全支持 · 🟦 高（有缺陷）· 🟨 中 · 🟧 低 · 🟥 不支持

## 📊 性能

> **测试环境**：AMD Ryzen 9 8945HX · Windows 10 22H2 · .NET 10.0.15（`net10.0` 单目标实测）· SQLite 临时文件库（WAL + 2 MB cache + mmap，7.2.0 起默认）· PostgreSQL 18.6 / MySQL 8.4.11 本机容器。
>
> **数据来源**：9 组同批同轮采集，2026-12-14，批次 `crossbench-20261214-144036.json`（1566 条测量，两遍反序）；PalORM 列代码基线 7.7.0-dev（横评仍未在 7.8.0 重跑）。7.8.0 代码自身回归的 PerfHub 最新完整批为 `history-20261217-184450.json`（2026-12-17，三方言 560 项，见「调用形态对照」与 `bench/perfhub/results/`）。9 组为 PalORM / Dapper / Dapper.AOT / linq2db / EF Core / SqlSugar / FreeSql / RepoDb 与 ADO.NET 手写 SQL（基准），各用生态惯用写法。历史完整报告见 [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md)，图表见 [横评图表-20261206.html](docs/perf/横评图表-20261206.html)（图示为 12-06 批，组间相对关系稳定）。

### 总览

9 组 × 三方言 × 两档（2000 / 20000）× 17 操作（事务仅最小档）= **87 格**，每操作两遍反序取平均；所有倍数以同批 ADO.NET 手写 SQL 为基准 1.00，小于 1 为更快。

| 组 | 胜场 /87 | 时延中位比 | 内存中位比 |
|---|---:|---:|---:|
| ADO | — | 1.00 | 1.00 |
| PalORM | 28 | 1.01 | 1.00 |
| Dapper.AOT | 6 | 1.05 | 1.17 |
| RepoDb | 1 | 1.15 | 1.47 |
| EF Core | 8 | 3.15 | 10.07 |
| Dapper | 2 | 1.12 | 1.67 |
| FreeSql | 0 | 1.47 | 2.08 |
| linq2db | 4 | 1.15 | 2.12 |
| SqlSugar | 1 | 1.50 | 3.46 |

- **PalORM**：胜场 28/87（32%），时延中位比 **1.01**，内存中位比 **1.00**；单行读写与批量写与 ADO 地板持平（批量删除 0.47 至 1.16 倍、内存 0.10 倍），最差格 SQLite/Count/2000 为 1.28 倍。
- **最大离群**：SqlSugar UpsertBatch（SQLite 124.8 倍、118.7 倍）、EF Core UpsertBatch（SQLite 59.4 倍，每操作 DbContext 形态）。

### 操作对照（时延 [倍数] 与内存 [相对基准]，颜色同百分比六档）

> 🏆 = 时延最快组 · 💾 = 内存最省组（均含 ADO 基准）

#### SQLite（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;7.5&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 🏆&nbsp;6.5&nbsp;µs<br>$\color{#65a30d}{0.88}$<br>2.4KB<br>$\color{#ea580c}{1.13}$ | 7.0&nbsp;µs<br>0.95<br>2.1KB<br>1.00 | 14.3&nbsp;µs<br>1.93<br>4.5KB<br>**2.14** | 166.9&nbsp;µs<br>**22.40**<br>53.0KB<br>**25.07** | 9.6&nbsp;µs<br>1.29<br>2.8KB<br>1.34 | 36.4&nbsp;µs<br>**4.88**<br>10.3KB<br>**4.84** | 18.4&nbsp;µs<br>**2.48**<br>6.6KB<br>**3.12** | 88.8&nbsp;µs<br>**11.93**<br>30.4KB<br>**14.38** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;6.6&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 6.8&nbsp;µs<br>$\color{#d97706}{1.04}$<br>2.4KB<br>$\color{#ea580c}{1.13}$ | 8.0&nbsp;µs<br>1.21<br>2.1KB<br>1.00 | 8.9&nbsp;µs<br>1.35<br>4.5KB<br>**2.10** | 103.8&nbsp;µs<br>**15.73**<br>52.7KB<br>**24.81** | 7.6&nbsp;µs<br>1.15<br>2.8KB<br>1.33 | 33.8&nbsp;µs<br>**5.12**<br>10.4KB<br>**4.91** | 16.9&nbsp;µs<br>**2.56**<br>6.6KB<br>**3.10** | 83.0&nbsp;µs<br>**12.57**<br>30.3KB<br>**14.23** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.05&nbsp;ms<br>1.00<br>309KB<br>1.00 | 🏆&nbsp;💾&nbsp;1.01&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.21&nbsp;ms<br>1.15<br>356KB<br>1.15 | 1.23&nbsp;ms<br>1.17<br>372KB<br>1.21 | 1.48&nbsp;ms<br>1.41<br>732KB<br>**2.37** | 1.46&nbsp;ms<br>1.39<br>513KB<br>1.66 | 1.48&nbsp;ms<br>1.41<br>314KB<br>1.02 | 1.46&nbsp;ms<br>1.39<br>311KB<br>1.01 | 3.23&nbsp;ms<br>**3.07**<br>580KB<br>1.88 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 10.27&nbsp;ms<br>1.00<br>3341KB<br>1.00 | 🏆&nbsp;💾&nbsp;10.03&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2984KB<br>$\color{#65a30d}{0.89}$ | 11.56&nbsp;ms<br>1.13<br>3814KB<br>1.14 | 11.86&nbsp;ms<br>1.15<br>3971KB<br>1.19 | 13.96&nbsp;ms<br>1.36<br>7149KB<br>**2.14** | 14.44&nbsp;ms<br>1.41<br>5385KB<br>1.61 | 13.98&nbsp;ms<br>1.36<br>3355KB<br>1.00 | 14.00&nbsp;ms<br>1.36<br>3353KB<br>1.00 | 31.28&nbsp;ms<br>**3.05**<br>5914KB<br>1.77 |
| QueryAll | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.04&nbsp;ms<br>1.00<br>308KB<br>1.00 | 🏆&nbsp;💾&nbsp;1.01&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.19&nbsp;ms<br>1.14<br>356KB<br>1.15 | 1.23&nbsp;ms<br>1.18<br>372KB<br>1.21 | 1.45&nbsp;ms<br>1.40<br>732KB<br>**2.37** | 1.45&nbsp;ms<br>1.39<br>513KB<br>1.66 | 1.47&nbsp;ms<br>1.41<br>314KB<br>1.02 | 1.45&nbsp;ms<br>1.39<br>311KB<br>1.01 | 3.26&nbsp;ms<br>**3.13**<br>580KB<br>1.88 |
| QueryAll | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 10.20&nbsp;ms<br>1.00<br>3341KB<br>1.00 | 🏆&nbsp;💾&nbsp;10.05&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2985KB<br>$\color{#65a30d}{0.89}$ | 11.80&nbsp;ms<br>1.16<br>3814KB<br>1.14 | 11.92&nbsp;ms<br>1.17<br>3972KB<br>1.19 | 13.87&nbsp;ms<br>1.36<br>7149KB<br>**2.14** | 14.68&nbsp;ms<br>1.44<br>5387KB<br>1.61 | 14.24&nbsp;ms<br>1.40<br>3357KB<br>1.00 | 14.25&nbsp;ms<br>1.40<br>3353KB<br>1.00 | 31.96&nbsp;ms<br>**3.14**<br>5915KB<br>1.77 |
| Insert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;18.1&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 18.5&nbsp;µs<br>$\color{#d97706}{1.02}$<br>2.9KB<br>$\color{#d97706}{1.03}$ | 💾&nbsp;19.1&nbsp;µs<br>1.05<br>2.8KB<br>1.00 | 21.3&nbsp;µs<br>1.17<br>3.1KB<br>1.07 | 159.1&nbsp;µs<br>**8.76**<br>56.2KB<br>**19.76** | 20.0&nbsp;µs<br>1.10<br>3.6KB<br>1.25 | 32.5&nbsp;µs<br>1.79<br>5.8KB<br>**2.03** | 25.2&nbsp;µs<br>1.39<br>13.8KB<br>**4.84** | 57.0&nbsp;µs<br>**3.14**<br>12.2KB<br>**4.29** |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;18.1&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 18.1&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.9KB<br>$\color{#d97706}{1.03}$ | 💾&nbsp;18.3&nbsp;µs<br>1.01<br>2.8KB<br>1.00 | 20.2&nbsp;µs<br>1.12<br>3.0KB<br>1.06 | 109.4&nbsp;µs<br>**6.06**<br>56.0KB<br>**19.70** | 19.1&nbsp;µs<br>1.06<br>3.6KB<br>1.28 | 31.8&nbsp;µs<br>1.76<br>5.8KB<br>**2.04** | 21.9&nbsp;µs<br>1.21<br>13.7KB<br>**4.82** | 61.2&nbsp;µs<br>**3.39**<br>12.2KB<br>**4.30** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;7.5&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 7.7&nbsp;µs<br>$\color{#d97706}{1.03}$<br>2.9KB<br>$\color{#ea580c}{1.15}$ | 8.1&nbsp;µs<br>1.09<br>2.8KB<br>1.11 | 10.7&nbsp;µs<br>1.43<br>4.1KB<br>1.63 | 106.8&nbsp;µs<br>**14.34**<br>56.3KB<br>**22.37** | 8.5&nbsp;µs<br>1.14<br>3.3KB<br>1.30 | 21.1&nbsp;µs<br>**2.83**<br>7.5KB<br>**2.97** | 11.5&nbsp;µs<br>1.54<br>13.2KB<br>**5.26** | 46.2&nbsp;µs<br>**6.20**<br>14.8KB<br>**5.90** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;8.5&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 🏆&nbsp;8.3&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>2.9KB<br>$\color{#ea580c}{1.15}$ | 8.8&nbsp;µs<br>1.04<br>2.8KB<br>1.11 | 9.6&nbsp;µs<br>1.12<br>4.0KB<br>1.61 | 108.8&nbsp;µs<br>**12.81**<br>56.3KB<br>**22.33** | 8.3&nbsp;µs<br>0.98<br>3.3KB<br>1.30 | 22.8&nbsp;µs<br>**2.68**<br>7.5KB<br>**2.98** | 12.9&nbsp;µs<br>1.52<br>13.2KB<br>**5.25** | 55.7&nbsp;µs<br>**6.55**<br>14.9KB<br>**5.90** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.74&nbsp;ms<br>1.00<br>1758KB<br>1.00 | 🏆&nbsp;2.73&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1759KB<br>$\color{#6b7280}{1.00}$ | 4.57&nbsp;ms<br>1.67<br>4353KB<br>**2.48** | 17.96&nbsp;ms<br>**6.55**<br>2709KB<br>1.54 | 21.92&nbsp;ms<br>**8.00**<br>17792KB<br>**10.12** | 4.61&nbsp;ms<br>1.68<br>4354KB<br>**2.48** | 10.94&nbsp;ms<br>**3.99**<br>6819KB<br>**3.88** | 💾&nbsp;3.02&nbsp;ms<br>1.10<br>1283KB<br>0.73 | 6.54&nbsp;ms<br>**2.39**<br>4508KB<br>**2.56** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;28.31&nbsp;ms<br>1.00<br>17565KB<br>1.00 | 29.07&nbsp;ms<br>$\color{#d97706}{1.03}$<br>17562KB<br>$\color{#6b7280}{1.00}$ | 47.33&nbsp;ms<br>1.67<br>43537KB<br>**2.48** | 166.71&nbsp;ms<br>**5.89**<br>26726KB<br>1.52 | 261.65&nbsp;ms<br>**9.24**<br>177010KB<br>**10.08** | 47.95&nbsp;ms<br>1.69<br>43534KB<br>**2.48** | 123.61&nbsp;ms<br>**4.37**<br>69399KB<br>**3.95** | 💾&nbsp;31.37&nbsp;ms<br>1.11<br>11156KB<br>0.64 | 83.83&nbsp;ms<br>**2.96**<br>45956KB<br>**2.62** |
| BulkUpdate | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.43&nbsp;ms<br>1.00<br>1735KB<br>1.00 | 2.62&nbsp;ms<br>$\color{#d97706}{1.08}$<br>1736KB<br>$\color{#6b7280}{1.00}$ | 9.30&nbsp;ms<br>**3.82**<br>5643KB<br>**3.25** | 7.54&nbsp;ms<br>**3.10**<br>5309KB<br>**3.06** | 27.56&nbsp;ms<br>**11.32**<br>18480KB<br>**10.65** | 9.38&nbsp;ms<br>**3.85**<br>6503KB<br>**3.75** | 14.50&nbsp;ms<br>**5.96**<br>7407KB<br>**4.27** | 16.23&nbsp;ms<br>**6.66**<br>26427KB<br>**15.23** | 5.97&nbsp;ms<br>**2.45**<br>4502KB<br>**2.59** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.58&nbsp;ms<br>1.00<br>17400KB<br>1.00 | 26.76&nbsp;ms<br>$\color{#d97706}{1.05}$<br>17404KB<br>$\color{#6b7280}{1.00}$ | 93.17&nbsp;ms<br>**3.64**<br>56482KB<br>**3.25** | 73.99&nbsp;ms<br>**2.89**<br>53101KB<br>**3.05** | 324.85&nbsp;ms<br>**12.70**<br>184043KB<br>**10.58** | 93.33&nbsp;ms<br>**3.65**<br>65076KB<br>**3.74** | 141.19&nbsp;ms<br>**5.52**<br>77171KB<br>**4.44** | 144.64&nbsp;ms<br>**5.66**<br>264280KB<br>**15.19** | 83.56&nbsp;ms<br>**3.27**<br>45859KB<br>**2.64** |
| BulkDelete | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;829.0&nbsp;µs<br>1.00<br>197KB<br>1.00 | 💾&nbsp;833.3&nbsp;µs<br>$\color{#d97706}{1.01}$<br>105KB<br>$\color{#16a34a}{0.53}$ | 23.77&nbsp;ms<br>**28.68**<br>1604KB<br>**8.13** | 21.25&nbsp;ms<br>**25.63**<br>3088KB<br>**15.65** | 9.88&nbsp;ms<br>**11.92**<br>2523KB<br>**12.79** | 24.02&nbsp;ms<br>**28.97**<br>1605KB<br>**8.14** | 1.67&nbsp;ms<br>**2.02**<br>569KB<br>**2.88** | 1.42&nbsp;ms<br>1.72<br>260KB<br>1.32 | 1.30&nbsp;ms<br>1.56<br>350KB<br>1.78 |
| BulkDelete | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;8.29&nbsp;ms<br>1.00<br>2074KB<br>1.00 | 💾&nbsp;8.35&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1096KB<br>$\color{#16a34a}{0.53}$ | 225.70&nbsp;ms<br>**27.24**<br>15989KB<br>**7.71** | 207.88&nbsp;ms<br>**25.09**<br>30458KB<br>**14.68** | 96.88&nbsp;ms<br>**11.69**<br>25202KB<br>**12.15** | 227.62&nbsp;ms<br>**27.47**<br>15998KB<br>**7.71** | 18.40&nbsp;ms<br>**2.22**<br>6096KB<br>**2.94** | 13.57&nbsp;ms<br>1.64<br>2707KB<br>1.30 | 13.89&nbsp;ms<br>1.68<br>4285KB<br>**2.07** |
| UpsertBatch | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.53&nbsp;ms<br>1.00<br>1736KB<br>1.00 | 2.67&nbsp;ms<br>$\color{#d97706}{1.06}$<br>1738KB<br>$\color{#6b7280}{1.00}$ | 114.01&nbsp;ms<br>**45.10**<br>8172KB<br>**4.71** | 19.55&nbsp;ms<br>**7.73**<br>11904KB<br>**6.86** | 20.18&nbsp;ms<br>**7.98**<br>5507KB<br>**3.17** | 4.34&nbsp;ms<br>1.72<br>4334KB<br>**2.50** | 3.98&nbsp;ms<br>1.57<br>2635KB<br>1.52 | 17.68&nbsp;ms<br>**6.99**<br>33713KB<br>**19.42** | 315.54&nbsp;ms<br>**124.83**<br>225587KB<br>**129.95** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.87&nbsp;ms<br>1.00<br>17401KB<br>1.00 | 28.32&nbsp;ms<br>$\color{#ea580c}{1.09}$<br>17409KB<br>$\color{#6b7280}{1.00}$ | 1.09&nbsp;s<br>**41.99**<br>81572KB<br>**4.69** | 181.50&nbsp;ms<br>**7.02**<br>119069KB<br>**6.84** | 1.54&nbsp;s<br>**59.36**<br>58221KB<br>**3.35** | 45.04&nbsp;ms<br>1.74<br>43393KB<br>**2.49** | 51.46&nbsp;ms<br>1.99<br>27239KB<br>1.57 | 172.66&nbsp;ms<br>**6.67**<br>337171KB<br>**19.38** | 3.07&nbsp;s<br>**118.67**<br>2368.5MB<br>**139.38** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;57.2&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 62.7&nbsp;µs<br>$\color{#ea580c}{1.10}$<br>18.5KB<br>$\color{#d97706}{1.03}$ | 69.2&nbsp;µs<br>1.21<br>20.8KB<br>1.16 | 70.3&nbsp;µs<br>1.23<br>25.1KB<br>1.40 | 199.6&nbsp;µs<br>**3.49**<br>90.6KB<br>**5.04** | 82.0&nbsp;µs<br>1.43<br>29.3KB<br>1.63 | 111.5&nbsp;µs<br>1.95<br>28.1KB<br>1.56 | 88.4&nbsp;µs<br>1.55<br>23.4KB<br>1.30 | 244.6&nbsp;µs<br>**4.28**<br>63.7KB<br>**3.55** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;54.1&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 58.5&nbsp;µs<br>$\color{#d97706}{1.08}$<br>18.5KB<br>$\color{#d97706}{1.03}$ | 66.7&nbsp;µs<br>1.23<br>20.8KB<br>1.16 | 67.2&nbsp;µs<br>1.24<br>25.1KB<br>1.40 | 182.2&nbsp;µs<br>**3.37**<br>90.6KB<br>**5.05** | 78.3&nbsp;µs<br>1.45<br>29.3KB<br>1.63 | 107.8&nbsp;µs<br>1.99<br>28.0KB<br>1.56 | 85.0&nbsp;µs<br>1.57<br>23.4KB<br>1.30 | 234.7&nbsp;µs<br>**4.34**<br>63.7KB<br>**3.54** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 135.7&nbsp;µs<br>1.00<br>47.4KB<br>1.00 | 🏆&nbsp;💾&nbsp;75.9&nbsp;µs<br>$\color{#16a34a}{0.56}$<br>17.6KB<br>$\color{#16a34a}{0.37}$ | 261.1&nbsp;µs<br>1.93<br>101KB<br>**2.13** | 272.9&nbsp;µs<br>**2.01**<br>91.7KB<br>1.94 | 318.2&nbsp;µs<br>**2.35**<br>207KB<br>**4.37** | 255.2&nbsp;µs<br>1.88<br>101KB<br>**2.14** | 173.6&nbsp;µs<br>1.28<br>45.3KB<br>0.96 | 151.2&nbsp;µs<br>1.11<br>36.9KB<br>0.78 | 361.1&nbsp;µs<br>**2.66**<br>110KB<br>**2.33** |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 128.8&nbsp;µs<br>1.00<br>48.0KB<br>1.00 | 🏆&nbsp;💾&nbsp;75.2&nbsp;µs<br>$\color{#16a34a}{0.58}$<br>18.9KB<br>$\color{#16a34a}{0.39}$ | 245.1&nbsp;µs<br>1.90<br>102KB<br>**2.12** | 257.9&nbsp;µs<br>**2.00**<br>92.3KB<br>1.92 | 306.4&nbsp;µs<br>**2.38**<br>208KB<br>**4.33** | 243.0&nbsp;µs<br>1.89<br>102KB<br>**2.13** | 167.6&nbsp;µs<br>1.30<br>49.4KB<br>1.03 | 145.7&nbsp;µs<br>1.13<br>38.2KB<br>0.80 | 349.1&nbsp;µs<br>**2.71**<br>113KB<br>**2.35** |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;4.5&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 5.3&nbsp;µs<br>$\color{#ea580c}{1.18}$<br>2.1KB<br>$\color{#dc2626}{2.05}$ | 5.0&nbsp;µs<br>1.09<br>1.1KB<br>1.11 | 5.3&nbsp;µs<br>1.16<br>1.3KB<br>1.33 | 80.4&nbsp;µs<br>**17.67**<br>50.0KB<br>**49.79** | 4.9&nbsp;µs<br>1.08<br>1.1KB<br>1.07 | 33.6&nbsp;µs<br>**7.38**<br>5.9KB<br>**5.87** | 7.5&nbsp;µs<br>1.65<br>2.5KB<br>**2.48** | 62.0&nbsp;µs<br>**13.64**<br>25.7KB<br>**25.61** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;9.2&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 9.8&nbsp;µs<br>$\color{#d97706}{1.06}$<br>2.1KB<br>$\color{#dc2626}{2.03}$ | 🏆&nbsp;8.1&nbsp;µs<br>0.88<br>1.1KB<br>1.10 | 9.7&nbsp;µs<br>1.05<br>1.3KB<br>1.32 | 84.5&nbsp;µs<br>**9.14**<br>50.0KB<br>**49.19** | 9.4&nbsp;µs<br>1.02<br>1.1KB<br>1.07 | 233.2&nbsp;µs<br>**25.22**<br>6.5KB<br>**6.34** | 11.3&nbsp;µs<br>1.22<br>2.5KB<br>**2.46** | 262.9&nbsp;µs<br>**28.42**<br>26.3KB<br>**25.81** |

#### MySQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;205.5&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 208.5&nbsp;µs<br>$\color{#d97706}{1.01}$<br>5.7KB<br>$\color{#dc2626}{1.30}$ | 210.8&nbsp;µs<br>1.03<br>5.2KB<br>1.18 | 220.7&nbsp;µs<br>1.07<br>8.4KB<br>1.92 | 739.9&nbsp;µs<br>**3.60**<br>94.8KB<br>**21.69** | 205.6&nbsp;µs<br>1.00<br>5.8KB<br>1.32 | 437.2&nbsp;µs<br>**2.13**<br>16.3KB<br>**3.73** | 232.1&nbsp;µs<br>1.13<br>9.3KB<br>**2.13** | 296.9&nbsp;µs<br>1.44<br>32.9KB<br>**7.53** |
| GetByKey | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;221.6&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 🏆&nbsp;219.6&nbsp;µs<br>$\color{#d97706}{0.99}$<br>5.7KB<br>$\color{#dc2626}{1.29}$ | 225.0&nbsp;µs<br>1.02<br>5.2KB<br>1.18 | 240.3&nbsp;µs<br>1.08<br>8.5KB<br>1.91 | 790.8&nbsp;µs<br>**3.57**<br>95.1KB<br>**21.50** | 226.1&nbsp;µs<br>1.02<br>5.8KB<br>1.31 | 486.5&nbsp;µs<br>**2.20**<br>16.7KB<br>**3.77** | 238.8&nbsp;µs<br>1.08<br>9.3KB<br>**2.11** | 317.9&nbsp;µs<br>1.44<br>33.0KB<br>**7.46** |
| GetAllAsync | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.12&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.16&nbsp;ms<br>$\color{#d97706}{1.03}$<br>227KB<br>$\color{#2563eb}{0.94}$ | 1.15&nbsp;ms<br>1.03<br>243KB<br>1.01 | 1.17&nbsp;ms<br>1.05<br>245KB<br>1.01 | 3.36&nbsp;ms<br>**3.00**<br>4503KB<br>**18.61** | 1.20&nbsp;ms<br>1.07<br>447KB<br>1.85 | 1.43&nbsp;ms<br>1.28<br>251KB<br>1.04 | 1.14&nbsp;ms<br>1.02<br>244KB<br>1.01 | 1.45&nbsp;ms<br>1.30<br>259KB<br>1.07 |
| GetAllAsync | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 10.44&nbsp;ms<br>1.00<br>2582KB<br>1.00 | 💾&nbsp;10.21&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2227KB<br>$\color{#65a30d}{0.86}$ | 10.17&nbsp;ms<br>0.97<br>2582KB<br>1.00 | 10.50&nbsp;ms<br>1.01<br>2585KB<br>1.00 | 38.91&nbsp;ms<br>**3.73**<br>47391KB<br>**18.36** | 11.65&nbsp;ms<br>1.12<br>4619KB<br>1.79 | 11.73&nbsp;ms<br>1.12<br>2595KB<br>1.01 | 🏆&nbsp;8.68&nbsp;ms<br>0.83<br>2580KB<br>1.00 | 13.31&nbsp;ms<br>1.28<br>2606KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.11&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.16&nbsp;ms<br>$\color{#d97706}{1.04}$<br>230KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.04<br>243KB<br>1.01 | 1.18&nbsp;ms<br>1.06<br>245KB<br>1.01 | 3.50&nbsp;ms<br>**3.15**<br>4503KB<br>**18.61** | 1.19&nbsp;ms<br>1.07<br>447KB<br>1.85 | 1.45&nbsp;ms<br>1.30<br>251KB<br>1.04 | 1.16&nbsp;ms<br>1.04<br>245KB<br>1.01 | 1.48&nbsp;ms<br>1.33<br>259KB<br>1.07 |
| QueryAll | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 10.35&nbsp;ms<br>1.00<br>2582KB<br>1.00 | 💾&nbsp;10.24&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2229KB<br>$\color{#65a30d}{0.86}$ | 9.97&nbsp;ms<br>0.96<br>2582KB<br>1.00 | 10.67&nbsp;ms<br>1.03<br>2586KB<br>1.00 | 38.27&nbsp;ms<br>**3.70**<br>47391KB<br>**18.35** | 11.49&nbsp;ms<br>1.11<br>4618KB<br>1.79 | 11.75&nbsp;ms<br>1.14<br>2595KB<br>1.00 | 🏆&nbsp;8.59&nbsp;ms<br>0.83<br>2579KB<br>1.00 | 13.48&nbsp;ms<br>1.30<br>2607KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;ADO | 💾&nbsp;4.40&nbsp;ms<br>1.00<br>17.4KB<br>1.00 | 4.29&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>18.0KB<br>$\color{#d97706}{1.04}$ | 3.77&nbsp;ms<br>0.86<br>17.8KB<br>1.02 | 4.09&nbsp;ms<br>0.93<br>17.4KB<br>1.00 | 5.55&nbsp;ms<br>1.26<br>121KB<br>**6.96** | 4.18&nbsp;ms<br>0.95<br>18.7KB<br>1.08 | 4.50&nbsp;ms<br>1.02<br>23.0KB<br>1.32 | 3.78&nbsp;ms<br>0.86<br>27.0KB<br>1.55 | 🏆&nbsp;3.77&nbsp;ms<br>0.86<br>26.0KB<br>1.49 |
| Insert | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 4.10&nbsp;ms<br>1.00<br>16.9KB<br>1.00 | 4.09&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>17.6KB<br>$\color{#d97706}{1.04}$ | 🏆&nbsp;💾&nbsp;4.03&nbsp;ms<br>0.98<br>16.1KB<br>0.95 | 4.19&nbsp;ms<br>1.02<br>17.5KB<br>1.03 | 5.85&nbsp;ms<br>1.43<br>123KB<br>**7.27** | 4.24&nbsp;ms<br>1.04<br>17.4KB<br>1.03 | 4.54&nbsp;ms<br>1.11<br>23.2KB<br>1.37 | 4.16&nbsp;ms<br>1.01<br>28.1KB<br>1.66 | 4.35&nbsp;ms<br>1.06<br>28.4KB<br>1.68 |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;203.8&nbsp;µs<br>1.00<br>5.1KB<br>1.00 | 213.2&nbsp;µs<br>$\color{#d97706}{1.05}$<br>5.9KB<br>$\color{#ea580c}{1.14}$ | 💾&nbsp;215.8&nbsp;µs<br>1.06<br>4.7KB<br>0.92 | 231.1&nbsp;µs<br>1.13<br>7.5KB<br>1.46 | 772.8&nbsp;µs<br>**3.79**<br>93.2KB<br>**18.11** | 212.3&nbsp;µs<br>1.04<br>5.1KB<br>0.99 | 442.7&nbsp;µs<br>**2.17**<br>13.2KB<br>**2.56** | 244.9&nbsp;µs<br>1.20<br>17.5KB<br>**3.40** | 272.6&nbsp;µs<br>1.34<br>17.9KB<br>**3.47** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;214.6&nbsp;µs<br>1.00<br>5.2KB<br>1.00 | 217.1&nbsp;µs<br>$\color{#d97706}{1.01}$<br>5.9KB<br>$\color{#ea580c}{1.13}$ | 💾&nbsp;223.9&nbsp;µs<br>1.04<br>4.7KB<br>0.91 | 237.8&nbsp;µs<br>1.11<br>7.5KB<br>1.45 | 795.5&nbsp;µs<br>**3.71**<br>93.3KB<br>**18.01** | 223.1&nbsp;µs<br>1.04<br>5.2KB<br>0.99 | 473.1&nbsp;µs<br>**2.20**<br>13.2KB<br>**2.56** | 254.9&nbsp;µs<br>1.19<br>17.5KB<br>**3.38** | 279.1&nbsp;µs<br>1.30<br>17.9KB<br>**3.46** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;RepoDb | 🏆&nbsp;11.63&nbsp;ms<br>1.00<br>476KB<br>1.00 | 11.96&nbsp;ms<br>$\color{#d97706}{1.03}$<br>482KB<br>$\color{#d97706}{1.01}$ | 43.98&nbsp;ms<br>**3.78**<br>6940KB<br>**14.58** | 💾&nbsp;11.67&nbsp;ms<br>1.00<br>476KB<br>1.00 | 189.23&nbsp;ms<br>**16.27**<br>20875KB<br>**43.85** | 36.10&nbsp;ms<br>**3.10**<br>6835KB<br>**14.36** | 18.13&nbsp;ms<br>1.56<br>3480KB<br>**7.31** | 34.55&nbsp;ms<br>**2.97**<br>1269KB<br>**2.67** | 17.53&nbsp;ms<br>1.51<br>2465KB<br>**5.18** |
| BulkInsert | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;61.15&nbsp;ms<br>1.00<br>4511KB<br>1.00 | 61.19&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>4516KB<br>$\color{#6b7280}{1.00}$ | 265.59&nbsp;ms<br>**4.34**<br>68038KB<br>**15.08** | 🏆&nbsp;60.83&nbsp;ms<br>0.99<br>4525KB<br>1.00 | 655.95&nbsp;ms<br>**10.73**<br>204283KB<br>**45.29** | 257.12&nbsp;ms<br>**4.20**<br>67999KB<br>**15.08** | 127.31&nbsp;ms<br>**2.08**<br>35662KB<br>**7.91** | 218.44&nbsp;ms<br>**3.57**<br>10402KB<br>**2.31** | 110.00&nbsp;ms<br>1.80<br>24922KB<br>**5.53** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 10.34&nbsp;ms<br>1.00<br>4690KB<br>1.00 | 🏆&nbsp;9.19&nbsp;ms<br>$\color{#65a30d}{0.89}$<br>3743KB<br>$\color{#65a30d}{0.80}$ | 11.83&nbsp;ms<br>1.14<br>6611KB<br>1.41 | 💾&nbsp;274.09&nbsp;ms<br>**26.52**<br>1462KB<br>**0.31** | 130.32&nbsp;ms<br>**12.61**<br>36248KB<br>**7.73** | 11.94&nbsp;ms<br>1.15<br>6609KB<br>1.41 | 10.22&nbsp;ms<br>0.99<br>2222KB<br>**0.47** | 9.95&nbsp;ms<br>0.96<br>4582KB<br>0.98 | 12.29&nbsp;ms<br>1.19<br>2352KB<br>0.50 |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 100.52&nbsp;ms<br>1.00<br>14997KB<br>1.00 | 🏆&nbsp;93.19&nbsp;ms<br>$\color{#2563eb}{0.93}$<br>14029KB<br>$\color{#2563eb}{0.94}$ | 156.23&nbsp;ms<br>1.55<br>66107KB<br>**4.41** | 💾&nbsp;400.18&nbsp;ms<br>**3.98**<br>5387KB<br>**0.36** | 1.39&nbsp;s<br>**13.84**<br>361644KB<br>**24.11** | 158.48&nbsp;ms<br>1.58<br>66121KB<br>**4.41** | 105.28&nbsp;ms<br>1.05<br>23309KB<br>1.55 | 110.24&nbsp;ms<br>1.10<br>45824KB<br>**3.06** | 118.76&nbsp;ms<br>1.18<br>24459KB<br>1.63 |
| BulkDelete | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;PalORM | 12.62&nbsp;ms<br>1.00<br>884KB<br>1.00 | 💾&nbsp;14.68&nbsp;ms<br>$\color{#ea580c}{1.16}$<br>137KB<br>$\color{#16a34a}{0.15}$ | 12.86&nbsp;ms<br>1.02<br>1384KB<br>1.56 | 27.99&nbsp;ms<br>**2.22**<br>19756KB<br>**22.34** | 24.56&nbsp;ms<br>1.95<br>3790KB<br>**4.29** | 12.76&nbsp;ms<br>1.01<br>1381KB<br>1.56 | 18.76&nbsp;ms<br>1.49<br>612KB<br>0.69 | 12.27&nbsp;ms<br>0.97<br>284KB<br>**0.32** | 🏆&nbsp;11.40&nbsp;ms<br>0.90<br>372KB<br>**0.42** |
| BulkDelete | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;75.14&nbsp;ms<br>1.00<br>8644KB<br>1.00 | 💾&nbsp;80.77&nbsp;ms<br>$\color{#d97706}{1.07}$<br>1250KB<br>$\color{#16a34a}{0.14}$ | 78.72&nbsp;ms<br>1.05<br>13569KB<br>1.57 | 240.32&nbsp;ms<br>**3.20**<br>199895KB<br>**23.13** | 248.98&nbsp;ms<br>**3.31**<br>37856KB<br>**4.38** | 78.23&nbsp;ms<br>1.04<br>13563KB<br>1.57 | 185.75&nbsp;ms<br>**2.47**<br>6079KB<br>0.70 | 78.99&nbsp;ms<br>1.05<br>2772KB<br>**0.32** | 172.36&nbsp;ms<br>**2.29**<br>4417KB<br>0.51 |
| UpsertBatch | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 8.30&nbsp;ms<br>1.00<br>2966KB<br>1.00 | 🏆&nbsp;8.13&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2504KB<br>$\color{#65a30d}{0.84}$ | 10.71&nbsp;ms<br>1.29<br>6778KB<br>**2.29** | 💾&nbsp;155.93&nbsp;ms<br>**18.78**<br>902KB<br>**0.30** | 16.11&nbsp;ms<br>1.94<br>10424KB<br>**3.51** | 10.99&nbsp;ms<br>1.32<br>6778KB<br>**2.29** | 9.53&nbsp;ms<br>1.15<br>2631KB<br>0.89 | 9.28&nbsp;ms<br>1.12<br>4751KB<br>1.60 | 334.10&nbsp;ms<br>**40.23**<br>225051KB<br>**75.88** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;RepoDb | 🏆&nbsp;80.74&nbsp;ms<br>1.00<br>13173KB<br>1.00 | 87.43&nbsp;ms<br>$\color{#d97706}{1.08}$<br>12735KB<br>$\color{#2563eb}{0.97}$ | 153.20&nbsp;ms<br>1.90<br>67766KB<br>**5.14** | 💾&nbsp;400.95&nbsp;ms<br>**4.97**<br>5401KB<br>**0.41** | 197.24&nbsp;ms<br>**2.44**<br>105904KB<br>**8.04** | 152.34&nbsp;ms<br>1.89<br>67755KB<br>**5.14** | 143.95&nbsp;ms<br>1.78<br>27227KB<br>**2.07** | 111.61&nbsp;ms<br>1.38<br>47509KB<br>**3.61** | 3.38&nbsp;s<br>**41.85**<br>2362.0MB<br>**183.60** |
| KeysetPage | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;273.0&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 278.1&nbsp;µs<br>$\color{#d97706}{1.02}$<br>20.7KB<br>$\color{#ea580c}{1.23}$ | 🏆&nbsp;258.9&nbsp;µs<br>0.95<br>17.8KB<br>1.06 | 282.9&nbsp;µs<br>1.04<br>22.5KB<br>1.33 | 874.1&nbsp;µs<br>**3.20**<br>318KB<br>**18.89** | 267.9&nbsp;µs<br>0.98<br>28.5KB<br>1.69 | 490.4&nbsp;µs<br>1.80<br>30.5KB<br>1.81 | 297.1&nbsp;µs<br>1.09<br>22.7KB<br>1.34 | 377.1&nbsp;µs<br>1.38<br>50.4KB<br>**2.99** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;272.2&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 312.7&nbsp;µs<br>$\color{#ea580c}{1.15}$<br>20.8KB<br>$\color{#ea580c}{1.23}$ | 330.9&nbsp;µs<br>1.22<br>18.0KB<br>1.07 | 331.1&nbsp;µs<br>1.22<br>22.6KB<br>1.34 | 994.1&nbsp;µs<br>**3.65**<br>318KB<br>**18.91** | 283.9&nbsp;µs<br>1.04<br>28.5KB<br>1.69 | 571.4&nbsp;µs<br>**2.10**<br>30.9KB<br>1.83 | 348.4&nbsp;µs<br>1.28<br>22.8KB<br>1.36 | 420.6&nbsp;µs<br>1.54<br>50.6KB<br>**3.00** |
| WhereIn | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;344.0&nbsp;µs<br>1.00<br>58.0KB<br>1.00 | 💾&nbsp;362.2&nbsp;µs<br>$\color{#d97706}{1.05}$<br>18.6KB<br>$\color{#16a34a}{0.32}$ | 393.6&nbsp;µs<br>1.14<br>90.5KB<br>1.56 | 489.8&nbsp;µs<br>1.42<br>102KB<br>1.76 | 1.23&nbsp;ms<br>**3.56**<br>491KB<br>**8.46** | 397.6&nbsp;µs<br>1.16<br>91.0KB<br>1.57 | 580.0&nbsp;µs<br>1.69<br>47.9KB<br>0.82 | 397.4&nbsp;µs<br>1.16<br>36.4KB<br>0.63 | 526.0&nbsp;µs<br>1.53<br>96.8KB<br>1.67 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 418.2&nbsp;µs<br>1.00<br>58.3KB<br>1.00 | 🏆&nbsp;💾&nbsp;379.3&nbsp;µs<br>$\color{#2563eb}{0.91}$<br>18.8KB<br>$\color{#16a34a}{0.32}$ | 404.9&nbsp;µs<br>0.97<br>90.5KB<br>1.55 | 513.4&nbsp;µs<br>1.23<br>102KB<br>1.75 | 1.29&nbsp;ms<br>**3.09**<br>506KB<br>**8.68** | 447.2&nbsp;µs<br>1.07<br>91.1KB<br>1.56 | 621.9&nbsp;µs<br>1.49<br>51.4KB<br>0.88 | 422.8&nbsp;µs<br>1.01<br>37.1KB<br>0.64 | 571.5&nbsp;µs<br>1.37<br>98.8KB<br>1.70 |
| Count | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;568.8&nbsp;µs<br>1.00<br>4.0KB<br>1.00 | 571.2&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>5.9KB<br>$\color{#dc2626}{1.47}$ | 🏆&nbsp;559.8&nbsp;µs<br>0.98<br>4.2KB<br>1.05 | 562.9&nbsp;µs<br>0.99<br>4.6KB<br>1.16 | 1.09&nbsp;ms<br>1.91<br>81.8KB<br>**20.42** | 572.0&nbsp;µs<br>1.01<br>4.1KB<br>1.03 | 776.2&nbsp;µs<br>1.36<br>12.2KB<br>**3.05** | 586.1&nbsp;µs<br>1.03<br>4.2KB<br>1.04 | 600.2&nbsp;µs<br>1.06<br>28.1KB<br>**7.03** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;ADO | 💾&nbsp;789.9&nbsp;µs<br>1.00<br>4.6KB<br>1.00 | 837.5&nbsp;µs<br>$\color{#d97706}{1.06}$<br>6.6KB<br>$\color{#dc2626}{1.44}$ | 834.8&nbsp;µs<br>1.06<br>5.0KB<br>1.09 | 811.8&nbsp;µs<br>1.03<br>5.4KB<br>1.16 | 1.32&nbsp;ms<br>1.67<br>82.4KB<br>**17.87** | 789.3&nbsp;µs<br>1.00<br>4.8KB<br>1.03 | 1.08&nbsp;ms<br>1.37<br>13.1KB<br>**2.85** | 🏆&nbsp;789.1&nbsp;µs<br>1.00<br>4.7KB<br>1.02 | 903.9&nbsp;µs<br>1.14<br>29.0KB<br>**6.29** |

#### PostgreSQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 229.9&nbsp;µs<br>1.00<br>2.9KB<br>1.00 | 213.3&nbsp;µs<br>$\color{#2563eb}{0.93}$<br>4.1KB<br>$\color{#dc2626}{1.44}$ | 🏆&nbsp;💾&nbsp;211.3&nbsp;µs<br>0.92<br>2.5KB<br>0.89 | 229.7&nbsp;µs<br>1.00<br>5.7KB<br>1.98 | 344.3&nbsp;µs<br>1.50<br>43.9KB<br>**15.29** | 225.0&nbsp;µs<br>0.98<br>3.2KB<br>1.10 | 305.1&nbsp;µs<br>1.33<br>11.7KB<br>**4.09** | 246.2&nbsp;µs<br>1.07<br>7.9KB<br>**2.76** | 332.9&nbsp;µs<br>1.45<br>31.4KB<br>**10.94** |
| GetByKey | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 214.9&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 220.8&nbsp;µs<br>$\color{#d97706}{1.03}$<br>4.2KB<br>$\color{#dc2626}{1.47}$ | 🏆&nbsp;💾&nbsp;214.4&nbsp;µs<br>1.00<br>2.6KB<br>0.90 | 230.0&nbsp;µs<br>1.07<br>5.7KB<br>**2.01** | 348.8&nbsp;µs<br>1.62<br>43.9KB<br>**15.50** | 223.8&nbsp;µs<br>1.04<br>3.1KB<br>1.11 | 297.9&nbsp;µs<br>1.39<br>11.7KB<br>**4.15** | 249.4&nbsp;µs<br>1.16<br>7.9KB<br>**2.80** | 328.4&nbsp;µs<br>1.53<br>31.4KB<br>**11.09** |
| GetAllAsync | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 726.0&nbsp;µs<br>1.00<br>240KB<br>1.00 | 💾&nbsp;740.1&nbsp;µs<br>$\color{#d97706}{1.02}$<br>225KB<br>$\color{#2563eb}{0.94}$ | 🏆&nbsp;715.4&nbsp;µs<br>0.99<br>239KB<br>1.00 | 734.8&nbsp;µs<br>1.01<br>241KB<br>1.01 | 961.4&nbsp;µs<br>1.32<br>652KB<br>**2.72** | 770.6&nbsp;µs<br>1.06<br>442KB<br>1.85 | 819.1&nbsp;µs<br>1.13<br>245KB<br>1.02 | 796.9&nbsp;µs<br>1.10<br>242KB<br>1.01 | 950.4&nbsp;µs<br>1.31<br>255KB<br>1.06 |
| GetAllAsync | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 5.73&nbsp;ms<br>1.00<br>2570KB<br>1.00 | 💾&nbsp;5.70&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2220KB<br>$\color{#65a30d}{0.86}$ | 5.71&nbsp;ms<br>1.00<br>2564KB<br>1.00 | 🏆&nbsp;5.58&nbsp;ms<br>0.97<br>2570KB<br>1.00 | 7.54&nbsp;ms<br>1.31<br>6358KB<br>**2.47** | 5.87&nbsp;ms<br>1.02<br>4597KB<br>1.79 | 5.81&nbsp;ms<br>1.01<br>2570KB<br>1.00 | 6.14&nbsp;ms<br>1.07<br>2567KB<br>1.00 | 7.40&nbsp;ms<br>1.29<br>2582KB<br>1.00 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;699.1&nbsp;µs<br>1.00<br>240KB<br>1.00 | 💾&nbsp;755.7&nbsp;µs<br>$\color{#d97706}{1.08}$<br>228KB<br>$\color{#2563eb}{0.95}$ | 752.6&nbsp;µs<br>1.08<br>239KB<br>1.00 | 747.2&nbsp;µs<br>1.07<br>241KB<br>1.01 | 947.1&nbsp;µs<br>1.35<br>652KB<br>**2.72** | 727.4&nbsp;µs<br>1.04<br>442KB<br>1.85 | 794.7&nbsp;µs<br>1.14<br>245KB<br>1.02 | 754.6&nbsp;µs<br>1.08<br>241KB<br>1.01 | 914.5&nbsp;µs<br>1.31<br>254KB<br>1.06 |
| QueryAll | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 5.67&nbsp;ms<br>1.00<br>2570KB<br>1.00 | 💾&nbsp;5.67&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>2218KB<br>$\color{#65a30d}{0.86}$ | 🏆&nbsp;5.53&nbsp;ms<br>0.98<br>2563KB<br>1.00 | 5.84&nbsp;ms<br>1.03<br>2571KB<br>1.00 | 7.47&nbsp;ms<br>1.32<br>6357KB<br>**2.47** | 6.13&nbsp;ms<br>1.08<br>4597KB<br>1.79 | 5.75&nbsp;ms<br>1.01<br>2570KB<br>1.00 | 5.88&nbsp;ms<br>1.04<br>2566KB<br>1.00 | 7.28&nbsp;ms<br>1.28<br>2582KB<br>1.00 |
| Insert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.41&nbsp;ms<br>1.00<br>7.4KB<br>1.00 | 1.35&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>7.8KB<br>$\color{#d97706}{1.06}$ | 🏆&nbsp;💾&nbsp;1.32&nbsp;ms<br>0.94<br>6.4KB<br>0.87 | 1.44&nbsp;ms<br>1.02<br>7.7KB<br>1.04 | 1.54&nbsp;ms<br>1.09<br>51.9KB<br>**7.05** | 1.42&nbsp;ms<br>1.01<br>7.1KB<br>0.97 | 1.39&nbsp;ms<br>0.99<br>10.5KB<br>1.43 | 1.41&nbsp;ms<br>1.00<br>18.7KB<br>**2.54** | 1.48&nbsp;ms<br>1.05<br>18.6KB<br>**2.53** |
| Insert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 1.42&nbsp;ms<br>1.00<br>7.5KB<br>1.00 | 🏆&nbsp;1.37&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>7.9KB<br>$\color{#d97706}{1.05}$ | 💾&nbsp;1.38&nbsp;ms<br>0.97<br>6.4KB<br>0.86 | 1.43&nbsp;ms<br>1.01<br>7.6KB<br>1.02 | 1.52&nbsp;ms<br>1.07<br>51.8KB<br>**6.92** | 1.37&nbsp;ms<br>0.97<br>7.0KB<br>0.94 | 1.43&nbsp;ms<br>1.01<br>10.6KB<br>1.42 | 1.43&nbsp;ms<br>1.01<br>18.7KB<br>**2.50** | 1.47&nbsp;ms<br>1.04<br>18.6KB<br>**2.48** |
| Update | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;Dapper.AOT | 1.48&nbsp;ms<br>1.00<br>7.5KB<br>1.00 | 1.46&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>8.0KB<br>$\color{#d97706}{1.07}$ | 💾&nbsp;1.45&nbsp;ms<br>0.98<br>6.5KB<br>0.87 | 1.45&nbsp;ms<br>0.98<br>9.3KB<br>1.24 | 1.52&nbsp;ms<br>1.03<br>51.8KB<br>**6.91** | 🏆&nbsp;1.41&nbsp;ms<br>0.95<br>6.8KB<br>0.91 | 1.54&nbsp;ms<br>1.04<br>12.8KB<br>1.71 | 1.47&nbsp;ms<br>0.99<br>18.5KB<br>**2.46** | 1.46&nbsp;ms<br>0.99<br>21.0KB<br>**2.81** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.38&nbsp;ms<br>1.00<br>7.2KB<br>1.00 | 1.46&nbsp;ms<br>$\color{#d97706}{1.06}$<br>8.0KB<br>$\color{#ea580c}{1.11}$ | 💾&nbsp;1.46&nbsp;ms<br>1.06<br>6.6KB<br>0.92 | 1.40&nbsp;ms<br>1.01<br>9.3KB<br>1.29 | 1.59&nbsp;ms<br>1.15<br>52.1KB<br>**7.24** | 1.43&nbsp;ms<br>1.03<br>6.9KB<br>0.96 | 1.51&nbsp;ms<br>1.10<br>13.0KB<br>1.80 | 1.45&nbsp;ms<br>1.05<br>18.5KB<br>**2.57** | 1.50&nbsp;ms<br>1.09<br>21.1KB<br>**2.94** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;5.08&nbsp;ms<br>1.00<br>339KB<br>1.00 | 5.39&nbsp;ms<br>$\color{#d97706}{1.06}$<br>342KB<br>$\color{#d97706}{1.01}$ | 17.76&nbsp;ms<br>**3.50**<br>6849KB<br>**20.21** | 6.15&nbsp;ms<br>1.21<br>845KB<br>**2.49** | 48.43&nbsp;ms<br>**9.53**<br>16233KB<br>**47.89** | 17.93&nbsp;ms<br>**3.53**<br>6851KB<br>**20.21** | 15.75&nbsp;ms<br>**3.10**<br>4116KB<br>**12.14** | 12.62&nbsp;ms<br>**2.48**<br>1171KB<br>**3.45** | 29.18&nbsp;ms<br>**5.74**<br>7703KB<br>**22.73** |
| BulkInsert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 118.82&nbsp;ms<br>1.00<br>3449KB<br>1.00 | 🏆&nbsp;💾&nbsp;23.09&nbsp;ms<br>$\color{#16a34a}{0.19}$<br>3344KB<br>$\color{#2563eb}{0.97}$ | 211.31&nbsp;ms<br>1.78<br>68470KB<br>**19.85** | 29.09&nbsp;ms<br>**0.24**<br>8205KB<br>**2.38** | 470.23&nbsp;ms<br>**3.96**<br>156864KB<br>**45.48** | 210.66&nbsp;ms<br>1.77<br>68647KB<br>**19.90** | 132.46&nbsp;ms<br>1.11<br>42214KB<br>**12.24** | 132.03&nbsp;ms<br>1.11<br>10268KB<br>**2.98** | 309.03&nbsp;ms<br>**2.60**<br>78261KB<br>**22.69** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;5.93&nbsp;ms<br>1.00<br>420KB<br>1.00 | 🏆&nbsp;5.77&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>423KB<br>$\color{#d97706}{1.01}$ | 17.58&nbsp;ms<br>**2.96**<br>6690KB<br>**15.93** | 56.94&nbsp;ms<br>**9.60**<br>3880KB<br>**9.24** | 65.86&nbsp;ms<br>**11.11**<br>16425KB<br>**39.11** | 17.71&nbsp;ms<br>**2.99**<br>6690KB<br>**15.93** | 15.82&nbsp;ms<br>**2.67**<br>2860KB<br>**6.81** | 18.24&nbsp;ms<br>**3.08**<br>5289KB<br>**12.59** | 41.99&nbsp;ms<br>**7.08**<br>12390KB<br>**29.50** |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 174.03&nbsp;ms<br>1.00<br>4411KB<br>1.00 | 🏆&nbsp;💾&nbsp;166.49&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>4373KB<br>$\color{#d97706}{0.99}$ | 334.24&nbsp;ms<br>1.92<br>67145KB<br>**15.22** | 657.32&nbsp;ms<br>**3.78**<br>38979KB<br>**8.84** | 695.72&nbsp;ms<br>**4.00**<br>158954KB<br>**36.03** | 329.08&nbsp;ms<br>1.89<br>67158KB<br>**15.22** | 246.16&nbsp;ms<br>1.41<br>29967KB<br>**6.79** | 290.25&nbsp;ms<br>1.67<br>53330KB<br>**12.09** | 541.73&nbsp;ms<br>**3.11**<br>126787KB<br>**28.74** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 4.03&nbsp;ms<br>1.00<br>785KB<br>1.00 | 🏆&nbsp;💾&nbsp;2.54&nbsp;ms<br>$\color{#16a34a}{0.63}$<br>89.9KB<br>$\color{#16a34a}{0.11}$ | 4.24&nbsp;ms<br>1.05<br>1339KB<br>1.70 | 20.58&nbsp;ms<br>**5.10**<br>19625KB<br>**24.99** | 4.23&nbsp;ms<br>1.05<br>177KB<br>**0.23** | 4.26&nbsp;ms<br>1.06<br>1339KB<br>1.70 | 5.84&nbsp;ms<br>1.45<br>570KB<br>0.73 | 4.86&nbsp;ms<br>1.20<br>258KB<br>**0.33** | 4.04&nbsp;ms<br>1.00<br>346KB<br>**0.44** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 27.47&nbsp;ms<br>1.00<br>7797KB<br>1.00 | 🏆&nbsp;💾&nbsp;12.36&nbsp;ms<br>$\color{#16a34a}{0.45}$<br>819KB<br>$\color{#16a34a}{0.10}$ | 33.57&nbsp;ms<br>1.22<br>13347KB<br>1.71 | 194.55&nbsp;ms<br>**7.08**<br>198510KB<br>**25.46** | 42.66&nbsp;ms<br>1.55<br>1757KB<br>**0.23** | 29.29&nbsp;ms<br>1.07<br>13341KB<br>1.71 | 65.41&nbsp;ms<br>**2.38**<br>6103KB<br>0.78 | 36.37&nbsp;ms<br>1.32<br>2637KB<br>**0.34** | 29.53&nbsp;ms<br>1.08<br>4450KB<br>0.57 |
| UpsertBatch | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 17.82&nbsp;ms<br>1.00<br>2784KB<br>1.00 | 💾&nbsp;9.11&nbsp;ms<br>$\color{#16a34a}{0.51}$<br>434KB<br>$\color{#16a34a}{0.16}$ | 22.20&nbsp;ms<br>1.25<br>6866KB<br>**2.47** | 28.86&nbsp;ms<br>1.62<br>5918KB<br>**2.13** | 🏆&nbsp;3.31&nbsp;ms<br>**0.19**<br>3041KB<br>1.09 | 23.34&nbsp;ms<br>1.31<br>6867KB<br>**2.47** | 19.70&nbsp;ms<br>1.11<br>2883KB<br>1.04 | 20.07&nbsp;ms<br>1.13<br>5303KB<br>1.90 | 347.18&nbsp;ms<br>**19.49**<br>225020KB<br>**80.82** |
| UpsertBatch | 20,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 160.10&nbsp;ms<br>1.00<br>11888KB<br>1.00 | 💾&nbsp;105.50&nbsp;ms<br>$\color{#16a34a}{0.66}$<br>4279KB<br>$\color{#16a34a}{0.36}$ | 238.48&nbsp;ms<br>1.49<br>68567KB<br>**5.77** | 266.94&nbsp;ms<br>1.67<br>58771KB<br>**4.94** | 🏆&nbsp;52.96&nbsp;ms<br>**0.33**<br>29752KB<br>**2.50** | 254.12&nbsp;ms<br>1.59<br>68590KB<br>**5.77** | 171.94&nbsp;ms<br>1.07<br>29853KB<br>**2.51** | 205.74&nbsp;ms<br>1.29<br>53188KB<br>**4.47** | 3.56&nbsp;s<br>**22.22**<br>2363.4MB<br>**203.58** |
| KeysetPage | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 295.2&nbsp;µs<br>1.00<br>15.4KB<br>1.00 | 285.7&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>19.3KB<br>$\color{#ea580c}{1.25}$ | 🏆&nbsp;💾&nbsp;269.5&nbsp;µs<br>0.91<br>15.3KB<br>1.00 | 295.6&nbsp;µs<br>1.00<br>19.8KB<br>1.29 | 429.6&nbsp;µs<br>1.45<br>78.5KB<br>**5.10** | 295.2&nbsp;µs<br>1.00<br>26.0KB<br>1.69 | 377.9&nbsp;µs<br>1.28<br>26.1KB<br>1.69 | 307.8&nbsp;µs<br>1.04<br>21.3KB<br>1.38 | 407.4&nbsp;µs<br>1.38<br>49.0KB<br>**3.18** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;250.8&nbsp;µs<br>1.00<br>15.3KB<br>1.00 | 270.3&nbsp;µs<br>$\color{#d97706}{1.08}$<br>19.3KB<br>$\color{#ea580c}{1.26}$ | 261.3&nbsp;µs<br>1.04<br>15.3KB<br>1.00 | 273.9&nbsp;µs<br>1.09<br>19.7KB<br>1.29 | 422.9&nbsp;µs<br>1.69<br>78.5KB<br>**5.14** | 269.8&nbsp;µs<br>1.08<br>25.9KB<br>1.70 | 372.1&nbsp;µs<br>1.48<br>26.0KB<br>1.71 | 303.1&nbsp;µs<br>1.21<br>21.3KB<br>1.40 | 402.4&nbsp;µs<br>1.60<br>49.0KB<br>**3.21** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 387.2&nbsp;µs<br>1.00<br>52.7KB<br>1.00 | 🏆&nbsp;💾&nbsp;330.9&nbsp;µs<br>$\color{#65a30d}{0.85}$<br>16.1KB<br>$\color{#16a34a}{0.30}$ | 412.4&nbsp;µs<br>1.06<br>87.1KB<br>1.65 | 506.5&nbsp;µs<br>1.31<br>94.7KB<br>1.80 | 470.6&nbsp;µs<br>1.22<br>76.9KB<br>1.46 | 405.6&nbsp;µs<br>1.05<br>87.6KB<br>1.66 | 525.5&nbsp;µs<br>1.36<br>43.5KB<br>0.82 | 478.9&nbsp;µs<br>1.24<br>35.6KB<br>0.67 | 606.6&nbsp;µs<br>1.57<br>94.9KB<br>1.80 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 420.5&nbsp;µs<br>1.00<br>52.8KB<br>1.00 | 🏆&nbsp;💾&nbsp;339.0&nbsp;µs<br>$\color{#65a30d}{0.81}$<br>16.1KB<br>$\color{#16a34a}{0.30}$ | 423.5&nbsp;µs<br>1.01<br>87.1KB<br>1.65 | 532.5&nbsp;µs<br>1.27<br>94.7KB<br>1.79 | 493.1&nbsp;µs<br>1.17<br>77.0KB<br>1.46 | 424.9&nbsp;µs<br>1.01<br>87.6KB<br>1.66 | 523.0&nbsp;µs<br>1.24<br>46.9KB<br>0.89 | 493.6&nbsp;µs<br>1.17<br>36.2KB<br>0.69 | 626.5&nbsp;µs<br>1.49<br>96.9KB<br>1.83 |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;258.1&nbsp;µs<br>1.00<br>1.7KB<br>1.00 | 296.6&nbsp;µs<br>$\color{#ea580c}{1.15}$<br>3.6KB<br>$\color{#dc2626}{2.07}$ | 260.1&nbsp;µs<br>1.01<br>1.9KB<br>1.10 | 289.8&nbsp;µs<br>1.12<br>2.6KB<br>1.53 | 380.2&nbsp;µs<br>1.47<br>41.0KB<br>**23.68** | 266.6&nbsp;µs<br>1.03<br>1.9KB<br>1.09 | 510.1&nbsp;µs<br>1.98<br>7.8KB<br>**4.54** | 277.9&nbsp;µs<br>1.08<br>2.7KB<br>1.55 | 347.4&nbsp;µs<br>1.35<br>26.4KB<br>**15.23** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;ADO | 💾&nbsp;740.3&nbsp;µs<br>1.00<br>3.1KB<br>1.00 | 724.9&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>4.8KB<br>$\color{#dc2626}{1.54}$ | 720.5&nbsp;µs<br>0.97<br>3.2KB<br>1.03 | 718.9&nbsp;µs<br>0.97<br>3.8KB<br>1.23 | 829.1&nbsp;µs<br>1.12<br>42.2KB<br>**13.57** | 723.0&nbsp;µs<br>0.98<br>3.2KB<br>1.02 | 818.0&nbsp;µs<br>1.10<br>8.8KB<br>**2.82** | 🏆&nbsp;713.8&nbsp;µs<br>0.96<br>3.9KB<br>1.26 | 835.0&nbsp;µs<br>1.13<br>27.7KB<br>**8.91** |

### 事务对照（仅 2000 档）

#### SQLite

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;20.0&nbsp;µs<br>1.00<br>4.0KB<br>1.00 | 20.7&nbsp;µs<br>$\color{#d97706}{1.03}$<br>4.5KB<br>$\color{#ea580c}{1.13}$ | 20.1&nbsp;µs<br>1.00<br>4.1KB<br>1.01 | 23.2&nbsp;µs<br>1.16<br>4.2KB<br>1.05 | 128.7&nbsp;µs<br>**6.43**<br>59.5KB<br>**14.79** | 21.1&nbsp;µs<br>1.06<br>4.7KB<br>1.18 | 35.1&nbsp;µs<br>1.76<br>7.1KB<br>1.76 | 25.4&nbsp;µs<br>1.27<br>15.2KB<br>**3.78** | 89.7&nbsp;µs<br>**4.49**<br>13.7KB<br>**3.41** |
| TxHundredInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;191.8&nbsp;µs<br>1.00<br>137KB<br>1.00 | 💾&nbsp;198.5&nbsp;µs<br>$\color{#d97706}{1.04}$<br>93.2KB<br>$\color{#16a34a}{0.68}$ | 457.6&nbsp;µs<br>**2.39**<br>280KB<br>**2.05** | 597.0&nbsp;µs<br>**3.11**<br>297KB<br>**2.17** | 939.3&nbsp;µs<br>**4.90**<br>936KB<br>**6.84** | 257.3&nbsp;µs<br>1.34<br>220KB<br>1.61 | 1.58&nbsp;ms<br>**8.26**<br>550KB<br>**4.02** | 757.7&nbsp;µs<br>**3.95**<br>1361KB<br>**9.95** | 3.80&nbsp;ms<br>**19.81**<br>1215KB<br>**8.89** |
| TxBulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.69&nbsp;ms<br>1.00<br>1758KB<br>1.00 | 🏆&nbsp;2.65&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>1759KB<br>$\color{#6b7280}{1.00}$ | 4.41&nbsp;ms<br>1.64<br>4353KB<br>**2.48** | 17.53&nbsp;ms<br>**6.52**<br>2707KB<br>1.54 | 20.21&nbsp;ms<br>**7.52**<br>17772KB<br>**10.11** | 4.49&nbsp;ms<br>1.67<br>4354KB<br>**2.48** | 8.20&nbsp;ms<br>**3.05**<br>3734KB<br>**2.12** | 💾&nbsp;2.97&nbsp;ms<br>1.11<br>1285KB<br>0.73 | 7.51&nbsp;ms<br>**2.79**<br>5626KB<br>**3.20** |
| TxRollback | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;591.0&nbsp;µs<br>1.00<br>435KB<br>1.00 | 749.5&nbsp;µs<br>$\color{#ea580c}{1.27}$<br>438KB<br>$\color{#d97706}{1.01}$ | 2.24&nbsp;ms<br>**3.79**<br>1410KB<br>**3.24** | 2.81&nbsp;ms<br>**4.75**<br>2010KB<br>**4.62** | 5.62&nbsp;ms<br>**9.51**<br>4628KB<br>**10.65** | 2.27&nbsp;ms<br>**3.84**<br>1625KB<br>**3.74** | 8.19&nbsp;ms<br>**13.86**<br>3592KB<br>**8.26** | 3.73&nbsp;ms<br>**6.32**<br>6606KB<br>**15.20** | 21.96&nbsp;ms<br>**37.16**<br>7385KB<br>**16.99** |
| EnumInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;135.4&nbsp;µs<br>1.00<br>59.1KB<br>1.00 | 159.7&nbsp;µs<br>$\color{#ea580c}{1.18}$<br>59.6KB<br>$\color{#d97706}{1.01}$ | 341.1&nbsp;µs<br>**2.52**<br>190KB<br>**3.21** | 502.5&nbsp;µs<br>**3.71**<br>233KB<br>**3.95** | 766.7&nbsp;µs<br>**5.66**<br>764KB<br>**12.92** | 366.6&nbsp;µs<br>**2.71**<br>223KB<br>**3.77** | 1.30&nbsp;ms<br>**9.63**<br>503KB<br>**8.51** | 571.9&nbsp;µs<br>**4.22**<br>1053KB<br>**17.82** | 3.10&nbsp;ms<br>**22.89**<br>953KB<br>**16.13** |

#### MySQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;Dapper.AOT | 4.43&nbsp;ms<br>1.00<br>20.8KB<br>1.00 | 4.40&nbsp;ms<br>$\color{#d97706}{0.99}$<br>22.2KB<br>$\color{#d97706}{1.07}$ | 💾&nbsp;4.40&nbsp;ms<br>0.99<br>20.2KB<br>0.97 | 🏆&nbsp;4.28&nbsp;ms<br>0.97<br>21.5KB<br>1.04 | 5.75&nbsp;ms<br>1.30<br>134KB<br>**6.47** | 4.29&nbsp;ms<br>0.97<br>20.5KB<br>0.99 | 4.53&nbsp;ms<br>1.02<br>26.6KB<br>1.28 | 4.50&nbsp;ms<br>1.02<br>32.5KB<br>1.56 | 4.56&nbsp;ms<br>1.03<br>32.7KB<br>1.58 |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 27.18&nbsp;ms<br>1.00<br>352KB<br>1.00 | 💾&nbsp;26.96&nbsp;ms<br>$\color{#d97706}{0.99}$<br>330KB<br>$\color{#2563eb}{0.94}$ | 27.83&nbsp;ms<br>1.02<br>470KB<br>1.33 | 28.99&nbsp;ms<br>1.07<br>617KB<br>1.75 | 🏆&nbsp;10.44&nbsp;ms<br>**0.38**<br>1135KB<br>**3.22** | 27.97&nbsp;ms<br>1.03<br>363KB<br>1.03 | 30.69&nbsp;ms<br>1.13<br>812KB<br>**2.31** | 30.92&nbsp;ms<br>1.14<br>1608KB<br>**4.56** | 32.13&nbsp;ms<br>1.18<br>1515KB<br>**4.30** |
| TxBulkInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;RepoDb | 11.59&nbsp;ms<br>1.00<br>480KB<br>1.00 | 11.29&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>490KB<br>$\color{#d97706}{1.02}$ | 20.73&nbsp;ms<br>1.79<br>6811KB<br>**14.18** | 🏆&nbsp;💾&nbsp;11.26&nbsp;ms<br>0.97<br>478KB<br>0.99 | 92.26&nbsp;ms<br>**7.96**<br>20621KB<br>**42.94** | 18.27&nbsp;ms<br>1.58<br>6805KB<br>**14.17** | 20.21&nbsp;ms<br>1.74<br>3669KB<br>**7.64** | 14.22&nbsp;ms<br>1.23<br>1187KB<br>**2.47** | 35.85&nbsp;ms<br>**3.09**<br>7057KB<br>**14.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;106.07&nbsp;ms<br>1.00<br>1313KB<br>1.00 | 100.08&nbsp;ms<br>$\color{#2563eb}{0.94}$<br>1607KB<br>$\color{#ea580c}{1.22}$ | 109.30&nbsp;ms<br>1.03<br>2270KB<br>1.73 | 119.16&nbsp;ms<br>1.12<br>3691KB<br>**2.81** | 🏆&nbsp;36.18&nbsp;ms<br>**0.34**<br>9093KB<br>**6.92** | 110.94&nbsp;ms<br>1.05<br>2495KB<br>1.90 | 128.96&nbsp;ms<br>1.22<br>4987KB<br>**3.80** | 121.01&nbsp;ms<br>1.14<br>8664KB<br>**6.60** | 141.22&nbsp;ms<br>1.33<br>8853KB<br>**6.74** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;26.07&nbsp;ms<br>1.00<br>263KB<br>1.00 | 27.03&nbsp;ms<br>$\color{#d97706}{1.04}$<br>312KB<br>$\color{#ea580c}{1.18}$ | 28.21&nbsp;ms<br>1.08<br>405KB<br>1.54 | 27.95&nbsp;ms<br>1.07<br>525KB<br>1.99 | 🏆&nbsp;9.36&nbsp;ms<br>**0.36**<br>848KB<br>**3.22** | 26.80&nbsp;ms<br>1.03<br>426KB<br>1.62 | 30.19&nbsp;ms<br>1.16<br>765KB<br>**2.91** | 31.07&nbsp;ms<br>1.19<br>1347KB<br>**5.11** | 33.77&nbsp;ms<br>1.30<br>1230KB<br>**4.67** |

#### PostgreSQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.53&nbsp;ms<br>1.00<br>8.3KB<br>1.00 | 1.56&nbsp;ms<br>$\color{#d97706}{1.02}$<br>9.6KB<br>$\color{#ea580c}{1.16}$ | 💾&nbsp;1.55&nbsp;ms<br>1.02<br>7.4KB<br>0.90 | 1.60&nbsp;ms<br>1.05<br>8.6KB<br>1.04 | 2.03&nbsp;ms<br>1.33<br>57.1KB<br>**6.91** | 1.54&nbsp;ms<br>1.01<br>7.9KB<br>0.96 | 1.62&nbsp;ms<br>1.06<br>11.8KB<br>1.43 | 1.58&nbsp;ms<br>1.03<br>20.4KB<br>**2.47** | 1.64&nbsp;ms<br>1.07<br>19.7KB<br>**2.38** |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 24.37&nbsp;ms<br>1.00<br>316KB<br>1.00 | 💾&nbsp;23.54&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>240KB<br>$\color{#65a30d}{0.76}$ | 22.93&nbsp;ms<br>0.94<br>315KB<br>1.00 | 25.48&nbsp;ms<br>1.05<br>434KB<br>1.37 | 🏆&nbsp;3.81&nbsp;ms<br>**0.16**<br>879KB<br>**2.78** | 23.29&nbsp;ms<br>0.96<br>282KB<br>0.89 | 26.58&nbsp;ms<br>1.09<br>687KB<br>**2.18** | 26.08&nbsp;ms<br>1.07<br>1537KB<br>**4.87** | 29.58&nbsp;ms<br>1.21<br>1522KB<br>**4.82** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;5.19&nbsp;ms<br>1.00<br>340KB<br>1.00 | 5.26&nbsp;ms<br>$\color{#d97706}{1.01}$<br>341KB<br>$\color{#6b7280}{1.00}$ | 17.42&nbsp;ms<br>**3.35**<br>6849KB<br>**20.16** | 6.19&nbsp;ms<br>1.19<br>845KB<br>**2.49** | 47.21&nbsp;ms<br>**9.09**<br>16236KB<br>**47.79** | 17.94&nbsp;ms<br>**3.45**<br>6849KB<br>**20.16** | 23.05&nbsp;ms<br>**4.44**<br>3663KB<br>**10.78** | 11.77&nbsp;ms<br>**2.27**<br>1172KB<br>**3.45** | 28.16&nbsp;ms<br>**5.42**<br>7704KB<br>**22.68** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;114.54&nbsp;ms<br>1.00<br>920KB<br>1.00 | 127.14&nbsp;ms<br>$\color{#ea580c}{1.11}$<br>1263KB<br>$\color{#dc2626}{1.37}$ | 124.99&nbsp;ms<br>1.09<br>1549KB<br>1.68 | 127.14&nbsp;ms<br>1.11<br>2956KB<br>**3.21** | 🏆&nbsp;15.39&nbsp;ms<br>**0.13**<br>4244KB<br>**4.62** | 122.72&nbsp;ms<br>1.07<br>1758KB<br>1.91 | 140.29&nbsp;ms<br>1.22<br>4462KB<br>**4.85** | 139.60&nbsp;ms<br>1.22<br>7541KB<br>**8.20** | 155.67&nbsp;ms<br>1.36<br>8848KB<br>**9.62** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;22.85&nbsp;ms<br>1.00<br>163KB<br>1.00 | 22.98&nbsp;ms<br>$\color{#d97706}{1.01}$<br>212KB<br>$\color{#dc2626}{1.29}$ | 23.27&nbsp;ms<br>1.02<br>260KB<br>1.59 | 24.77&nbsp;ms<br>1.08<br>353KB<br>**2.16** | 🏆&nbsp;3.42&nbsp;ms<br>**0.15**<br>665KB<br>**4.07** | 22.91&nbsp;ms<br>1.00<br>278KB<br>1.70 | 26.50&nbsp;ms<br>1.16<br>643KB<br>**3.93** | 25.81&nbsp;ms<br>1.13<br>1248KB<br>**7.64** | 27.76&nbsp;ms<br>1.22<br>1164KB<br>**7.12** |

### 调用形态对照（读取三态 / 写入两态）

同一个查询或写入，会话形态不同，开销差一档。下表是 PerfHub 最近 3 个完整批的中位（2,000 档，`history-20261217-184450` / `history-20261214-144031` / `history-20261211-111458`，2026-12-17 / 12-14 / 12-11），读取按**每键**折算（单会话 32 键循环按 32 除），写入按**每操作**，括号内为相对 per-op 形态的变化。MySQL / PostgreSQL 的往返时延与池化分配存在批间摆动（同键跨批可差数十个百分点），故本表按三批中位给量级，不承诺单批复现。

| 方言 | per-op（每操作新建会话） | 长会话（单会话 32 键循环） | 池化租还（每操作一租期） |
|---|---:|---:|---:|
| SQLite | 7.1 µs / 2.7KB | 4.2 µs / 0.9KB（−42% / −67%） | 4.0 µs / 0.9KB（−43% / −67%） |
| MySQL | 246.3 µs / 6.3KB | 215.6 µs / 4.3KB（−12% / −32%） | 241.4 µs / 4.4KB（−2% / −30%） |
| PostgreSQL | 214.0 µs / 4.7KB | 218.9 µs / 3.3KB（+2% / −30%） | 187.5 µs / 3.0KB（−12% / −36%） |

| 方言 | Insert per-op | Insert 池化 | Update per-op | Update 池化 | BulkInsert（2,000 行） | BulkInsert 池化 |
|---|---:|---:|---:|---:|---:|---:|
| SQLite | 20.7 µs / 3.1KB | 16.4 µs / 1.1KB（−21% / −65%） | 7.9 µs / 3.1KB | 5.8 µs / 1.0KB（−27% / −68%） | 3.11 ms / 1.72MB | 3.16 ms / 1.72MB（+2% / +0%） |
| MySQL | 4.49 ms / 19.1KB | 4.18 ms / 15.5KB（−7% / −19%） | 235.9 µs / 6.3KB | 220.6 µs / 3.7KB（−6% / −41%） | 13.57 ms / 496KB | 13.37 ms / 508KB（−1% / +2%） |
| PostgreSQL | 1.43 ms / 8.2KB | 1.39 ms / 5.6KB（−3% / −32%） | 1.40 ms / 8.2KB | 1.30 ms / 5.5KB（−7% / −33%） | 5.14 ms / 343KB | 5.19 ms / 347KB（+1% / +1%） |

**多键点读**：同形状的多键读改用 `GetByKeyManyAsync`（SQLite 单参数 `json_each`、PostgreSQL `= ANY(数组)`、MySQL `JSON_TABLE` 键集——8.0.4 以下回退分批 `IN`），比逐键 `GetAsync` 快 5.0 至 7.8 倍、内存低 3.2 至 3.5 倍（`bench/crossbench/ReadManyProbe`，100 / 1000 / 10000 三档，2026-11-05）。

**形态选择判据**：

- 会话寿命跨多个操作（同一请求里多次读写、报表批次）：用长会话，别每操作新建。读取省约四成时延与三分之二内存（SQLite）；写入池化在 2,000 行档跨三方言省 1% 至 27% 时延（SQLite Insert/Update −21%/−27%，MySQL −6%/−7%，PostgreSQL −3%/−7%），两颗 2,000 行 BulkInsert 池化高 1% 至 2%。
- 每请求一会话（Web/服务端的典型形状）：用 `DataSessionPool` 租还，收益与长会话同量级（SQLite 池化 −43% 对长会话 −42%；PostgreSQL 池化 −12% 优于长会话 +2%；MySQL 长会话 −12%、池化 −2%，均优于 per-op），且不需要在业务代码里传会话对象。
- 一次性调用或低频操作：per-op 形态即可，池化只会多一次租还。
- 单次大调用（整批批量插入）：池化不划算，租还开销摊在单次调用上，实测 20,000 行档 SQLite +4%、PostgreSQL 0%、MySQL +3%（池化相对 per-op，最近 3 批中位；2,000 行档为 SQLite +2%、PostgreSQL +1%、MySQL −1%），大调用一律用 per-op。

### 复现

```bash
# 周度全量（横评 + 微基准 + PerfHub + 门禁 + 报告，约 34 分钟，需本机 PG / MySQL 容器）
dotnet run --project tools/PalORM.PerfCli -c Release -- full --with-crossbench
# 只跑横评批
dotnet run --project tools/PalORM.PerfCli -c Release -- crossbench
```

说明：9 组同批同轮，比值只在同一批内可比；跨机绝对值不可比。87 行完整明细（全部 17 操作、两档、三方言，含时延与内存百分比）见 [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md)。PalORM 自身回归（微基准、并发、内存曲线、长稳）由 PerfHub 夹具单独度量，见 [bench/perfhub/README.md](bench/perfhub/README.md)。

## 🚀 快速开始

> `.NET 10`（全部包单目标 `net10.0`）+ SDK 版本由 `global.json` 精确钉住（当前 `10.0.401`），IDE 需支持 Roslyn 源生成器；Native AOT 发布另需约 4 GB 内存（ILC 编译期，非运行时）。

```xml
<PackageReference Include="PalORM.PostgreSql" Version="7.9.0" />   <!-- 或 PalORM.MySql / PalORM.Sqlite -->
<PackageReference Include="PalORM.SourceGen" Version="7.9.0" PrivateAssets="all" />
```

Provider 包自动带入 `PalORM.Core` 与驱动；源生成器须另行引用 `PalORM.SourceGen`（`PrivateAssets="all"` 使它不流向下游）。以下步骤跑通核心路径，完整写法与决策项见[最佳实践](docs/最佳实践.md)。

### 定义实体

```csharp
using PalORM;

[Table("users")]
public partial class User
{
    [Key] public long Id { get; set; }
    [Column("email")] public string Email { get; set; } = "";
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
```

> 非空列遇数据库 NULL 一律响亮失败，不向非空属性注入 null：NRT 开启且声明非空时直接读取，NULL 由驱动抛异常（类型随驱动而异，如 `SqlNullValueException` 或 `InvalidCastException`）；未启用 NRT（`#nullable disable`）的实体由生成代码抛带列名与属性名的 `InvalidOperationException`。可能存 NULL 的列请声明为可空（`string?`）。

### 创建会话

```csharp
using PalORM.PostgreSql;

await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
{
    ConnectionString = "Host=localhost;Username=user;Password=xxx;Database=mydb"
});
```

同一作用域复用一个 `db`（第 3 次同形状操作自动晋升命令复用槽）；启动期可 `PreWarmAsync(options, count: 10)` 预热连接池。

按请求创建会话（Web / API）建议用 `DataSessionPool`：会话、连接、命令复用槽跨请求存活，归还时瞬态状态复位。本机 SQLite 基准（PerfHub 2026-12-06 批）中，池化租还的单键读时延比每操作新建会话低约 46%（6.7 → 3.6 µs），分配低约 61%（2.3 → 0.9 KB）。

```csharp
var pool = DataSessionPool<PostgreSqlProvider>.Create(options, maxIdleSize: 16);

await using var db = await pool.RentAsync();   // DisposeAsync 即归还；池满或池已释放时降级为真实释放并关闭物理连接
```

### 建表、版本化迁移与种子

```csharp
await db.MigrateAsync();                                                                    // 三方言 DDL，幂等；FK 按依赖拓扑序
await db.SeedAsync([new User { Id = 1, Email = "admin@example.com", CreatedAt = DateTime.UtcNow }]);   // 事务内幂等 Upsert
List<string> missing = await db.ValidateSchemaAsync<User>();                                // 对照实体查缺列
```

`MigrateAsync` 是实体全量幂等建表路径；需要可逆版本历史时改用 `MigrationRunner<TProvider>`，两者在同一数据库上互斥（检测到 `__PalORM_Migrations` 时 `MigrateAsync` 抛出明确异常）。把脚本放在 `Migrations/` 前缀下，源生成器会自动收集迁移清单并在 emit 阶段固化 SHA-256 checksum：

```csharp
public static partial class DbMigrations
{
    [SqlFile("Migrations/0001_init.sql")]
    public static partial string Up0001();

    [SqlFile("Migrations/0001_init.down.sql")]
    public static partial string Down0001();
}

var runner = new MigrationRunner<PostgreSqlProvider>(db);
IReadOnlyList<string> applied = await runner.MigrateUpAsync();          // 升序应用全部待执行版本
applied = await runner.MigrateDownAsync("0001_init");                   // 倒序回退到目标版本（"" 或无参表示全部）
IReadOnlyList<string> alter = await new SchemaScriptGenerator<PostgreSqlProvider>(db)
    .GenerateAsync<User>();                                             // 只产出建表/加列/加索引/唯一约束文本，不执行
```

脚本文件名即版本号（`0001_init.sql` → `0001_init`，down 为 `0001_init.down.sql`）；重复执行无副作用，已执行版本 checksum 被篡改或缺失 down 脚本时拒绝并报出版本号；down 只保证结构回退，不保证数据回退。

### CRUD

```csharp
var user  = await db.InsertAsync(new User { Email = "alice@example.com", CreatedAt = DateTime.UtcNow });  // 自增 ID 回填
var alice = await db.GetAsync<User>(user.Id);                                                             // 单键直查
var all   = await db.From<User>().Where($"email LIKE {"%@example.com%"}").ToListAsync();

alice.Email = "new@example.com";
await db.UpdateAsync(alice);            // 乐观锁实体自动校验版本，冲突抛 ConcurrencyConflictException
await db.SaveAsync(alice);              // 默认主键走 Insert，非默认主键单行 UPSERT（[ConcurrencyCheck] 实体抛 NotSupportedException）
await db.DeleteAsync<User>(alice.Id);   // 软删实体自动转 UPDATE
```

**单键直查用 `GetAsync`**：同口径比 `From<T>().Where(Id==x).FirstOrDefaultAsync()` 省约 880 B/操作、快 25~30%。

### 事务结果

`WithTransactionResult<T>` 把回调失败、提交失败与回滚失败分成四态，不再靠异常类型猜提交阶段结果：

```csharp
TransactionResult<long> result = await db.WithTransactionResult(async ct =>
{
    User saved = await db.InsertAsync(new User { Email = "bob@example.com", CreatedAt = DateTime.UtcNow }, ct);
    return saved.Id;
});

switch (result.Outcome)
{
    case TransactionOutcome.Committed:       // result.Value 为回调返回值，Error 为 null
        break;
    case TransactionOutcome.CallbackFailed:  // 回调抛出且已回滚；Error 为回调异常
        break;
    case TransactionOutcome.CommitFailed:    // 提交阶段失败；回滚成功或服务端事务已终结
        break;
    case TransactionOutcome.RolledBack:      // 回调或提交失败后回滚也失败，服务端状态未知，需人工核对
        break;
}
```

调用方取消仍抛出 `OperationCanceledException`；提交成功后本地回填失败保留 `PalORM.CommittedWithPostCommitFailure` 标记并抛出，不折进四态。

### 编译查询（重复形状）

```csharp
using var plan = db.Compile<User>(
    """SELECT "Id", "email" FROM "users" WHERE "Id" = @p0""", "@p0");
var user = (await plan.ExecuteAsync([userId]))[0];
```

计划把 SQL 与参数模板固定为会话级对象，重复执行只写参数值并复用命令。本机 SQLite 的 BDN 基准（2026-10-31）中，单行查询比优化后的 Fluent 路径快 22.6%、分配低 29.8%。SQL 逐字执行，默认过滤不适用；参数运行时类型须稳定，计划须在会话释放前 `Dispose`。

### 批量操作

```csharp
await db.BulkInsertAsync(users);                 // PG Binary COPY / MySQL BulkCopy 或多值 INSERT / SQLite 行预编译（不回填主键）
await db.BulkUpdateAsync(users);                 // 乐观锁实体：版本化单语句（PG UNNEST / MySQL JOIN VALUES ROW；回退时 PG/MySQL 走 DbBatch，SQLite 逐条）
await db.BulkUpdateSetBasedAsync(users);         // 单语句多行 SET（PG 优先 UNNEST 数组、FROM VALUES 为回退；MySQL 8.0.19+ JOIN VALUES ROW，低版本 CASE WHEN）
await db.BulkDeleteAsync<User, long>(keyList);   // PG = ANY / SQLite json_each / MySQL JSON_TABLE（旧版回退 IN 分批）
await db.BulkMergeAsync(users);                  // 多行 UPSERT
```

`BulkInsertAsync` 走各方言最快的写入形态，不返回自增主键，需要回填时用 `BulkInsertReturningAsync`。`BulkMergeAsync` 的默认键新行在 PG/SQLite 走多行 `INSERT ... RETURNING` 批量回填、MySQL 逐条，`[ConcurrencyCheck]` 实体维持逐条。

## 🔧 配置

> 三预设起步（Development / Production / Testing），30 项配置按需覆盖；连接串自动调优只补默认。全量项见 [docs/配置参考.md](docs/配置参考.md)。

```csharp
var dev  = DbOptions.Development(connectionString);            // 开发环境
var prod = DbOptions.Production(connectionString, readConn);  // 生产（含连接池 + 读写分离）
var test = DbOptions.Testing(connectionString);               // 测试（零重试 + 短超时）
var env  = DbOptions.FromEnvironment("PALORM_CONNECTION");    // 环境变量（Docker/K8s 友好）
```

`FromEnvironment` 读取 `PALORM_*` 环境变量（`PALORM_CONNECTION` 必需），组装后自动 `Validate()`；全量清单见 [docs/配置参考.md](docs/配置参考.md)。

## 数据库兼容性

| 数据库     | 已验证版本                    | 驱动                                   | 硬门槛                                                                     |
| ---------- | ----------------------------- | -------------------------------------- | -------------------------------------------------------------------------- |
| PostgreSQL | **18.6**（CI `postgres:18`）  | Npgsql 11.0.0                          | 未设；源码不做版本探测，实际下限由所用语法决定（Binary COPY、JSONB `->>`、`pg_advisory_xact_lock`） |
| MySQL      | **8.4.11**（CI `mysql:8.4`）  | MySqlConnector 3.0.0                   | **8.0.19**（`UPDATE JOIN VALUES ROW`）；更低版本回退 `CASE WHEN`，代码兼容 5.7 版本串 |
| SQLite     | **3.54.1**（SQLite3MC 2.8.0） | Microsoft.Data.Sqlite.Core 11.0.1      | **3.35+**（`INSERT ... RETURNING`，代码无条件声明支持）；批删 `json_each` 走运行时探针，不可用即回退 `IN` |

> 已验证版本为 CI 实测。MySQL 8.0.19 与 SQLite 3.35 是源码可查的语法分支；SQLite `json_each` 与 MySQL `JSON_TABLE`（8.0.4+）走运行时引擎能力探测，不可用即回退；PostgreSQL 不做版本校验。

## 🗂️ 仓库结构

```text
Pal.ORM/
├── src/                                  # 产品代码（5 个 NuGet 包 + 共享源）
│   ├── PalORM.Core/                      # 运行时：会话、查询构建、批量、事务、池
│   ├── PalORM.SourceGen/                 # 分析器与源生成器（PALORM001-067）
│   ├── PalORM.Sqlite/                    # 三方言驱动适配
│   ├── PalORM.PostgreSql/
│   ├── PalORM.MySql/
│   ├── PalORM.Testing/                   # 内部测试工程（故障注入连接/命令；IsPackable=false 不打包）
│   └── Shared/                           # 多项目共享源
├── test/                                 # 测试按执行环境分层
│   ├── PalORM.SourceGen.Tests/           # Roslyn 宿主：词法矩阵、fuzz、诊断覆盖、对抗
│   ├── PalORM.Core.Tests/                # SQLite 内存库：边界、护栏、并发、故障注入
│   ├── PalORM.Integration.Tests/         # PG/MySQL 真库：契约、差分、方言、批量
│   ├── Adversarial/                      # 项目级对抗标准
│   ├── PalORM.AotTest/                   # Native AOT 冒烟（含 .Pg/.MySql 与 AotModels）
│   └── PalORM.PackageConsumer.Aot/       # 打包消费端 AOT 验证
├── bench/                                # 基准与基线
│   ├── PalORM.PerfHub/                   # 回归基准（12 维门禁）
│   ├── crossbench/                       # 9 库 × 3 方言 × 17 操作横评
│   ├── PalORM.Benchmarks/                # BenchmarkDotNet 套件
│   └── baselines/                        # 门禁消费的数据：计数、覆盖率、API、变异规则
├── tools/                                # 性能与代码生成工具
│   ├── PalORM.PerfCli/                   # 性能报告生成
│   ├── PalORM.PerfGate/                  # 表格与门禁产物生成
│   ├── PalORM.Scaffold/                  # 数据库反向工程
│   └── AotProbe/                         # AOT 兼容性探针
├── scripts/                              # 门禁与工具脚本（file-based C#）
├── docs/                                 # 规范、设计、审计报告
│   ├── adr/                              # 架构决策记录
│   ├── perf/                             # 性能方法与账本
│   └── review/                           # 审计与评审记录
├── .github/workflows/                    # CI：verify、release、nightly、mutation 等
├── .githooks/pre-commit                  # 本地十三段门禁
├── Directory.Build.props / .targets      # 版本真源与构建约定
├── Directory.Packages.props              # 中央包版本
├── .editorconfig                         # 分析器严重度（最高规范真源）
├── PalORM.slnx / PalORM.ci.slnf          # 解决方案与 CI 构建过滤
├── PalORM.mutation.slnx                  # 变异测试解决方案
├── CONTRIBUTING.md / CHANGELOG.md        # 贡献指南与变更日志
├── AGENTS.md                             # AI 协作规范
└── README.md / README.en.md              # 项目说明（中/英）
```

> 仅列 git 跟踪的关键结构；AotModels 变体、bench 运行产物、本地生成物（`architecture/` 等）不展开。三套对抗测试可用 `dotnet run --file scripts/run-adversarial.cs` 一次跑完；Integration 默认 SQLite-only，加 `--with-external` 跑 PG/MySQL 全量。

## 🤝 贡献

欢迎 issue 与 PR；提交前保持 0 警告（`TreatWarningsAsErrors`），性能改动附前后对比。流程见 [CONTRIBUTING.md](CONTRIBUTING.md)。

## 💬 社区

<div align="center">

<img src="docs/qq-group.jpg" width="260" alt="QQ 群二维码：C#/.NET 新技术交流群（群号 1125599744）">

**C#/.NET 新技术交流群**（群号 **1125599744**）

</div>

## 🤖 AI 代码声明

本项目的全部代码均由 AI 生成。

这是一个实验性质项目，不建议在生产环境使用。

## 📄 许可证

[Apache-2.0](LICENSE)

许可按发布版本划分，不按代码引入时间划分：

- v6.7.0 及更早的已发布版本：AGPL-3.0-only（已发布的授权不因后续换证而撤销）
- v6.8.0（2026-10-26）及以后的已发布版本：Apache-2.0（覆盖该版本的全部源码，含 6.7 之前继承的代码）

仓库当前全部源码以 Apache-2.0 授权。
