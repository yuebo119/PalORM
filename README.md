<div align="center">

# PalORM

**面向 Native AOT 的 .NET 10 微 ORM：实体 CRUD 编译时生成，运行时零反射**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/PalORM.Core)](https://www.nuget.org/packages/PalORM.Core)
[![CI](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

[![Native AOT](https://img.shields.io/badge/Native_AOT-3_dialects_verified-512BD4)](docs/AOT部署指南.md)
[![Diagnostics](https://img.shields.io/badge/Compile--time_diagnostics-54_rules-512BD4)](docs/API参考.md)
[![Dialects](https://img.shields.io/badge/Dialects-PostgreSQL_·_MySQL_·_SQLite-512BD4)](#数据库兼容性)

简体中文 | [English](README.en.md)

*AOT 原生、编译期可验证、SQL 可控的微 ORM*

</div>

Roslyn 源生成器在编译期产出实体 CRUD 的 SQL、参数绑定、对象映射与迁移 DDL，运行时零反射、零 IL Emit；链式查询的 SQL 在运行期按形状构建（仍参数化，仍零反射）。支持 PostgreSQL / MySQL / SQLite 三方言，多租户、乐观锁、软删除、审计、咨询锁等企业级特性开箱即用。

---

深度文档：[最佳实践](docs/最佳实践.md) · [功能特性](docs/功能特性.md) · [API 参考](docs/API参考.md) · [配置参考](docs/配置参考.md) · [AOT 部署指南](docs/AOT部署指南.md) · [架构设计](docs/架构设计.md) · [性能基准规范](docs/性能基准规范.md) · [编码规范](docs/编码规范.md) · [发布规范](docs/发布规范.md) · [升级指南](docs/升级指南.md) · [ADR](docs/adr/) · [贡献指南](CONTRIBUTING.md) · [变更日志](CHANGELOG.md)

---

## ✨ 特性

- **编译期生成**：Roslyn 源生成器为每个 `[Table]` 实体生成 RowFactory、CommandFactory 与三方言 Migration DDL，为 `[Projection]` DTO 生成物化委托，运行时零反射、零 IL Emit。
- **编译期安全网**：54 条 Roslyn 诊断覆盖缺主键、租户列可空绕过隔离、乐观锁基线为 0、循环内 N+1 等形态。缺主键与租户列两项为 Error 级默认阻断，N+1 与乐观锁基线为 Warning 级（本项目开启 `TreatWarningsAsErrors`，构建期同样拦截）；除生成器跳过实体（无位置）与大文件降级提示（只到文件级）2 条外均可定位到声明或 `.sql` 出错行列（PALORM061/062）。
- **全链路 Native AOT**：SQLite / PostgreSQL / MySQL 三方言 AOT 发布与原生运行全部通过，消费方不需要 TrimmerRootAssembly。
- **基准级性能**：单行 CRUD 与 ADO.NET 手写基准同量级，批量写按方言自动选择 PG Binary COPY、MySQL LOAD DATA、SQLite 行预编译与 json_each 批删，Web 一请求一会话形态内置会话池。
- **企业级横切**：多租户列隔离、乐观锁、软删除、审计拦截器、读写分离、咨询锁、弹性重试与熔断开箱即用。
- **SQL 资产编译期管理**：`[SqlFile]` 嵌入并校验 .sql，`[SqlTemplate]` 把插值 SQL 常量化，AutoTagging（`PalORMAutoTagging=true` opt-in）自动注入“文件:行号 成员”定位注释。
- **运维与可观测**：健康检查、跨方言统一异常族、OpenTelemetry tracing 与 metrics 内置。
- **方言专属能力**：PG 的 UNNEST、咨询锁、LISTEN/NOTIFY、pgvector 文本边界（`VectorText` + `::vector` cast）与 JSONB 路径查询，MySQL 的 local_infile 降级与 UPDATE JOIN，SQLite 的驱动层 AES-256 静态加密与 PRAGMA 自动调优。
- **Schema 与种子**：`MigrateAsync` 按外键拓扑序执行三方言 DDL，`SeedAsync` 事务内幂等种子，`ValidateSchemaAsync` 对照实体返回缺失列。
- **零依赖核心**：PalORM.Core 无第三方运行时依赖，代码只用 BCL、ADO.NET 抽象与共享框架内的日志抽象；构建期仅 SourceLink 与 SonarAnalyzer（均为 `PrivateAssets=all`，不进消费方依赖）。

## 🆚 与主流 ORM 对比

> 版本（2026-12-08 核对）：PalORM 7.3.0 · Dapper 2.1.100 + Dapper.AOT 1.1.0 · EF Core 10.0.15 · RepoDb 1.17.1。

| 特性                    | **PalORM**                                                      | Dapper                                                               | EF Core                                                         | RepoDb                                       |
| ----------------------- |:---------------------------------------------------------------:|:--------------------------------------------------------------------:|:---------------------------------------------------------------:|:--------------------------------------------:|
| **AOT 与生成时机**      | ✓ 实体 CRUD 的 SQL / 参数绑定 / 映射 / DDL 全部编译期生成；链式查询运行期构建 SQL，运行时零反射 | △ 手写 SQL；Dapper.AOT 可选（拦截器式源生成）                        | △ 运行时表达式树 + 模型构建；AOT 须 Compiled Model + 预编译查询 | △ 运行时反射 + 表达式编译，AOT 靠裁剪注解    |
| **编译时类型诊断**      | ✓ 54 条（49 分析器 + 5 生成器），可跳转声明或 .sql 行列        | ❌ 运行时失败                                                         | △ 迁移检查（设计时）                                            | ❌ 运行时失败                                 |
| **SQL 注入面**          | △ 主查询族统一 `FormattableString`；`Compile<T>(string sql)`、`Raw(string)`、`UnsafeWindowOver` 为显式裸串入口      | △ `string` + 匿名对象参数（反射绑定）                                | △ LINQ 参数化，`FromSqlRaw` 存裸串形态                          | △ 值进运行时表达式树                         |
| **查询书写范式**        | ✓ 链式构建器（SQL 显式可见）+ `FormattableString`               | △ 手写 SQL                                                           | ✓ LINQ 强类型翻译                                               | △ QueryBuilder                               |
| **三方言批量策略**      | ✓ COPY / BulkCopy / 行预编译 / `= ANY`；键集按方言参数上限分批（查询 `WhereIn` 超 500 值自动分段）  | ❌ 手写多值 SQL 与 IN 拼串                                            | △ 按 Provider 而异                                              | △ Bulk 扩展包覆盖 17 个 Provider，无自动分批 |
| **单语句多行 UPDATE**   | ✓ FROM VALUES / JOIN VALUES ROW / CASE WHEN                     | ❌                                                                    | ❌ `ExecuteUpdate` 仅按 WHERE 单值                               | ❌                                            |
| **批量 UPSERT**         | ✓ `BulkMergeAsync`（冲突更新限定本租户）                        | ❌ 手写                                                               | ❌ 需 raw SQL                                                    | △ `Merge` 在核心包                           |
| **乐观锁**              | ✓ `[ConcurrencyCheck]`；批量走版本化单语句                      | ❌ 手写                                                               | ✓ `RowVersion` 自动                                             | ❌ 手写                                       |
| **软删除**              | ✓ `[SoftDelete]` 自动过滤（批量删转 UPDATE）                    | ❌                                                                    | ✓ 全局过滤器                                                    | ❌                                            |
| **多租户隔离**          | ✓ `[TenantAware]` 编译期列隔离 + 跨租户写入护栏                 | ❌                                                                    | △ 需手动实现                                                    | ❌                                            |
| **Schema 迁移**         | ✓ `MigrateAsync`（外键拓扑序 + 竞态容错）                       | ❌ 无迁移系统                                                         | ✓ Migrations（最全）                                            | ❌                                            |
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

| 选型维度             | PalORM 7.3.0                                                                    | Dapper.AOT 1.1.0                                                                    | RepoDb 1.17.1                                              | EF Core 10.0.15                                      | FreeSql 3.5.312                                                                  |
| -------------------- | ------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------- | ---------------------------------------------------------- | --------------------------------------------------- | -------------------------------------------------------------------------------- |
| **实现路线**         | 实体 CRUD 编译期源生成，链式查询运行期构建；运行时零反射                          | 源生成 + 拦截器替换调用点                                                           | 运行时表达式树，AOT 下解释执行                             | 运行时表达式树编译 + 模型构建                       | 运行时反射，无 AOT 适配                                                          |
| **AOT 支持程度**     | ✅ **完全支持**：三方言发布通过，零 IL 告警，5 平台 CI 矩阵                        | 🟦 **高**：核心 API 生成实现，须显式启用                                             | 🟨 **中**：常规实体与 LINQ 可用                             | 🟧 **低**：Compiled Model + 预编译查询，实验性       | 🟥 **不支持**：零注解、无 AOT CI，默认发布 9 项中 7 项失败                        |
| **缺陷与失败模式**   | 多数不支持形态编译期诊断；`BulkUpdateSetBasedAsync`+`[ConcurrencyCheck]` 仅 Warning，`WhereJson` 非 PG 与 SQLite `ForUpdate/ForShare` 等在运行期抛 `NotSupportedException` | 未覆盖 API 回退反射（不安全）；Contrib 与非泛型 `typeof` 不支持；拦截器配错静默失效 | dynamic / Expando 标注不安全；仅 SQLite 冒烟；解释执行降速 | 预编译查询与模型须手写并随模型维护；能力为 JIT 子集 | 须 TrimmerRootAssembly 保根；开分析器 212 条 IL 警告；执行期崩溃（构造函数被裁） |
| **AOT 下性能**       | AOT 无分层编译与动态 PGO，稳态吞吐与 JIT 存在部署形态差异；跨形态只比同批同形态比值 | 绕开反射，官方定位 AOT 安全                                                         | 单查询高于 JIT                                             | 依赖预编译，无性能承诺                              | 解释降级 + 首次元数据构建成本                                                    |
| **集成约束**         | `[Table]` / `[Projection]` 注解 + 公共无参构造；生成器随包分发                  | 存量调用零改写；显式 opt-in；TypeHandler 声明式注册                                 | 开箱即用；AOT 下规避动态 API                               | 须预编译查询 + Compiled Model                       | 须 TrimmerRootAssembly + 逐项原生冒烟                                            |
| **逃生舱与功能边界** | `FormattableString` / `[SqlFile]` 是 AOT 安全出口；无动态实体、无完整 LINQ 翻译 | 未覆盖调用只能改写形态；与主包允许细微行为差异                                      | 无安全出口；JIT 下 API 面宽，22 个 Provider                | 无逃生舱承诺；JIT 功能最全                          | 无逃生舱；功能面最广，AOT 责任在使用方                                           |

> 色标（AOT 下）：✅ 完全支持 · 🟦 高（有缺陷）· 🟨 中 · 🟧 低 · 🟥 不支持

## 📊 性能

> **测试环境**：AMD Ryzen 9 8945HX · Windows 10 22H2 · .NET 11 GA（历史批次采集环境；`net10.0` 分支未重录性能数据，跨运行时绝对值不可比）· SQLite 临时文件库（WAL + 2 MB cache + mmap，7.2.0 起默认）· PostgreSQL 18.6 / MySQL 8.4.11 本机容器。
>
> **数据来源**：9 组同批同轮采集，2026-12-06，批次 `crossbench-20261206-152602.json`（783/783 测量点，缺 0）；PalORM 列代码基线 7.2.0（7.3.0 未改热路径，未重跑）。9 组为 PalORM / Dapper / Dapper.AOT / linq2db / EF Core / SqlSugar / FreeSql / RepoDb 与 ADO.NET 手写 SQL（基准），各用生态惯用写法。完整报告见 [性能全量报告-2026-12-06.md](docs/性能全量报告-2026-12-06.md)，图表见 [横评图表-20261206.html](docs/perf/横评图表-20261206.html)。

### 总览

9 组 × 三方言 × 两档（2000 / 20000）× 17 操作（事务仅最小档）= **87 格**，每操作两遍反序取平均；所有倍数以同批 ADO.NET 手写 SQL 为基准 1.00，小于 1 为更快。

| 组 | 胜场 /87 | 时延中位比 | 内存中位比 |
|---|---:|---:|---:|
| ADO | — | 1.00 | 1.00 |
| PalORM | 30 | 1.00 | 1.00 |
| Dapper.AOT | 6 | 1.08 | 1.15 |
| RepoDb | 5 | 1.16 | 1.52 |
| EF Core | 8 | 3.30 | 8.78 |
| Dapper | 5 | 1.10 | 1.69 |
| FreeSql | 0 | 1.43 | 1.98 |
| linq2db | 0 | 1.41 | 3.02 |
| SqlSugar | 1 | 2.16 | 3.52 |

- **PalORM**：胜场 30/87（34%），时延中位比 **1.00**（全距 0.45 ~ 1.16），内存中位比 **1.00**，无 1.5 倍以上的劣化格。单行读写与批量写与 ADO 地板持平；PG 批删 0.45 倍（json_each 形态）、MySQL 批量插入 0.49 倍、PG 批量 UPSERT 0.52 倍（UNNEST 形态）。
- **最大离群**：SqlSugar UpsertBatch（SQLite 112.1 倍、107.4 倍）、EF Core 单条 Insert（SQLite 66.5 倍、64.1 倍，每操作 DbContext 形态）。

### 操作对照（时延 [倍数] 与内存 [相对基准]，颜色同百分比六档）

> 🏆 = 时延最快组 · 💾 = 内存最省组（均含 ADO 基准）

#### SQLite（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 7.5&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 🏆&nbsp;6.2&nbsp;µs<br>$\color{#65a30d}{0.81}$<br>2.5KB<br>$\color{#ea580c}{1.18}$ | 💾&nbsp;6.8&nbsp;µs<br>0.89<br>2.0KB<br>0.97 | 16.6&nbsp;µs<br>**2.20**<br>4.5KB<br>**2.13** | 136.9&nbsp;µs<br>**18.13**<br>49.2KB<br>**23.31** | 10.2&nbsp;µs<br>1.34<br>2.8KB<br>1.34 | 33.4&nbsp;µs<br>**4.42**<br>10.2KB<br>**4.84** | 17.5&nbsp;µs<br>**2.32**<br>6.4KB<br>**3.02** | 86.8&nbsp;µs<br>**11.50**<br>30.0KB<br>**14.23** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;6.2&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 6.2&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.5KB<br>$\color{#ea580c}{1.18}$ | 💾&nbsp;6.8&nbsp;µs<br>1.11<br>2.0KB<br>0.97 | 8.6&nbsp;µs<br>1.39<br>4.4KB<br>**2.07** | 80.0&nbsp;µs<br>**13.02**<br>48.9KB<br>**23.16** | 7.0&nbsp;µs<br>1.14<br>2.8KB<br>1.33 | 31.1&nbsp;µs<br>**5.07**<br>10.4KB<br>**4.92** | 16.3&nbsp;µs<br>**2.65**<br>6.4KB<br>**3.02** | 74.7&nbsp;µs<br>**12.15**<br>29.8KB<br>**14.13** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.07&nbsp;ms<br>1.00<br>309KB<br>1.00 | 🏆&nbsp;💾&nbsp;971.5&nbsp;µs<br>$\color{#2563eb}{0.91}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.08<br>356KB<br>1.15 | 1.19&nbsp;ms<br>1.12<br>372KB<br>1.21 | 1.39&nbsp;ms<br>1.30<br>728KB<br>**2.36** | 1.42&nbsp;ms<br>1.33<br>513KB<br>1.66 | 1.41&nbsp;ms<br>1.32<br>314KB<br>1.02 | 1.39&nbsp;ms<br>1.30<br>311KB<br>1.01 | 3.22&nbsp;ms<br>**3.02**<br>580KB<br>1.88 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 9.42&nbsp;ms<br>1.00<br>3339KB<br>1.00 | 🏆&nbsp;💾&nbsp;9.32&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2982KB<br>$\color{#65a30d}{0.89}$ | 10.94&nbsp;ms<br>1.16<br>3812KB<br>1.14 | 11.22&nbsp;ms<br>1.19<br>3969KB<br>1.19 | 13.93&nbsp;ms<br>1.48<br>7143KB<br>**2.14** | 13.53&nbsp;ms<br>1.44<br>5382KB<br>1.61 | 13.39&nbsp;ms<br>1.42<br>3353KB<br>1.00 | 13.08&nbsp;ms<br>1.39<br>3349KB<br>1.00 | 29.64&nbsp;ms<br>**3.15**<br>5910KB<br>1.77 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;983.1&nbsp;µs<br>1.00<br>308KB<br>1.00 | 💾&nbsp;989.0&nbsp;µs<br>$\color{#d97706}{1.01}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.17<br>356KB<br>1.15 | 1.18&nbsp;ms<br>1.20<br>372KB<br>1.21 | 1.34&nbsp;ms<br>1.36<br>728KB<br>**2.36** | 1.41&nbsp;ms<br>1.44<br>513KB<br>1.66 | 1.41&nbsp;ms<br>1.43<br>314KB<br>1.02 | 1.35&nbsp;ms<br>1.37<br>311KB<br>1.01 | 3.18&nbsp;ms<br>**3.23**<br>579KB<br>1.88 |
| QueryAll | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 9.43&nbsp;ms<br>1.00<br>3339KB<br>1.00 | 🏆&nbsp;💾&nbsp;9.30&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2983KB<br>$\color{#65a30d}{0.89}$ | 10.92&nbsp;ms<br>1.16<br>3811KB<br>1.14 | 11.28&nbsp;ms<br>1.20<br>3970KB<br>1.19 | 13.33&nbsp;ms<br>1.41<br>7142KB<br>**2.14** | 13.49&nbsp;ms<br>1.43<br>5382KB<br>1.61 | 13.27&nbsp;ms<br>1.41<br>3353KB<br>1.00 | 13.37&nbsp;ms<br>1.42<br>3349KB<br>1.00 | 30.14&nbsp;ms<br>**3.20**<br>5911KB<br>1.77 |
| Insert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;17.6&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 18.9&nbsp;µs<br>$\color{#d97706}{1.07}$<br>3.1KB<br>$\color{#ea580c}{1.10}$ | 19.2&nbsp;µs<br>1.09<br>2.8KB<br>1.02 | 20.1&nbsp;µs<br>1.14<br>3.0KB<br>1.10 | 1.13&nbsp;ms<br>**64.14**<br>58.0KB<br>**20.91** | 18.6&nbsp;µs<br>1.05<br>3.5KB<br>1.28 | 32.5&nbsp;µs<br>1.84<br>5.7KB<br>**2.06** | 1.12&nbsp;ms<br>**63.37**<br>22.3KB<br>**8.04** | 1.12&nbsp;ms<br>**63.41**<br>17.8KB<br>**6.42** |
| Insert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 17.6&nbsp;µs<br>1.00<br>2.9KB<br>1.00 | 🏆&nbsp;17.5&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>3.0KB<br>$\color{#d97706}{1.06}$ | 💾&nbsp;18.0&nbsp;µs<br>1.03<br>2.8KB<br>0.99 | 19.4&nbsp;µs<br>1.11<br>3.0KB<br>1.04 | 1.17&nbsp;ms<br>**66.52**<br>55.2KB<br>**19.15** | 18.2&nbsp;µs<br>1.04<br>3.6KB<br>1.26 | 30.5&nbsp;µs<br>1.74<br>5.7KB<br>1.98 | 1.09&nbsp;ms<br>**62.19**<br>19.4KB<br>**6.74** | 1.11&nbsp;ms<br>**63.05**<br>15.0KB<br>**5.19** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;7.5&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 7.5&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>3.0KB<br>$\color{#ea580c}{1.20}$ | 7.9&nbsp;µs<br>1.05<br>2.8KB<br>1.11 | 9.4&nbsp;µs<br>1.25<br>4.1KB<br>1.62 | 84.5&nbsp;µs<br>**11.19**<br>52.5KB<br>**20.87** | 8.1&nbsp;µs<br>1.07<br>3.3KB<br>1.30 | 20.7&nbsp;µs<br>**2.74**<br>7.4KB<br>**2.94** | 14.8&nbsp;µs<br>1.97<br>19.7KB<br>**7.84** | 33.8&nbsp;µs<br>**4.47**<br>14.5KB<br>**5.78** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;8.2&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 🏆&nbsp;7.3&nbsp;µs<br>$\color{#65a30d}{0.89}$<br>3.0KB<br>$\color{#ea580c}{1.20}$ | 7.8&nbsp;µs<br>0.95<br>2.8KB<br>1.11 | 9.3&nbsp;µs<br>1.13<br>4.1KB<br>1.62 | 85.0&nbsp;µs<br>**10.30**<br>52.5KB<br>**20.85** | 8.2&nbsp;µs<br>0.99<br>3.3KB<br>1.30 | 23.1&nbsp;µs<br>**2.79**<br>7.4KB<br>**2.94** | 16.1&nbsp;µs<br>1.95<br>19.8KB<br>**7.84** | 35.5&nbsp;µs<br>**4.30**<br>14.6KB<br>**5.78** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.52&nbsp;ms<br>1.00<br>1764KB<br>1.00 | 🏆&nbsp;2.49&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>1758KB<br>$\color{#6b7280}{1.00}$ | 4.09&nbsp;ms<br>1.62<br>4353KB<br>**2.47** | 16.99&nbsp;ms<br>**6.74**<br>2706KB<br>1.53 | 22.10&nbsp;ms<br>**8.77**<br>17808KB<br>**10.09** | 4.14&nbsp;ms<br>1.64<br>4360KB<br>**2.47** | 9.92&nbsp;ms<br>**3.94**<br>6646KB<br>**3.77** | 💾&nbsp;4.91&nbsp;ms<br>1.95<br>1275KB<br>0.72 | 6.99&nbsp;ms<br>**2.77**<br>4508KB<br>**2.56** |
| BulkInsert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 26.89&nbsp;ms<br>1.00<br>17563KB<br>1.00 | 🏆&nbsp;26.83&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>17563KB<br>$\color{#6b7280}{1.00}$ | 43.56&nbsp;ms<br>1.62<br>43525KB<br>**2.48** | 163.08&nbsp;ms<br>**6.07**<br>26720KB<br>1.52 | 251.57&nbsp;ms<br>**9.36**<br>177479KB<br>**10.11** | 44.17&nbsp;ms<br>1.64<br>43531KB<br>**2.48** | 123.07&nbsp;ms<br>**4.58**<br>67660KB<br>**3.85** | 💾&nbsp;51.91&nbsp;ms<br>1.93<br>11155KB<br>0.64 | 81.19&nbsp;ms<br>**3.02**<br>45952KB<br>**2.62** |
| BulkUpdate | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.28&nbsp;ms<br>1.00<br>1734KB<br>1.00 | 2.39&nbsp;ms<br>$\color{#d97706}{1.05}$<br>1736KB<br>$\color{#6b7280}{1.00}$ | 8.27&nbsp;ms<br>**3.63**<br>5640KB<br>**3.25** | 6.96&nbsp;ms<br>**3.05**<br>5307KB<br>**3.06** | 26.36&nbsp;ms<br>**11.56**<br>18430KB<br>**10.63** | 8.77&nbsp;ms<br>**3.85**<br>6501KB<br>**3.75** | 13.69&nbsp;ms<br>**6.01**<br>7201KB<br>**4.15** | 20.94&nbsp;ms<br>**9.18**<br>39441KB<br>**22.74** | 5.60&nbsp;ms<br>**2.46**<br>4501KB<br>**2.60** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;24.00&nbsp;ms<br>1.00<br>17396KB<br>1.00 | 24.93&nbsp;ms<br>$\color{#d97706}{1.04}$<br>17399KB<br>$\color{#6b7280}{1.00}$ | 86.85&nbsp;ms<br>**3.62**<br>56470KB<br>**3.25** | 70.40&nbsp;ms<br>**2.93**<br>53089KB<br>**3.05** | 313.48&nbsp;ms<br>**13.06**<br>183723KB<br>**10.56** | 86.88&nbsp;ms<br>**3.62**<br>65066KB<br>**3.74** | 132.10&nbsp;ms<br>**5.50**<br>75108KB<br>**4.32** | 203.14&nbsp;ms<br>**8.46**<br>394447KB<br>**22.67** | 72.85&nbsp;ms<br>**3.04**<br>45843KB<br>**2.64** |
| BulkDelete | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;770.0&nbsp;µs<br>1.00<br>197KB<br>1.00 | 💾&nbsp;773.5&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>104KB<br>$\color{#16a34a}{0.53}$ | 22.21&nbsp;ms<br>**28.84**<br>1600KB<br>**8.12** | 19.72&nbsp;ms<br>**25.61**<br>3197KB<br>**16.23** | 11.21&nbsp;ms<br>**14.56**<br>2520KB<br>**12.80** | 22.20&nbsp;ms<br>**28.83**<br>1601KB<br>**8.13** | 1.57&nbsp;ms<br>**2.04**<br>569KB<br>**2.89** | 2.51&nbsp;ms<br>**3.26**<br>271KB<br>1.37 | 2.35&nbsp;ms<br>**3.05**<br>353KB<br>1.79 |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 8.25&nbsp;ms<br>1.00<br>2075KB<br>1.00 | 🏆&nbsp;💾&nbsp;8.14&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>1095KB<br>$\color{#16a34a}{0.53}$ | 219.47&nbsp;ms<br>**26.60**<br>15974KB<br>**7.70** | 193.12&nbsp;ms<br>**23.40**<br>31005KB<br>**14.94** | 114.00&nbsp;ms<br>**13.82**<br>25166KB<br>**12.13** | 220.49&nbsp;ms<br>**26.72**<br>15979KB<br>**7.70** | 17.74&nbsp;ms<br>**2.15**<br>6094KB<br>**2.94** | 15.53&nbsp;ms<br>1.88<br>2787KB<br>1.34 | 34.80&nbsp;ms<br>**4.22**<br>4334KB<br>**2.09** |
| UpsertBatch | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.29&nbsp;ms<br>1.00<br>1735KB<br>1.00 | 2.45&nbsp;ms<br>$\color{#d97706}{1.07}$<br>1737KB<br>$\color{#6b7280}{1.00}$ | 108.68&nbsp;ms<br>**47.49**<br>8153KB<br>**4.70** | 17.50&nbsp;ms<br>**7.65**<br>11868KB<br>**6.84** | 18.95&nbsp;ms<br>**8.28**<br>5500KB<br>**3.17** | 3.88&nbsp;ms<br>1.69<br>4333KB<br>**2.50** | 3.72&nbsp;ms<br>1.62<br>2556KB<br>1.47 | 20.70&nbsp;ms<br>**9.05**<br>43784KB<br>**25.23** | 256.52&nbsp;ms<br>**112.08**<br>225151KB<br>**129.76** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;24.48&nbsp;ms<br>1.00<br>17397KB<br>1.00 | 26.58&nbsp;ms<br>$\color{#d97706}{1.09}$<br>17404KB<br>$\color{#6b7280}{1.00}$ | 1.04&nbsp;s<br>**42.56**<br>81439KB<br>**4.68** | 172.06&nbsp;ms<br>**7.03**<br>118732KB<br>**6.82** | 1.49&nbsp;s<br>**61.03**<br>58682KB<br>**3.37** | 43.95&nbsp;ms<br>1.80<br>43385KB<br>**2.49** | 39.29&nbsp;ms<br>1.61<br>26426KB<br>1.52 | 203.63&nbsp;ms<br>**8.32**<br>437882KB<br>**25.17** | 2.63&nbsp;s<br>**107.36**<br>2364.7MB<br>**139.18** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;53.3&nbsp;µs<br>1.00<br>17.9KB<br>1.00 | 57.6&nbsp;µs<br>$\color{#d97706}{1.08}$<br>18.6KB<br>$\color{#d97706}{1.04}$ | 64.5&nbsp;µs<br>1.21<br>20.7KB<br>1.15 | 65.2&nbsp;µs<br>1.22<br>25.0KB<br>1.39 | 160.1&nbsp;µs<br>**3.00**<br>86.7KB<br>**4.83** | 78.3&nbsp;µs<br>1.47<br>29.2KB<br>1.63 | 104.8&nbsp;µs<br>1.97<br>28.0KB<br>1.56 | 82.7&nbsp;µs<br>1.55<br>23.2KB<br>1.29 | 232.8&nbsp;µs<br>**4.37**<br>63.2KB<br>**3.52** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;52.0&nbsp;µs<br>1.00<br>17.9KB<br>1.00 | 56.3&nbsp;µs<br>$\color{#d97706}{1.08}$<br>18.6KB<br>$\color{#d97706}{1.04}$ | 63.6&nbsp;µs<br>1.22<br>20.7KB<br>1.15 | 65.0&nbsp;µs<br>1.25<br>24.9KB<br>1.39 | 157.1&nbsp;µs<br>**3.02**<br>86.6KB<br>**4.83** | 77.0&nbsp;µs<br>1.48<br>29.2KB<br>1.63 | 103.7&nbsp;µs<br>1.99<br>28.0KB<br>1.56 | 82.8&nbsp;µs<br>1.59<br>23.2KB<br>1.29 | 228.8&nbsp;µs<br>**4.39**<br>63.2KB<br>**3.52** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 126.8&nbsp;µs<br>1.00<br>47.3KB<br>1.00 | 🏆&nbsp;124.0&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>42.1KB<br>$\color{#65a30d}{0.89}$ | 243.6&nbsp;µs<br>1.92<br>101KB<br>**2.13** | 249.8&nbsp;µs<br>1.97<br>90.8KB<br>1.92 | 274.7&nbsp;µs<br>**2.17**<br>203KB<br>**4.29** | 241.9&nbsp;µs<br>1.91<br>101KB<br>**2.14** | 158.7&nbsp;µs<br>1.25<br>45.2KB<br>0.96 | 💾&nbsp;138.2&nbsp;µs<br>1.09<br>41.9KB<br>0.89 | 350.2&nbsp;µs<br>**2.76**<br>108KB<br>**2.29** |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 125.8&nbsp;µs<br>1.00<br>48.0KB<br>1.00 | 🏆&nbsp;💾&nbsp;124.7&nbsp;µs<br>$\color{#d97706}{0.99}$<br>42.7KB<br>$\color{#65a30d}{0.89}$ | 238.7&nbsp;µs<br>1.90<br>102KB<br>**2.12** | 247.8&nbsp;µs<br>1.97<br>91.5KB<br>1.91 | 274.8&nbsp;µs<br>**2.18**<br>204KB<br>**4.25** | 241.4&nbsp;µs<br>1.92<br>102KB<br>**2.13** | 159.1&nbsp;µs<br>1.27<br>49.4KB<br>1.03 | 140.1&nbsp;µs<br>1.11<br>43.3KB<br>0.90 | 348.8&nbsp;µs<br>**2.77**<br>111KB<br>**2.31** |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;4.3&nbsp;µs<br>1.00<br>1020B<br>1.00 | 5.0&nbsp;µs<br>$\color{#ea580c}{1.16}$<br>2.2KB<br>$\color{#dc2626}{2.17}$ | 4.8&nbsp;µs<br>1.09<br>1.0KB<br>1.04 | 5.1&nbsp;µs<br>1.17<br>1.3KB<br>1.33 | 53.6&nbsp;µs<br>**12.33**<br>46.2KB<br>**46.33** | 4.8&nbsp;µs<br>1.11<br>1.1KB<br>1.07 | 32.9&nbsp;µs<br>**7.56**<br>5.8KB<br>**5.86** | 6.1&nbsp;µs<br>1.40<br>2.2KB<br>**2.25** | 57.4&nbsp;µs<br>**13.18**<br>25.5KB<br>**25.56** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;9.2&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 9.7&nbsp;µs<br>$\color{#d97706}{1.05}$<br>2.2KB<br>$\color{#dc2626}{2.15}$ | 🏆&nbsp;8.4&nbsp;µs<br>0.92<br>1.0KB<br>1.04 | 9.7&nbsp;µs<br>1.06<br>1.3KB<br>1.33 | 66.4&nbsp;µs<br>**7.26**<br>46.2KB<br>**45.72** | 9.3&nbsp;µs<br>1.02<br>1.1KB<br>1.07 | 221.7&nbsp;µs<br>**24.23**<br>6.4KB<br>**6.30** | 8.5&nbsp;µs<br>0.93<br>2.2KB<br>**2.22** | 245.3&nbsp;µs<br>**26.81**<br>26.0KB<br>**25.74** |

#### MySQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;191.9&nbsp;µs<br>1.00<br>3.9KB<br>1.00 | 193.5&nbsp;µs<br>$\color{#d97706}{1.01}$<br>5.1KB<br>$\color{#dc2626}{1.31}$ | 194.8&nbsp;µs<br>1.02<br>4.8KB<br>1.24 | 207.9&nbsp;µs<br>1.08<br>8.0KB<br>**2.08** | 679.0&nbsp;µs<br>**3.54**<br>94.6KB<br>**24.55** | 198.9&nbsp;µs<br>1.04<br>5.5KB<br>1.42 | 412.7&nbsp;µs<br>**2.15**<br>15.6KB<br>**4.06** | 250.3&nbsp;µs<br>1.30<br>25.6KB<br>**6.65** | 425.1&nbsp;µs<br>**2.21**<br>35.3KB<br>**9.15** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;178.1&nbsp;µs<br>1.00<br>3.8KB<br>1.00 | 182.2&nbsp;µs<br>$\color{#d97706}{1.02}$<br>5.0KB<br>$\color{#dc2626}{1.32}$ | 180.2&nbsp;µs<br>1.01<br>4.7KB<br>1.24 | 199.7&nbsp;µs<br>1.12<br>8.0KB<br>**2.09** | 671.4&nbsp;µs<br>**3.77**<br>94.7KB<br>**24.81** | 188.2&nbsp;µs<br>1.06<br>5.4KB<br>1.42 | 413.6&nbsp;µs<br>**2.32**<br>15.8KB<br>**4.15** | 251.0&nbsp;µs<br>1.41<br>25.8KB<br>**6.76** | 424.1&nbsp;µs<br>**2.38**<br>35.2KB<br>**9.23** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 910.9&nbsp;µs<br>1.00<br>242KB<br>1.00 | 🏆&nbsp;💾&nbsp;877.6&nbsp;µs<br>$\color{#2563eb}{0.96}$<br>227KB<br>$\color{#2563eb}{0.94}$ | 881.1&nbsp;µs<br>0.97<br>243KB<br>1.01 | 925.0&nbsp;µs<br>1.02<br>244KB<br>1.01 | 3.11&nbsp;ms<br>**3.42**<br>4502KB<br>**18.64** | 938.5&nbsp;µs<br>1.03<br>446KB<br>1.84 | 1.12&nbsp;ms<br>1.23<br>248KB<br>1.03 | 2.52&nbsp;ms<br>**2.77**<br>4057KB<br>**16.80** | 1.28&nbsp;ms<br>1.40<br>260KB<br>1.08 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 7.51&nbsp;ms<br>1.00<br>2572KB<br>1.00 | 🏆&nbsp;💾&nbsp;7.46&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2217KB<br>$\color{#65a30d}{0.86}$ | 7.52&nbsp;ms<br>1.00<br>2574KB<br>1.00 | 7.68&nbsp;ms<br>1.02<br>2576KB<br>1.00 | 30.67&nbsp;ms<br>**4.08**<br>47383KB<br>**18.42** | 8.22&nbsp;ms<br>1.09<br>4607KB<br>1.79 | 8.31&nbsp;ms<br>1.11<br>2580KB<br>1.00 | 27.62&nbsp;ms<br>**3.68**<br>44258KB<br>**17.20** | 9.75&nbsp;ms<br>1.30<br>2594KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 892.1&nbsp;µs<br>1.00<br>241KB<br>1.00 | 🏆&nbsp;💾&nbsp;882.1&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>229KB<br>$\color{#2563eb}{0.95}$ | 897.5&nbsp;µs<br>1.01<br>243KB<br>1.01 | 901.1&nbsp;µs<br>1.01<br>244KB<br>1.01 | 3.16&nbsp;ms<br>**3.54**<br>4502KB<br>**18.65** | 955.0&nbsp;µs<br>1.07<br>446KB<br>1.85 | 1.14&nbsp;ms<br>1.28<br>248KB<br>1.03 | 2.53&nbsp;ms<br>**2.84**<br>4057KB<br>**16.81** | 1.26&nbsp;ms<br>1.41<br>260KB<br>1.08 |
| QueryAll | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 7.53&nbsp;ms<br>1.00<br>2572KB<br>1.00 | 🏆&nbsp;💾&nbsp;7.50&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>2219KB<br>$\color{#65a30d}{0.86}$ | 7.63&nbsp;ms<br>1.01<br>2574KB<br>1.00 | 7.74&nbsp;ms<br>1.03<br>2577KB<br>1.00 | 30.96&nbsp;ms<br>**4.11**<br>47384KB<br>**18.42** | 8.28&nbsp;ms<br>1.10<br>4607KB<br>1.79 | 8.34&nbsp;ms<br>1.11<br>2580KB<br>1.00 | 28.32&nbsp;ms<br>**3.76**<br>44258KB<br>**17.20** | 9.80&nbsp;ms<br>1.30<br>2594KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;Dapper.AOT | 3.75&nbsp;ms<br>1.00<br>15.4KB<br>1.00 | 3.67&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>15.8KB<br>$\color{#d97706}{1.03}$ | 💾&nbsp;3.63&nbsp;ms<br>0.97<br>14.8KB<br>0.96 | 3.67&nbsp;ms<br>0.98<br>16.2KB<br>1.05 | 4.93&nbsp;ms<br>1.32<br>120KB<br>**7.76** | 🏆&nbsp;3.63&nbsp;ms<br>0.97<br>15.5KB<br>1.01 | 3.93&nbsp;ms<br>1.05<br>21.0KB<br>1.36 | 3.79&nbsp;ms<br>1.01<br>36.1KB<br>**2.34** | 4.11&nbsp;ms<br>1.10<br>27.6KB<br>1.79 |
| Insert | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;Dapper.AOT | 3.74&nbsp;ms<br>1.00<br>15.4KB<br>1.00 | 3.77&nbsp;ms<br>$\color{#d97706}{1.01}$<br>16.0KB<br>$\color{#d97706}{1.04}$ | 💾&nbsp;3.71&nbsp;ms<br>0.99<br>15.1KB<br>0.98 | 🏆&nbsp;3.62&nbsp;ms<br>0.97<br>16.1KB<br>1.05 | 5.27&nbsp;ms<br>1.41<br>120KB<br>**7.82** | 3.70&nbsp;ms<br>0.99<br>15.6KB<br>1.01 | 3.97&nbsp;ms<br>1.06<br>21.0KB<br>1.37 | 3.74&nbsp;ms<br>1.00<br>36.1KB<br>**2.35** | 4.08&nbsp;ms<br>1.09<br>28.2KB<br>1.83 |
| Update | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 184.6&nbsp;µs<br>1.00<br>4.7KB<br>1.00 | 🏆&nbsp;182.2&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>5.5KB<br>$\color{#ea580c}{1.16}$ | 💾&nbsp;205.3&nbsp;µs<br>1.11<br>4.4KB<br>0.95 | 216.8&nbsp;µs<br>1.17<br>7.3KB<br>1.56 | 663.4&nbsp;µs<br>**3.59**<br>92.9KB<br>**19.81** | 200.3&nbsp;µs<br>1.09<br>4.9KB<br>1.05 | 397.2&nbsp;µs<br>**2.15**<br>12.4KB<br>**2.65** | 265.4&nbsp;µs<br>1.44<br>31.0KB<br>**6.61** | 397.0&nbsp;µs<br>**2.15**<br>19.5KB<br>**4.15** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 178.2&nbsp;µs<br>1.00<br>4.7KB<br>1.00 | 🏆&nbsp;176.3&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>5.5KB<br>$\color{#ea580c}{1.17}$ | 💾&nbsp;179.7&nbsp;µs<br>1.01<br>4.4KB<br>0.94 | 201.9&nbsp;µs<br>1.13<br>7.3KB<br>1.56 | 658.3&nbsp;µs<br>**3.69**<br>92.9KB<br>**19.88** | 180.8&nbsp;µs<br>1.01<br>4.9KB<br>1.04 | 351.1&nbsp;µs<br>1.97<br>12.3KB<br>**2.63** | 255.9&nbsp;µs<br>1.44<br>31.0KB<br>**6.63** | 400.9&nbsp;µs<br>**2.25**<br>19.5KB<br>**4.18** |
| BulkInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 23.26&nbsp;ms<br>1.00<br>598KB<br>1.00 | 💾&nbsp;11.47&nbsp;ms<br>$\color{#16a34a}{0.49}$<br>513KB<br>$\color{#65a30d}{0.86}$ | 33.70&nbsp;ms<br>1.45<br>6945KB<br>**11.61** | 🏆&nbsp;11.19&nbsp;ms<br>**0.48**<br>544KB<br>0.91 | 79.60&nbsp;ms<br>**3.42**<br>20624KB<br>**34.47** | 29.37&nbsp;ms<br>1.26<br>6885KB<br>**11.51** | 18.29&nbsp;ms<br>0.79<br>3372KB<br>**5.64** | 20.13&nbsp;ms<br>0.87<br>3347KB<br>**5.59** | 14.19&nbsp;ms<br>0.61<br>2384KB<br>**3.98** |
| BulkInsert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;55.91&nbsp;ms<br>1.00<br>4500KB<br>1.00 | 🏆&nbsp;55.24&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>4513KB<br>$\color{#6b7280}{1.00}$ | 237.87&nbsp;ms<br>**4.25**<br>67967KB<br>**15.10** | 56.75&nbsp;ms<br>1.02<br>4512KB<br>1.00 | 570.92&nbsp;ms<br>**10.21**<br>204550KB<br>**45.46** | 242.00&nbsp;ms<br>**4.33**<br>67984KB<br>**15.11** | 117.06&nbsp;ms<br>**2.09**<br>34013KB<br>**7.56** | 210.81&nbsp;ms<br>**3.77**<br>31974KB<br>**7.11** | 92.93&nbsp;ms<br>1.66<br>24959KB<br>**5.55** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 8.49&nbsp;ms<br>1.00<br>4687KB<br>1.00 | 🏆&nbsp;8.32&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>3734KB<br>$\color{#65a30d}{0.80}$ | 10.18&nbsp;ms<br>1.20<br>6608KB<br>1.41 | 💾&nbsp;150.65&nbsp;ms<br>**17.75**<br>1046KB<br>**0.22** | 118.12&nbsp;ms<br>**13.92**<br>36763KB<br>**7.84** | 9.89&nbsp;ms<br>1.17<br>6607KB<br>1.41 | 9.35&nbsp;ms<br>1.10<br>2121KB<br>**0.45** | 29.21&nbsp;ms<br>**3.44**<br>7734KB<br>1.65 | 10.81&nbsp;ms<br>1.27<br>2358KB<br>0.50 |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;RepoDb | 🏆&nbsp;75.74&nbsp;ms<br>1.00<br>14933KB<br>1.00 | 78.02&nbsp;ms<br>$\color{#d97706}{1.03}$<br>13995KB<br>$\color{#2563eb}{0.94}$ | 146.85&nbsp;ms<br>1.94<br>66097KB<br>**4.43** | 💾&nbsp;393.32&nbsp;ms<br>**5.19**<br>5541KB<br>**0.37** | 1.32&nbsp;s<br>**17.44**<br>367397KB<br>**24.60** | 144.25&nbsp;ms<br>1.90<br>66066KB<br>**4.42** | 89.81&nbsp;ms<br>1.19<br>22300KB<br>1.49 | 292.37&nbsp;ms<br>**3.86**<br>77616KB<br>**5.20** | 97.30&nbsp;ms<br>1.28<br>24515KB<br>1.64 |
| BulkDelete | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;SqlSugar | 11.67&nbsp;ms<br>1.00<br>879KB<br>1.00 | 11.93&nbsp;ms<br>$\color{#d97706}{1.02}$<br>806KB<br>$\color{#2563eb}{0.92}$ | 11.90&nbsp;ms<br>1.02<br>1377KB<br>1.57 | 25.63&nbsp;ms<br>**2.20**<br>19752KB<br>**22.48** | 23.43&nbsp;ms<br>**2.01**<br>3781KB<br>**4.30** | 12.35&nbsp;ms<br>1.06<br>1374KB<br>1.56 | 17.00&nbsp;ms<br>1.46<br>614KB<br>0.70 | 12.28&nbsp;ms<br>1.05<br>712KB<br>0.81 | 🏆&nbsp;💾&nbsp;11.52&nbsp;ms<br>0.99<br>416KB<br>**0.47** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 68.71&nbsp;ms<br>1.00<br>8623KB<br>1.00 | 🏆&nbsp;💾&nbsp;65.27&nbsp;ms<br>$\color{#2563eb}{0.95}$<br>3581KB<br>$\color{#16a34a}{0.42}$ | 71.61&nbsp;ms<br>1.04<br>13538KB<br>1.57 | 212.49&nbsp;ms<br>**3.09**<br>199833KB<br>**23.17** | 239.41&nbsp;ms<br>**3.48**<br>37818KB<br>**4.39** | 72.36&nbsp;ms<br>1.05<br>13543KB<br>1.57 | 188.91&nbsp;ms<br>**2.75**<br>6059KB<br>0.70 | 75.20&nbsp;ms<br>1.09<br>7049KB<br>0.82 | 162.49&nbsp;ms<br>**2.37**<br>4395KB<br>0.51 |
| UpsertBatch | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 7.60&nbsp;ms<br>1.00<br>2963KB<br>1.00 | 🏆&nbsp;7.46&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2500KB<br>$\color{#65a30d}{0.84}$ | 9.95&nbsp;ms<br>1.31<br>6777KB<br>**2.29** | 💾&nbsp;158.22&nbsp;ms<br>**20.81**<br>1062KB<br>**0.36** | 14.39&nbsp;ms<br>1.89<br>10424KB<br>**3.52** | 9.97&nbsp;ms<br>1.31<br>6777KB<br>**2.29** | 8.40&nbsp;ms<br>1.10<br>2549KB<br>0.86 | 29.24&nbsp;ms<br>**3.85**<br>8085KB<br>**2.73** | 256.99&nbsp;ms<br>**33.80**<br>224478KB<br>**75.77** |
| UpsertBatch | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 72.35&nbsp;ms<br>1.00<br>13143KB<br>1.00 | 🏆&nbsp;71.56&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>12685KB<br>$\color{#2563eb}{0.97}$ | 139.38&nbsp;ms<br>1.93<br>67740KB<br>**5.15** | 💾&nbsp;402.70&nbsp;ms<br>**5.57**<br>5422KB<br>**0.41** | 181.40&nbsp;ms<br>**2.51**<br>105887KB<br>**8.06** | 135.82&nbsp;ms<br>1.88<br>67717KB<br>**5.15** | 115.41&nbsp;ms<br>1.60<br>26364KB<br>**2.01** | 304.61&nbsp;ms<br>**4.21**<br>81012KB<br>**6.16** | 2.64&nbsp;s<br>**36.55**<br>2358.0MB<br>**183.72** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;235.3&nbsp;µs<br>1.00<br>16.3KB<br>1.00 | 259.4&nbsp;µs<br>$\color{#ea580c}{1.10}$<br>19.5KB<br>$\color{#ea580c}{1.20}$ | 254.4&nbsp;µs<br>1.08<br>17.5KB<br>1.07 | 249.2&nbsp;µs<br>1.06<br>22.0KB<br>1.35 | 837.9&nbsp;µs<br>**3.56**<br>318KB<br>**19.54** | 243.3&nbsp;µs<br>1.03<br>28.2KB<br>1.73 | 456.4&nbsp;µs<br>1.94<br>29.6KB<br>1.82 | 378.5&nbsp;µs<br>1.61<br>228KB<br>**14.00** | 511.9&nbsp;µs<br>**2.18**<br>52.6KB<br>**3.24** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;245.5&nbsp;µs<br>1.00<br>16.3KB<br>1.00 | 260.6&nbsp;µs<br>$\color{#d97706}{1.06}$<br>19.5KB<br>$\color{#ea580c}{1.20}$ | 253.9&nbsp;µs<br>1.03<br>17.5KB<br>1.07 | 265.1&nbsp;µs<br>1.08<br>22.0KB<br>1.35 | 833.1&nbsp;µs<br>**3.39**<br>318KB<br>**19.50** | 254.2&nbsp;µs<br>1.04<br>28.2KB<br>1.73 | 484.9&nbsp;µs<br>1.97<br>29.7KB<br>1.82 | 377.2&nbsp;µs<br>1.54<br>228KB<br>**13.97** | 496.2&nbsp;µs<br>**2.02**<br>52.6KB<br>**3.23** |
| WhereIn | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;FreeSql | 🏆&nbsp;311.9&nbsp;µs<br>1.00<br>57.5KB<br>1.00 | 316.9&nbsp;µs<br>$\color{#d97706}{1.02}$<br>54.7KB<br>$\color{#2563eb}{0.95}$ | 340.5&nbsp;µs<br>1.09<br>90.1KB<br>1.57 | 432.8&nbsp;µs<br>1.39<br>101KB<br>1.75 | 1.14&nbsp;ms<br>**3.66**<br>490KB<br>**8.53** | 341.3&nbsp;µs<br>1.09<br>90.5KB<br>1.57 | 💾&nbsp;529.6&nbsp;µs<br>1.70<br>46.8KB<br>0.81 | 485.2&nbsp;µs<br>1.56<br>266KB<br>**4.62** | 640.9&nbsp;µs<br>**2.05**<br>97.6KB<br>1.70 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;FreeSql | 345.1&nbsp;µs<br>1.00<br>57.6KB<br>1.00 | 🏆&nbsp;337.7&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>54.8KB<br>$\color{#2563eb}{0.95}$ | 383.2&nbsp;µs<br>1.11<br>90.2KB<br>1.57 | 434.8&nbsp;µs<br>1.26<br>101KB<br>1.75 | 1.14&nbsp;ms<br>**3.30**<br>506KB<br>**8.78** | 360.0&nbsp;µs<br>1.04<br>90.6KB<br>1.57 | 💾&nbsp;571.0&nbsp;µs<br>1.65<br>50.4KB<br>0.87 | 530.9&nbsp;µs<br>1.54<br>285KB<br>**4.95** | 646.4&nbsp;µs<br>1.87<br>99.5KB<br>1.73 |
| Count | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;524.5&nbsp;µs<br>1.00<br>3.6KB<br>1.00 | 523.0&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>5.4KB<br>$\color{#dc2626}{1.51}$ | 523.3&nbsp;µs<br>1.00<br>3.9KB<br>1.09 | 527.6&nbsp;µs<br>1.01<br>4.4KB<br>1.23 | 985.7&nbsp;µs<br>1.88<br>81.5KB<br>**22.85** | 🏆&nbsp;522.8&nbsp;µs<br>1.00<br>3.8KB<br>1.08 | 722.5&nbsp;µs<br>1.38<br>11.4KB<br>**3.19** | 530.4&nbsp;µs<br>1.01<br>6.6KB<br>1.86 | 752.0&nbsp;µs<br>1.43<br>30.0KB<br>**8.41** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;705.5&nbsp;µs<br>1.00<br>4.1KB<br>1.00 | 709.1&nbsp;µs<br>$\color{#d97706}{1.01}$<br>6.0KB<br>$\color{#dc2626}{1.46}$ | 🏆&nbsp;702.8&nbsp;µs<br>1.00<br>4.4KB<br>1.08 | 704.2&nbsp;µs<br>1.00<br>4.9KB<br>1.20 | 1.16&nbsp;ms<br>1.65<br>82.0KB<br>**20.06** | 710.5&nbsp;µs<br>1.01<br>4.4KB<br>1.07 | 892.6&nbsp;µs<br>1.27<br>11.9KB<br>**2.90** | 710.2&nbsp;µs<br>1.01<br>7.1KB<br>1.75 | 937.4&nbsp;µs<br>1.33<br>30.5KB<br>**7.46** |

#### PostgreSQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;Dapper.AOT | 219.2&nbsp;µs<br>1.00<br>2.9KB<br>1.00 | 208.8&nbsp;µs<br>$\color{#2563eb}{0.95}$<br>4.1KB<br>$\color{#dc2626}{1.40}$ | 💾&nbsp;214.3&nbsp;µs<br>0.98<br>2.6KB<br>0.88 | 225.1&nbsp;µs<br>1.03<br>5.7KB<br>1.94 | 306.9&nbsp;µs<br>1.40<br>43.8KB<br>**14.89** | 🏆&nbsp;208.2&nbsp;µs<br>0.95<br>3.2KB<br>1.09 | 287.4&nbsp;µs<br>1.31<br>11.9KB<br>**4.05** | 216.1&nbsp;µs<br>0.99<br>7.6KB<br>**2.58** | 323.1&nbsp;µs<br>1.47<br>31.2KB<br>**10.62** |
| GetByKey | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 228.6&nbsp;µs<br>1.00<br>3.0KB<br>1.00 | 244.3&nbsp;µs<br>$\color{#d97706}{1.07}$<br>4.2KB<br>$\color{#dc2626}{1.42}$ | 🏆&nbsp;💾&nbsp;226.9&nbsp;µs<br>0.99<br>2.6KB<br>0.89 | 246.8&nbsp;µs<br>1.08<br>5.8KB<br>1.94 | 359.6&nbsp;µs<br>1.57<br>44.0KB<br>**14.79** | 245.8&nbsp;µs<br>1.08<br>3.3KB<br>1.12 | 327.7&nbsp;µs<br>1.43<br>12.1KB<br>**4.06** | 262.8&nbsp;µs<br>1.15<br>7.7KB<br>**2.59** | 367.6&nbsp;µs<br>1.61<br>31.4KB<br>**10.56** |
| GetAllAsync | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 662.8&nbsp;µs<br>1.00<br>240KB<br>1.00 | 💾&nbsp;667.3&nbsp;µs<br>$\color{#d97706}{1.01}$<br>225KB<br>$\color{#2563eb}{0.94}$ | 667.2&nbsp;µs<br>1.01<br>239KB<br>1.00 | 🏆&nbsp;658.9&nbsp;µs<br>0.99<br>241KB<br>1.01 | 905.3&nbsp;µs<br>1.37<br>652KB<br>**2.72** | 742.5&nbsp;µs<br>1.12<br>442KB<br>1.85 | 747.3&nbsp;µs<br>1.13<br>244KB<br>1.02 | 752.8&nbsp;µs<br>1.14<br>241KB<br>1.01 | 942.7&nbsp;µs<br>1.42<br>255KB<br>1.06 |
| GetAllAsync | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;5.87&nbsp;ms<br>1.00<br>2572KB<br>1.00 | 💾&nbsp;6.01&nbsp;ms<br>$\color{#d97706}{1.02}$<br>2219KB<br>$\color{#65a30d}{0.86}$ | 6.14&nbsp;ms<br>1.05<br>2565KB<br>1.00 | 6.08&nbsp;ms<br>1.04<br>2574KB<br>1.00 | 8.12&nbsp;ms<br>1.38<br>6358KB<br>**2.47** | 6.99&nbsp;ms<br>1.19<br>4599KB<br>1.79 | 6.21&nbsp;ms<br>1.06<br>2571KB<br>1.00 | 6.04&nbsp;ms<br>1.03<br>2565KB<br>1.00 | 7.67&nbsp;ms<br>1.31<br>2583KB<br>1.00 |
| QueryAll | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 687.9&nbsp;µs<br>1.00<br>240KB<br>1.00 | 🏆&nbsp;💾&nbsp;663.5&nbsp;µs<br>$\color{#2563eb}{0.96}$<br>226KB<br>$\color{#2563eb}{0.94}$ | 675.0&nbsp;µs<br>0.98<br>239KB<br>1.00 | 676.5&nbsp;µs<br>0.98<br>241KB<br>1.01 | 911.2&nbsp;µs<br>1.32<br>652KB<br>**2.72** | 764.7&nbsp;µs<br>1.11<br>443KB<br>1.85 | 788.0&nbsp;µs<br>1.15<br>244KB<br>1.02 | 751.9&nbsp;µs<br>1.09<br>241KB<br>1.01 | 944.5&nbsp;µs<br>1.37<br>254KB<br>1.06 |
| QueryAll | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 6.26&nbsp;ms<br>1.00<br>2575KB<br>1.00 | 💾&nbsp;5.99&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>2221KB<br>$\color{#65a30d}{0.86}$ | 5.61&nbsp;ms<br>0.89<br>2563KB<br>1.00 | 🏆&nbsp;5.54&nbsp;ms<br>0.88<br>2571KB<br>1.00 | 7.61&nbsp;ms<br>1.22<br>6358KB<br>**2.47** | 6.81&nbsp;ms<br>1.09<br>4599KB<br>1.79 | 6.43&nbsp;ms<br>1.03<br>2572KB<br>1.00 | 6.12&nbsp;ms<br>0.98<br>2566KB<br>1.00 | 7.65&nbsp;ms<br>1.22<br>2583KB<br>1.00 |
| Insert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.32&nbsp;ms<br>1.00<br>7.7KB<br>1.00 | 1.36&nbsp;ms<br>$\color{#d97706}{1.03}$<br>8.0KB<br>$\color{#d97706}{1.04}$ | 💾&nbsp;1.35&nbsp;ms<br>1.02<br>6.5KB<br>0.84 | 1.40&nbsp;ms<br>1.06<br>7.8KB<br>1.01 | 1.55&nbsp;ms<br>1.17<br>54.8KB<br>**7.12** | 1.38&nbsp;ms<br>1.05<br>7.9KB<br>1.03 | 1.43&nbsp;ms<br>1.08<br>10.9KB<br>1.41 | 1.43&nbsp;ms<br>1.08<br>21.6KB<br>**2.81** | 1.51&nbsp;ms<br>1.14<br>21.6KB<br>**2.80** |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.35&nbsp;ms<br>1.00<br>7.4KB<br>1.00 | 1.43&nbsp;ms<br>$\color{#d97706}{1.06}$<br>8.2KB<br>$\color{#ea580c}{1.11}$ | 💾&nbsp;1.40&nbsp;ms<br>1.03<br>6.6KB<br>0.89 | 1.41&nbsp;ms<br>1.04<br>7.8KB<br>1.05 | 1.55&nbsp;ms<br>1.14<br>52.1KB<br>**7.02** | 1.37&nbsp;ms<br>1.01<br>7.2KB<br>0.96 | 1.49&nbsp;ms<br>1.10<br>11.0KB<br>1.48 | 1.52&nbsp;ms<br>1.12<br>21.9KB<br>**2.95** | 1.52&nbsp;ms<br>1.13<br>18.8KB<br>**2.53** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.36&nbsp;ms<br>1.00<br>7.3KB<br>1.00 | 1.41&nbsp;ms<br>$\color{#d97706}{1.04}$<br>8.1KB<br>$\color{#ea580c}{1.11}$ | 💾&nbsp;1.40&nbsp;ms<br>1.03<br>6.6KB<br>0.91 | 1.42&nbsp;ms<br>1.04<br>9.5KB<br>1.30 | 1.63&nbsp;ms<br>1.20<br>52.3KB<br>**7.19** | 1.44&nbsp;ms<br>1.06<br>7.3KB<br>1.01 | 1.49&nbsp;ms<br>1.10<br>13.1KB<br>1.80 | 1.44&nbsp;ms<br>1.06<br>25.1KB<br>**3.45** | 1.59&nbsp;ms<br>1.17<br>21.4KB<br>**2.94** |
| Update | 20,000 | 🏆&nbsp;Dapper<br>💾&nbsp;Dapper.AOT | 1.40&nbsp;ms<br>1.00<br>7.3KB<br>1.00 | 1.45&nbsp;ms<br>$\color{#d97706}{1.03}$<br>8.1KB<br>$\color{#ea580c}{1.11}$ | 💾&nbsp;1.41&nbsp;ms<br>1.01<br>6.5KB<br>0.90 | 1.40&nbsp;ms<br>1.00<br>9.5KB<br>1.29 | 1.54&nbsp;ms<br>1.10<br>52.0KB<br>**7.12** | 🏆&nbsp;1.37&nbsp;ms<br>0.98<br>6.9KB<br>0.95 | 1.53&nbsp;ms<br>1.09<br>13.1KB<br>1.79 | 1.47&nbsp;ms<br>1.05<br>25.0KB<br>**3.43** | 1.49&nbsp;ms<br>1.07<br>21.1KB<br>**2.89** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;5.02&nbsp;ms<br>1.00<br>339KB<br>1.00 | 5.14&nbsp;ms<br>$\color{#d97706}{1.02}$<br>341KB<br>$\color{#d97706}{1.01}$ | 17.84&nbsp;ms<br>**3.55**<br>6849KB<br>**20.20** | 6.09&nbsp;ms<br>1.21<br>845KB<br>**2.49** | 45.49&nbsp;ms<br>**9.06**<br>16277KB<br>**48.01** | 16.97&nbsp;ms<br>**3.38**<br>6850KB<br>**20.21** | 14.84&nbsp;ms<br>**2.95**<br>3937KB<br>**11.61** | 12.24&nbsp;ms<br>**2.44**<br>1170KB<br>**3.45** | 28.35&nbsp;ms<br>**5.64**<br>7574KB<br>**22.34** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;22.55&nbsp;ms<br>1.00<br>3329KB<br>1.00 | 22.66&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>3332KB<br>$\color{#6b7280}{1.00}$ | 210.08&nbsp;ms<br>**9.32**<br>68460KB<br>**20.56** | 28.60&nbsp;ms<br>1.27<br>8203KB<br>**2.46** | 476.28&nbsp;ms<br>**21.12**<br>157335KB<br>**47.26** | 204.44&nbsp;ms<br>**9.07**<br>68449KB<br>**20.56** | 124.29&nbsp;ms<br>**5.51**<br>40483KB<br>**12.16** | 134.28&nbsp;ms<br>**5.95**<br>10273KB<br>**3.09** | 310.92&nbsp;ms<br>**13.79**<br>76763KB<br>**23.06** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;6.09&nbsp;ms<br>1.00<br>420KB<br>1.00 | 🏆&nbsp;5.85&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>423KB<br>$\color{#d97706}{1.01}$ | 17.69&nbsp;ms<br>**2.90**<br>6693KB<br>**15.92** | 57.58&nbsp;ms<br>**9.45**<br>3881KB<br>**9.23** | 64.45&nbsp;ms<br>**10.58**<br>16402KB<br>**39.02** | 17.69&nbsp;ms<br>**2.90**<br>6691KB<br>**15.92** | 15.55&nbsp;ms<br>**2.55**<br>2783KB<br>**6.62** | 15.36&nbsp;ms<br>**2.52**<br>2138KB<br>**5.09** | 41.30&nbsp;ms<br>**6.78**<br>12108KB<br>**28.80** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;70.88&nbsp;ms<br>1.00<br>4187KB<br>1.00 | 76.21&nbsp;ms<br>$\color{#d97706}{1.08}$<br>4205KB<br>$\color{#6b7280}{1.00}$ | 225.64&nbsp;ms<br>**3.18**<br>66946KB<br>**15.99** | 584.55&nbsp;ms<br>**8.25**<br>38781KB<br>**9.26** | 691.08&nbsp;ms<br>**9.75**<br>158683KB<br>**37.90** | 233.82&nbsp;ms<br>**3.30**<br>66960KB<br>**15.99** | 147.69&nbsp;ms<br>**2.08**<br>28996KB<br>**6.93** | 164.09&nbsp;ms<br>**2.31**<br>21672KB<br>**5.18** | 407.74&nbsp;ms<br>**5.75**<br>123327KB<br>**29.46** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 3.63&nbsp;ms<br>1.00<br>784KB<br>1.00 | 🏆&nbsp;💾&nbsp;2.50&nbsp;ms<br>$\color{#16a34a}{0.69}$<br>90.0KB<br>$\color{#16a34a}{0.11}$ | 4.27&nbsp;ms<br>1.18<br>1339KB<br>1.71 | 20.17&nbsp;ms<br>**5.56**<br>19624KB<br>**25.03** | 4.20&nbsp;ms<br>1.16<br>177KB<br>**0.23** | 3.95&nbsp;ms<br>1.09<br>1339KB<br>1.71 | 6.29&nbsp;ms<br>1.73<br>572KB<br>0.73 | 4.84&nbsp;ms<br>1.33<br>265KB<br>**0.34** | 4.26&nbsp;ms<br>1.18<br>347KB<br>**0.44** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 27.31&nbsp;ms<br>1.00<br>7800KB<br>1.00 | 🏆&nbsp;💾&nbsp;12.19&nbsp;ms<br>$\color{#16a34a}{0.45}$<br>818KB<br>$\color{#16a34a}{0.10}$ | 31.07&nbsp;ms<br>1.14<br>13342KB<br>1.71 | 191.17&nbsp;ms<br>**7.00**<br>198503KB<br>**25.45** | 42.18&nbsp;ms<br>1.54<br>1751KB<br>**0.22** | 31.55&nbsp;ms<br>1.16<br>13344KB<br>1.71 | 61.35&nbsp;ms<br>**2.25**<br>6097KB<br>0.78 | 35.49&nbsp;ms<br>1.30<br>2706KB<br>**0.35** | 31.63&nbsp;ms<br>1.16<br>4463KB<br>0.57 |
| UpsertBatch | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 16.81&nbsp;ms<br>1.00<br>2782KB<br>1.00 | 💾&nbsp;8.78&nbsp;ms<br>$\color{#16a34a}{0.52}$<br>433KB<br>$\color{#16a34a}{0.16}$ | 21.65&nbsp;ms<br>1.29<br>6865KB<br>**2.47** | 26.43&nbsp;ms<br>1.57<br>5912KB<br>**2.12** | 🏆&nbsp;3.15&nbsp;ms<br>**0.19**<br>3041KB<br>1.09 | 21.37&nbsp;ms<br>1.27<br>6863KB<br>**2.47** | 18.25&nbsp;ms<br>1.09<br>2804KB<br>1.01 | 16.83&nbsp;ms<br>1.00<br>2149KB<br>0.77 | 289.50&nbsp;ms<br>**17.22**<br>224457KB<br>**80.68** |
| UpsertBatch | 20,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 158.32&nbsp;ms<br>1.00<br>11896KB<br>1.00 | 💾&nbsp;105.75&nbsp;ms<br>$\color{#16a34a}{0.67}$<br>4276KB<br>$\color{#16a34a}{0.36}$ | 239.13&nbsp;ms<br>1.51<br>68570KB<br>**5.76** | 273.79&nbsp;ms<br>1.73<br>58785KB<br>**4.94** | 🏆&nbsp;48.37&nbsp;ms<br>**0.31**<br>29749KB<br>**2.50** | 245.85&nbsp;ms<br>1.55<br>68582KB<br>**5.77** | 171.51&nbsp;ms<br>1.08<br>29061KB<br>**2.44** | 180.73&nbsp;ms<br>1.14<br>21714KB<br>1.83 | 3.10&nbsp;s<br>**19.58**<br>2358.6MB<br>**203.03** |
| KeysetPage | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 299.1&nbsp;µs<br>1.00<br>15.5KB<br>1.00 | 309.3&nbsp;µs<br>$\color{#d97706}{1.03}$<br>18.7KB<br>$\color{#ea580c}{1.21}$ | 🏆&nbsp;💾&nbsp;288.0&nbsp;µs<br>0.96<br>15.4KB<br>0.99 | 311.1&nbsp;µs<br>1.04<br>19.9KB<br>1.28 | 421.6&nbsp;µs<br>1.41<br>78.4KB<br>**5.06** | 314.6&nbsp;µs<br>1.05<br>26.2KB<br>1.69 | 362.0&nbsp;µs<br>1.21<br>25.9KB<br>1.67 | 327.9&nbsp;µs<br>1.10<br>21.1KB<br>1.36 | 412.6&nbsp;µs<br>1.38<br>48.8KB<br>**3.15** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;259.3&nbsp;µs<br>1.00<br>15.4KB<br>1.00 | 289.3&nbsp;µs<br>$\color{#ea580c}{1.12}$<br>18.7KB<br>$\color{#ea580c}{1.21}$ | 💾&nbsp;263.9&nbsp;µs<br>1.02<br>15.4KB<br>1.00 | 273.9&nbsp;µs<br>1.06<br>19.8KB<br>1.28 | 428.5&nbsp;µs<br>1.65<br>78.4KB<br>**5.09** | 272.2&nbsp;µs<br>1.05<br>26.0KB<br>1.69 | 351.6&nbsp;µs<br>1.36<br>25.9KB<br>1.68 | 291.5&nbsp;µs<br>1.12<br>21.0KB<br>1.36 | 420.6&nbsp;µs<br>1.62<br>48.8KB<br>**3.17** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 357.4&nbsp;µs<br>1.00<br>52.8KB<br>1.00 | 🏆&nbsp;💾&nbsp;296.7&nbsp;µs<br>$\color{#65a30d}{0.83}$<br>19.1KB<br>$\color{#16a34a}{0.36}$ | 372.6&nbsp;µs<br>1.04<br>87.1KB<br>1.65 | 446.2&nbsp;µs<br>1.25<br>93.8KB<br>1.78 | 430.0&nbsp;µs<br>1.20<br>76.7KB<br>1.45 | 386.0&nbsp;µs<br>1.08<br>87.6KB<br>1.66 | 483.4&nbsp;µs<br>1.35<br>43.3KB<br>0.82 | 434.1&nbsp;µs<br>1.21<br>40.3KB<br>0.76 | 589.0&nbsp;µs<br>1.65<br>93.1KB<br>1.76 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 406.2&nbsp;µs<br>1.00<br>52.9KB<br>1.00 | 🏆&nbsp;💾&nbsp;353.6&nbsp;µs<br>$\color{#65a30d}{0.87}$<br>19.3KB<br>$\color{#16a34a}{0.36}$ | 434.1&nbsp;µs<br>1.07<br>87.3KB<br>1.65 | 544.9&nbsp;µs<br>1.34<br>94.1KB<br>1.78 | 472.6&nbsp;µs<br>1.16<br>76.9KB<br>1.45 | 432.3&nbsp;µs<br>1.06<br>87.8KB<br>1.66 | 541.0&nbsp;µs<br>1.33<br>46.9KB<br>0.89 | 479.4&nbsp;µs<br>1.18<br>41.1KB<br>0.78 | 648.5&nbsp;µs<br>1.60<br>95.2KB<br>1.80 |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;227.6&nbsp;µs<br>1.00<br>1.8KB<br>1.00 | 252.5&nbsp;µs<br>$\color{#ea580c}{1.11}$<br>3.6KB<br>$\color{#dc2626}{1.95}$ | 244.4&nbsp;µs<br>1.07<br>1.9KB<br>1.04 | 257.1&nbsp;µs<br>1.13<br>2.7KB<br>1.45 | 344.5&nbsp;µs<br>1.51<br>40.9KB<br>**22.17** | 253.3&nbsp;µs<br>1.11<br>2.0KB<br>1.08 | 302.6&nbsp;µs<br>1.33<br>7.5KB<br>**4.07** | 249.2&nbsp;µs<br>1.09<br>2.3KB<br>1.23 | 345.1&nbsp;µs<br>1.52<br>26.4KB<br>**14.30** |
| Count | 20,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;694.1&nbsp;µs<br>1.00<br>3.1KB<br>1.00 | 705.8&nbsp;µs<br>$\color{#d97706}{1.02}$<br>4.9KB<br>$\color{#dc2626}{1.57}$ | 693.0&nbsp;µs<br>1.00<br>3.2KB<br>1.02 | 697.8&nbsp;µs<br>1.01<br>3.9KB<br>1.25 | 819.9&nbsp;µs<br>1.18<br>42.2KB<br>**13.43** | 🏆&nbsp;683.2&nbsp;µs<br>0.98<br>3.2KB<br>1.02 | 805.5&nbsp;µs<br>1.16<br>8.9KB<br>**2.84** | 696.6&nbsp;µs<br>1.00<br>3.5KB<br>1.12 | 853.5&nbsp;µs<br>1.23<br>27.8KB<br>**8.84** |

### 事务对照（仅 2000 档）

#### SQLite

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;19.9&nbsp;µs<br>1.00<br>3.9KB<br>1.00 | 20.1&nbsp;µs<br>$\color{#d97706}{1.02}$<br>4.7KB<br>$\color{#ea580c}{1.20}$ | 🏆&nbsp;19.8&nbsp;µs<br>1.00<br>4.0KB<br>1.02 | 21.6&nbsp;µs<br>1.09<br>4.2KB<br>1.07 | 1.17&nbsp;ms<br>**58.90**<br>58.5KB<br>**14.85** | 21.9&nbsp;µs<br>1.10<br>4.7KB<br>1.20 | 34.2&nbsp;µs<br>1.73<br>7.0KB<br>1.77 | 1.08&nbsp;ms<br>**54.52**<br>20.9KB<br>**5.30** | 1.09&nbsp;ms<br>**55.13**<br>16.3KB<br>**4.14** |
| TxHundredInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;186.6&nbsp;µs<br>1.00<br>137KB<br>1.00 | 💾&nbsp;186.8&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>93.3KB<br>$\color{#16a34a}{0.68}$ | 432.4&nbsp;µs<br>**2.32**<br>280KB<br>**2.05** | 562.7&nbsp;µs<br>**3.02**<br>295KB<br>**2.16** | 1.94&nbsp;ms<br>**10.41**<br>934KB<br>**6.83** | 243.9&nbsp;µs<br>1.31<br>220KB<br>1.61 | 1.55&nbsp;ms<br>**8.29**<br>541KB<br>**3.96** | 1.87&nbsp;ms<br>**10.02**<br>1646KB<br>**12.03** | 3.30&nbsp;ms<br>**17.68**<br>1197KB<br>**8.75** |
| TxBulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.46&nbsp;ms<br>1.00<br>1757KB<br>1.00 | 🏆&nbsp;2.45&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1758KB<br>$\color{#6b7280}{1.00}$ | 4.05&nbsp;ms<br>1.65<br>4353KB<br>**2.48** | 16.56&nbsp;ms<br>**6.74**<br>2704KB<br>1.54 | 21.72&nbsp;ms<br>**8.84**<br>17757KB<br>**10.11** | 4.01&nbsp;ms<br>1.63<br>4353KB<br>**2.48** | 7.69&nbsp;ms<br>**3.13**<br>3565KB<br>**2.03** | 💾&nbsp;3.89&nbsp;ms<br>1.58<br>1279KB<br>0.73 | 8.33&nbsp;ms<br>**3.39**<br>5570KB<br>**3.17** |
| TxRollback | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;560.9&nbsp;µs<br>1.00<br>435KB<br>1.00 | 641.0&nbsp;µs<br>$\color{#ea580c}{1.14}$<br>437KB<br>$\color{#d97706}{1.01}$ | 2.01&nbsp;ms<br>**3.58**<br>1410KB<br>**3.24** | 2.64&nbsp;ms<br>**4.71**<br>2029KB<br>**4.67** | 5.40&nbsp;ms<br>**9.62**<br>4616KB<br>**10.62** | 2.05&nbsp;ms<br>**3.66**<br>1625KB<br>**3.74** | 7.71&nbsp;ms<br>**13.75**<br>3547KB<br>**8.16** | 5.08&nbsp;ms<br>**9.05**<br>9860KB<br>**22.68** | 13.04&nbsp;ms<br>**23.24**<br>7227KB<br>**16.62** |
| EnumInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;131.4&nbsp;µs<br>1.00<br>59.1KB<br>1.00 | 152.1&nbsp;µs<br>$\color{#ea580c}{1.16}$<br>59.7KB<br>$\color{#d97706}{1.01}$ | 330.1&nbsp;µs<br>**2.51**<br>190KB<br>**3.21** | 474.1&nbsp;µs<br>**3.61**<br>232KB<br>**3.92** | 1.88&nbsp;ms<br>**14.32**<br>758KB<br>**12.82** | 355.6&nbsp;µs<br>**2.71**<br>223KB<br>**3.77** | 1.26&nbsp;ms<br>**9.59**<br>497KB<br>**8.41** | 1.68&nbsp;ms<br>**12.79**<br>1252KB<br>**21.18** | 2.76&nbsp;ms<br>**21.01**<br>940KB<br>**15.90** |

#### MySQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;4.41&nbsp;ms<br>1.00<br>19.1KB<br>1.00 | 4.34&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>21.0KB<br>$\color{#ea580c}{1.10}$ | 4.31&nbsp;ms<br>0.98<br>19.9KB<br>1.04 | 🏆&nbsp;4.21&nbsp;ms<br>0.95<br>20.3KB<br>1.07 | 5.67&nbsp;ms<br>1.28<br>132KB<br>**6.94** | 4.31&nbsp;ms<br>0.98<br>19.5KB<br>1.02 | 4.54&nbsp;ms<br>1.03<br>25.1KB<br>1.32 | 4.50&nbsp;ms<br>1.02<br>52.8KB<br>**2.77** | 4.61&nbsp;ms<br>1.05<br>32.3KB<br>1.69 |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 23.38&nbsp;ms<br>1.00<br>305KB<br>1.00 | 💾&nbsp;24.96&nbsp;ms<br>$\color{#d97706}{1.07}$<br>276KB<br>$\color{#2563eb}{0.90}$ | 25.48&nbsp;ms<br>1.09<br>427KB<br>1.40 | 27.09&nbsp;ms<br>1.16<br>574KB<br>1.88 | 🏆&nbsp;9.36&nbsp;ms<br>**0.40**<br>1131KB<br>**3.70** | 25.51&nbsp;ms<br>1.09<br>318KB<br>1.04 | 27.67&nbsp;ms<br>1.18<br>778KB<br>**2.55** | 30.57&nbsp;ms<br>1.31<br>2517KB<br>**8.25** | 30.49&nbsp;ms<br>1.30<br>1480KB<br>**4.85** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;10.94&nbsp;ms<br>1.00<br>472KB<br>1.00 | 11.11&nbsp;ms<br>$\color{#d97706}{1.02}$<br>477KB<br>$\color{#d97706}{1.01}$ | 17.47&nbsp;ms<br>1.60<br>6796KB<br>**14.39** | 11.25&nbsp;ms<br>1.03<br>476KB<br>1.01 | 78.34&nbsp;ms<br>**7.16**<br>20551KB<br>**43.51** | 18.49&nbsp;ms<br>1.69<br>6800KB<br>**14.40** | 19.10&nbsp;ms<br>1.75<br>3492KB<br>**7.39** | 15.89&nbsp;ms<br>1.45<br>3201KB<br>**6.78** | 23.65&nbsp;ms<br>**2.16**<br>6977KB<br>**14.77** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;91.75&nbsp;ms<br>1.00<br>1092KB<br>1.00 | 92.91&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1314KB<br>$\color{#ea580c}{1.20}$ | 97.10&nbsp;ms<br>1.06<br>2093KB<br>1.92 | 104.78&nbsp;ms<br>1.14<br>3520KB<br>**3.22** | 🏆&nbsp;28.83&nbsp;ms<br>**0.31**<br>9195KB<br>**8.42** | 97.90&nbsp;ms<br>1.07<br>2309KB<br>**2.11** | 109.35&nbsp;ms<br>1.19<br>4828KB<br>**4.42** | 127.82&nbsp;ms<br>1.39<br>15177KB<br>**13.90** | 126.69&nbsp;ms<br>1.38<br>8565KB<br>**7.84** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;23.51&nbsp;ms<br>1.00<br>217KB<br>1.00 | 23.85&nbsp;ms<br>$\color{#d97706}{1.01}$<br>256KB<br>$\color{#ea580c}{1.18}$ | 24.64&nbsp;ms<br>1.05<br>357KB<br>1.65 | 26.30&nbsp;ms<br>1.12<br>484KB<br>**2.23** | 🏆&nbsp;8.66&nbsp;ms<br>**0.37**<br>842KB<br>**3.88** | 25.18&nbsp;ms<br>1.07<br>391KB<br>1.80 | 27.99&nbsp;ms<br>1.19<br>739KB<br>**3.40** | 28.77&nbsp;ms<br>1.22<br>2034KB<br>**9.38** | 30.68&nbsp;ms<br>1.30<br>1186KB<br>**5.47** |

#### PostgreSQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.57&nbsp;ms<br>1.00<br>8.4KB<br>1.00 | 1.56&nbsp;ms<br>$\color{#d97706}{0.99}$<br>9.7KB<br>$\color{#ea580c}{1.16}$ | 🏆&nbsp;💾&nbsp;1.54&nbsp;ms<br>0.98<br>7.4KB<br>0.89 | 1.56&nbsp;ms<br>0.99<br>8.7KB<br>1.03 | 1.97&nbsp;ms<br>1.25<br>57.1KB<br>**6.80** | 1.54&nbsp;ms<br>0.98<br>8.0KB<br>0.96 | 1.61&nbsp;ms<br>1.02<br>12.1KB<br>1.44 | 1.57&nbsp;ms<br>1.00<br>23.4KB<br>**2.78** | 1.60&nbsp;ms<br>1.02<br>19.9KB<br>**2.38** |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 22.77&nbsp;ms<br>1.00<br>312KB<br>1.00 | 💾&nbsp;22.78&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>227KB<br>$\color{#65a30d}{0.73}$ | 23.23&nbsp;ms<br>1.02<br>309KB<br>0.99 | 25.03&nbsp;ms<br>1.10<br>432KB<br>1.39 | 🏆&nbsp;3.85&nbsp;ms<br>**0.17**<br>878KB<br>**2.82** | 23.50&nbsp;ms<br>1.03<br>282KB<br>0.91 | 25.96&nbsp;ms<br>1.14<br>693KB<br>**2.22** | 26.41&nbsp;ms<br>1.16<br>1816KB<br>**5.83** | 30.72&nbsp;ms<br>1.35<br>1514KB<br>**4.86** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;5.11&nbsp;ms<br>1.00<br>357KB<br>1.00 | 💾&nbsp;5.17&nbsp;ms<br>$\color{#d97706}{1.01}$<br>355KB<br>$\color{#d97706}{0.99}$ | 24.43&nbsp;ms<br>**4.78**<br>6864KB<br>**19.20** | 6.36&nbsp;ms<br>1.24<br>862KB<br>**2.41** | 45.43&nbsp;ms<br>**8.88**<br>16241KB<br>**45.44** | 17.29&nbsp;ms<br>**3.38**<br>6866KB<br>**19.21** | 22.71&nbsp;ms<br>**4.44**<br>3511KB<br>**9.82** | 11.51&nbsp;ms<br>**2.25**<br>1197KB<br>**3.35** | 28.30&nbsp;ms<br>**5.53**<br>7593KB<br>**21.24** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;109.96&nbsp;ms<br>1.00<br>908KB<br>1.00 | 113.90&nbsp;ms<br>$\color{#d97706}{1.04}$<br>1141KB<br>$\color{#ea580c}{1.26}$ | 118.34&nbsp;ms<br>1.08<br>1533KB<br>1.69 | 118.87&nbsp;ms<br>1.08<br>2954KB<br>**3.25** | 🏆&nbsp;15.15&nbsp;ms<br>**0.14**<br>4239KB<br>**4.67** | 113.43&nbsp;ms<br>1.03<br>1730KB<br>1.91 | 136.98&nbsp;ms<br>1.25<br>4490KB<br>**4.94** | 129.51&nbsp;ms<br>1.18<br>10746KB<br>**11.83** | 154.52&nbsp;ms<br>1.41<br>8733KB<br>**9.62** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;21.97&nbsp;ms<br>1.00<br>171KB<br>1.00 | 22.36&nbsp;ms<br>$\color{#d97706}{1.02}$<br>198KB<br>$\color{#ea580c}{1.16}$ | 20.83&nbsp;ms<br>0.95<br>245KB<br>1.44 | 24.27&nbsp;ms<br>1.10<br>364KB<br>**2.13** | 🏆&nbsp;3.48&nbsp;ms<br>**0.16**<br>663KB<br>**3.89** | 23.53&nbsp;ms<br>1.07<br>292KB<br>1.71 | 26.46&nbsp;ms<br>1.20<br>653KB<br>**3.83** | 24.96&nbsp;ms<br>1.14<br>1440KB<br>**8.44** | 28.70&nbsp;ms<br>1.31<br>1161KB<br>**6.80** |

### 调用形态对照（读取三态 / 写入两态）

同一个查询或写入，会话形态不同，开销差一档。下表是 PerfHub 同批实测（2,000 档，批次 `history-20261206-152558.json`，2026-12-06），读取按**每键**折算（单会话 32 键循环按 32 除），写入按**每操作**，括号内为相对 per-op 形态的变化。

| 方言 | per-op（每操作新建会话） | 长会话（单会话 32 键循环） | 池化租还（每操作一租期） |
|---|---:|---:|---:|
| SQLite | 6.7 µs / 2.3KB | 3.5 µs / 0.7KB（−48% / −70%） | 3.6 µs / 0.9KB（−46% / −61%） |
| MySQL | 213.4 µs / 5.3KB | 183.4 µs / 3.0KB（−14% / −44%） | 204.5 µs / 3.6KB（−4% / −32%） |
| PostgreSQL | 229.6 µs / 4.4KB | 237.4 µs / 2.6KB（+3% / −41%） | 199.1 µs / 2.8KB（−13% / −36%） |

| 方言 | Insert per-op | Insert 池化 | Update per-op | Update 池化 | BulkInsert（2,000 行） | BulkInsert 池化 |
|---|---:|---:|---:|---:|---:|---:|
| SQLite | 20.1 µs / 2.8KB | 15.2 µs / 1.0KB（−24% / −64%） | 7.3 µs / 3.2KB | 5.1 µs / 1.0KB（−30% / −69%） | 3.21 ms / 1.72MB | 2.92 ms / 1.72MB（−9% / +0%） |
| MySQL | 4.18 ms / 16.9KB | 4.11 ms / 14.2KB（−2% / −16%） | 211.3 µs / 6.2KB | 206.7 µs / 3.2KB（−2% / −48%） | 11.64 ms / 483KB | 11.84 ms / 509KB（+2% / +5%） |
| PostgreSQL | 1.41 ms / 7.8KB | 1.43 ms / 5.2KB（+1% / −33%） | 1.56 ms / 8.4KB | 1.32 ms / 5.7KB（−15% / −33%） | 5.25 ms / 345KB | 5.01 ms / 348KB（−4% / +1%） |

**多键点读**：同形状的多键读改用 `GetByKeyManyAsync`（SQLite 单参数 `json_each`、PostgreSQL `= ANY(数组)`、MySQL `JSON_TABLE` 键集——8.0.4 以下回退分批 `IN`），比逐键 `GetAsync` 快 5.0 至 7.8 倍、内存低 3.2 至 3.5 倍（`bench/crossbench/ReadManyProbe`，100 / 1000 / 10000 三档，2026-11-05）。

**形态选择判据**：

- 会话寿命跨多个操作（同一请求里多次读写、报表批次）：用长会话，别每操作新建。读取省约四成时延与三分之二内存（SQLite）；写入池化跨三方言省 4% 至 30% 时延，PG Update 是唯一例外（+2%）。
- 每请求一会话（Web/服务端的典型形状）：用 `DataSessionPool` 租还，收益与长会话同量级（SQLite −40% 对 −41%；PG 池化 −18% 优于长会话 −1%；MySQL 两种形态都比 per-op 慢 5% 至 9%），且不需要在业务代码里传会话对象。
- 一次性调用或低频操作：per-op 形态即可，池化只会多一次租还。
- 单次大调用（整批批量插入）：池化不划算，租还开销摊在单次调用上，实测 SQLite +2%、PostgreSQL −1%、MySQL +5%（20,000 行档）。2,000 行档 MySQL 池化的租还开销占比更大且单批波动明显（同档复测 +11%~+37%），大调用一律用 per-op。

### 复现

```bash
# 周度全量（横评 + 微基准 + PerfHub + 门禁 + 报告，约 34 分钟，需本机 PG / MySQL 容器）
dotnet run --project tools/PalORM.PerfCli -c Release -- full --with-crossbench
# 只跑横评批
dotnet run --project tools/PalORM.PerfCli -c Release -- crossbench
```

说明：9 组同批同轮，比值只在同一批内可比；跨机绝对值不可比。87 行完整明细（全部 17 操作、两档、三方言，含时延与内存百分比）见 [性能全量报告-2026-12-06.md](docs/性能全量报告-2026-12-06.md)。PalORM 自身回归（微基准、并发、内存曲线、长稳）由 PerfHub 夹具单独度量，见 [bench/perfhub/README.md](bench/perfhub/README.md)。

## 🚀 快速开始

> `.NET 10`（全部包单目标 `net10.0`）+ SDK 版本由 `global.json` 精确钉住（当前 `10.0.401`），IDE 需支持 Roslyn 源生成器；Native AOT 发布另需约 4 GB 内存（ILC 编译期，非运行时）。

```xml
<PackageReference Include="PalORM.PostgreSql" Version="7.3.0" />   <!-- 或 PalORM.MySql / PalORM.Sqlite -->
<PackageReference Include="PalORM.SourceGen" Version="7.3.0" PrivateAssets="all" />
```

Provider 包自动带入 `PalORM.Core` 与驱动；源生成器须另行引用 `PalORM.SourceGen`（`PrivateAssets="all"` 使它不流向下游）。六步跑通，完整写法与决策项见[最佳实践](docs/最佳实践.md)。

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

### 建表与种子

```csharp
await db.MigrateAsync();                                                                    // 三方言 DDL，幂等；FK 按依赖拓扑序
await db.SeedAsync([new User { Id = 1, Email = "admin@example.com", CreatedAt = DateTime.UtcNow }]);   // 事务内幂等 Upsert
List<string> missing = await db.ValidateSchemaAsync<User>();                                // 对照实体查缺列
```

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
| SQLite     | **3.54.1**（SQLite3MC 2.7.1） | Microsoft.Data.Sqlite.Core 11.0.0      | **3.35+**（`INSERT ... RETURNING`，代码无条件声明支持）；批删 `json_each` 走运行时探针，不可用即回退 `IN` |

> 已验证版本为 CI 实测。MySQL 8.0.19 与 SQLite 3.35 是源码可查的语法分支；SQLite `json_each` 与 MySQL `JSON_TABLE`（8.0.4+）走运行时引擎能力探测，不可用即回退；PostgreSQL 不做版本校验。

## 🗂️ 仓库结构

```text
Pal.ORM/
├── src/                                  # 产品代码（5 个 NuGet 包 + 共享源）
│   ├── PalORM.Core/                      # 运行时：会话、查询构建、批量、事务、池
│   ├── PalORM.SourceGen/                 # 分析器与源生成器（PALORM001-063）
│   ├── PalORM.Sqlite/                    # 三方言驱动适配
│   ├── PalORM.PostgreSql/
│   ├── PalORM.MySql/
│   ├── PalORM.Testing/                   # 测试辅助包（故障注入连接/命令）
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
