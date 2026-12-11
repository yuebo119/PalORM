<div align="center">

# PalORM

**面向 Native AOT 的 .NET 10 微 ORM：实体 CRUD 编译时生成，运行时零反射**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/PalORM.Core)](https://www.nuget.org/packages/PalORM.Core)
[![CI](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

[![Native AOT](https://img.shields.io/badge/Native_AOT-3_dialects_verified-512BD4)](docs/AOT部署指南.md)
[![Diagnostics](https://img.shields.io/badge/Compile--time_diagnostics-55_rules-512BD4)](docs/API参考.md)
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
- **编译期安全网**：55 条 Roslyn 诊断覆盖缺主键、租户列可空绕过隔离、乐观锁基线为 0、循环内 N+1 等形态。缺主键与租户列两项为 Error 级默认阻断，N+1 与乐观锁基线为 Warning 级（本项目开启 `TreatWarningsAsErrors`，构建期同样拦截）；除生成器跳过实体（无位置）与大文件降级提示（只到文件级）2 条外均可定位到声明或 `.sql` 出错行列（PALORM061/062）。
- **全链路 Native AOT**：SQLite / PostgreSQL / MySQL 三方言 AOT 发布与原生运行全部通过，消费方不需要 TrimmerRootAssembly。
- **基准级性能**：单行 CRUD 与 ADO.NET 手写基准同量级，批量写按方言自动选择 PG Binary COPY、MySQL LOAD DATA、SQLite 行预编译与 json_each 批删，Web 一请求一会话形态内置会话池。
- **企业级横切**：多租户列隔离、乐观锁、软删除、审计拦截器、读写分离、咨询锁、弹性重试与熔断开箱即用。
- **SQL 资产编译期管理**：`[SqlFile]` 嵌入并校验 .sql，`[SqlTemplate]` 把插值 SQL 常量化，AutoTagging（`PalORMAutoTagging=true` opt-in）自动注入“文件:行号 成员”定位注释。
- **运维与可观测**：健康检查、跨方言统一异常族、OpenTelemetry tracing 与 metrics 内置。
- **方言专属能力**：PG 的 UNNEST、咨询锁、LISTEN/NOTIFY、pgvector 文本边界（`VectorText` + `::vector` cast）与 JSONB 路径查询，MySQL 的 local_infile 降级与 UPDATE JOIN，SQLite 的驱动层 AES-256 静态加密与 PRAGMA 自动调优。
- **Schema 与种子**：`MigrateAsync` 按外键拓扑序执行三方言 DDL，`SeedAsync` 事务内幂等种子，`ValidateSchemaAsync` 对照实体返回缺失列。
- **零依赖核心**：PalORM.Core 无第三方运行时依赖，代码只用 BCL、ADO.NET 抽象与共享框架内的日志抽象；构建期仅 SonarAnalyzer（`PrivateAssets=all`，不进消费方依赖；SourceLink 由 .NET 10 SDK 内置，无显式包引用）。

## 🆚 与主流 ORM 对比

> 版本（2026-12-10 核对）：PalORM 7.5.0 · Dapper 2.1.100 + Dapper.AOT 1.1.0 · EF Core 10.0.15 · RepoDb 1.17.1。

| 特性                    | **PalORM**                                                      | Dapper                                                               | EF Core                                                         | RepoDb                                       |
| ----------------------- |:---------------------------------------------------------------:|:--------------------------------------------------------------------:|:---------------------------------------------------------------:|:--------------------------------------------:|
| **AOT 与生成时机**      | ✓ 实体 CRUD 的 SQL / 参数绑定 / 映射 / DDL 全部编译期生成；链式查询运行期构建 SQL，运行时零反射 | △ 手写 SQL；Dapper.AOT 可选（拦截器式源生成）                        | △ 运行时表达式树 + 模型构建；AOT 须 Compiled Model + 预编译查询 | △ 运行时反射 + 表达式编译，AOT 靠裁剪注解    |
| **编译时类型诊断**      | ✓ 55 条（50 分析器 + 5 生成器），可跳转声明或 .sql 行列        | ❌ 运行时失败                                                         | △ 迁移检查（设计时）                                            | ❌ 运行时失败                                 |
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

| 选型维度             | PalORM 7.5.0                                                                    | Dapper.AOT 1.1.0                                                                    | RepoDb 1.17.1                                              | EF Core 10.0.15                                      | FreeSql 3.5.312                                                                  |
| -------------------- | ------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------- | ---------------------------------------------------------- | --------------------------------------------------- | -------------------------------------------------------------------------------- |
| **实现路线**         | 实体 CRUD 编译期源生成，链式查询运行期构建；运行时零反射                          | 源生成 + 拦截器替换调用点                                                           | 运行时表达式树，AOT 下解释执行                             | 运行时表达式树编译 + 模型构建                       | 运行时反射，无 AOT 适配                                                          |
| **AOT 支持程度**     | ✅ **完全支持**：三方言发布通过，零 IL 告警，5 平台 CI 矩阵                        | 🟦 **高**：核心 API 生成实现，须显式启用                                             | 🟨 **中**：常规实体与 LINQ 可用                             | 🟧 **低**：Compiled Model + 预编译查询，实验性       | 🟥 **不支持**：零注解、无 AOT CI，默认发布 9 项中 7 项失败                        |
| **缺陷与失败模式**   | 多数不支持形态编译期诊断；`BulkUpdateSetBasedAsync`+`[ConcurrencyCheck]` 仅 Warning，`WhereJson` 非 PG 与 SQLite `ForUpdate/ForShare` 等在运行期抛 `NotSupportedException` | 未覆盖 API 回退反射（不安全）；Contrib 与非泛型 `typeof` 不支持；拦截器配错静默失效 | dynamic / Expando 标注不安全；仅 SQLite 冒烟；解释执行降速 | 预编译查询与模型须手写并随模型维护；能力为 JIT 子集 | 须 TrimmerRootAssembly 保根；开分析器 212 条 IL 警告；执行期崩溃（构造函数被裁） |
| **AOT 下性能**       | AOT 无分层编译与动态 PGO，稳态吞吐与 JIT 存在部署形态差异；跨形态只比同批同形态比值 | 绕开反射，官方定位 AOT 安全                                                         | 单查询高于 JIT                                             | 依赖预编译，无性能承诺                              | 解释降级 + 首次元数据构建成本                                                    |
| **集成约束**         | `[Table]` / `[Projection]` 注解 + 公共无参构造；生成器随包分发                  | 存量调用零改写；显式 opt-in；TypeHandler 声明式注册                                 | 开箱即用；AOT 下规避动态 API                               | 须预编译查询 + Compiled Model                       | 须 TrimmerRootAssembly + 逐项原生冒烟                                            |
| **逃生舱与功能边界** | `FormattableString` / `[SqlFile]` 是 AOT 安全出口；无动态实体、无完整 LINQ 翻译 | 未覆盖调用只能改写形态；与主包允许细微行为差异                                      | 无安全出口；JIT 下 API 面宽，22 个 Provider                | 无逃生舱承诺；JIT 功能最全                          | 无逃生舱；功能面最广，AOT 责任在使用方                                           |

> 色标（AOT 下）：✅ 完全支持 · 🟦 高（有缺陷）· 🟨 中 · 🟧 低 · 🟥 不支持

## 📊 性能

> **测试环境**：AMD Ryzen 9 8945HX · Windows 10 22H2 · .NET 10.0.15（`net10.0` 单目标实测）· SQLite 临时文件库（WAL + 2 MB cache + mmap，7.2.0 起默认）· PostgreSQL 18.6 / MySQL 8.4.11 本机容器。
>
> **数据来源**：9 组同批同轮采集，2026-12-10，批次 `crossbench-20261210-160516.json`（1566 条测量，两遍反序）；PalORM 列代码基线 7.5.0（net10 适配）。9 组为 PalORM / Dapper / Dapper.AOT / linq2db / EF Core / SqlSugar / FreeSql / RepoDb 与 ADO.NET 手写 SQL（基准），各用生态惯用写法。历史完整报告见 [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md)，图表见 [横评图表-20261206.html](docs/perf/横评图表-20261206.html)（图示为 12-06 批，组间相对关系稳定）。

### 总览

9 组 × 三方言 × 两档（2000 / 20000）× 17 操作（事务仅最小档）= **87 格**，每操作两遍反序取平均；所有倍数以同批 ADO.NET 手写 SQL 为基准 1.00，小于 1 为更快。

| 组 | 胜场 /87 | 时延中位比 | 内存中位比 |
|---|---:|---:|---:|
| ADO | — | 1.00 | 1.00 |
| PalORM | 22 | 1.01 | 1.00 |
| Dapper.AOT | 10 | 1.08 | 1.16 |
| RepoDb | 4 | 1.14 | 1.46 |
| EF Core | 8 | 3.03 | 8.69 |
| Dapper | 2 | 1.12 | 1.69 |
| FreeSql | 0 | 1.46 | 2.02 |
| linq2db | 4 | 1.19 | 2.12 |
| SqlSugar | 2 | 1.56 | 3.39 |

- **PalORM**：胜场 22/87（25%），时延中位比 **1.01**，内存中位比 **1.00**；单行读写与批量写与 ADO 地板持平（批量删除 0.39 至 1.01 倍、内存 0.10 倍），最差格 MySQL/QueryAll/20000 为 1.77 倍。
- **最大离群**：SqlSugar UpsertBatch（SQLite 123.6 倍、114.1 倍）、EF Core UpsertBatch（SQLite 57.1 倍，每操作 DbContext 形态）。

### 操作对照（时延 [倍数] 与内存 [相对基准]，颜色同百分比六档）

> 🏆 = 时延最快组 · 💾 = 内存最省组（均含 ADO 基准）

#### SQLite（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;7.1&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 🏆&nbsp;6.3&nbsp;µs<br>$\color{#65a30d}{0.89}$<br>2.3KB<br>$\color{#ea580c}{1.10}$ | 6.8&nbsp;µs<br>0.96<br>2.1KB<br>1.00 | 13.6&nbsp;µs<br>1.91<br>4.5KB<br>**2.14** | 160.2&nbsp;µs<br>**22.56**<br>53.8KB<br>**25.44** | 9.2&nbsp;µs<br>1.30<br>2.8KB<br>1.34 | 36.8&nbsp;µs<br>**5.18**<br>10.3KB<br>**4.87** | 14.9&nbsp;µs<br>**2.10**<br>6.6KB<br>**3.11** | 88.4&nbsp;µs<br>**12.45**<br>30.4KB<br>**14.40** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;6.2&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 6.2&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.3KB<br>$\color{#ea580c}{1.10}$ | 7.6&nbsp;µs<br>1.22<br>2.1KB<br>1.00 | 8.6&nbsp;µs<br>1.38<br>4.5KB<br>**2.10** | 101.6&nbsp;µs<br>**16.26**<br>54.2KB<br>**25.53** | 7.0&nbsp;µs<br>1.13<br>2.8KB<br>1.33 | 33.3&nbsp;µs<br>**5.33**<br>10.4KB<br>**4.91** | 16.9&nbsp;µs<br>**2.70**<br>6.6KB<br>**3.10** | 82.1&nbsp;µs<br>**13.14**<br>30.3KB<br>**14.24** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.04&nbsp;ms<br>1.00<br>309KB<br>1.00 | 🏆&nbsp;💾&nbsp;969.9&nbsp;µs<br>$\color{#2563eb}{0.93}$<br>292KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.10<br>356KB<br>1.15 | 1.19&nbsp;ms<br>1.14<br>372KB<br>1.21 | 1.39&nbsp;ms<br>1.34<br>733KB<br>**2.37** | 1.39&nbsp;ms<br>1.33<br>513KB<br>1.66 | 1.44&nbsp;ms<br>1.39<br>314KB<br>1.02 | 1.37&nbsp;ms<br>1.31<br>311KB<br>1.01 | 3.08&nbsp;ms<br>**2.96**<br>580KB<br>1.88 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 9.77&nbsp;ms<br>1.00<br>3340KB<br>1.00 | 🏆&nbsp;💾&nbsp;9.72&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2984KB<br>$\color{#65a30d}{0.89}$ | 11.72&nbsp;ms<br>1.20<br>3814KB<br>1.14 | 11.76&nbsp;ms<br>1.20<br>3972KB<br>1.19 | 13.97&nbsp;ms<br>1.43<br>7150KB<br>**2.14** | 14.27&nbsp;ms<br>1.46<br>5386KB<br>1.61 | 13.93&nbsp;ms<br>1.43<br>3356KB<br>1.00 | 13.93&nbsp;ms<br>1.43<br>3353KB<br>1.00 | 31.68&nbsp;ms<br>**3.24**<br>5916KB<br>1.77 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;952.1&nbsp;µs<br>1.00<br>309KB<br>1.00 | 💾&nbsp;963.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.21<br>356KB<br>1.15 | 1.17&nbsp;ms<br>1.23<br>372KB<br>1.21 | 1.37&nbsp;ms<br>1.44<br>733KB<br>**2.38** | 1.38&nbsp;ms<br>1.45<br>513KB<br>1.66 | 1.44&nbsp;ms<br>1.51<br>314KB<br>1.02 | 1.37&nbsp;ms<br>1.44<br>311KB<br>1.01 | 3.06&nbsp;ms<br>**3.21**<br>579KB<br>1.88 |
| QueryAll | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;9.89&nbsp;ms<br>1.00<br>3340KB<br>1.00 | 💾&nbsp;10.02&nbsp;ms<br>$\color{#d97706}{1.01}$<br>2985KB<br>$\color{#65a30d}{0.89}$ | 11.68&nbsp;ms<br>1.18<br>3814KB<br>1.14 | 11.75&nbsp;ms<br>1.19<br>3971KB<br>1.19 | 13.77&nbsp;ms<br>1.39<br>7150KB<br>**2.14** | 14.42&nbsp;ms<br>1.46<br>5387KB<br>1.61 | 14.13&nbsp;ms<br>1.43<br>3356KB<br>1.00 | 13.60&nbsp;ms<br>1.38<br>3353KB<br>1.00 | 31.34&nbsp;ms<br>**3.17**<br>5915KB<br>1.77 |
| Insert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;17.9&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 🏆&nbsp;17.6&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>2.9KB<br>$\color{#d97706}{1.03}$ | 18.0&nbsp;µs<br>1.01<br>2.8KB<br>1.02 | 19.9&nbsp;µs<br>1.11<br>3.1KB<br>1.10 | 133.3&nbsp;µs<br>**7.45**<br>57.7KB<br>**20.76** | 18.6&nbsp;µs<br>1.04<br>3.6KB<br>1.28 | 30.9&nbsp;µs<br>1.72<br>5.8KB<br>**2.08** | 23.6&nbsp;µs<br>1.32<br>13.8KB<br>**4.96** | 57.2&nbsp;µs<br>**3.20**<br>12.2KB<br>**4.39** |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;17.4&nbsp;µs<br>1.00<br>2.9KB<br>1.00 | 17.4&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.9KB<br>$\color{#d97706}{1.01}$ | 💾&nbsp;17.9&nbsp;µs<br>1.03<br>2.8KB<br>0.99 | 21.2&nbsp;µs<br>1.22<br>3.0KB<br>1.05 | 107.0&nbsp;µs<br>**6.15**<br>57.5KB<br>**20.11** | 18.3&nbsp;µs<br>1.05<br>3.6KB<br>1.26 | 31.0&nbsp;µs<br>1.78<br>5.8KB<br>**2.02** | 21.4&nbsp;µs<br>1.23<br>13.7KB<br>**4.79** | 61.5&nbsp;µs<br>**3.54**<br>12.2KB<br>**4.27** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;7.2&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 7.3&nbsp;µs<br>$\color{#d97706}{1.01}$<br>2.8KB<br>$\color{#ea580c}{1.13}$ | 7.8&nbsp;µs<br>1.08<br>2.8KB<br>1.11 | 9.1&nbsp;µs<br>1.26<br>4.0KB<br>1.61 | 104.0&nbsp;µs<br>**14.45**<br>57.8KB<br>**22.98** | 8.1&nbsp;µs<br>1.12<br>3.3KB<br>1.30 | 20.4&nbsp;µs<br>**2.84**<br>7.5KB<br>**2.97** | 10.6&nbsp;µs<br>1.47<br>13.2KB<br>**5.26** | 44.1&nbsp;µs<br>**6.12**<br>14.8KB<br>**5.90** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;8.2&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 🏆&nbsp;7.2&nbsp;µs<br>$\color{#65a30d}{0.88}$<br>2.8KB<br>$\color{#ea580c}{1.13}$ | 8.6&nbsp;µs<br>1.05<br>2.8KB<br>1.11 | 9.2&nbsp;µs<br>1.13<br>4.0KB<br>1.60 | 103.2&nbsp;µs<br>**12.67**<br>57.8KB<br>**22.93** | 8.1&nbsp;µs<br>0.99<br>3.3KB<br>1.30 | 23.2&nbsp;µs<br>**2.85**<br>7.5KB<br>**2.98** | 12.3&nbsp;µs<br>1.52<br>13.2KB<br>**5.26** | 54.7&nbsp;µs<br>**6.71**<br>14.9KB<br>**5.91** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;2.54&nbsp;ms<br>1.00<br>1759KB<br>1.00 | 2.58&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1758KB<br>$\color{#6b7280}{1.00}$ | 4.23&nbsp;ms<br>1.67<br>4353KB<br>**2.47** | 16.78&nbsp;ms<br>**6.60**<br>2705KB<br>1.54 | 19.55&nbsp;ms<br>**7.69**<br>17796KB<br>**10.12** | 4.23&nbsp;ms<br>1.66<br>4354KB<br>**2.48** | 10.13&nbsp;ms<br>**3.99**<br>6818KB<br>**3.88** | 💾&nbsp;2.91&nbsp;ms<br>1.15<br>1283KB<br>0.73 | 5.91&nbsp;ms<br>**2.33**<br>4508KB<br>**2.56** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;27.71&nbsp;ms<br>1.00<br>17564KB<br>1.00 | 28.54&nbsp;ms<br>$\color{#d97706}{1.03}$<br>17563KB<br>$\color{#6b7280}{1.00}$ | 45.03&nbsp;ms<br>1.63<br>43519KB<br>**2.48** | 159.20&nbsp;ms<br>**5.75**<br>26712KB<br>1.52 | 238.07&nbsp;ms<br>**8.59**<br>176995KB<br>**10.08** | 45.74&nbsp;ms<br>1.65<br>43531KB<br>**2.48** | 121.12&nbsp;ms<br>**4.37**<br>69404KB<br>**3.95** | 💾&nbsp;31.15&nbsp;ms<br>1.12<br>11164KB<br>0.64 | 74.95&nbsp;ms<br>**2.70**<br>45948KB<br>**2.62** |
| BulkUpdate | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.31&nbsp;ms<br>1.00<br>1735KB<br>1.00 | 2.42&nbsp;ms<br>$\color{#d97706}{1.05}$<br>1736KB<br>$\color{#6b7280}{1.00}$ | 8.53&nbsp;ms<br>**3.70**<br>5641KB<br>**3.25** | 7.00&nbsp;ms<br>**3.03**<br>5307KB<br>**3.06** | 25.74&nbsp;ms<br>**11.16**<br>18480KB<br>**10.65** | 8.85&nbsp;ms<br>**3.84**<br>6501KB<br>**3.75** | 13.70&nbsp;ms<br>**5.94**<br>7405KB<br>**4.27** | 14.09&nbsp;ms<br>**6.11**<br>26422KB<br>**15.23** | 5.62&nbsp;ms<br>**2.43**<br>4501KB<br>**2.59** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.05&nbsp;ms<br>1.00<br>17398KB<br>1.00 | 26.50&nbsp;ms<br>$\color{#d97706}{1.06}$<br>17403KB<br>$\color{#6b7280}{1.00}$ | 91.36&nbsp;ms<br>**3.65**<br>56487KB<br>**3.25** | 74.73&nbsp;ms<br>**2.98**<br>53103KB<br>**3.05** | 326.37&nbsp;ms<br>**13.03**<br>184054KB<br>**10.58** | 92.50&nbsp;ms<br>**3.69**<br>65078KB<br>**3.74** | 140.91&nbsp;ms<br>**5.63**<br>77171KB<br>**4.44** | 143.15&nbsp;ms<br>**5.72**<br>264280KB<br>**15.19** | 78.59&nbsp;ms<br>**3.14**<br>45848KB<br>**2.64** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 772.2&nbsp;µs<br>1.00<br>197KB<br>1.00 | 🏆&nbsp;💾&nbsp;765.4&nbsp;µs<br>$\color{#d97706}{0.99}$<br>104KB<br>$\color{#16a34a}{0.53}$ | 22.17&nbsp;ms<br>**28.71**<br>1600KB<br>**8.12** | 19.99&nbsp;ms<br>**25.88**<br>3067KB<br>**15.56** | 9.27&nbsp;ms<br>**12.01**<br>2524KB<br>**12.80** | 22.11&nbsp;ms<br>**28.63**<br>1600KB<br>**8.12** | 1.53&nbsp;ms<br>1.98<br>568KB<br>**2.88** | 1.33&nbsp;ms<br>1.72<br>260KB<br>1.32 | 1.18&nbsp;ms<br>1.53<br>350KB<br>1.77 |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 8.36&nbsp;ms<br>1.00<br>2075KB<br>1.00 | 🏆&nbsp;💾&nbsp;8.35&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1096KB<br>$\color{#16a34a}{0.53}$ | 222.32&nbsp;ms<br>**26.59**<br>15983KB<br>**7.70** | 200.37&nbsp;ms<br>**23.96**<br>29958KB<br>**14.44** | 94.88&nbsp;ms<br>**11.35**<br>25226KB<br>**12.16** | 221.23&nbsp;ms<br>**26.46**<br>15983KB<br>**7.70** | 18.22&nbsp;ms<br>**2.18**<br>6095KB<br>**2.94** | 13.38&nbsp;ms<br>1.60<br>2707KB<br>1.30 | 14.03&nbsp;ms<br>1.68<br>4286KB<br>**2.07** |
| UpsertBatch | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.36&nbsp;ms<br>1.00<br>1735KB<br>1.00 | 2.51&nbsp;ms<br>$\color{#d97706}{1.06}$<br>1737KB<br>$\color{#6b7280}{1.00}$ | 109.52&nbsp;ms<br>**46.36**<br>8155KB<br>**4.70** | 18.24&nbsp;ms<br>**7.72**<br>11885KB<br>**6.85** | 19.51&nbsp;ms<br>**8.26**<br>5506KB<br>**3.17** | 4.10&nbsp;ms<br>1.73<br>4334KB<br>**2.50** | 3.77&nbsp;ms<br>1.60<br>2635KB<br>1.52 | 16.89&nbsp;ms<br>**7.15**<br>33710KB<br>**19.42** | 292.01&nbsp;ms<br>**123.61**<br>225522KB<br>**129.95** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.66&nbsp;ms<br>1.00<br>17400KB<br>1.00 | 27.09&nbsp;ms<br>$\color{#d97706}{1.06}$<br>17405KB<br>$\color{#6b7280}{1.00}$ | 1.07&nbsp;s<br>**41.58**<br>81510KB<br>**4.68** | 176.65&nbsp;ms<br>**6.88**<br>118907KB<br>**6.83** | 1.47&nbsp;s<br>**57.09**<br>58057KB<br>**3.34** | 45.11&nbsp;ms<br>1.76<br>43394KB<br>**2.49** | 54.58&nbsp;ms<br>**2.13**<br>27243KB<br>1.57 | 167.80&nbsp;ms<br>**6.54**<br>337156KB<br>**19.38** | 2.93&nbsp;s<br>**114.05**<br>2368.1MB<br>**139.37** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;54.4&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 59.3&nbsp;µs<br>$\color{#ea580c}{1.09}$<br>18.4KB<br>$\color{#d97706}{1.03}$ | 67.3&nbsp;µs<br>1.24<br>20.8KB<br>1.16 | 68.0&nbsp;µs<br>1.25<br>25.1KB<br>1.40 | 186.9&nbsp;µs<br>**3.44**<br>92.1KB<br>**5.13** | 78.8&nbsp;µs<br>1.45<br>29.3KB<br>1.63 | 108.0&nbsp;µs<br>1.99<br>28.0KB<br>1.56 | 84.6&nbsp;µs<br>1.56<br>23.4KB<br>1.30 | 237.1&nbsp;µs<br>**4.36**<br>63.7KB<br>**3.55** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;53.9&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 58.5&nbsp;µs<br>$\color{#d97706}{1.09}$<br>18.4KB<br>$\color{#d97706}{1.03}$ | 66.5&nbsp;µs<br>1.23<br>20.8KB<br>1.16 | 66.9&nbsp;µs<br>1.24<br>25.1KB<br>1.40 | 182.9&nbsp;µs<br>**3.40**<br>92.1KB<br>**5.13** | 78.0&nbsp;µs<br>1.45<br>29.3KB<br>1.63 | 108.0&nbsp;µs<br>**2.00**<br>28.0KB<br>1.56 | 84.7&nbsp;µs<br>1.57<br>23.4KB<br>1.30 | 235.0&nbsp;µs<br>**4.36**<br>63.7KB<br>**3.55** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 130.9&nbsp;µs<br>1.00<br>47.4KB<br>1.00 | 🏆&nbsp;💾&nbsp;74.4&nbsp;µs<br>$\color{#16a34a}{0.57}$<br>17.5KB<br>$\color{#16a34a}{0.37}$ | 251.1&nbsp;µs<br>1.92<br>101KB<br>**2.13** | 258.9&nbsp;µs<br>1.98<br>91.7KB<br>1.94 | 308.3&nbsp;µs<br>**2.36**<br>209KB<br>**4.41** | 248.6&nbsp;µs<br>1.90<br>101KB<br>**2.14** | 166.9&nbsp;µs<br>1.28<br>45.3KB<br>0.96 | 148.4&nbsp;µs<br>1.13<br>36.9KB<br>0.78 | 352.2&nbsp;µs<br>**2.69**<br>110KB<br>**2.33** |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 127.8&nbsp;µs<br>1.00<br>48.0KB<br>1.00 | 🏆&nbsp;💾&nbsp;76.2&nbsp;µs<br>$\color{#16a34a}{0.60}$<br>18.9KB<br>$\color{#16a34a}{0.39}$ | 241.6&nbsp;µs<br>1.89<br>102KB<br>**2.12** | 280.4&nbsp;µs<br>**2.20**<br>92.4KB<br>1.93 | 305.2&nbsp;µs<br>**2.39**<br>209KB<br>**4.36** | 241.9&nbsp;µs<br>1.89<br>102KB<br>**2.13** | 165.6&nbsp;µs<br>1.30<br>49.4KB<br>1.03 | 147.8&nbsp;µs<br>1.16<br>38.2KB<br>0.80 | 348.4&nbsp;µs<br>**2.73**<br>113KB<br>**2.35** |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;4.5&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 5.2&nbsp;µs<br>$\color{#ea580c}{1.17}$<br>2.0KB<br>$\color{#dc2626}{1.99}$ | 4.8&nbsp;µs<br>1.09<br>1.1KB<br>1.11 | 5.1&nbsp;µs<br>1.15<br>1.3KB<br>1.33 | 79.2&nbsp;µs<br>**17.81**<br>51.5KB<br>**51.31** | 4.9&nbsp;µs<br>1.10<br>1.1KB<br>1.07 | 33.1&nbsp;µs<br>**7.44**<br>5.9KB<br>**5.87** | 7.4&nbsp;µs<br>1.66<br>2.4KB<br>**2.34** | 62.2&nbsp;µs<br>**13.99**<br>25.7KB<br>**25.62** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;9.1&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 9.7&nbsp;µs<br>$\color{#d97706}{1.07}$<br>2.0KB<br>$\color{#dc2626}{1.98}$ | 🏆&nbsp;8.2&nbsp;µs<br>0.90<br>1.1KB<br>1.11 | 9.6&nbsp;µs<br>1.05<br>1.3KB<br>1.32 | 83.8&nbsp;µs<br>**9.20**<br>51.5KB<br>**50.73** | 9.2&nbsp;µs<br>1.01<br>1.1KB<br>1.07 | 227.0&nbsp;µs<br>**24.95**<br>6.4KB<br>**6.33** | 11.1&nbsp;µs<br>1.22<br>2.4KB<br>**2.33** | 259.1&nbsp;µs<br>**28.47**<br>26.3KB<br>**25.84** |

#### MySQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;203.9&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 🏆&nbsp;202.0&nbsp;µs<br>$\color{#d97706}{0.99}$<br>5.6KB<br>$\color{#ea580c}{1.29}$ | 206.3&nbsp;µs<br>1.01<br>5.1KB<br>1.18 | 214.1&nbsp;µs<br>1.05<br>8.4KB<br>1.92 | 713.9&nbsp;µs<br>**3.50**<br>94.8KB<br>**21.76** | 206.6&nbsp;µs<br>1.01<br>5.7KB<br>1.32 | 429.1&nbsp;µs<br>**2.10**<br>16.3KB<br>**3.73** | 221.8&nbsp;µs<br>1.09<br>9.3KB<br>**2.12** | 283.4&nbsp;µs<br>1.39<br>32.9KB<br>**7.54** |
| GetByKey | 20,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;203.7&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 203.7&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>5.6KB<br>$\color{#ea580c}{1.29}$ | 203.8&nbsp;µs<br>1.00<br>5.1KB<br>1.18 | 213.6&nbsp;µs<br>1.05<br>8.4KB<br>1.92 | 690.8&nbsp;µs<br>**3.39**<br>94.8KB<br>**21.78** | 🏆&nbsp;203.6&nbsp;µs<br>1.00<br>5.7KB<br>1.32 | 434.9&nbsp;µs<br>**2.14**<br>16.5KB<br>**3.79** | 207.4&nbsp;µs<br>1.02<br>9.2KB<br>**2.12** | 283.0&nbsp;µs<br>1.39<br>32.9KB<br>**7.55** |
| GetAllAsync | 2,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 1.09&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.09&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>227KB<br>$\color{#2563eb}{0.94}$ | 1.10&nbsp;ms<br>1.01<br>243KB<br>1.00 | 1.14&nbsp;ms<br>1.04<br>244KB<br>1.01 | 3.18&nbsp;ms<br>**2.91**<br>4502KB<br>**18.62** | 1.23&nbsp;ms<br>1.13<br>447KB<br>1.85 | 1.38&nbsp;ms<br>1.27<br>250KB<br>1.04 | 🏆&nbsp;1.08&nbsp;ms<br>0.99<br>244KB<br>1.01 | 1.40&nbsp;ms<br>1.28<br>258KB<br>1.07 |
| GetAllAsync | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 9.62&nbsp;ms<br>1.00<br>2580KB<br>1.00 | 💾&nbsp;9.52&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2225KB<br>$\color{#65a30d}{0.86}$ | 9.74&nbsp;ms<br>1.01<br>2581KB<br>1.00 | 9.94&nbsp;ms<br>1.03<br>2584KB<br>1.00 | 31.38&nbsp;ms<br>**3.26**<br>47387KB<br>**18.37** | 11.15&nbsp;ms<br>1.16<br>4619KB<br>1.79 | 10.86&nbsp;ms<br>1.13<br>2593KB<br>1.00 | 🏆&nbsp;7.92&nbsp;ms<br>0.82<br>2578KB<br>1.00 | 12.70&nbsp;ms<br>1.32<br>2605KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.08&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.09&nbsp;ms<br>$\color{#d97706}{1.01}$<br>229KB<br>$\color{#2563eb}{0.95}$ | 1.10&nbsp;ms<br>1.02<br>243KB<br>1.00 | 1.11&nbsp;ms<br>1.03<br>244KB<br>1.01 | 3.16&nbsp;ms<br>**2.92**<br>4502KB<br>**18.62** | 1.20&nbsp;ms<br>1.11<br>447KB<br>1.85 | 1.39&nbsp;ms<br>1.29<br>251KB<br>1.04 | 1.08&nbsp;ms<br>1.00<br>244KB<br>1.01 | 1.40&nbsp;ms<br>1.30<br>258KB<br>1.07 |
| QueryAll | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 9.48&nbsp;ms<br>1.00<br>2580KB<br>1.00 | 💾&nbsp;9.44&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>2229KB<br>$\color{#65a30d}{0.86}$ | 9.63&nbsp;ms<br>1.02<br>2582KB<br>1.00 | 9.84&nbsp;ms<br>1.04<br>2583KB<br>1.00 | 34.31&nbsp;ms<br>**3.62**<br>47395KB<br>**18.37** | 10.95&nbsp;ms<br>1.15<br>4619KB<br>1.79 | 10.86&nbsp;ms<br>1.14<br>2593KB<br>1.01 | 🏆&nbsp;7.92&nbsp;ms<br>0.84<br>2579KB<br>1.00 | 12.78&nbsp;ms<br>1.35<br>2605KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 3.74&nbsp;ms<br>1.00<br>16.0KB<br>1.00 | 🏆&nbsp;3.60&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>15.8KB<br>$\color{#2563eb}{0.99}$ | 💾&nbsp;3.63&nbsp;ms<br>0.97<br>14.9KB<br>0.93 | 3.63&nbsp;ms<br>0.97<br>16.4KB<br>1.02 | 4.79&nbsp;ms<br>1.28<br>120KB<br>**7.47** | 3.68&nbsp;ms<br>0.98<br>15.7KB<br>0.98 | 4.06&nbsp;ms<br>1.09<br>21.6KB<br>1.35 | 3.65&nbsp;ms<br>0.98<br>26.2KB<br>1.64 | 3.70&nbsp;ms<br>0.99<br>25.4KB<br>1.59 |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;3.69&nbsp;ms<br>1.00<br>15.6KB<br>1.00 | 3.78&nbsp;ms<br>$\color{#d97706}{1.03}$<br>16.5KB<br>$\color{#d97706}{1.06}$ | 💾&nbsp;3.73&nbsp;ms<br>1.01<br>15.5KB<br>0.99 | 3.75&nbsp;ms<br>1.02<br>16.7KB<br>1.07 | 5.52&nbsp;ms<br>1.50<br>121KB<br>**7.74** | 3.77&nbsp;ms<br>1.02<br>15.8KB<br>1.01 | 4.19&nbsp;ms<br>1.14<br>22.1KB<br>1.42 | 3.84&nbsp;ms<br>1.04<br>26.7KB<br>1.71 | 3.92&nbsp;ms<br>1.06<br>27.3KB<br>1.75 |
| Update | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 203.9&nbsp;µs<br>1.00<br>5.2KB<br>1.00 | 🏆&nbsp;197.1&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>5.7KB<br>$\color{#ea580c}{1.12}$ | 💾&nbsp;198.8&nbsp;µs<br>0.97<br>4.7KB<br>0.90 | 220.9&nbsp;µs<br>1.08<br>7.4KB<br>1.44 | 702.8&nbsp;µs<br>**3.45**<br>93.0KB<br>**18.06** | 208.9&nbsp;µs<br>1.02<br>5.1KB<br>0.99 | 409.9&nbsp;µs<br>**2.01**<br>12.9KB<br>**2.51** | 226.8&nbsp;µs<br>1.11<br>17.4KB<br>**3.38** | 257.5&nbsp;µs<br>1.26<br>17.8KB<br>**3.46** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;186.7&nbsp;µs<br>1.00<br>5.1KB<br>1.00 | 194.7&nbsp;µs<br>$\color{#d97706}{1.04}$<br>5.7KB<br>$\color{#ea580c}{1.13}$ | 💾&nbsp;203.6&nbsp;µs<br>1.09<br>4.7KB<br>0.92 | 203.6&nbsp;µs<br>1.09<br>7.4KB<br>1.46 | 673.1&nbsp;µs<br>**3.61**<br>92.9KB<br>**18.26** | 192.3&nbsp;µs<br>1.03<br>5.1KB<br>0.99 | 399.9&nbsp;µs<br>**2.14**<br>13.0KB<br>**2.55** | 228.2&nbsp;µs<br>1.22<br>17.4KB<br>**3.42** | 252.7&nbsp;µs<br>1.35<br>17.8KB<br>**3.50** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 11.24&nbsp;ms<br>1.00<br>479KB<br>1.00 | 🏆&nbsp;10.98&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>480KB<br>$\color{#6b7280}{1.00}$ | 26.71&nbsp;ms<br>**2.38**<br>6815KB<br>**14.24** | 💾&nbsp;10.98&nbsp;ms<br>0.98<br>478KB<br>1.00 | 78.30&nbsp;ms<br>**6.96**<br>20553KB<br>**42.94** | 32.17&nbsp;ms<br>**2.86**<br>6824KB<br>**14.26** | 17.04&nbsp;ms<br>1.52<br>3477KB<br>**7.27** | 18.23&nbsp;ms<br>1.62<br>1193KB<br>**2.49** | 13.94&nbsp;ms<br>1.24<br>2383KB<br>**4.98** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;55.73&nbsp;ms<br>1.00<br>4509KB<br>1.00 | 💾&nbsp;56.31&nbsp;ms<br>$\color{#d97706}{1.01}$<br>4503KB<br>$\color{#6b7280}{1.00}$ | 247.53&nbsp;ms<br>**4.44**<br>67983KB<br>**15.08** | 56.25&nbsp;ms<br>1.01<br>4505KB<br>1.00 | 564.18&nbsp;ms<br>**10.12**<br>204102KB<br>**45.27** | 245.24&nbsp;ms<br>**4.40**<br>67982KB<br>**15.08** | 123.01&nbsp;ms<br>**2.21**<br>35657KB<br>**7.91** | 188.40&nbsp;ms<br>**3.38**<br>10317KB<br>**2.29** | 94.46&nbsp;ms<br>1.69<br>24928KB<br>**5.53** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 8.44&nbsp;ms<br>1.00<br>4687KB<br>1.00 | 🏆&nbsp;8.38&nbsp;ms<br>$\color{#d97706}{0.99}$<br>3735KB<br>$\color{#65a30d}{0.80}$ | 10.65&nbsp;ms<br>1.26<br>6608KB<br>1.41 | 💾&nbsp;150.79&nbsp;ms<br>**17.86**<br>1049KB<br>**0.22** | 118.55&nbsp;ms<br>**14.05**<br>36316KB<br>**7.75** | 10.74&nbsp;ms<br>1.27<br>6609KB<br>1.41 | 9.63&nbsp;ms<br>1.14<br>2202KB<br>**0.47** | 9.08&nbsp;ms<br>1.08<br>4579KB<br>0.98 | 11.06&nbsp;ms<br>1.31<br>2349KB<br>0.50 |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 79.04&nbsp;ms<br>1.00<br>14936KB<br>1.00 | 🏆&nbsp;78.36&nbsp;ms<br>$\color{#d97706}{0.99}$<br>13999KB<br>$\color{#2563eb}{0.94}$ | 140.80&nbsp;ms<br>1.78<br>66091KB<br>**4.42** | 💾&nbsp;392.08&nbsp;ms<br>**4.96**<br>5351KB<br>**0.36** | 1.26&nbsp;s<br>**15.94**<br>361314KB<br>**24.19** | 141.07&nbsp;ms<br>1.78<br>66088KB<br>**4.42** | 93.74&nbsp;ms<br>1.19<br>23185KB<br>1.55 | 99.91&nbsp;ms<br>1.26<br>45801KB<br>**3.07** | 98.74&nbsp;ms<br>1.25<br>24420KB<br>1.63 |
| BulkDelete | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;PalORM | 11.17&nbsp;ms<br>1.00<br>880KB<br>1.00 | 💾&nbsp;12.96&nbsp;ms<br>$\color{#ea580c}{1.16}$<br>131KB<br>$\color{#16a34a}{0.15}$ | 11.92&nbsp;ms<br>1.07<br>1376KB<br>1.56 | 115.94&nbsp;ms<br>**10.38**<br>19930KB<br>**22.64** | 23.15&nbsp;ms<br>**2.07**<br>3778KB<br>**4.29** | 12.03&nbsp;ms<br>1.08<br>1440KB<br>1.64 | 17.22&nbsp;ms<br>1.54<br>650KB<br>0.74 | 11.71&nbsp;ms<br>1.05<br>283KB<br>**0.32** | 🏆&nbsp;11.07&nbsp;ms<br>0.99<br>368KB<br>**0.42** |
| BulkDelete | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 76.12&nbsp;ms<br>1.00<br>8652KB<br>1.00 | 💾&nbsp;73.76&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>1206KB<br>$\color{#16a34a}{0.14}$ | 71.22&nbsp;ms<br>0.94<br>13566KB<br>1.57 | 230.47&nbsp;ms<br>**3.03**<br>199914KB<br>**23.11** | 231.17&nbsp;ms<br>**3.04**<br>37786KB<br>**4.37** | 268.12&nbsp;ms<br>**3.52**<br>14117KB<br>1.63 | 174.71&nbsp;ms<br>**2.30**<br>6036KB<br>0.70 | 🏆&nbsp;68.66&nbsp;ms<br>0.90<br>2748KB<br>**0.32** | 182.17&nbsp;ms<br>**2.39**<br>4466KB<br>0.52 |
| UpsertBatch | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 7.78&nbsp;ms<br>1.00<br>2965KB<br>1.00 | 🏆&nbsp;7.59&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>2502KB<br>$\color{#65a30d}{0.84}$ | 9.99&nbsp;ms<br>1.28<br>6779KB<br>**2.29** | 💾&nbsp;175.25&nbsp;ms<br>**22.51**<br>1111KB<br>**0.37** | 14.37&nbsp;ms<br>1.85<br>10422KB<br>**3.52** | 10.09&nbsp;ms<br>1.30<br>6778KB<br>**2.29** | 8.76&nbsp;ms<br>1.13<br>2629KB<br>0.89 | 8.87&nbsp;ms<br>1.14<br>4749KB<br>1.60 | 295.21&nbsp;ms<br>**37.93**<br>224810KB<br>**75.82** |
| UpsertBatch | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 74.02&nbsp;ms<br>1.00<br>13158KB<br>1.00 | 🏆&nbsp;73.92&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>12700KB<br>$\color{#2563eb}{0.97}$ | 149.60&nbsp;ms<br>**2.02**<br>67743KB<br>**5.15** | 💾&nbsp;393.89&nbsp;ms<br>**5.32**<br>5409KB<br>**0.41** | 170.15&nbsp;ms<br>**2.30**<br>105863KB<br>**8.05** | 139.60&nbsp;ms<br>1.89<br>67736KB<br>**5.15** | 119.48&nbsp;ms<br>1.61<br>27161KB<br>**2.06** | 94.37&nbsp;ms<br>1.28<br>47462KB<br>**3.61** | 3.08&nbsp;s<br>**41.62**<br>2361.4MB<br>**183.77** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;251.8&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 265.1&nbsp;µs<br>$\color{#d97706}{1.05}$<br>20.1KB<br>$\color{#ea580c}{1.20}$ | 264.1&nbsp;µs<br>1.05<br>17.8KB<br>1.06 | 267.0&nbsp;µs<br>1.06<br>22.4KB<br>1.34 | 843.3&nbsp;µs<br>**3.35**<br>318KB<br>**18.96** | 265.3&nbsp;µs<br>1.05<br>28.5KB<br>1.70 | 503.1&nbsp;µs<br>2.00<br>30.5KB<br>1.82 | 293.6&nbsp;µs<br>1.17<br>22.6KB<br>1.35 | 364.2&nbsp;µs<br>1.45<br>50.3KB<br>**3.00** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;263.6&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 274.3&nbsp;µs<br>$\color{#d97706}{1.04}$<br>20.1KB<br>$\color{#ea580c}{1.20}$ | 270.1&nbsp;µs<br>1.02<br>17.8KB<br>1.06 | 282.9&nbsp;µs<br>1.07<br>22.4KB<br>1.34 | 853.5&nbsp;µs<br>**3.24**<br>318KB<br>**18.92** | 278.3&nbsp;µs<br>1.06<br>28.5KB<br>1.70 | 482.9&nbsp;µs<br>1.83<br>30.5KB<br>1.82 | 288.9&nbsp;µs<br>1.10<br>22.6KB<br>1.35 | 387.4&nbsp;µs<br>1.47<br>50.4KB<br>**3.00** |
| WhereIn | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;335.5&nbsp;µs<br>1.00<br>58.0KB<br>1.00 | 💾&nbsp;336.8&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>18.4KB<br>$\color{#16a34a}{0.32}$ | 363.6&nbsp;µs<br>1.08<br>90.4KB<br>1.56 | 457.6&nbsp;µs<br>1.36<br>102KB<br>1.76 | 1.16&nbsp;ms<br>**3.46**<br>491KB<br>**8.46** | 360.9&nbsp;µs<br>1.08<br>90.9KB<br>1.57 | 555.4&nbsp;µs<br>1.66<br>47.7KB<br>0.82 | 389.4&nbsp;µs<br>1.16<br>36.4KB<br>0.63 | 495.7&nbsp;µs<br>1.48<br>96.6KB<br>1.67 |
| WhereIn | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;358.1&nbsp;µs<br>1.00<br>58.1KB<br>1.00 | 💾&nbsp;361.4&nbsp;µs<br>$\color{#d97706}{1.01}$<br>18.7KB<br>$\color{#16a34a}{0.32}$ | 408.2&nbsp;µs<br>1.14<br>90.5KB<br>1.56 | 471.9&nbsp;µs<br>1.32<br>102KB<br>1.76 | 1.18&nbsp;ms<br>**3.31**<br>506KB<br>**8.71** | 375.4&nbsp;µs<br>1.05<br>90.9KB<br>1.57 | 590.2&nbsp;µs<br>1.65<br>51.3KB<br>0.88 | 392.2&nbsp;µs<br>1.10<br>37.0KB<br>0.64 | 502.2&nbsp;µs<br>1.40<br>98.6KB<br>1.70 |
| Count | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 532.5&nbsp;µs<br>1.00<br>3.9KB<br>1.00 | 🏆&nbsp;526.9&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>5.7KB<br>$\color{#dc2626}{1.46}$ | 528.5&nbsp;µs<br>0.99<br>4.1KB<br>1.06 | 535.6&nbsp;µs<br>1.01<br>4.6KB<br>1.18 | 1.00&nbsp;ms<br>1.88<br>81.5KB<br>**21.01** | 534.9&nbsp;µs<br>1.00<br>4.0KB<br>1.03 | 741.0&nbsp;µs<br>1.39<br>12.1KB<br>**3.12** | 💾&nbsp;531.0&nbsp;µs<br>1.00<br>3.8KB<br>0.99 | 601.8&nbsp;µs<br>1.13<br>28.2KB<br>**7.26** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;linq2db | 725.1&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 732.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>6.3KB<br>$\color{#dc2626}{1.42}$ | 725.0&nbsp;µs<br>1.00<br>4.7KB<br>1.05 | 723.1&nbsp;µs<br>1.00<br>5.1KB<br>1.15 | 1.18&nbsp;ms<br>1.62<br>82.0KB<br>**18.48** | 719.3&nbsp;µs<br>0.99<br>4.5KB<br>1.02 | 918.4&nbsp;µs<br>1.27<br>12.7KB<br>**2.86** | 🏆&nbsp;💾&nbsp;719.0&nbsp;µs<br>0.99<br>4.4KB<br>0.99 | 778.9&nbsp;µs<br>1.07<br>28.7KB<br>**6.46** |

#### PostgreSQL（2000 与 20000 档）

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 215.2&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 🏆&nbsp;209.5&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>4.1KB<br>$\color{#dc2626}{1.44}$ | 💾&nbsp;211.2&nbsp;µs<br>0.98<br>2.5KB<br>0.90 | 215.3&nbsp;µs<br>1.00<br>5.6KB<br>2.00 | 321.8&nbsp;µs<br>1.49<br>43.8KB<br>**15.54** | 211.5&nbsp;µs<br>0.98<br>3.1KB<br>1.10 | 289.9&nbsp;µs<br>1.35<br>11.7KB<br>**4.14** | 234.0&nbsp;µs<br>1.09<br>7.9KB<br>**2.79** | 306.3&nbsp;µs<br>1.42<br>31.3KB<br>**11.11** |
| GetByKey | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 207.5&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 🏆&nbsp;206.7&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>4.0KB<br>$\color{#dc2626}{1.45}$ | 💾&nbsp;207.1&nbsp;µs<br>1.00<br>2.5KB<br>0.90 | 214.0&nbsp;µs<br>1.03<br>5.6KB<br>**2.02** | 317.9&nbsp;µs<br>1.53<br>43.8KB<br>**15.68** | 208.8&nbsp;µs<br>1.01<br>3.1KB<br>1.10 | 277.0&nbsp;µs<br>1.33<br>11.7KB<br>**4.18** | 219.4&nbsp;µs<br>1.06<br>7.8KB<br>**2.80** | 304.1&nbsp;µs<br>1.47<br>31.3KB<br>**11.21** |
| GetAllAsync | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 657.5&nbsp;µs<br>1.00<br>239KB<br>1.00 | 💾&nbsp;669.2&nbsp;µs<br>$\color{#d97706}{1.02}$<br>225KB<br>$\color{#2563eb}{0.94}$ | 🏆&nbsp;652.9&nbsp;µs<br>0.99<br>239KB<br>1.00 | 666.1&nbsp;µs<br>1.01<br>241KB<br>1.01 | 909.8&nbsp;µs<br>1.38<br>652KB<br>**2.72** | 666.0&nbsp;µs<br>1.01<br>442KB<br>1.85 | 724.4&nbsp;µs<br>1.10<br>244KB<br>1.02 | 716.9&nbsp;µs<br>1.09<br>241KB<br>1.01 | 912.6&nbsp;µs<br>1.39<br>254KB<br>1.06 |
| GetAllAsync | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;4.99&nbsp;ms<br>1.00<br>2568KB<br>1.00 | 💾&nbsp;5.14&nbsp;ms<br>$\color{#d97706}{1.03}$<br>2214KB<br>$\color{#65a30d}{0.86}$ | 4.99&nbsp;ms<br>1.00<br>2562KB<br>1.00 | 5.12&nbsp;ms<br>1.03<br>2568KB<br>1.00 | 7.12&nbsp;ms<br>1.43<br>6357KB<br>**2.48** | 5.45&nbsp;ms<br>1.09<br>4595KB<br>1.79 | 5.77&nbsp;ms<br>1.16<br>2572KB<br>1.00 | 5.52&nbsp;ms<br>1.11<br>2565KB<br>1.00 | 7.24&nbsp;ms<br>1.45<br>2583KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;654.7&nbsp;µs<br>1.00<br>239KB<br>1.00 | 💾&nbsp;661.5&nbsp;µs<br>$\color{#d97706}{1.01}$<br>226KB<br>$\color{#2563eb}{0.95}$ | 662.1&nbsp;µs<br>1.01<br>239KB<br>1.00 | 659.5&nbsp;µs<br>1.01<br>241KB<br>1.01 | 916.5&nbsp;µs<br>1.40<br>652KB<br>**2.72** | 677.6&nbsp;µs<br>1.03<br>442KB<br>1.85 | 738.4&nbsp;µs<br>1.13<br>244KB<br>1.02 | 729.2&nbsp;µs<br>1.11<br>241KB<br>1.01 | 905.5&nbsp;µs<br>1.38<br>254KB<br>1.06 |
| QueryAll | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 5.01&nbsp;ms<br>1.00<br>2568KB<br>1.00 | 💾&nbsp;5.08&nbsp;ms<br>$\color{#d97706}{1.01}$<br>2215KB<br>$\color{#65a30d}{0.86}$ | 5.03&nbsp;ms<br>1.00<br>2562KB<br>1.00 | 🏆&nbsp;4.93&nbsp;ms<br>0.98<br>2567KB<br>1.00 | 7.18&nbsp;ms<br>1.43<br>6357KB<br>**2.48** | 5.34&nbsp;ms<br>1.06<br>4595KB<br>1.79 | 5.46&nbsp;ms<br>1.09<br>2569KB<br>1.00 | 5.69&nbsp;ms<br>1.13<br>2565KB<br>1.00 | 7.37&nbsp;ms<br>1.47<br>2583KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.36&nbsp;ms<br>1.00<br>7.2KB<br>1.00 | 1.37&nbsp;ms<br>$\color{#d97706}{1.01}$<br>7.7KB<br>$\color{#d97706}{1.06}$ | 🏆&nbsp;💾&nbsp;1.33&nbsp;ms<br>0.97<br>6.3KB<br>0.86 | 1.39&nbsp;ms<br>1.02<br>7.4KB<br>1.03 | 1.47&nbsp;ms<br>1.08<br>51.6KB<br>**7.12** | 1.36&nbsp;ms<br>1.00<br>6.9KB<br>0.95 | 1.41&nbsp;ms<br>1.04<br>10.5KB<br>1.45 | 1.38&nbsp;ms<br>1.01<br>18.6KB<br>**2.56** | 1.42&nbsp;ms<br>1.04<br>18.4KB<br>**2.53** |
| Insert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 1.34&nbsp;ms<br>1.00<br>7.2KB<br>1.00 | 🏆&nbsp;1.31&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>7.6KB<br>$\color{#d97706}{1.05}$ | 💾&nbsp;1.36&nbsp;ms<br>1.02<br>6.3KB<br>0.87 | 1.33&nbsp;ms<br>1.00<br>7.4KB<br>1.03 | 1.46&nbsp;ms<br>1.09<br>51.6KB<br>**7.12** | 1.32&nbsp;ms<br>0.99<br>6.9KB<br>0.95 | 1.42&nbsp;ms<br>1.06<br>11.5KB<br>1.58 | 1.38&nbsp;ms<br>1.03<br>18.5KB<br>**2.55** | 1.43&nbsp;ms<br>1.07<br>18.4KB<br>**2.55** |
| Update | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.40&nbsp;ms<br>1.00<br>7.1KB<br>1.00 | 1.37&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>7.7KB<br>$\color{#d97706}{1.08}$ | 🏆&nbsp;💾&nbsp;1.36&nbsp;ms<br>0.97<br>6.3KB<br>0.89 | 1.43&nbsp;ms<br>1.03<br>9.2KB<br>1.29 | 1.43&nbsp;ms<br>1.03<br>51.6KB<br>**7.24** | 1.37&nbsp;ms<br>0.98<br>6.7KB<br>0.94 | 1.44&nbsp;ms<br>1.03<br>12.7KB<br>1.78 | 1.40&nbsp;ms<br>1.00<br>18.2KB<br>**2.56** | 1.44&nbsp;ms<br>1.03<br>20.9KB<br>**2.93** |
| Update | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.36&nbsp;ms<br>1.00<br>7.7KB<br>1.00 | 1.35&nbsp;ms<br>$\color{#d97706}{0.99}$<br>7.7KB<br>$\color{#6b7280}{1.00}$ | 🏆&nbsp;💾&nbsp;1.34&nbsp;ms<br>0.99<br>6.3KB<br>0.82 | 1.36&nbsp;ms<br>1.00<br>9.1KB<br>1.18 | 1.46&nbsp;ms<br>1.08<br>51.6KB<br>**6.71** | 1.37&nbsp;ms<br>1.01<br>6.7KB<br>0.87 | 1.43&nbsp;ms<br>1.05<br>12.6KB<br>1.63 | 1.38&nbsp;ms<br>1.02<br>18.2KB<br>**2.36** | 1.43&nbsp;ms<br>1.06<br>21.0KB<br>**2.73** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;4.96&nbsp;ms<br>1.00<br>338KB<br>1.00 | 🏆&nbsp;4.86&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>340KB<br>$\color{#6b7280}{1.00}$ | 16.23&nbsp;ms<br>**3.27**<br>6846KB<br>**20.26** | 5.84&nbsp;ms<br>1.18<br>844KB<br>**2.50** | 41.43&nbsp;ms<br>**8.35**<br>16221KB<br>**48.00** | 15.88&nbsp;ms<br>**3.20**<br>6847KB<br>**20.26** | 13.80&nbsp;ms<br>**2.78**<br>4106KB<br>**12.15** | 12.02&nbsp;ms<br>**2.42**<br>1171KB<br>**3.47** | 26.00&nbsp;ms<br>**5.24**<br>7698KB<br>**22.78** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;20.92&nbsp;ms<br>1.00<br>3326KB<br>1.00 | 20.93&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>3329KB<br>$\color{#6b7280}{1.00}$ | 204.00&nbsp;ms<br>**9.75**<br>68443KB<br>**20.58** | 26.94&nbsp;ms<br>1.29<br>8206KB<br>**2.47** | 423.93&nbsp;ms<br>**20.27**<br>156753KB<br>**47.13** | 200.94&nbsp;ms<br>**9.61**<br>68451KB<br>**20.58** | 118.67&nbsp;ms<br>**5.67**<br>42201KB<br>**12.69** | 122.13&nbsp;ms<br>**5.84**<br>10240KB<br>**3.08** | 279.49&nbsp;ms<br>**13.36**<br>78207KB<br>**23.51** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;5.46&nbsp;ms<br>1.00<br>419KB<br>1.00 | 🏆&nbsp;5.33&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>422KB<br>$\color{#d97706}{1.01}$ | 16.21&nbsp;ms<br>**2.97**<br>6687KB<br>**15.97** | 52.36&nbsp;ms<br>**9.59**<br>3866KB<br>**9.24** | 58.59&nbsp;ms<br>**10.73**<br>16407KB<br>**39.19** | 15.59&nbsp;ms<br>**2.86**<br>6687KB<br>**15.97** | 13.99&nbsp;ms<br>**2.56**<br>2855KB<br>**6.82** | 15.78&nbsp;ms<br>**2.89**<br>5281KB<br>**12.61** | 37.09&nbsp;ms<br>**6.80**<br>12379KB<br>**29.57** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;64.32&nbsp;ms<br>1.00<br>4169KB<br>1.00 | 65.03&nbsp;ms<br>$\color{#d97706}{1.01}$<br>4173KB<br>$\color{#6b7280}{1.00}$ | 199.79&nbsp;ms<br>**3.11**<br>66895KB<br>**16.05** | 504.75&nbsp;ms<br>**7.85**<br>38576KB<br>**9.25** | 595.01&nbsp;ms<br>**9.25**<br>158670KB<br>**38.06** | 214.52&nbsp;ms<br>**3.34**<br>66920KB<br>**16.05** | 134.67&nbsp;ms<br>**2.09**<br>29741KB<br>**7.13** | 177.49&nbsp;ms<br>**2.76**<br>53113KB<br>**12.74** | 373.02&nbsp;ms<br>**5.80**<br>126334KB<br>**30.30** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 3.49&nbsp;ms<br>1.00<br>785KB<br>1.00 | 🏆&nbsp;💾&nbsp;2.42&nbsp;ms<br>$\color{#16a34a}{0.69}$<br>89.7KB<br>$\color{#16a34a}{0.11}$ | 3.75&nbsp;ms<br>1.07<br>1338KB<br>1.70 | 18.96&nbsp;ms<br>**5.43**<br>19622KB<br>**24.99** | 3.75&nbsp;ms<br>1.07<br>176KB<br>**0.22** | 3.81&nbsp;ms<br>1.09<br>1338KB<br>1.70 | 5.73&nbsp;ms<br>1.64<br>570KB<br>0.73 | 4.46&nbsp;ms<br>1.28<br>257KB<br>**0.33** | 3.85&nbsp;ms<br>1.10<br>346KB<br>**0.44** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 23.72&nbsp;ms<br>1.00<br>7791KB<br>1.00 | 🏆&nbsp;💾&nbsp;13.23&nbsp;ms<br>$\color{#16a34a}{0.56}$<br>837KB<br>$\color{#16a34a}{0.11}$ | 27.64&nbsp;ms<br>1.17<br>13333KB<br>1.71 | 178.58&nbsp;ms<br>**7.53**<br>197586KB<br>**25.36** | 42.17&nbsp;ms<br>1.78<br>1754KB<br>**0.23** | 27.66&nbsp;ms<br>1.17<br>13336KB<br>1.71 | 61.57&nbsp;ms<br>**2.60**<br>6093KB<br>0.78 | 31.84&nbsp;ms<br>1.34<br>2625KB<br>**0.34** | 27.23&nbsp;ms<br>1.15<br>4443KB<br>0.57 |
| UpsertBatch | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 15.96&nbsp;ms<br>1.00<br>2779KB<br>1.00 | 💾&nbsp;8.32&nbsp;ms<br>$\color{#16a34a}{0.52}$<br>435KB<br>$\color{#16a34a}{0.16}$ | 19.53&nbsp;ms<br>1.22<br>6862KB<br>**2.47** | 25.07&nbsp;ms<br>1.57<br>5909KB<br>**2.13** | 🏆&nbsp;2.75&nbsp;ms<br>**0.17**<br>3040KB<br>1.09 | 20.16&nbsp;ms<br>1.26<br>6861KB<br>**2.47** | 18.31&nbsp;ms<br>1.15<br>2879KB<br>1.04 | 16.07&nbsp;ms<br>1.01<br>5292KB<br>1.90 | 307.00&nbsp;ms<br>**19.23**<br>224903KB<br>**80.92** |
| UpsertBatch | 20,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 143.08&nbsp;ms<br>1.00<br>11845KB<br>1.00 | 💾&nbsp;96.67&nbsp;ms<br>$\color{#16a34a}{0.68}$<br>4252KB<br>$\color{#16a34a}{0.36}$ | 219.21&nbsp;ms<br>1.53<br>68526KB<br>**5.79** | 249.14&nbsp;ms<br>1.74<br>58712KB<br>**4.96** | 🏆&nbsp;44.86&nbsp;ms<br>**0.31**<br>29744KB<br>**2.51** | 221.55&nbsp;ms<br>1.55<br>68534KB<br>**5.79** | 154.38&nbsp;ms<br>1.08<br>29812KB<br>**2.52** | 192.22&nbsp;ms<br>1.34<br>53164KB<br>**4.49** | 3.24&nbsp;s<br>**22.65**<br>2362.6MB<br>**204.25** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;234.9&nbsp;µs<br>1.00<br>15.2KB<br>1.00 | 249.0&nbsp;µs<br>$\color{#d97706}{1.06}$<br>18.7KB<br>$\color{#ea580c}{1.23}$ | 250.2&nbsp;µs<br>1.07<br>15.3KB<br>1.00 | 248.2&nbsp;µs<br>1.06<br>19.7KB<br>1.29 | 387.4&nbsp;µs<br>1.65<br>78.3KB<br>**5.15** | 243.3&nbsp;µs<br>1.04<br>25.8KB<br>1.70 | 337.9&nbsp;µs<br>1.44<br>25.9KB<br>1.70 | 271.1&nbsp;µs<br>1.15<br>21.2KB<br>1.39 | 366.8&nbsp;µs<br>1.56<br>48.9KB<br>**3.22** |
| KeysetPage | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;256.0&nbsp;µs<br>1.00<br>15.3KB<br>1.00 | 266.5&nbsp;µs<br>$\color{#d97706}{1.04}$<br>18.7KB<br>$\color{#ea580c}{1.23}$ | 260.2&nbsp;µs<br>1.02<br>15.3KB<br>1.00 | 🏆&nbsp;252.2&nbsp;µs<br>0.99<br>19.6KB<br>1.29 | 392.2&nbsp;µs<br>1.53<br>78.4KB<br>**5.13** | 261.1&nbsp;µs<br>1.02<br>25.9KB<br>1.70 | 329.9&nbsp;µs<br>1.29<br>25.9KB<br>1.70 | 281.6&nbsp;µs<br>1.10<br>21.2KB<br>1.39 | 366.4&nbsp;µs<br>1.43<br>48.9KB<br>**3.20** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 330.6&nbsp;µs<br>1.00<br>52.6KB<br>1.00 | 🏆&nbsp;💾&nbsp;276.4&nbsp;µs<br>$\color{#65a30d}{0.84}$<br>15.8KB<br>$\color{#16a34a}{0.30}$ | 362.5&nbsp;µs<br>1.10<br>86.9KB<br>1.65 | 448.9&nbsp;µs<br>1.36<br>94.6KB<br>1.80 | 414.6&nbsp;µs<br>1.25<br>76.7KB<br>1.46 | 356.9&nbsp;µs<br>1.08<br>87.4KB<br>1.66 | 458.9&nbsp;µs<br>1.39<br>43.3KB<br>0.82 | 411.6&nbsp;µs<br>1.25<br>35.4KB<br>0.67 | 529.8&nbsp;µs<br>1.60<br>94.6KB<br>1.80 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 381.7&nbsp;µs<br>1.00<br>52.7KB<br>1.00 | 🏆&nbsp;💾&nbsp;313.8&nbsp;µs<br>$\color{#65a30d}{0.82}$<br>16.0KB<br>$\color{#16a34a}{0.30}$ | 397.1&nbsp;µs<br>1.04<br>87.1KB<br>1.65 | 472.9&nbsp;µs<br>1.24<br>94.6KB<br>1.80 | 460.1&nbsp;µs<br>1.21<br>76.9KB<br>1.46 | 382.4&nbsp;µs<br>1.00<br>87.5KB<br>1.66 | 508.6&nbsp;µs<br>1.33<br>46.8KB<br>0.89 | 450.4&nbsp;µs<br>1.18<br>36.1KB<br>0.68 | 574.5&nbsp;µs<br>1.51<br>96.7KB<br>1.83 |
| Count | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;242.6&nbsp;µs<br>1.00<br>1.7KB<br>1.00 | 245.2&nbsp;µs<br>$\color{#d97706}{1.01}$<br>3.4KB<br>$\color{#dc2626}{2.02}$ | 241.1&nbsp;µs<br>0.99<br>1.8KB<br>1.10 | 243.1&nbsp;µs<br>1.00<br>2.5KB<br>1.49 | 332.0&nbsp;µs<br>1.37<br>40.8KB<br>**24.46** | 🏆&nbsp;226.5&nbsp;µs<br>0.93<br>1.8KB<br>1.06 | 292.8&nbsp;µs<br>1.21<br>7.3KB<br>**4.37** | 235.8&nbsp;µs<br>0.97<br>2.4KB<br>1.45 | 309.4&nbsp;µs<br>1.28<br>26.2KB<br>**15.72** |
| Count | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;656.0&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 645.8&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>4.5KB<br>$\color{#dc2626}{1.59}$ | 639.5&nbsp;µs<br>0.97<br>3.0KB<br>1.04 | 🏆&nbsp;634.0&nbsp;µs<br>0.97<br>3.6KB<br>1.27 | 787.0&nbsp;µs<br>1.20<br>42.1KB<br>**14.84** | 643.7&nbsp;µs<br>0.98<br>2.9KB<br>1.04 | 759.0&nbsp;µs<br>1.16<br>8.6KB<br>**3.03** | 661.4&nbsp;µs<br>1.01<br>3.6KB<br>1.27 | 762.2&nbsp;µs<br>1.16<br>27.5KB<br>**9.70** |

### 事务对照（仅 2000 档）

#### SQLite

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;20.4&nbsp;µs<br>1.00<br>4.0KB<br>1.00 | 20.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>4.5KB<br>$\color{#ea580c}{1.15}$ | 🏆&nbsp;20.1&nbsp;µs<br>0.99<br>4.1KB<br>1.03 | 22.1&nbsp;µs<br>1.08<br>4.3KB<br>1.08 | 123.9&nbsp;µs<br>**6.06**<br>60.9KB<br>**15.38** | 21.3&nbsp;µs<br>1.04<br>4.7KB<br>1.20 | 34.8&nbsp;µs<br>1.70<br>7.1KB<br>1.78 | 24.8&nbsp;µs<br>1.21<br>15.2KB<br>**3.83** | 92.5&nbsp;µs<br>**4.52**<br>13.6KB<br>**3.44** |
| TxHundredInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;187.8&nbsp;µs<br>1.00<br>137KB<br>1.00 | 💾&nbsp;210.0&nbsp;µs<br>$\color{#ea580c}{1.12}$<br>93.2KB<br>$\color{#16a34a}{0.68}$ | 458.1&nbsp;µs<br>**2.44**<br>280KB<br>**2.05** | 562.0&nbsp;µs<br>**2.99**<br>297KB<br>**2.17** | 882.4&nbsp;µs<br>**4.70**<br>937KB<br>**6.85** | 247.1&nbsp;µs<br>1.32<br>220KB<br>1.61 | 1.63&nbsp;ms<br>**8.66**<br>550KB<br>**4.02** | 729.6&nbsp;µs<br>**3.89**<br>1361KB<br>**9.95** | 3.88&nbsp;ms<br>**20.69**<br>1216KB<br>**8.89** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;2.56&nbsp;ms<br>1.00<br>1758KB<br>1.00 | 2.59&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1758KB<br>$\color{#6b7280}{1.00}$ | 4.21&nbsp;ms<br>1.64<br>4353KB<br>**2.48** | 16.82&nbsp;ms<br>**6.57**<br>2705KB<br>1.54 | 19.39&nbsp;ms<br>**7.57**<br>17771KB<br>**10.11** | 4.20&nbsp;ms<br>1.64<br>4354KB<br>**2.48** | 8.04&nbsp;ms<br>**3.14**<br>3736KB<br>**2.13** | 💾&nbsp;2.90&nbsp;ms<br>1.13<br>1285KB<br>0.73 | 6.97&nbsp;ms<br>**2.72**<br>5627KB<br>**3.20** |
| TxRollback | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;585.3&nbsp;µs<br>1.00<br>435KB<br>1.00 | 704.6&nbsp;µs<br>$\color{#ea580c}{1.20}$<br>437KB<br>$\color{#d97706}{1.01}$ | 2.13&nbsp;ms<br>**3.64**<br>1410KB<br>**3.24** | 2.74&nbsp;ms<br>**4.68**<br>2005KB<br>**4.61** | 5.45&nbsp;ms<br>**9.31**<br>4629KB<br>**10.65** | 2.20&nbsp;ms<br>**3.77**<br>1625KB<br>**3.74** | 7.83&nbsp;ms<br>**13.38**<br>3591KB<br>**8.26** | 3.45&nbsp;ms<br>**5.90**<br>6605KB<br>**15.19** | 21.38&nbsp;ms<br>**36.53**<br>7383KB<br>**16.98** |
| EnumInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;132.7&nbsp;µs<br>1.00<br>59.1KB<br>1.00 | 155.7&nbsp;µs<br>$\color{#ea580c}{1.17}$<br>59.5KB<br>$\color{#d97706}{1.01}$ | 336.1&nbsp;µs<br>**2.53**<br>190KB<br>**3.21** | 478.2&nbsp;µs<br>**3.60**<br>233KB<br>**3.94** | 757.0&nbsp;µs<br>**5.70**<br>765KB<br>**12.95** | 357.1&nbsp;µs<br>**2.69**<br>223KB<br>**3.77** | 1.27&nbsp;ms<br>**9.57**<br>503KB<br>**8.51** | 553.7&nbsp;µs<br>**4.17**<br>1053KB<br>**17.82** | 3.22&nbsp;ms<br>**24.26**<br>954KB<br>**16.13** |

#### MySQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 4.28&nbsp;ms<br>1.00<br>20.5KB<br>1.00 | 🏆&nbsp;4.20&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>22.2KB<br>$\color{#d97706}{1.08}$ | 💾&nbsp;4.27&nbsp;ms<br>1.00<br>19.9KB<br>0.97 | 4.31&nbsp;ms<br>1.01<br>21.2KB<br>1.03 | 5.53&nbsp;ms<br>1.29<br>133KB<br>**6.46** | 4.38&nbsp;ms<br>1.02<br>20.5KB<br>1.00 | 4.42&nbsp;ms<br>1.03<br>26.5KB<br>1.29 | 4.30&nbsp;ms<br>1.01<br>32.6KB<br>1.59 | 4.35&nbsp;ms<br>1.02<br>30.7KB<br>1.50 |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 25.28&nbsp;ms<br>1.00<br>347KB<br>1.00 | 💾&nbsp;26.09&nbsp;ms<br>$\color{#d97706}{1.03}$<br>328KB<br>$\color{#2563eb}{0.94}$ | 26.57&nbsp;ms<br>1.05<br>466KB<br>1.34 | 27.84&nbsp;ms<br>1.10<br>611KB<br>1.76 | 🏆&nbsp;9.32&nbsp;ms<br>**0.37**<br>1132KB<br>**3.26** | 25.82&nbsp;ms<br>1.02<br>350KB<br>1.01 | 29.81&nbsp;ms<br>1.18<br>808KB<br>**2.33** | 29.09&nbsp;ms<br>1.15<br>1604KB<br>**4.62** | 30.87&nbsp;ms<br>1.22<br>1512KB<br>**4.36** |
| TxBulkInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;RepoDb | 11.25&nbsp;ms<br>1.00<br>479KB<br>1.00 | 11.20&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>490KB<br>$\color{#d97706}{1.02}$ | 22.66&nbsp;ms<br>**2.02**<br>6810KB<br>**14.21** | 🏆&nbsp;💾&nbsp;11.19&nbsp;ms<br>1.00<br>478KB<br>1.00 | 99.07&nbsp;ms<br>**8.81**<br>20607KB<br>**42.99** | 20.55&nbsp;ms<br>1.83<br>6802KB<br>**14.19** | 19.42&nbsp;ms<br>1.73<br>3666KB<br>**7.65** | 14.30&nbsp;ms<br>1.27<br>1188KB<br>**2.48** | 23.13&nbsp;ms<br>**2.06**<br>7044KB<br>**14.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;96.28&nbsp;ms<br>1.00<br>1284KB<br>1.00 | 98.07&nbsp;ms<br>$\color{#d97706}{1.02}$<br>1600KB<br>$\color{#ea580c}{1.25}$ | 103.02&nbsp;ms<br>1.07<br>2255KB<br>1.76 | 107.53&nbsp;ms<br>1.12<br>3632KB<br>**2.83** | 🏆&nbsp;29.76&nbsp;ms<br>**0.31**<br>9088KB<br>**7.08** | 103.21&nbsp;ms<br>1.07<br>2473KB<br>1.93 | 111.63&nbsp;ms<br>1.16<br>4953KB<br>**3.86** | 115.58&nbsp;ms<br>1.20<br>8650KB<br>**6.74** | 129.48&nbsp;ms<br>1.34<br>8822KB<br>**6.87** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;24.88&nbsp;ms<br>1.00<br>258KB<br>1.00 | 24.49&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>311KB<br>$\color{#ea580c}{1.21}$ | 25.27&nbsp;ms<br>1.02<br>397KB<br>1.54 | 26.77&nbsp;ms<br>1.08<br>520KB<br>**2.01** | 🏆&nbsp;8.31&nbsp;ms<br>**0.33**<br>845KB<br>**3.28** | 25.47&nbsp;ms<br>1.02<br>423KB<br>1.64 | 28.72&nbsp;ms<br>1.15<br>769KB<br>**2.98** | 26.84&nbsp;ms<br>1.08<br>1336KB<br>**5.18** | 30.84&nbsp;ms<br>1.24<br>1221KB<br>**4.73** |

#### PostgreSQL

| 操作 | 档 | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.48&nbsp;ms<br>1.00<br>8.2KB<br>1.00 | 1.54&nbsp;ms<br>$\color{#d97706}{1.04}$<br>9.5KB<br>$\color{#ea580c}{1.16}$ | 💾&nbsp;1.51&nbsp;ms<br>1.02<br>7.3KB<br>0.89 | 1.50&nbsp;ms<br>1.02<br>8.5KB<br>1.03 | 1.98&nbsp;ms<br>1.34<br>57.0KB<br>**6.93** | 1.52&nbsp;ms<br>1.03<br>7.9KB<br>0.96 | 1.60&nbsp;ms<br>1.08<br>11.8KB<br>1.43 | 1.48&nbsp;ms<br>1.00<br>20.2KB<br>**2.46** | 1.61&nbsp;ms<br>1.09<br>19.6KB<br>**2.39** |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 21.23&nbsp;ms<br>1.00<br>306KB<br>1.00 | 💾&nbsp;21.03&nbsp;ms<br>$\color{#d97706}{0.99}$<br>233KB<br>$\color{#65a30d}{0.76}$ | 19.91&nbsp;ms<br>0.94<br>306KB<br>1.00 | 22.76&nbsp;ms<br>1.07<br>425KB<br>1.39 | 🏆&nbsp;3.43&nbsp;ms<br>**0.16**<br>878KB<br>**2.86** | 21.28&nbsp;ms<br>1.00<br>276KB<br>0.90 | 23.89&nbsp;ms<br>1.13<br>679KB<br>**2.22** | 22.43&nbsp;ms<br>1.06<br>1527KB<br>**4.98** | 27.17&nbsp;ms<br>1.28<br>1516KB<br>**4.95** |
| TxBulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;4.91&nbsp;ms<br>1.00<br>339KB<br>1.00 | 🏆&nbsp;4.82&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>340KB<br>$\color{#6b7280}{1.00}$ | 15.50&nbsp;ms<br>**3.15**<br>6845KB<br>**20.18** | 5.80&nbsp;ms<br>1.18<br>844KB<br>**2.49** | 41.40&nbsp;ms<br>**8.42**<br>16229KB<br>**47.84** | 16.03&nbsp;ms<br>**3.26**<br>6846KB<br>**20.18** | 21.15&nbsp;ms<br>**4.30**<br>3658KB<br>**10.78** | 10.94&nbsp;ms<br>**2.23**<br>1177KB<br>**3.47** | 25.85&nbsp;ms<br>**5.26**<br>7701KB<br>**22.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;106.16&nbsp;ms<br>1.00<br>900KB<br>1.00 | 106.55&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1209KB<br>$\color{#dc2626}{1.34}$ | 107.39&nbsp;ms<br>1.01<br>1503KB<br>1.67 | 113.89&nbsp;ms<br>1.07<br>2915KB<br>**3.24** | 🏆&nbsp;13.67&nbsp;ms<br>**0.13**<br>4239KB<br>**4.71** | 107.88&nbsp;ms<br>1.02<br>1718KB<br>1.91 | 117.60&nbsp;ms<br>1.11<br>4402KB<br>**4.89** | 116.44&nbsp;ms<br>1.10<br>7480KB<br>**8.31** | 140.69&nbsp;ms<br>1.33<br>8803KB<br>**9.78** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;20.29&nbsp;ms<br>1.00<br>155KB<br>1.00 | 19.36&nbsp;ms<br>$\color{#2563eb}{0.95}$<br>201KB<br>$\color{#dc2626}{1.30}$ | 19.63&nbsp;ms<br>0.97<br>249KB<br>1.61 | 20.71&nbsp;ms<br>1.02<br>340KB<br>**2.20** | 🏆&nbsp;3.14&nbsp;ms<br>**0.15**<br>665KB<br>**4.29** | 19.70&nbsp;ms<br>0.97<br>269KB<br>1.74 | 22.24&nbsp;ms<br>1.10<br>631KB<br>**4.08** | 22.51&nbsp;ms<br>1.11<br>1239KB<br>**8.00** | 26.40&nbsp;ms<br>1.30<br>1161KB<br>**7.50** |

### 调用形态对照（读取三态 / 写入两态）

同一个查询或写入，会话形态不同，开销差一档。下表是 PerfHub 最近 3 个完整批的中位（2,000 档，`history-20261211-092623 / 014240 / 20261210-174227`，2026-12-11），读取按**每键**折算（单会话 32 键循环按 32 除），写入按**每操作**，括号内为相对 per-op 形态的变化。MySQL / PostgreSQL 的往返时延与池化分配批间摆动可达 30% 至 190%（单批 vs 三批中位），故本表按中位给量级，不承诺单批复现。

| 方言 | per-op（每操作新建会话） | 长会话（单会话 32 键循环） | 池化租还（每操作一租期） |
|---|---:|---:|---:|
| SQLite | 7.2 µs / 2.4KB | 4.2 µs / 0.7KB（−42% / −69%） | 4.3 µs / 0.9KB（−40% / −62%） |
| MySQL | 233.1 µs / 5.9KB | 230.0 µs / 3.9KB（−1% / −33%） | 231.6 µs / 4.5KB（−1% / −23%） |
| PostgreSQL | 222.1 µs / 4.2KB | 225.8 µs / 2.9KB（+2% / −32%） | 185.9 µs / 3.0KB（−16% / −28%） |

| 方言 | Insert per-op | Insert 池化 | Update per-op | Update 池化 | BulkInsert（2,000 行） | BulkInsert 池化 |
|---|---:|---:|---:|---:|---:|---:|
| SQLite | 21.0 µs / 2.9KB | 16.6 µs / 1.0KB（−21% / −65%） | 8.3 µs / 2.9KB | 5.5 µs / 1.0KB（−34% / −66%） | 3.24 ms / 1.72MB | 3.12 ms / 1.72MB（−4% / +0%） |
| MySQL | 4.61 ms / 19.6KB | 4.00 ms / 17.9KB（−13% / −9%） | 235.9 µs / 6.0KB | 221.6 µs / 3.7KB（−6% / −39%） | 13.68 ms / 497KB | 12.68 ms / 507KB（−7% / +2%） |
| PostgreSQL | 1.39 ms / 7.9KB | 1.35 ms / 5.5KB（−3% / −30%） | 1.44 ms / 8.1KB | 1.31 ms / 5.6KB（−9% / −30%） | 5.23 ms / 344KB | 5.13 ms / 347KB（−2% / +1%） |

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

说明：9 组同批同轮，比值只在同一批内可比；跨机绝对值不可比。87 行完整明细（全部 17 操作、两档、三方言，含时延与内存百分比）见 [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md)。PalORM 自身回归（微基准、并发、内存曲线、长稳）由 PerfHub 夹具单独度量，见 [bench/perfhub/README.md](bench/perfhub/README.md)。

## 🚀 快速开始

> `.NET 10`（全部包单目标 `net10.0`）+ SDK 版本由 `global.json` 精确钉住（当前 `10.0.401`），IDE 需支持 Roslyn 源生成器；Native AOT 发布另需约 4 GB 内存（ILC 编译期，非运行时）。

```xml
<PackageReference Include="PalORM.PostgreSql" Version="7.5.0" />   <!-- 或 PalORM.MySql / PalORM.Sqlite -->
<PackageReference Include="PalORM.SourceGen" Version="7.5.0" PrivateAssets="all" />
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
