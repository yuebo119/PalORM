# perf-budgets.md（PalORM 性能预算契约 · EPSL 接入件）

> 生成：2026-10-11（EPSL T2.1）｜ 定位：把既有 PerfHub/PerfGate 门禁口径收拢为单一事实源；本文件不改变任何现有阈值，只做成文声明。
> 真源关系：测量明细在 `bench/perfhub/results/history-*.json`；门禁执行在 `tools/PalORM.PerfGate`；汇报规范在根 AGENTS.md。本文件与三者冲突时以本文件发起修订、同批次更新。

## 1. 量级声明

| 维度 | 当前档位 | 说明 |
| --- | --- | --- |
| 基准覆盖 | 15 类 | bench/PalORM.Benchmarks 12 + bench/PalORM.DapperSuite 3；vendored bench/BenchmarkDotNet 子树（第三方 fork 的测试夹具）不计。EPSL 对账件按此口径核对（`eps-perf-check` 实测 15，2026-12-11 核对） |
| 行档 | 2,000 / 20,000 | 测试矩阵固定双档 |
| 方言 | SQLite（进程内）/ MySQL / PostgreSQL（远程） | 三方言全量为一轮 |
| 并发 | 混合读写 80/20，t1/t4/t8 | 并发项单独组 |

## 2. SLO 预算（比值口径优先，绝对值仅量级参考）

跨机绝对值不可比（B100），预算以批内三臂比值与确定性分配为口径：

| 指标 | 预算 | 口径 | 执行 |
| --- | --- | --- | --- |
| 批内 P/ADO 时延比 | ≤ 1.30（批量族 + GetAllAsync 为主门禁面） | 同批三臂，per-operation，中位数 | PerfGate tables 自动标色（🟥 ≥+30%） |
| 偏离基准待看线 | P/ADO ≥ 1.50 或 ≤ 0.67 → 📌 待人工判读（两个方向都过目：劣化或基准缺陷） | 同上 | 同上 |
| 基准健全性 | 任一 ORM 臂快过 ADO 基准 >10% → 判基准实现缺陷，该轮相关项作废 | 同批 | PerfHub ⚠基准? 门禁 |
| 分配相对 ADO | 记录带内波动（表五/五B 每格第二行）；单行族带 ~+26~45%（已知分配税），批量族收敛至 ±10% 内 | AllocatedBytesPerOp | 报告表五/五B（8+1 横评） |
| 基准稳定度 | 基准自身同轮漂移 >18% → 该轮 P/F 作废，判环境态 | 三层判据：分配 > 绝对耗时 > 同轮比值 > 跨轮比值 | B100 纪律 |
| BDN 微基准 | 27 项阈值内绿（MemoryDiagnoser 受控进程） | 单独套件 | bench 阈值文件 |
| L0 快线比值 | PalORM/ADO 相对 L0 基线 ≤ +30%（判定窗口为最近 3 个 L0 批次中位数；单批离群被吸收，持续回归需连续 2 批） | 6 操作 × 三方言 × 20000 档，18 键 | `PerfGate check-l0`（`PerfCli l0` 调用） |
| L0 快线分配 | PalORM AllocBytes 相对 L0 基线 ≤ +20%（确定性指标，不设噪声带；**按最新完整批次**取值，三态为有效正值/确为零/未采集，正基线变 0 须有确零采集状态） | 同上；录制口径=比值/耗时取窗口 N 批中位数、分配取最新批 | 同上 |
| L0 覆盖 | 18 键（6 操作 × 三方言 × 20000 档）必须齐全：基线、窗口内每批、所需 PalORM 臂先校验缺失/重复/无效数值再聚合；缺样本逐组合打印并标记「数据不完整」，不得用较早批次冒充最新覆盖 | 同上；L0 严格规则不外溢到允许子集的其他报告 | `PerfGate record-l0` / `check-l0` 复用同一校验 |

## 3. 复杂度契约（库形态）

PalORM 的"热路径" = 物化器（QueryAll/StreamAll 按序号取列）与 SQL 构建器；契约形态为 O(列数 + 行数) 线性物化，无逐行 GetOrdinal / 全表缓存。既有锁定测试承载（Core/Integration 套件），新增公共 API 时随行为测试补契约断言。

## 4. GC 与环境口径（测量有效性前提）

工作站 GC（Environment 记录于每批 history JSON）；远程方言的 MySQL/PG 慢态既有族（filtered 复测回落先例）判环境态不判回归。

## 5. 明确不做（引用既有裁决，防重复提案）

| 项 | 出处 |
| --- | --- |
| 单条 Insert/Update 池化 | B75（单次调用语义无池化前提，驱动固有下限 2024B） |
| MySQL Insert_1by1 池化 | B77（分解数据在案：可省仅约 5%） |
| 每请求复用 DataSession 的默认化 | 报告口径声明项（复用可快 35~40%，属调用方决策） |
| N6 以下量级逐项立项 | step23 收敛结论（低于批间摆动带，机制可证 + 行为测试锁定即可） |
| MySQL BulkCopy 值载体 object[] 化（弃参数池中转） | EPSL 2026-10-11 审计 B 批 #4 否决：库内 PG-4 探针实测未定类型参数 Value setter 13ns/格（DbType+Value 31ns 对照），20K 行 × 5 列 ≈ 1.5ms ≈ 操作的 1.7%——低于 5% 不做线与 ±8pp 批间摆动带，基准不可见；而改动面 = SourceGen 新 binder + 注册链 + 快照重录 + 旧模型回退（7caa357 同形否决过的成本面） |
| 护栏 SQL 上移生成器（F23/A06 本版不做） | 2026-12-04 全量重读审计 F23 的运行时文本手术已具备 4 槽静态缓存（UpsertGuarded/UpdateWithFilters）与锁定测试；生成器化需为 4 种守卫组合×3 语句族发射变体（生成物体积 ×4）并重录全部快照。收益（生成器改格式不静默失效）可由现有测试与槽位缓存覆盖，暂缓到下一 MAJOR 与回退开关一并评估 |
| SQLite 每连接 cache_size/mmap_size 默认值（F17） | **已实测并定案（2026-12-06，tmp/probe-sqlite-cache，97MB 库 / 50 万行 / 四组交替 3 轮 + 32 连接内存轴）**：cache 保持引擎默认 2MB，mmap 保留 256MB。依据——①单连接吞吐：2MB+mmap 组点查 5.7µs、扫描 9.8ms，与 64MB+mmap 组（5.6µs / 10.1ms）无显著差；无 mmap 两组退到 7.8~9.0µs / 11.1~13.5ms。②多连接内存：32 连接扫 2 万行，64MB cache 组 WorkingSet 增量 ~103MB（策略 C 111.8MB），2MB+mmap 组 ~14MB、2MB 无 mmap 组 -52.5MB（噪声地板级）。结论=mmap 承担文件页缓存后 pager cache 再加 64MB 是重复缓存，且多连接按需填满形成放大 |
| `QueryBuilder<T>` 49 字段栈拷贝改 `in` 参数 | 方案 §4.5 未纳入项：无基线约束、结果未知，需先 A/B |
| MySQL `JSON_TABLE` 键集合形态（C01） | **已实现（2026-12-06）**：探针（tmp/probe-json-table）MySQL 8.4 真库、20K 键、5 轮交替（验证 20000/20000 行数一致）——JSON_TABLE 单条 23.34 ms vs IN 分批 1000 键 48.90 ms，**0.48×（快 2.1 倍）**，分配 0.8 KB → 0。实现覆盖多键读、批量删除/软删、类型化重载（单参数键集构造单一真源）；MySQL < 8.0.4 与非白名单键形态回退 IN。锁定测试 `test/PalORM.Integration.Tests/MySqlJsonTableKeySetTests.cs`（8 用例，含强制回退等价与 SQL 形态断言） |
| 单批批量操作免事务（C04） | 依赖 C01/A01 结论（C01 探针已支持）；语义（失败不留部分行）需单独裁决，未裁决前不实施 |
| SQLite 参数上限提到 32766（V05，方案 §10.2） | 同轮 A/B 证伪：BulkInsert 6.08×、UpsertBatch 15.80×、BulkDelete 1.84× 负优化；证据 `SqlLimits.cs` 注释与 2026-10 批量实测 |
| 引入运行时反射或表达式编译（V05） | AOT 红线（IL3050），与 `IsAotCompatible` 承诺冲突；见 `docs/AOT部署指南.md` |
| 为消除 `DbParameter.Value` 每列装箱生成 provider 专属绑定（V05） | 与"生成物方言无关"架构冲突；每列 24B 装箱在批量分配中占比小，收益不抵生成器复杂度 |
| 把方言作为 transform 输入（V05，本版） | 属性变更触发全量再生成，与 MINOR 节奏冲突；条件满足时由 S09 承接（方案 §1.2 决策七） |
| 基于未完成的 SQLite 批量归因做改动（V05） | 已排除分配、委托层、固定开销；剩余候选需 ETW 证据（M10 采样结论） |
| 引入第三方批处理抽象（V05） | 批量性能依赖对驱动协议的精确控制（LOAD DATA 分片、COPY 二进制、SQLite 语句缓存），第三方层会挡在中间 |
| 重写 ORM 主循环（放弃 SessionOperationState 门禁）（V05） | 门禁是并发正确性的唯一载体，单 CAS 快路径已把成本压到可忽略；重写收益无法证明 |
| 把 `ValidateQueryColumnOrder` 默认关闭以省成本（V05） | 它是 ADR-A 的静默错配防线，成本是每查询一次 O(列数) 比较；见 `DbOptions.cs` |
| 大改 SQLite WAL/PRAGMA 默认值（V05） | 已有双轴实测与 ADR 定案（mmap 是收益项、cache 64MB→2MB）；WAL 变更无测量支持 |

## 6. 门禁接线表

| 预算项 | 执行载体 | 触发 |
| --- | --- | --- |
| 比值/色标/📌 | PerfGate tables（PerfCli report 自动附带） | 每次跑测汇报 |
| 基准健全性 | PerfHub 报告检查 | 每批 |
| 回归自动归因 | perf-bisect（EPSL perf-template/audit/bisect-design.md，设计稿） | 门禁红且复测确认非环境态 |
| 趋势曲线 | `python curve.py bench/perfhub/results`（EPSL T0.6，已对本仓 268 批跑通） | 节点审计 |
| 结果登记 latest 新鲜度 | `node ~/.zcode/scripts/eps-perf-check.mjs` + `PerfCli report` 重建 | 每次全量跑测后 |
| 连接/池 churn | `bench/PalORM.Benchmarks --pool sqlite`（观测，不卡阈值） | 周度 PerfGate / 节点审计 |
| L0 快线 | `dotnet run --project tools/PalORM.PerfCli -- l0`（约 3.5 分钟；比值 +30% / 分配 +20% / 三方言覆盖） | 每次提交或 PR |
| L0 基线录制 | `PerfGate record-l0 --out bench/baselines/perfhub-l0-baseline.json --batches 3` | L0 覆盖或预算变更后 |
| 版本化批量更新形态 | `bench/PalORM.Benchmarks --versioned-update pg`（观测，不卡阈值；决定单语句实现是否立项） | 节点审计 |
| 长时稳定 | `bench/PalORM.Benchmarks --stability 180`（初筛 20%/30%） | 周度 PerfGate |

## 7. 修订触发

量级新增档位（如 10 万行曲线）、新方言、SLO 重谈时，本文件与 PerfGate 阈值同批次更新。
