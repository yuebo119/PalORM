# PalORM Native AOT 部署指南

> 严格 Native AOT 验收要求发布后运行真实数据库路径。三方言与 NuGet 消费方四条路径均已在 CI 服务容器实测通过（2026-10-24 起，含 2026-11-22 依赖 GA 线升级后）；2026-12-08 起 SQLite 臂与 NuGet consumer 臂扩展为 5 平台矩阵（linux-x64 / linux-arm64 / win-x64 / osx-x64 / osx-arm64），每个宿主先断言架构再测。2026-12-15 起该矩阵只在 tag 发版链运行（普通 PR 与 push 仅测 linux-x64），原因是 GitHub arm64 macOS 池容量告急、osx-arm64 排队 15 分钟即被平台取消，会卡住 PR 必需检查；发版前的五平台覆盖不变。任何 IL/AOT 警告均不得抑制。

## 快速开始

```bash
dotnet publish test/PalORM.AotTest -c Release -r win-x64 \
  --self-contained true -p:PublishAot=true -p:PublishTrimmed=true \
  -p:JsonSerializerIsReflectionEnabledByDefault=false -o artifacts/aot/sqlite
./artifacts/aot/sqlite/PalORM.AotTest.exe
```

发布后得到原生二进制，不含 JIT、IL 或运行时反射。二进制大小取决于 SDK、RID、Provider 和链接器版本，必须以实际发布产物为准。

## 前提条件

1. 本仓库使用 `global.json` 固定的 **.NET 10 SDK**（`10.0.401`）；消费者使用与目标 `net10.0` 兼容的 SDK
2. 项目文件中 `IsAotCompatible=true`
3. 实体类是顶级非泛型 `partial class`；可使用 `public` 或 `internal` 可见性

## 支持架构（RID）

PalORM 是纯托管库：`src/` 内零 `DllImport`/`LibraryImport`、零 `RuntimeInformation`/`OperatingSystem.Is*` 平台分支、零 SIMD/硬件内建项特化。架构差异由 .NET 运行时承担（JIT 在目标架构重新编译同一份 IL，Native AOT 由 ILC 按 RID 交叉编译），库层不按 CPU 或操作系统分叉，也不做架构专属性能优化。

唯一按 RID 分发原生资产的是 SQLite Provider 的 `SQLite3MC.PCLRaw.bundle 2.7.1`，包内自带 30 个 RID 的预编译库：

| 平台 | x86 | x64 | arm | arm64 |
|------|-----|-----|-----|-------|
| Windows | `win-x86` | `win-x64` | — | `win-arm64` |
| Linux（glibc） | `linux-x86` | `linux-x64` | `linux-arm` | `linux-arm64` |
| Linux（musl） | — | `linux-musl-x64` | `linux-musl-arm` | `linux-musl-arm64` |
| macOS | — | `osx-x64` | — | `osx-arm64` |
| Android | `android-x86` | `android-x64` | `android-arm` | `android-arm64` |
| iOS | — | — | `ios-arm` | `ios-arm64` |

包内另有 `linux-armel`、`linux-mips64`、`linux-ppc64le`、`linux-riscv64`、`linux-s390x`、`linux-musl-riscv64`、`linux-musl-s390x`、`maccatalyst-*`、`iossimulator-*` 等 RID。PostgreSQL（Npgsql）与 MySQL（MySqlConnector）为纯托管实现，不限架构。

发布时 `-r <rid>` 选择目标架构，Bundle 自动带入对应原生库。性能数据以目标架构实机批次为准，不跨架构比较绝对值（判读纪律见 AGENTS.md 性能测试结果输出规范）。

## 三 Provider AOT 状态

| Provider | AOT 状态 | NuGet 包 | 原生依赖 |
|----------|---------|----------|---------|
| **SQLite** | ✅ 本机原生运行通过 | `Microsoft.Data.Sqlite.Core` | `e_sqlite3mc`（随发布目录部署） |
| **PostgreSQL** | ✅ 本机与 CI 容器均通过（2026-09-16 本机 / 2026-10-24 CI） | `Npgsql` | 无 (纯托管) |
| **MySQL** | ✅ 本机与 CI 容器均通过（2026-09-16 本机 / 2026-10-24 CI） | `MySqlConnector` | 无 (纯托管) |

### SQLite — 推荐 AOT 首选

当前固定的 `Microsoft.Data.Sqlite.Core 11.0.0` 搭配 `SQLite3MC.PCLRaw.bundle 2.7.1`。Bundle 为目标 RID 提供 `e_sqlite3mc` 原生库，发布时该原生资产与应用一起部署；复制产物时必须保留完整发布目录。ADO.NET 层和原生 SQLite 安全更新可独立升级，未配置密码时保持普通 SQLite 行为。

验证：
```bash
dotnet publish test/PalORM.AotTest -c Release -r win-x64 \
  --self-contained true -p:PublishAot=true -p:PublishTrimmed=true \
  -p:JsonSerializerIsReflectionEnabledByDefault=false -o artifacts/aot/sqlite
./artifacts/aot/sqlite/PalORM.AotTest.exe
# 预期：PalORM AOT verification PASSED
```

### PostgreSQL — Npgsql AOT

`Npgsql` 是纯托管 ADO.NET Provider，不依赖 `libpq`。PalORM 不启用 Npgsql 运行时 JSON 类型映射；OwnedJson 只走 PalORM Source Generator 与 STJ `JsonTypeInfo<T>`。任何 Npgsql 路径产生的 IL/AOT 警告都阻断验收；不得通过抑制继续发布。最终状态以 CI 服务容器中的原生二进制 CRUD、并发、OwnedJson、批量插入和批量软删除运行结果为准。

程序覆盖：CRUD 往返、BulkCopy、OwnedJson、`MigrateAsync` 建表、悲观锁子句的事务内执行
（`FOR UPDATE` / `FOR SHARE` / `SKIP LOCKED`——SQLite 执行不了锁语句，锁的原生验证只在 PG/MySQL 程序里）。

**运行前必须注入凭据**（缺 `PALORM_PG_CONNECTION` 时程序以明确错误退出，不会静默跳过）：

```bash
export PALORM_PG_CONNECTION="Host=<host>;Port=5432;Username=<user>;Password=<pwd>;Database=<db>"
dotnet publish test/PalORM.AotTest.Pg -c Release -r win-x64   --self-contained true -p:PublishAot=true -p:PublishTrimmed=true -o artifacts/aot/pg
./artifacts/aot/pg/PalORM.AotTest.Pg.exe
# 预期：PalORM AOT PG verification PASSED
```

仓库本地检出可用 gitignored 的 `.env.test` 一次载入两个 Provider 的连接串：
`set -a && . ./.env.test && set +a`。

> 这两个程序**刻意不自己读 `.env.test`**：它们是 AOT 验收程序，凭据必须由环境显式注入
> （CI 直接注入 secret）。自动读仓库本地文件会让"从仓库跑"与"从 CI 跑"行为分叉，
> 而分叉点恰好是在验收最关键的凭据环节。

### MySQL — MySqlConnector AOT

`MySqlConnector` 纯托管实现，无原生依赖。理论上 AOT 兼容性最好，但未在生产中大规模验证。

⚠️ MySqlConnector 的连接池和 SSL/TLS 路径需要 AOT 链路验证。

程序覆盖：CRUD 往返、BulkCopy、OwnedJson、`MigrateAsync` 建表、AutoTagging 拦截器、
悲观锁子句的事务内执行（`FOR SHARE` 需 MySQL 8.0+，目标 8.4）。

**运行前必须注入凭据**（同上，缺 `PALORM_MYSQL_CONNECTION` 时明确报错退出）：

```bash
export PALORM_MYSQL_CONNECTION="Server=<host>;Port=3306;User ID=<user>;Password=<pwd>;Database=<db>"
dotnet publish test/PalORM.AotTest.MySql -c Release -r win-x64   --self-contained true -p:PublishAot=true -p:PublishTrimmed=true -o artifacts/aot/mysql
./artifacts/aot/mysql/PalORM.AotTest.MySql.exe
# 预期：PalORM AOT MySQL verification PASSED
```

## AOT 限制（PalORM 通用）

PalORM 运行时路径按严格 Native AOT 约束实现；以下机制不依赖运行时反射或动态代码，最终兼容性以原生发布和数据库运行矩阵为准：

| 特性 | JIT 实现 | AOT 实现 | 状态 |
|------|---------|---------|------|
| 实体物化 (RowFactory) | IIncrementalGenerator 生成 | ✅ 同 | 编译器保证 |
| SQL 生成 (CommandFactory) | IIncrementalGenerator 生成 | ✅ 同 | 编译器保证 |
| 参数绑定 (BindInsert/BindUpdate) | IIncrementalGenerator 生成 | ✅ 同 | 编译器保证 |
| 类型转换 (TypeMapper) | 编译时 Map 函数 | ✅ 同 | 编译器保证 |
| ModuleInitializer 注册 | ModuleInitializer | ✅ 同 | 运行时启动 |
| FrozenDictionary 查找 | FrozenDictionary | ✅ 同 | BCL 保证 |
| JSON (OwnedJson) | `string` 原始 JSON；对象使用 STJ 源生成 | ✅ 同 | 对象需 `[OwnedJson(typeof(TContext))]` + `[JsonSerializable]`，实体与上下文均为非泛型顶级类型，仅调用 `JsonTypeInfo<T>` overload |
| 连接池 (WithPool) | PG/MySQL 连接串 builder | ✅ 同 | DbOptions 覆盖连接串内同名池参数；SQLite 自定义池参数明确失败 |
| 重试 (Resilience) | Provider 强类型瞬时异常判定 + 循环 | ✅ 同 | 不使用反射；确定性异常不重试 |

## 验证清单

AOT 部署前逐项确认：

- [ ] 对目标 AOT 宿主执行带项目路径、RID、`PublishAot=true`、`PublishTrimmed=true` 和关闭 STJ 反射的 publish，且无 IL/AOT 警告
- [ ] 原生二进制可启动并连接数据库（`PalORM AOT verification PASSED`）
- [ ] CRUD 与批量操作通过（Insert / Query / Update / Delete / BulkInsert / BulkDelete）
- [ ] 带 alignment 或 format specifier 的 FormattableString 仍按原对象绑定参数
- [ ] CTE / Window / StoredProc 复杂查询通过
- [ ] OwnedJson 序列化/反序列化通过
- [ ] PostgreSQL/MySQL 连接池参数已应用；SQLite 未配置自定义池参数
- [ ] QueryBuilder 读写分离 (ForRead/ForWrite) 在执行时租用读连接，事务与写操作走主连接
- [ ] DataSession 单消费者门禁覆盖直接 CRUD、QueryBuilder、Bulk、StoredProc 与 GridReader；重叠操作 fail-fast
- [ ] Dispose 等待活动命令、GridReader 和 WithTransaction scope；事务 callback 仅执行顺序数据库操作

## 裁剪与 AOT 警告处理

任何 IL2xxx、IL3xxx、裁剪或 AOT 警告都视为发布阻断。不得使用 `NoWarn` 或无范围 `#pragma warning disable` 隐藏诊断；应定位实际执行路径并改为源生成元数据。仅 `PublishAot=true` 成功不代表兼容，发布后的原生二进制还必须执行真实 CRUD、OwnedJson、并发和批量路径。

## 已知不兼容项

以下 PalORM API 在 AOT 下**不可用**：

| API | 原因 | 替代方案 |
|-----|------|---------|
| `QueryAsync<T>(string rawSql)` 未使用源生成 | 裸 SQL 需要运行时类型映射 | 使用 `FormattableString` 重载 |
| `ExecuteAsync(string rawSql)` 无类型参数 | 同上 | 使用 `FormattableString` 重载 |

### 聚合/标量查询的 AOT 注意事项（v4.0 补录）

`MaxAsync<T, TValue>` / `MinAsync<T, TValue>` / `ScalarAsync<T>` 通过 <xref:System.Convert.ChangeType%2A> 转换 DB 返回值。
`Convert.ChangeType(object, Type, IFormatProvider)` 本身 AOT 安全（走 IConvertible 接口分发，不依赖反射），
但 **TValue 必须是实现 IConvertible 的基元类型**：`int`/`long`/`decimal`/`double`/`float`/`string`/`DateTime` 等。

非 IConvertible 类型在 **JIT 与 AOT 下行为一致**——均抛 `InvalidCastException`：
- `Guid` / `DateOnly` / `TimeOnly`
- 枚举类型
- 自定义 struct（除非显式实现 IConvertible）

如需聚合这些类型，建议先 `MaxAsync<T, long>` 取基础类型，再在应用层显式构造目标类型。

## 消费方须知（2026-10 补录）

三条部署级事实，避免常见的错误预期：

**零 rooting 配置**。PalORM 不需要 `TrimmerRootAssembly`、`DynamicDependency` 或任何裁剪保留配置：实体元数据全部由源生成器在编译期展开，裁剪器对每条引用都静态可见。消费方为 PalORM 追加 rooting 配置属画蛇添足，还可能掩盖同应用内其他库的真实裁剪问题。

**运行时安全工具会失明**。基于 CLR Profiling API + IL 改写的运行时安全探针（IAST/RASP 类）在 NativeAOT 进程内整条链路失效，且失效是静默的：应用正常、探针不报错，零告警与"应用干净"在安全平台侧无法区分。该行为源自 Native AOT 的运行时模型（无 JIT 即无 IL 改写时机），与具体 ORM 无关。有安全合规要求的消费方建议：动态扫描在 JIT 发布的测试环境执行；AOT 产物依赖编译期防线，PalORM 分析器族在编译期拦截非法标识符与模板形状等注入面，查询参数化默认开启。

**性能口径**。README 与基准文档的性能数据以常规 JIT 发布形态采集。Native AOT 无分层编译与动态 PGO，稳态吞吐与 JIT 形态存在差异，属部署形态属性而非库缺陷；跨形态比较只看同批同形态比值，不直接套用绝对值。

## CI 集成

仓库的 `.github/workflows/ci.yml` 调用 `.github/workflows/verify.yml`，其中包含两类原生验证路径。

**跨平台矩阵（`aot-matrix`，5 个宿主，每个宿主跑两条臂）**：

| 宿主 runner | RID | 依据 |
|---|---|---|
| `ubuntu-22.04` | `linux-x64` | .NET 10 最低 Ubuntu；AOT 产物链接构建机 glibc，22.04 产物可在 22.04 及以后运行 |
| `ubuntu-22.04-arm` | `linux-arm64` | arm64 runner 没有更老版本可选；该臂额外跑 Core 测试的 JIT 路径 |
| `windows-2022` | `win-x64` | GitHub 可用的最老 Windows runner，比 Server 2025 保守 |
| `macos-15-intel` | `osx-x64` | 显式钉 15，不受 `latest` 漂移到 macOS 26 抬高最低系统要求 |
| `macos-15` | `osx-arm64` | 同上（Apple Silicon） |

每个宿主依次执行：宿主架构断言（`uname -m` 必须等于矩阵声明值）→ SQLite 臂（`test/PalORM.AotTest`）发布与原生运行 → 源码打包 → 包契约校验 → NuGet consumer 臂（`test/PalORM.PackageConsumer.Aot`）发布与原生运行。冷启动耗时只在 `linux-x64` 臂采集（`date +%s%N` 是 GNU 扩展，BSD date 不支持）。runner 版本显式钉住而不用 `-latest`：AOT 产物与宿主 glibc、macOS SDK 绑定，隐式漂移会让验证过的二进制与用户实际部署的基线脱节。

**Linux 专属服务容器臂（`aot-postgresql` / `aot-mysql`）**：PostgreSQL 18 与 MySQL 8.4 服务容器中的 Native AOT 发布与原生运行（linux-x64）。GitHub 只在 Linux runner 提供 `services`，Windows 与 macOS 无法复制这两个臂。

矩阵中的 5 个 RID 组合在写成本文时未经 CI 实测（`aot-matrix` 于 2026-12-08 引入）；`linux-x64` 与 `linux-arm64` 的 SQLite 臂此前已有实测证据（2026-10-24 的四个 AOT job 与 2026-12-07 的 ARM64 冒烟）。Windows ARM64（`win-arm64`）不在矩阵内，仍无 CI 证据，发布到该平台前须按本文「验证清单」在实机跑一次。
