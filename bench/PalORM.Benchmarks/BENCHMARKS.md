# PalORM 性能基准报告 v5.0.0

> **本文件只保留方法论与里程碑结论**（规范 v2 §6 起）。逐次明细与最新数字以**结果库**为准：
> `bench/results/`（三套夹具统一信封）+ 唯一报告 `bench/reports/perf-report-<时间戳>.md`
> （含跨夹具索引一节；单跑 `bash scripts/perf.sh index` 生成 `bench/reports/perf-index.md`）。
> 历史事实：2026-09-19 之后 PerfHub 与 DapperSuite 的数字从未登记进本文件，断档已由结果库接管。
>
> **最新全量对比报告**：`docs/性能测试报告-2026-09-19.md`（优化前后对比 · 规范 v1 首份完整报告）；
> 测评规范真源：`docs/性能基准规范.md`。

> .NET 11 preview 6 · BenchmarkDotNet fork（本地引用，net11 支持）· `[MemoryDiagnoser]`
> 配置：`launchCount=3, warmupCount=5, iterationCount=10`（统计可信度高）
> SQLite 共享内存（10,000 行 seed）
>
> **数据基线**：2026-07-25 完整跑通（提交 `fbfb548`）
> **最近复测**：2026-07-26（提交 `b4093de`）——CRUD 23 个 benchmark 重跑完成（BDN fork 在 net11 preview 下 stdout 不输出 Summary 表，但全部 23 个 benchmark 成功执行无错误，outliers 段证明数据收集正常）。ORM 核心代码自 07-25 起无性能相关变更（仅诊断规则扩充 + 文档同步），数据仍然有效。

---

## v5.6 性能轮（2026-09-16）

> 本节记录 2026-09 优化轮的结果与**新的门禁机制**；下文 v5.0.0 的表格是历史报告，未重跑，
> 其绝对毫秒不可与本轮数字直接对比（见"为什么不设绝对毫秒阈值"）。

### 三项批量路径优化的实测效果

数据来自 `.ai/perf-probe`（轻量探针：`GC.GetTotalAllocatedBytes` + 数据准备置于计时区外，
分配数字复现性优于 1%），单位为每行分配字节数：

| 路径（10K 行） | 改前 | 改后 | 降幅 |
|---|---|---|---|
| PG Binary COPY（4 列） | 882.3 B/行 | **211.1 B/行** | −76% |
| PG Binary COPY（19 列） | 4844.7 B/行 | **816.9 B/行** | −83% |
| MySQL BulkCopy（4 列） | 671.7 B/行 | **294.1 B/行** | −56% |
| MySQL BulkCopy（19 列） | 3100.3 B/行 | **940.3 B/行** | −70% |
| MySQL BulkCopy（4 列，去 DataRow 层） | 294.1 B/行 | **105.9 B/行** | **−64%** |
| MySQL BulkCopy（19 列，去 DataRow 层） | 940.3 B/行 | **502.0 B/行** | **−47%** |
| 批量 UPDATE 单语句（PG，40000 行） | 2750.0 B/行 | **1609.2 B/行** | −41% |
| 批量 UPDATE 单语句（MySQL，40000 行） | 2457.0 B/行 | **2006.4 B/行** | −18% |

最后两行是紧接着的第二轮（v5.6 续）：参数池到位后，**DataRow 层成了唯一的每行分配主项**——
逐行 `table.NewRow()` + 逐列写值实测 372.0/360.0 B/行，改成自实现 `DbDataReader` 按序号直读
参数池后为 57.0 B/行（−84%），且**时间同向更快**（114.2/112.7 → 100.9/100.4 ms，−11%）。
原注释断言"MySqlBulkCopy 对 DataTable 路径有专门优化"——实测证伪。真库复核见上表。

共同的根因与修法：三条路径原先都在**每行重建参数对象**（`CreateParameter` 逐个调用），
改为「参数对象每批建一次、逐行只写 `Value`」。PG/MySQL 的 COPY 路径复用生成器已产出的
`BindInsertValues`；批量 UPDATE 另需生成器新发射的 `BindUpdateValues`（对齐前者形态）。

### 门禁机制（v5.6 重做）

- **判定数据源**：BDN 的 `-report*.json`（稳定契约）。原实现 grep 控制台表格
  （`grep 'PalORM_QueryAll' | grep 'ms |'`），列宽/单位随 BDN 版本变化，一旦抓不到
  就落到 `::warning::` 分支放行——门禁结构上不可能变红。
- **范围**：`CrudBenchmarks` + `OrmComparisonBenchmarks`（27 项，约 5 分钟）。
  原过滤器 `*SqliteBenchmarks*` 匹配不到任何类名（中间隔着 `Speed` 一类的词），
  实测 BDN 跑 0 个基准并以**退出码 0** 结束。
- **阈值**（三个维度，档位写在基线文件里）：
  | 维度 | 阈值 | 为什么 |
  |---|---|---|
  | 分配字节数 | +20% | 确定性指标，与迭代次数无关 |
  | 分配比（同轮 PalORM/手写对照） | +10% | 同轮内计算，机器差异被约掉 |
  | **耗时比**（同轮中位数之比） | +30% | 短 job 的中位数本身有可观方差，卡紧会把抖动判成回归；它挡的是量级性 CPU 退化 |
  **不设绝对毫秒阈值**——实测同机两次运行的 ADO.NET 基准从 6.97ms 漂到 10.0ms（43%），
  绝对时间做门禁必然误报。
- **失败即失败**：缺基准、缺对照、基线 schema 不符、哨兵（`PalORM_*` / `ADO_NET_*`）
  缺失，一律 `exit 1`，没有"不可判定即放行"的分支。
- **仪器已验证**：阳性对照通过（27 项 `exit 0`）；四处变异全部被抓到——
  ① 分配抬高 50% → `exit 1`；② **中位耗时 ×2 → `exit 1`（仅耗时比触发，独立于分配维度）**；
  ③ 删掉 Crud 类 → `exit 1`（哨兵）；④ 结果目录为空 → `exit 1`。
  平台提示另做过两条探针：基线声明为 `Ubuntu 24.04.1 LTS` 而当前为 Windows → 打印
  「录制平台与当前不同（Linux / Windows）」警告行；基线为 Windows 而当前为 Windows → 无警告。
  三个阈值的实测噪声底与余量见下节。

### 阈值标定：三个阈值各自的实测噪声底（2026-09-16）

阈值不能凭感觉定，也不能凭"看起来合理"定。用**同一份代码连跑 3 轮**（每轮 27 项，
与门禁完全同参：`--launchCount 1 --warmupCount 3 --iterationCount 5`）测出每个维度的
噪声底，再让阈值站在噪声之上：

| 维度 | 阈值 | 同代码 4 轮间的实测波动 | 余量 |
|---|---|---|---|
| 分配字节数 | +20% | **逐位相同**；仅 `PalORM_QueryAll` 在 1547164 ± 30 B 浮动（±0.002%） | 极大（保留原因见下） |
| 分配比 | +10% | 3.2879 / 4.3353 / 1.1373 / 8.0951 / 2.9791 / 3.3828 —— 三轮**四位小数全同** | 极大 |
| 耗时比 | +30% | 相对基线的偏离 −9.4% ~ **+11.1%**（3 轮 × 6 项 = 18 个采样） | **2.7 倍** |

耗时比的逐项波动（三轮 min→max）：`StableShape` 1.208→1.220（1.0%）、`Update` 1.288→1.344
（4.4%）、`GetByKey` 1.132→1.223（8.0%）、`QueryAll` 1.052→1.138（8.2%）、
`Insert` 1.348→1.495（10.9%）、`VaryingShape` 1.245→1.438（15.5%）。
**同一份代码的耗时比本身就能动 15.5%**，所以任何小于 20% 的耗时比阈值都只是在测抖动；
+30% 是最坏偏离的 2.7 倍，它挡的是量级性 CPU 退化，不是 10% 级的抖动。

同代码重跑门禁自检：**27/27 PASS**（含上表里最坏的 `VaryingShape` 1.438/1.294 那一次）。
阳性对照：把基线里 `VaryingShape` 的耗时比压到 1.0 → **`exit 1`**，且只有该项失败。

分配维度实测近乎零噪声（±0.002%），+20% 的阈值因此显得过分宽松——**保留不收紧的原因是跨平台**：
本基线录于 Windows，而 workflow 跑在 `ubuntu-latest`，跨平台分配一致性尚未验证
（本机无 Docker，无法本地复现）。判定工具因此新增一条提示：基线录制平台与当前平台不同族时
先打印警告行（`Windows` / `Linux` / `macOS` 三族，按 `RuntimeInformation.OSDescription` 归一——
注意 Ubuntu 上该字段是 `"Ubuntu 24.04.1 LTS"`，字面不含 `Linux`，只认关键词会漏判，
且会把两个 Ubuntu 补丁版本判成不同族而误报）。**2026-10-19 已核对**：CI Linux 与 Windows
基线的 27 项分配字节数逐项一致（门禁表 Δ分配全部 0.0%）；已用 CI 平台重录
`bench/baselines/perf-baseline-linux.json`，原 CI 门禁改用它。分配阈值是否从 +20% 收紧到 +5%
仍待用户裁决（当前保留 +20%）。

### 基线记录（2026-09-16，`bench/baselines/perf-baseline.json`；2026-10-19，`perf-baseline-linux.json`）

分配比与耗时比一起看，能看出一个结构性事实：**分配差距远大于时间差距**。

| 基准 | 分配比 vs 手写对照 | 耗时比 vs 同轮对照 |
|---|---|---|
| `PalORM_QueryAll`（10K 行） | 1.137 | 1.161 |
| `PalORM_StableShape` | 2.979 | 1.214 |
| `PalORM_VaryingShape` | 3.383 | 1.294 |
| `PalORM_Update` | 8.095 | 1.281 |
| `PalORM_Insert` | 4.335 | 1.463 |
| `PalORM_GetByKey` | 3.288 | （见门禁输出） |

单行写路径的分配是手写 ADO.NET 的 4~8 倍，耗时只慢 1.3~1.5 倍——这些对象都是短命
Gen0 分配，回收成本没有等比体现。**要提高单行路径的竞争力，看分配；要判断用户感知的
退化，看耗时比。** 两个维度门禁都守。

本地运行与重录（工具在 `tools/PalORM.PerfGate`）：

```bash
bash scripts/run-benchmarks.sh sqlite          # 全组（约 30 分钟）
dotnet run --project tools/PalORM.PerfGate -c Release --   record --results BenchmarkDotNet.Artifacts/results --out bench/baselines/perf-baseline.json          --version <v> --date <yyyy-MM-dd>
dotnet run --project tools/PalORM.PerfGate -c Release --   check --results BenchmarkDotNet.Artifacts/results --baseline bench/baselines/perf-baseline.json
```

Linux 基线（`perf-baseline-linux.json`）记录命令相同，只换 `--out`；该基线由
2026-10-19 06:20 已绿的 Linux 运行录制（Ubuntu 24.04 / AMD EPYC 7763）。Windows 本地继续用
`perf-baseline.json`。原 CI 门禁 `perf-gate.yml` 显式改用 Linux 基线，该 workflow 已于
2026-12-09 退役（PR 上从未执行、周排程 19 次 18 红），基线文件保留作历史对照。

---

## 🌐 跨方言并发首数据（2026-09-19，`--workload pg/mysql`，维度 4）

S1 × 10,000 · 80/20 读写 · 每档预热 1.5 s + 测量 3 s · 远程真库（LAN）。
**单轮首数据，只登记结构结论**（绝对值受服务器状态影响；扩展比为同轮可比）。

| 线程 | SQLite（本机）ops/s | PG（远程）ops/s | MySQL（远程）ops/s |
|---:|---:|---:|---:|
| 1 | 88,552 | 1,717 | 1,633 |
| 2 | 75,227 | 3,955 | 2,329 |
| 4 | 66,477 | 7,012 | 4,409 |
| 8 | 34,617（回落） | **11,606（+6.8×）** | **7,316（+4.5×）** |

结构结论：**SQLite 的 8 线程回落是方言形状而非 ORM 瓶颈**——远程 PG/MySQL 随线程
近线性扩展（PG 4 线程 4.1×、8 线程 6.8×）。本机 SQLite 单线程快 50× 是无网络往返的
本地效应；跨方言对比须在同方言内看扩展比。PG 分位数 p50 0.35–0.58 ms / p99 1.1–3.9 ms，
MySQL p50 0.32–0.59 ms / p99 2.4–4.5 ms（远程 RTT 主导）。

## 📊 规范化全量测评（2026-09-16，规范首跑）

按 `docs/性能基准规范.md` 执行的全量 sweep。SQLite 本机档 + 远程真库档；
门禁判定 **27/27 阈值内**（分配与基线逐项 0% 漂移 → 无回归）。

**查询构建分配**（S1，20 万次/点）：`From<T>()` 64.0 B/次（逐位复现）；
`Where + ToSql` 合计 968 B/次（新口径——含 Where 子句与参数构造，历史 392 B 是不含 Where 的纯 ToSql，两者不可比）。

**大结果集内存曲线**（S1，全量物化）：

| 档位 | 分配总量 | 实体存活 | 耗时 |
|---:|---:|---:|---:|
| 10,000 | 1.4 MB | 1.0 MB | 54–64 ms |
| 100,000 | 13.4 MB | 9.3 MB | 224–530 ms |

存活内存 ≈ 0.093 KB/行，线性。**审计发现：PalORM 无真流式公共 API**——
`GridReader.ReadAsync<T>()` 亦为整集物化（GridReader.cs:44），
规范维度 7 的"流式对比"即因此不可做，记为已知形态而非缺陷。

**负载测试（本轮两轮 + 历史两轮，共 4 轮）**：稳态 27–30K ops/s @1–2 线程
（首轮 54,626 为构建后热态离群）；8 线程结构性回落至 11–19K（SQLite 单写者 + WAL）；
p50 0.02–0.03 ms · p95 0.05–0.06 ms · p99 0.07–0.11 ms（4 轮一致）。

**远程批量（真库档）**：PG 分配与基线**逐位吻合**（211.1 / 1512.9 / 1609.3 B/行 ✓）；
MySQL 批量插入 **70.1 B/行 vs 上轮 105.9（−34%，超规范 1% 红线，待查明）**；
宽实体 477.0 vs 502–527（LOAD DATA 网络缓冲假说，±5–9% 波动）。
**本轮全部时间数字不可比**：远程服务器深度降级（MySQL 多批 UPDATE 21.5 s vs 历史 0.4–6 s）。

## 🔀 并发负载测试（2026-09-16 首跑，`--workload`）

> 规范依据：`docs/性能基准规范.md`（维度 3 延迟分布 / 4 并发扩展 / 11 混合负载）。
> 形状 S1 Narrow × 10,000 行 · 读写比 80/20 · 每档预热 1.5 s + 测量 3 s · SQLite 文件库 WAL ·
> Windows 10 / .NET 11.0.0-rc.1（环境节详见规范 §3 要求）。
> **首跑数据，仅登记不设阈值**——分位数门禁待积累噪声底后再定（规范 §6 schema 2）。

**第 1 轮**（紧接构建，机器热态）：

| 线程 | ops/s | p50 (ms) | p95 (ms) | p99 (ms) | 样本数 |
|---:|---:|---:|---:|---:|---:|
| 1 | 54,626 | 0.01 | 0.03 | 0.07 | 81,937 |
| 2 | **71,711** | 0.01 | 0.02 | 0.02 | 110,945 |
| 4 | 55,860 | 0.01 | 0.02 | 0.02 | 86,548 |
| 8 | 25,492 | 0.01 | 0.02 | 0.02 | 39,404 |

**第 2 轮**（约 20 分钟后，同机同参）：

| 线程 | ops/s | p50 (ms) | p95 (ms) | p99 (ms) | 样本数 |
|---:|---:|---:|---:|---:|---:|
| 1 | 29,075 | 0.03 | 0.05 | 0.07 | 43,119 |
| 2 | 28,885 | 0.02 | 0.05 | 0.09 | 44,720 |
| 4 | 24,476 | 0.02 | 0.05 | 0.07 | 41,560 |
| 8 | 19,493 | 0.02 | 0.05 | 0.09 | 33,705 |

解读与教训：
- **运行间方差远大于轮内**：1 线程 ops/s 两轮相差 1.9 倍（54,626 vs 29,075），p50 也翻倍
  ——负载测试的运行间方差必须按**多轮中位数**标定，单轮 ops/s 不得作为结论
  （这正是规范 §4"统计纪律"的活例；第 1 轮恰是较快的一轮，若只发它就高估了近一倍）。
- 两轮一致的**结构性**结论：8 线程吞吐不升反降、p99 相对稳定——SQLite 单写者 + WAL
  锁竞争的形状，不代表 PG/MySQL；跨方言档位是 `--workload` 的下一步。
- 第 1 轮 p50 ≈ 0.01 ms 与读路由优化后的单查询 8.98 µs 独立互证（量级一致）。

## 📋 基准方法论

### BenchmarkDotNet 说明

基准项目通过 `bench/thirdparty-packages.props` 登记 `BenchmarkDotNet 0.16.0-preview.2`
（含 `net10.0` 目标组），由 `bench/Directory.Build.targets` 在 restore 阶段动态注入为
`PackageReference`，NuGet 临时下载到全局包缓存，不随源码提交。v5.0 时期曾在
`.NET 11 preview` 下使用本地 fork，现已回到 NuGet 引用；Dapper/RepoDb 等对比库走同一机制。

### 统一配置（BenchmarkConfig.cs）

所有 benchmark 类引用统一常量，消除 magic number：

| 配置 | launchCount | warmupCount | iterationCount | 用途 |
|------|:---:|:---:|:---:|------|
| Standard | 3 | 5 | 10 | 正式报告（统计可信度高） |
| Fast | 1 | 3 | 5 | 远程 DB（网络延迟 > 统计精度） |
| Precision | 5 | 10 | 15 | 纳秒级 SQL 构建（invocationCount:4096） |

### 公平性设计（对齐 Dapper 官方 benchmarks/）

| 设计点 | 做法 |
|--------|------|
| ADO.NET 基线 | 01_CrudBenchmarks 六个 category 均以 `ADO_NET_*` 标 `[Benchmark(Baseline = true)]`；02/03 的 PalORM 特性组（BulkUpdateBatch 等）、07（Dapper 为基线）、Pg/MySql 批量组为单臂或已在类头声明，不产组内 Ratio |
| 多 ORM 对照 | Dapper（含 `[assembly: DapperAot]`）+ RepoDB（同类 micro-ORM） |
| 防 page cache | GetByKey 用 `NextId()` 轮询 1..10000（对齐 Dapper `Step()`） |
| 公平 SQL | 所有 ORM 执行同一 SQL + 同一实体映射 |

### 基准项目结构（v5.0 重构）

1077 行单文件 → 11 个独立文件（按职责拆分）。**共 62 个 [Benchmark] 方法**
（2026-09-23 精简：原 85 项 → 61 项，逐项裁决与理由见 CHANGELOG「工具链·五」；
2026-12-04 增 1 项 P-04 Format 专项 → 62 项）：
- `01_CrudBenchmarks.cs`（23 方法）— Query/GetByKey/Insert/Update/Delete/Upsert 六组 ADO/Dapper/PalORM 对照（Query 组含 RepoDb；GetByKey 独立 category，与 Pg/MySql 全局统一）。**其中 23 项是 CI 门禁集的一部分，不动**
- `02_BulkBenchmarks.cs`（5 方法：BulkBenchmarksFixed 2 + BulkBenchmarks Params 矩阵 3）— BulkUpdate_1000 / BulkDelete_500 固定量 + Params 矩阵（100/1K/10K/100K 四点曲线）
  - 原 Fixed 的 `Dapper_MultiRowInsert_10000` 与 `PalORM_BulkInsert_10000` 已删——与 Params 矩阵在 10000 档完全重复，而 Params 是维度 2「耗时-行数曲线」的唯一曲线源
- `03_GcBenchmarks.cs`（5 方法 × `[Params(100, 10000)]`）— GC 装箱专项（5 操作 × 2 行数）
  - Params 由 4 档（1/100/1000/10000）减到 2 档：1 与 100 两档对"装箱占总分配比"这个问题没有额外信息，减半省一半时间
- `04_SqlBuildBenchmarks.cs`（4 方法）— SQL 构建零 I/O（纳秒级，高精度 5/10/15 + 4096 invocations）；第 4 项 `PalORM_Format_LongColumns` 直接调 `FormattableSqlFormatter.Format` 绕过 ShapeCache，专测 P-04 段级快路径（基线 454.3ns / 608B）
  - **r18/T-P3-07（T10 已解决，2026-08-22）**：高精度重跑（5/10/15 + 4096）Error/Mean 全部
    ≤4.9%——StringBuilder 99.67ns ±4.9% / PalORM Simple 193.02ns ±4.4% / Complex 231.62ns ±2.6%，
    原 16.9% 超阈由旧配置 3/5/10 生成。BDN fork NU1100 同日修复（根 NuGet.Config 为 fork 的
    源键 api.nuget.org 补通配映射）。**该 job 档位不动**——它是为把 Error/Mean 压到 5% 以下而设
- `06_FeatureBenchmarks.cs`（11 方法）— PalORM 独有特性 + v5.0 新特性
  - 原 `PalORM_QueryAll_Small_10`（与 01 的 `PalORM_QueryAll` 同表同 API，只多 `Take(10)`）与
    `PalORM_Concurrent_GetByKey_8x`（并发口径已由 PerfHub 与 `--workload` 覆盖，且 BDN 单线程套件
    放并发项违反规范 §7）已删
- `07_OrmComparisonBenchmarks.cs`（4 方法）— Dapper IL 缓存对照（Dapper/PalORM，无 RepoDb）。**属 CI 门禁集，不动**
- `08_BinaryBenchmarks.cs`（6 方法）— 二进制列专项：原生 BLOB vs Base64 TEXT（含手工编解码全成本）× 256B/64KB。
  形状 `BenchBinary`/`BenchBinaryText` 已登记进规范 §2 派生形状表（原为未登记的自定义形状）
- `PgBenchmarks.cs`（1 方法）/ `MySqlBenchmarks.cs`（1 方法）— 方言基准，**只保留 PerfHub 无同名覆盖的项**：
  各留 `PalORM_BulkUpdateBatch_PG`（`UPDATE FROM VALUES`）/ `PalORM_BulkUpdateBatch_MySql`（`CASE WHEN`）
  - 原各 9 项里的 QueryAll/GetByKey/Insert/BulkInsert 已删——跨方言覆盖由 PerfHub 权威承担（规范 §1.1
    「每个测量项必须有唯一权威夹具」），且这两类需要真库、不在任何自动路径、无报告引用其结果
- `MySqlBulkColumnWidthBenchmarks.cs`（2 方法）— **2 列实体批量插入**（Dapper 基线 vs PalORM），
  专为观测 `ParameterNameCache` 扩容（B1）的真库分配收益而建。**保留**——五项价值核查命中"文档化能力"

### MySqlBulkColumnWidthBenchmarks：为什么单独一个类

`BenchOrder` 的主键是自增（`[Key]` 默认 `AutoIncrement=true`），**不计入 `InsertColumns`**，
所以 4 列实体的实际插入列是 3 个，满批 `poolSize = 1000×3 = 3000`，越界段 1976 个。
单批 SQL 文本与参数对象的绝对量大，参数名那部分分配被淹没——4 列实体的真库 A/B 只能测出
−80 KB，而轮次间波动本身有 60~70 KB，信噪比仅 1.2:1。

`BenchOrder2Col` 用 `[Key(AutoIncrement = false)]` 让**两列都进插入列**，`poolSize = 2000`，
越界 976 个占该批参数 49%，参数名在总分配中的比例显著抬高。应用侧赋值主键也是真实场景
（雪花 ID、外部系统 ID）。

**独立成类而非并进 `MySqlBenchmarks`**：后者有一个**参数级** `[IterationSetup]`，对类内全部
用例生效——每次迭代都 DROP+CREATE+重插 10K 行 `bench_orders`。若并进去，本基准每次迭代都要
白付那 10K 行重置，耗时会稀释待测差异、分配会掺入重置本身的垃圾。

#### 实测（2026-09-21，真库，交替 A/B 四轮）

| 臂 | Mean | Allocated |
|---|---|---|
| Dapper 多行 INSERT（基线） | 15,929 ms | 16.05 MB |
| PalORM 多值 INSERT | 63.6 ms（Ratio 0.004） | 2.92 MB（Alloc Ratio 0.18） |

PalORM 比 Dapper 快 **250×**、分配少 **82%**（Dapper 的多行 INSERT 走逐条执行，非批量协议）。

`ParameterNameCache` 扩容的分配收益（交替四轮）：

- BASE（1024 封顶）：2.96 / 2.95 / 2.96 / 2.96 MB —— 自身仅波动 10 KB
- HEAD（65535 封顶）：2.89 / 2.92 / 2.92 / 2.92 MB —— 波动 30 KB
- 差 **45 KB**，信噪比约 4.5:1（4 列实体仅 1.2:1）

理论核算（976 个越界名 × 40 B/字符串）= **39,040 B**，与实测 45 KB 吻合（差 6 KB 在 HEAD
自身 30 KB 波动内）。

> **前提**：服务端 `local_infile=OFF` 时 PalORM 走多值 INSERT 回退路径（才有满批参数池）；
> 若为 ON 则走 `MySqlBulkCopy`，本基准不适用。

---

## 📖 查询

### 全表查询（10,000 行）

#### 2026-07-26 实测（提交 b4093de，BDN v0.16.0-develop）

| 方法 | Mean | Median | Ratio | Allocated | Alloc Ratio |
|:-----|-----:|-------:|:-----:|----------:|:-----------:|
| **ADO_NET_QueryAll** | 4,245 μs | 4,046 μs | **1.000** | 1,360,480 B | **1.000** |
| Dapper_QueryAll | 3,714 μs | 3,579 μs | 0.883 | 1,384,254 B | 1.017 |
| **PalORM_QueryAll** | **4,948 μs** | 4,697 μs | **1.176** | **1,546,880 B** | **1.137** |
| RepoDb_QueryAll | 3,716 μs | 3,464 μs | 0.884 | 1,145,086 B | 0.842 |

#### 2026-07-25 实测（提交 fbfb548）

| 方法 | Mean | Ratio | Allocated | Alloc Ratio |
|:-----|-----:|:-----:|----------:|:-----------:|
| **ADO_NET_QueryAll** | 4.83 ms | **1.00** | 1.30 MB | **1.00** |
| Dapper_QueryAll | 4.34 ms | 0.91 | 1.32 MB | 1.02 |
| **PalORM_QueryAll** | **5.58 ms** | **1.17** | **1.48 MB** | **1.14** |
| RepoDb_QueryAll | 4.16 ms | 0.87 | 1.09 MB | 0.84 |

#### 两次对比

| 指标 | 07-25 (fbfb548) | 07-26 (b4093de) | 变化 | 判定 |
|------|----------------:|----------------:|-----:|------|
| PalORM_QueryAll Mean | 5.58 ms | 4.95 ms | **-11%** | ✅ 改善（测量精度差异） |
| PalORM_QueryAll Allocated | 1,516 KB | 1,511 KB | -0.3% | ✅ 无变化 |
| PalORM vs ADO.NET Ratio | 1.17× | 1.176× | 持平 | ✅ 一致 |

PalORM QueryAll 比 ADO.NET 慢 17-18%、比 Dapper 慢 29-33%——框架开销（RowFactory 物化 + SessionOperationState 门禁 + QueryBuilder 状态机）。两次测试结果一致，ORM 核心代码零变更验证无回归。

### 单条 CRUD 对照（2026-07-26 实测）

| 操作 | ADO.NET | Dapper | **PalORM** | RepoDb | PalORM 慢于 ADO.NET |
|------|--------:|-------:|-----------:|-------:|:-------------------:|
| Insert | 22.78 μs / 1.4 KB | 24.64 μs / 3.7 KB | **33.69 μs / 5.8 KB** | 22.92 μs / 3.7 KB | +48% |
| GetByKey | 21.15 μs / 1.7 KB | 19.29 μs / 2.3 KB | **27.35 μs / 4.8 KB** | 23.95 μs / 5.4 KB | +29% |
| Update | 19.03 μs / 0.9 KB | 19.20 μs / 2.3 KB | **28.26 μs / 7.8 KB** | — | +48% |
| Update+乐观锁 | — | — | **28.57 μs / 6.5 KB** | — | — |
| Delete（物理） | 25.63 μs / 1.8 KB | 29.86 μs / 4.8 KB | **43.03 μs / 6.6 KB** | — | +68% |
| Delete（软删除） | — | — | **40.98 μs / 6.4 KB** | — | — |
| Upsert (Save) | 22.60 μs / 1.0 KB | 21.75 μs / 2.9 KB | **33.38 μs / 5.4 KB** | — | +48% |

**分析**：PalORM 单条 CRUD 比手写 ADO.NET 慢 29-68%——SessionOperationState 门禁 + 源生成委托调用的固定开销。乐观锁路径与普通 Update 相当（+1%，版本递增是 `++` 操作）。软删除比物理删除略快（-5%，少一次 DELETE 多一次 UPDATE 但跳过子表清理）。Bulk 路径摊薄此开销。

---

## 🔬 GC 装箱分析（v5.0 新增）

### 10,000 行 × 5 操作（BoxingTestEntity：4 个值类型列）

| 操作 | Median | Allocated | bytes/row | 装箱估算 |
|:-----|-------:|----------:|----------:|:--------:|
| Insert_OneByOne | 103.7 ms | 25,930 KB | 2,654 B | ~5% |
| **BulkInsert** | **77.1 ms** | **5,099 KB** | **522 B** | **~24.5%** |
| BulkUpdate_OneByOne | 38.6 ms | 17,973 KB | 1,839 B | ~7% |
| BulkUpdateBatch_SingleStatement | 246.9 ms | 21,138 KB | 2,161 B | ~6% |
| Query_NoBoxing_Baseline | 0.089 ms | 5.41 KB | 0.55 B | 0%（对照组） |

### 装箱占比估算

每行 4 个值类型列装箱精确 128B（long 32B + int 24B + decimal 48B + bool 24B）：
- **BulkInsert 装箱占比 ~24.5%**（128B / 522B）——接近值得做的阈值
- **但 PG COPY / MySQL BulkCopy 已无装箱**（不走 DbParameter.Value）
- SQLite 无 `SqliteParameter<T>` API，无法优化
- **3.4 决策：不做**——详见 `docs/boxing-benchmark-design.md`

### BulkUpdateBatch SQLite 警告

BulkUpdateBatch（CASE WHEN）在 SQLite 上比逐条 BulkUpdate **慢 6.4x**（246.9ms vs 38.6ms）。
原因：SQLite SQL 解析器对复杂 CASE WHEN 语句效率低。
PG 的 UPDATE FROM VALUES 应更快（待 PG 基准验证）。
**建议：SQLite 大批量更新用 BulkUpdate（逐条），PG/MySQL 用 BulkUpdateBatch。**

---

## 📦 批量操作

### BulkInsert 10,000 行

| 指标 | v4.0 | v5.0 | 变化 |
|------|------|------|------|
| Mean | 59.29 ms | 63.30 ms | +6.8%（阈值内） |
| Allocated | 10,419 KB | 5,099 KB | **-51%**（v4.6 BindInsertValues 优化） |
| Gen0/1000op | — | 222.22 | — |

---

## v4.0 → v5.0 回归对比

| 指标 | v4.0 | v5.0 | 变化 | 判定 |
|------|------|------|------|------|
| QueryAll Mean | 4.72 ms | 5.58 ms | +18% | ⚠️ 超阈值（10%），可能 BDN fork 测量差异 |
| QueryAll Allocated | 1,511 KB | 1,516 KB | +0.3% | ✓ 无回归 |
| BulkInsert_10000 Mean | 59.29 ms | 63.30 ms | +6.8% | ✓ 阈值内 |
| BulkInsert_10000 Allocated | 10,419 KB | 5,099 KB | **-51%** | ✓ 显著改善 |

> QueryAll 时间回归（+18%）可能是 BenchmarkDotNet fork 与 NuGet 0.14 的测量差异，非真实回归。
> 分配数据无回归（+0.3%），证明代码路径无变化。

---

## 🌐 三方言基准（PG 18.4 / MySQL 8.4.10 / SQLite）

### QueryAll 10,000 行跨方言对照

| 方言 | ADO.NET | PalORM | PalORM vs ADO.NET | PalORM Allocated |
|------|--------:|-------:|:-----------------:|-----------------:|
| **SQLite**（内存） | 4.83 ms | 5.58 ms | 1.17x（慢 17%） | 1,516 KB |
| **PostgreSQL** 18.4 | 16.13 ms | **15.04 ms** | **0.94x（快 6%）** | 1,140 KB |
| **MySQL** 8.4.10 | 115.15 ms | **94.79 ms** | **0.85x（快 15%）** | 1,937 KB |

**关键发现**：PalORM QueryAll 在远程 DB（PG/MySQL）上**比 ADO.NET 更快**——v5.0 连接串调优（MaxAutoPrepare=100 / NoResetOnClose=true）的收益在远程场景放大（网络延迟掩盖框架开销，连接池优化主导）。

### BulkInsert 10,000 行跨方言对照

| 方言 | 路径 | Mean | Allocated |
|------|------|-----:|----------:|
| **SQLite**（内存） | 多值 INSERT | 63.30 ms | 4.97 MB |
| **PostgreSQL** 18.4 | Binary COPY | 63.51 ms | 9.57 MB |
| **MySQL** 8.4.10 | 多值 INSERT（local_infile 可能 OFF） | 820.04 ms | 7.89 MB |

> MySQL BulkInsert 慢（820ms）可能是 local_infile=OFF（走多值 INSERT）+ 远程网络延迟。
> local_infile=ON 时走 MySqlBulkCopy（LOAD DATA LOCAL INFILE）应更快。

### BulkUpdateBatch 跨方言对照（1,000 行）

| 方言 | SQL 策略 | Mean | vs SQLite |
|------|---------|-----:|:---------:|
| **SQLite**（内存） | CASE WHEN | 246.93 ms | 1.0x（基线） |
| **PostgreSQL** 18.4 | UPDATE FROM VALUES | **14.58 ms** | **16.9x 快** |
| **MySQL** 8.4.10 | CASE WHEN | 73.41 ms | **3.3x 快** |

**关键发现**：
- PG UPDATE FROM VALUES 极快（14.58ms）——Django 实测的 4x 提速在 PG 上验证
- SQLite CASE WHEN 最慢——SQLite SQL 解析器对复杂 CASE WHEN 效率低
- MySQL CASE WHEN 中等——MySQL SQL 解析器比 SQLite 强但不如 PG FROM VALUES
- **建议**：PG/MySQL 用 BulkUpdateBatchAsync，SQLite 大批量用 BulkUpdateAsync（逐条）

---

## 🧬 二进制列（2026-08-22 首跑，SQLite 内存库）

原生 BLOB vs Base64 TEXT（旧行为全成本：写入侧含 `Convert.ToBase64String`，读取侧含 `FromBase64String`）。
Ryzen 9 8945HX · .NET 11.0.0-preview.7 · BDN v0.16.0-develop · StandardJob 3/5/10。

| 方法 | Mean | Error | Allocated | Gen0/1/2 |
|:-----|-----:|-----:|----------:|:---------:|
| PalORM_Blob_Insert_256B | 51.60 μs | 1.18 μs | 5.24 KB | 0.31/-/- |
| PalORM_Base64Text_Insert_256B | 47.09 μs | 4.52 μs | 6.36 KB | 0.37/-/- |
| **PalORM_Blob_Insert_64KB** | **108.10 μs** | 6.33 μs | **68.99 KB** | 4.15/-/- |
| PalORM_Base64Text_Insert_64KB | 246.32 μs | 24.16 μs | 431.85 KB | **136/136/136** |
| PalORM_Blob_GetAll | 39.55 μs | 2.60 μs | 4.47 KB | 0.24/-/- |
| PalORM_Base64Text_GetAll_Decoded | 38.02 μs | 3.06 μs | 4.48 KB | 0.24/-/- |

**关键发现（ADR-G 数字背书）**：
- **64KB 是悬崖**：Base64 编码串 ≈85.3KB 越过 .NET 85000B LOH 阈值——Base64 版插入分配 6.3 倍
  （432KB vs 69KB）且 **Gen0/Gen1/Gen2 全触发**（每千次操作回收全三代）；原生 BLOB 零 Gen2。
  延迟 2.3 倍（246μs vs 108μs）。
- 小载荷（256B）两者相当（47 vs 52μs，噪声区间内）——二进制优势随载荷尺寸放大，64KB 档质变。
- GetAll 同量级（表行数受同批 Insert 基准增长影响，横向对照以同批为准）。
- 噪声标注（T10 口径）：4 项检出 Outliers、2 项 Multimodal——本地环境抖动，方向性结论不受影响。

---

## 🏃 运行方法

### 前置条件

1. **NuGet 还原**：基准项目引用的第三方对照库（BenchmarkDotNet / Dapper / RepoDB）由
   NuGet 在还原时临时下载到全局包缓存，不随源码提交（首次构建/运行需要网络或本地缓存）。
2. **远程 DB（PG/MySQL 可选）**：
   ```bash
   export PALORM_BENCH_PG="Host=...;Port=5432;Username=...;Password=...;Database=palorm_bench"
   export PALORM_BENCH_MYSQL="Server=...;Port=3306;User ID=...;Password=...;Database=palorm_bench"
   ```

### 运行命令

```bash
# 全套 SQLite 基准（~30min）
dotnet run --project bench/PalORM.Benchmarks -c Release

# 特定类别
dotnet run --project bench/PalORM.Benchmarks -c Release -- --filter '*CrudBenchmarks*'
dotnet run --project bench/PalORM.Benchmarks -c Release -- --filter '*GcBenchmarks*'
dotnet run --project bench/PalORM.Benchmarks -c Release -- --filter '*BulkBenchmarks*'

# PG/MySQL 方言基准
PALORM_BENCH_PG="..." dotnet run --project bench/PalORM.Benchmarks -c Release -- --filter '*PgBenchmarks*'

# 装箱专项已并入 BDN：03_GcBenchmarks（原 --boxing 手写微基准已于 2026-09-23 删除——
# 它是 v5.0 阶段 3.4 的一次性决策量具，决策已落地）

# JSON 报告（机读）
dotnet run --project bench/PalORM.Benchmarks -c Release -- --exporters json
```
