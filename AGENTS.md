# PalORM 项目级 AI 规范

> 本文件被 ZCode 自动加载。分工：全局 `~/.zcode/AGENTS.md` 管行为准则（P0 硬约束、Karpathy 编码准则、写作与对话风格），本文件只写项目特有约定。冲突裁决按全局顺序：P0 > Karpathy > 全局其余 > 项目级 spec；项目规则只做细化或收紧，与全局默认方向相反时按全局顺序裁决。

## 启动清单（每次会话开始）

1. `git status`：工作树清洁？半成品改动显式声明（G33）
2. `dotnet build PalORM.ci.slnf -c Debug`：0 警告 0 错误（口径 = src+test；bench/BenchmarkDotNet vendored 子树登记豁免，不在 ci.slnf）
3. `dotnet run --file scripts/tech-debt-scan.cs`：技术债扫描（判定层已 C# 化迁主仓）
4. `.ai/lessons.md`：读最新版，重点 I 节（AI 协作 6 条铁律）与本次改动所属域（性能读 XI/AJ 节，测试读 `.ai/test/prompt.md`）
5. 性能相关改动：先查 `.ai/perf-ledger.md` 表 2/表 3 与 `perf-budgets.md`「明确不做」，命中即停并请示（EPSL §4.4）；跑测后按「性能测试结果输出规范」的 measurement-audit 四查判读

## 项目事实（会改变做法的硬约束）

| 事实 | 影响 |
|---|---|
| 运行时与测试项目统一 `net10.0` 单目标（`Directory.Build.props`；SourceGen 分析器按 Roslyn 要求为 `netstandard2.0`） | 不加多目标、不降 net8/net9；同一包在 net10 与 net11 运行时均可用，net11 靠向上兼容 |
| 版本真源 `Directory.Build.props`（当前 7.6.0） | 不手改其他位置的版本字面量；发版按 `docs/发布规范.md` §1.3 完成三方一致扫描 |
| `PackageValidationBaselineVersion` 保持前一发布版（当前 7.6.0，发版提交不跟升，发版后收口推进） | 跟升会让 ApiCompat 拿自己比自己，破坏性变更假绿 |
| `.ai/` 是独立嵌套 git 仓库 | 主仓 `git status` 看不到它的改动；改 `.ai/` 须在 `.ai` 内单独提交 |
| dev push 不触发 CI（`ci.yml` 的 push 只监听 main） | 验证 dev 用 `gh workflow run Verify --ref dev`（`verify.yml` 支持 workflow_dispatch）；PR 到 dev/main 才自动跑 |
| 隔离任务用 git worktree 原生 | `git worktree add` / `remove` / `prune`，不用目录副本或工具封装 |

## 规范真源（按优先级）

| 优先级 | 文件 | 用途 |
|---|---|---|
| 最高 | `.editorconfig` | 诊断守护层：error 级 SonarAnalyzer（S）与 CodeAnalysis（CA）条目编译期阻断（当前 19 条，条目数以文件为准） |
| 高 | `.ai/lessons.md` | 规范系统手册 v7.53 · 258 缺陷（A1-A7 + B1-B251）+ BK 汇编节，项目唯一真源（版本以文件头为准） |
| 高 | `.ai/perf-ledger.md` | 性能决策账本三表（已充分利用 / 明确不做 / 勿重开）；性能立项前必查"勿重开"表 |
| 高 | `perf-budgets.md` | 门禁阈值单一事实源（比值/分配/L0 三档 + 明确不做表）；改动预算与 PerfGate 阈值同批次提交 |
| 高 | `.ai/test/prompt.md` | 测试规范系统 v1.3（24 铁律 + 19 缺陷 T-DEF-1~19） |
| 高 | `docs/发布规范.md` | NuGet 发布 SOP；§九为 v5.0.0 实测教训 |
| 中 | `docs/编码规范.md` §18-19 | 诊断守护层文档化 + 脚本语言规范（项目级收紧：入库脚本一律 C#，白名单制；全局默认按任务选语言） |

**缺陷编号纪律**：过程纪律与缺陷编号以 `.ai/lessons.md` 为唯一真源，本文件不复述 B 系列摘要（旧摘要只覆盖到 B104，会让人误以为教训止步于此）。

**版本与发布**：遵循 SemVer 2.0.0；MAJOR = 破坏性变更，MINOR = 向后兼容新增，PATCH = 向后兼容修复，预发布用 `-preview.N`。发版按 `docs/发布规范.md` §1.2 判定类型、§1.3 完成三方一致扫描、§4.1 执行预检（含 5 平台 Native AOT 矩阵）。升版必做两件事：重录 SourceGen 快照（`PALORM_UPDATE_SNAPSHOTS=1`）；保持 `PackageValidationBaselineVersion` 不动。

**README 更新节奏**：只在发版时整体更新。README 的性能表与功能描述是按批与按发版更新的快照，不在全局准则 8「同一次提交同步」的范围内；其余引用文档（API 参考、编码规范、注释）仍按准则 8 同步。发版按 `docs/发布规范.md` §4.3 逐模块核对，每条文字断言（功能、特性、能力边界）回源码确认，不允许只改标题与版本号。

## 四系统（按需触发）

| 系统 | 规范文件 | 机械入口 |
|---|---|---|
| 审计评审 | `.ai/review/prompt.md` | `dotnet run --file scripts/review-scope.cs` 起步 |
| 门禁 | `.ai/gate/prompt.md` | `dotnet run --file scripts/gate-check.cs`（G1-G33；警告级 G10/G15/G16/G31） |
| 精炼 | `.ai/refine/prompt.md` | `dotnet run --file scripts/refine-scan.cs`（扫描矩阵见规范文件） |
| 测试 | `.ai/test/prompt.md` | `dotnet run --file scripts/test-gate.cs` |

**pre-commit**（`.githooks/pre-commit`，`core.hooksPath` 直连）：提交前十三段自动执行，段清单与每段判据以钩子脚本和 `.ai/README.md` 为准，本文件不逐段复述（双份清单必漂移，历史上已漏过一段；T27 内部契约扫描挂在契约账本段内，不单列段头）。两条顺序约束需要知道：SDK 一致性校验在 bash 层且必须先于任何 `dotnet run`（钉版缺失时 `dotnet run` 无法执行）；`verify-ai-system.cs -- --fast` 跑 27 项里的 25 项（跳过 V14/V17 两个副作用项）。

## 构建验证时机

| 时机 | 命令 |
|---|---|
| 同一类改动连续进行中 | 不构建（阶段性验证放在跨类别切换与提交前） |
| 跨类别切换 | `dotnet build` |
| 快照类改动 | 先 `PALORM_UPDATE_SNAPSHOTS=1 dotnet run` 确认基线 |
| 改生成器 emit / 升版 | 清 `obj`/`bin` 后重建并重录全部快照（复用旧 emit 会 NRE，B8） |
| 最终提交前 | `dotnet build --no-incremental` |

## 性能测试结果输出规范

EPSL v1.10 接入（全局方案 §4.13.7-4.13.10）。`perf-onboarding: waived（存量成熟库，等价载体：阈值表=perf-budgets.md；测量与微形态纪律=docs/性能基准规范.md + 本节；死路索引=.ai/perf-ledger.md 表 2/表 3 + ADR 否决项；bench 骨架=bench/PerfHub 与 bench/crossbench）`

测量判定前置：每批结果先过 `~/.zcode/perf-template/dotnet/measurement-audit.md` 四查（口径分离 / 夹具自检 / 判别力 / 跨批三查），任一不过则该批结论不成立。

触发：任何跑测后汇报，含 `PerfCli full`、PerfHub 批次、A/B 复测、单夹具运行。

**两个数据源，禁止混比**：横评 = `bench/crossbench/results/crossbench-*.json` 最近完整批（ADO 基准 + 8 库 = 9 组，三方言 × 两档 × 17 操作 × 两遍反序）；回归 = `bench/perfhub/results/history-*.json` 最近非子集批（PerfHub 三组，供 12 维总览、BDN、并发、内存、长稳、池与索引门禁）。两份夹具与批次不同，比值只在各自视图内可比。

**汇报结构**：套用 `docs/性能报告模板.md`（§0 结论、§3 异常判读、§4 环境、§8 产物手写，其余由 `PerfCli report` 自动生成并按文末清单核对）；对外形态对齐 `docs/性能汇报样例-2026-11-02.md`。七节：总体结论与解读前提、关键发现速览、异常判读、环境与服务现状、8+1 组横评表、指标定义与判读纪律、产物与后续行动。

**表格**：表一 CRUD、表二 批量、表三 事务、表四 跨方言精确比值（全 17 操作）、表五 补充读、表六 覆盖账本、表七 异常判读。12 列固定，单元格四行 = 时延 / 时延百分比 / 内存 / 内存百分比；时延取 `MedianNs` 并自带单位，分配取 `AllocatedBytesPerOp` 紧凑格式。百分比、色标与 📌 全部由当批数据推导，禁硬编码；展示调整先改 `tools/PalORM.PerfGate/TableGen.cs` 再重生成，禁手改生成物。

**判读纪律**：色标七档（🟢 ≤−30%、🟩 −29%~−10%、🔹 −9%~−1%、⚪ 0%、🔸 +1%~+9%、🟧 +10%~+29%、🟥 ≥+30%）；行级 📌 = P/ADO ≥1.50 或 ≤0.67，语义为标记待看，两个方向都要过目；P95/P99 只展示不门禁；离群先分单组尖峰与三组同向，未复测不归因；容器重启后首批为 transition，至少 3 个完整批再 `record-index`；门禁判定用当批、退化清单用窗口最大。跑测前先提交、跑测期间不编辑源码（编辑会触发自动提交与全量构建，污染被测机，B92）；批次脚本退出码用 `bash s.sh > log 2>&1; echo exit=$?` 采集，别管进 `tail`/`grep`（B104）。

**README 性能表**：按 `docs/README性能表模板.md` 更新。命名约定：性能表-表一 = 报告内表一~表七（`PerfCli report` 输出），性能表-表二 = README 展示表，两个名称必须带「性能表-」前缀。

## 详见

- 仓库结构：`README.md` 的「仓库结构」目录树（单一定义点）
- 对抗测试聚合入口：`dotnet run --file scripts/run-adversarial.cs`（`--with-external` 含 PG/MySQL 全量）
- 完整规范手册：`.ai/lessons.md`｜四系统导航：`.ai/README.md`｜发布流程：`docs/发布规范.md`｜性能测量口径：`docs/性能基准规范.md`、`perf-budgets.md`
- 贡献指南：`CONTRIBUTING.md`｜变更日志：`CHANGELOG.md`
