# 对抗性测试标准（项目级）

> 目标：在回归测试之外主动构造坏输入，找"实现能过、真实世界会炸"的缺口。
> 判据不是覆盖率，而是每个攻击面都有明确 oracle、边界样本与判别力自证。

## 1. 分层判据

| 层 | 判据 | 反例 |
|---|---|---|
| 正确性 | 合法输入零误报/误判 | 只测 happy path |
| 边界 | 空、单元素、上限、上限+1、负数、null | 只测中间值 |
| 通道 | 真实工具链（MSBuild/驱动/IDE）行为与单测宿主一致 | 拿 GeneratorDriver 结果替代 MSBuild |
| 判别力 | 改坏实现或数据后测试必须红 | 断言恒真、测试自引用 |
| 契约 | 目录与必填清单双向登记，孤儿用例/未登记码/重复项报红 | 只统计数量、不校验登记关系 |

## 2. 五步流程

1. 写清不变量（一句话，可证伪）。
2. 列出攻击形态：空值、边界、方言差异、调用形态、并发、故障注入。
3. 给每个形态写 oracle：期望码、期望值、期望异常类型、期望 SQL 片段。
4. 判别力自证：把实现改坏或把数据改坏，确认测试红；门禁类用变异探针，探针用完还原。
5. 测试与修复同一提交；修复提交信息写明攻击面与证据。

## 3. 域地图

| 域 | 攻击面 | 现有载体 | 状态 |
|---|---|---|---|
| SQL 词法/诊断 | L1-L8、方言矩阵、060/061/062/063、段映射、CRLF、缓存、开关 | `test/PalORM.SourceGen.Tests/Adversarial/README.md`、`SqlLexicalMatrixTests`、`SqlDiagnosticsAdversarialTests`、`CompileLiteralAdversarialTests`、`SqlLexicalFuzzTests` | 已标准化 |
| 分析器诊断 | 54 条诊断的触发/不触发、实体形状、继承、别名、nullable、调用形态 | `AnalyzerDiagnosticsTests`、`AnalyzerNegativeCoverageTests`、`DiagnosticCoverageTests` | 主回归齐备；每 ID 至少两个独立 `[Test]` 方法由覆盖门禁机械校验 |
| Core 运行时 | 空集合、批大小、分页、超时、缓存 TTL、租户/软删护栏、乐观锁、池化 | `test/PalORM.Core.Tests` 各边界/并发/故障注入套件 + `CoreBoundaryAdversarialTests`（空集合/零参数）+ `CoreGuardAdversarialTests`（软删在批量 UPSERT/集合更新/fluent UPDATE 的组合） | 主回归齐备，新增改动按本流程补 |
| 真库集成 | 方言差异、随机差分、边界契约、批量原子性、迁移漂移、软删/UPSERT 护栏三方言 | `test/PalORM.Integration.Tests`（Conformance/BoundaryContract、`BulkMergeSoftDeleteGuardTests` 等） | 主回归齐备 |
| 门禁脚本 | D4-D20、V1-V27、G1-G33 的判别力与盲区 | 脚本内联自检、变异探针、`test/PalORM.SourceGen.Tests/Adversarial/README.md` §1 | 按门禁逐个补 |
| 诊断通道 | 061/062/063 在真实 MSBuild 下的默认阻断与关闭通道 | `scripts/verify-diagnostic-channels.cs`（6 场景，临时项目隔离） | 已机械化，按需运行 |
| 打包/AOT | 包内容、分析器加载、AOT 发布与运行 | `scripts/test-package-contract.cs`、`PalORM.AotTest.*` | CI 矩阵覆盖 |

## 4. 新增改动的检查清单

1. 至少一条正向用例、一条负向用例、一条边界用例。
2. 涉及两个以上方言时，每个方言至少一条。
3. 涉及诊断通道（分析器/生成器/编译器）时，必须有一个真实工具链探针，不能只用单元宿主。
4. 涉及门禁或文档时，必须有一个变异探针证明旧实现会漏。
5. 无法测试的部分写进已知限制，注明为何不可测与替代证据。
6. 诊断规则至少一条触发用例加一条"合法形状不误报"用例；同一 ID 由单一测试方法同时承担两向不算覆盖，`AllDiagnosticIds_HaveAtLeastTwoTestMethods` 会报红。负向断言须与 ID 同行（`AllDiagnosticIds_HaveNegativeAssertionMethod`）；负向夹具同时断言零编译错误，否则编译失败会让负向断言恒真。

## 5. 确定性要求

- 固定随机种子（见 `SqlLexicalFuzzTests` 的 20261208/20261209），失败可复现。
- 不用墙钟、不用进程级全局状态做断言；并发测试用确定性交错或每 worker 独立状态。
- 外部服务（数据库/容器）不可用时，用例必须显式跳过并写明原因，不静默通过。

## 6. 运行

```bash
# 全量 SourceGen（含 SQL 矩阵/对抗/fuzz）
dotnet run --project test/PalORM.SourceGen.Tests -c Debug

# 全量 Core / Integration
dotnet run --project test/PalORM.Core.Tests -c Debug
dotnet run --project test/PalORM.Integration.Tests -c Debug

# 门禁（D20 自检随每次运行）
dotnet run --file scripts/doc-consistency-check.cs
```

SQL 诊断面的用例 schema、矩阵覆盖规则、诊断通道与已知限制见
`test/PalORM.SourceGen.Tests/Adversarial/README.md`。
