# PalORM 项目级 AI 规范

> 本文件被 ZCode 自动加载。分工：全局 `~/.zcode/AGENTS.md` 管行为准则（P0 硬约束、Karpathy 编码准则、写作与对话风格），本文件只写项目特有约定。冲突裁决：P0 > Karpathy > 全局其余 > 项目级 spec。

## 启动清单

1. `git status`：工作树清洁？半成品改动显式声明（G33）。
2. `dotnet build PalORM.ci.slnf -c Debug`：0 警告 0 错误。
3. `dotnet run --file scripts/tech-debt-scan.cs`。
4. 读 `.ai/lessons.md` 的 I 节与本次改动所属域节（按节标题定位，不整文件读）；测试改动另读 `.ai/test/prompt.md`。
5. 性能改动先查 `.ai/perf-ledger.md` 表 2/表 3 与 `perf-budgets.md`「明确不做」，命中即停并请示。

## 项目事实（会改变做法的硬约束）

| 事实 | 影响 |
|---|---|
| 运行时与测试项目统一 `net10.0` 单目标（`Directory.Build.props`；SourceGen 为 `netstandard2.0`） | 不加多目标、不降 net8/net9 |
| 版本真源 `Directory.Build.props`；`PackageValidationBaselineVersion` 保持前一发布版且发版提交不跟升 | 不手改其他位置的版本字面量；跟升会让 ApiCompat 自比自，破坏性变更假绿 |
| `.ai/` 是独立嵌套 git 仓库 | 主仓 `git status` 看不到它的改动；改 `.ai/` 须在其内单独提交 |
| dev push 不触发 CI（`ci.yml` 的 push 只监听 main） | 验证 dev 用 `gh workflow run Verify --ref dev` |
| 隔离任务用 `git worktree` 原生 | `add` / `remove` / `prune`，不用目录副本或工具封装 |
| `PalORM.ci.slnf` 含 `bench/PalORM.PerfHub`，不含 BDN 基准项目 | 构建口径 = src + test + PerfHub + tools；`PalORM.Benchmarks` / `PalORM.DapperSuite` 经 NuGet 还原依赖后走 `PalORM.slnx` 构建 |

## 规范真源（按优先级）

| 优先级 | 文件 | 用途 |
|---|---|---|
| 最高 | `.editorconfig` | error 级 S/CA 诊断编译期阻断（条数以文件为准） |
| 高 | `.ai/lessons.md` | 规范唯一真源（版本与缺陷编号以文件头为准） |
| 高 | `.ai/perf-ledger.md` / `perf-budgets.md` | 性能决策账本 / 门禁阈值单一事实源 |
| 高 | `.ai/test/prompt.md` | 测试规范（24 铁律 + 19 缺陷 T-DEF-1~19） |
| 高 | `docs/发布规范.md` | 发布 SOP 与 README 发版核对 |
| 中 | `docs/编码规范.md` | STD 规则与诊断守护层文档化 |

发版遵循 SemVer 2.0.0：按 `docs/发布规范.md` §1.2 定类型、§1.3 完成三方一致扫描、§4.1 执行预检；升版重录 SourceGen 快照并保持 `PackageValidationBaselineVersion` 不动。README 只在发版时整体更新，日常提交不改。

## 四系统与提交门禁

四系统入口、触发与裁决顺序见 `.ai/README.md`；提交前十三段自动执行，段清单与逐段判据以 `.githooks/pre-commit` 为准。两条顺序约束：SDK 一致性校验在 bash 层且必须先于任何 `dotnet run`；`verify-ai-system.cs -- --fast` 跑 27 项里的 25 项。

## 构建验证时机

| 时机 | 命令 |
|---|---|
| 同一类改动连续进行中 | 不构建，阶段性验证放在跨类别切换与提交前 |
| 跨类别切换 | `dotnet build` |
| 快照类改动 | 先 `PALORM_UPDATE_SNAPSHOTS=1 dotnet run` 确认基线 |
| 改生成器 emit / 升版 | 清 `obj`/`bin` 后重建并重录全部快照（复用旧 emit 会 NRE，B8） |
| 最终提交前 | `dotnet build --no-incremental` |
| 集成测试（PG/MySQL 真库） | 测试容器可能已停止：先自动拉起再运行 `dotnet run --project test/PalORM.Integration.Tests -c Debug` |

集成测试容器（本机 `wslc`：`pg186` / `mysql84`）默认可为 `Exited`。需要真库验证时不要因连接失败跳过测试——先自动拉起（无需询问），确认 `Up` 后再运行；测试后按需停止释放资源：

```bash
wslc start $(wslc ps -a | awk '$NF=="pg186"{print $1}')
wslc start $(wslc ps -a | awk '$NF=="mysql84"{print $1}')
wslc ps  # 确认 127.0.0.1:5432 / 3306 均为 Up
# ...运行测试，如 dotnet run --project test/PalORM.Integration.Tests -c Debug
# 需要释放资源时：
wslc stop $(wslc ps -a | awk '$NF=="pg186"{print $1}')
wslc stop $(wslc ps -a | awk '$NF=="mysql84"{print $1}')
```

## 性能跑测

汇报结构与表格格式由 `PerfCli report` 与 `TableGen.cs` 生成，测量口径、判读纪律与两数据源不可混比见 `docs/性能基准规范.md` §6-§8。每批结果先过 measurement-audit 六查（口径分离 / 夹具自检 / 判别力 / 跨批三查 / 完整键覆盖 / 零值状态与指标窗口）。跑测前先提交，跑测期间不编辑源码（会触发自动提交与全量构建，污染被测机，B92）；批次脚本退出码用 `bash s.sh > log 2>&1; echo exit=$?` 采集（B104）。

EPSL 接入：项目遵循 EPSL v1.11。`perf-onboarding: waived（PalORM 已接入 perf-budgets.md 与 .ai/perf-ledger.md 三表，分项阈值与死路查询以这两份为单一事实源，不另建 perf-thresholds / microform-checklist / perf-falsified-index 副本）`。

## 详见

- 仓库结构：`README.md` 的「仓库结构」；对抗测试：`dotnet run --file scripts/run-adversarial.cs`（`--with-external` 含 PG/MySQL 全量）
- 完整手册：`.ai/lessons.md`｜四系统导航：`.ai/README.md`｜发布：`docs/发布规范.md`｜性能：`docs/性能基准规范.md`、`perf-budgets.md`
- 贡献：`CONTRIBUTING.md`｜变更日志：`CHANGELOG.md`
