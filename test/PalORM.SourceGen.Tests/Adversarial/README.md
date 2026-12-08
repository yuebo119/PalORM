# 对抗性测试标准（SQL 诊断改动面）

> 适用范围：`[SqlFile]` 词法检查（PALORM061/062）、`Compile<T>` 字面量检查（PALORM063）、
> 开关与诊断通道、D20 文档门禁。`AnalyzerDiagnosticsTests` 仍是 54 条诊断的主回归套件，
> 本目录只补"攻击面"与"通道语义"，不重复主套件。

## 1. 分层与判据

| 层 | 文件 | 判据 |
|---|---|---|
| 矩阵单元 | `SqlLexicalMatrixTests` + `SqlLexicalMatrixCases` | 合法用例零误报；非法用例只命中声明码且行列正确；每个必填 (方言, 特性) 格至少 3 条合法；每个 L1-L8 至少 3 条非法；目录与必填清单双向登记（孤儿用例、重复格、未登记码均报红） |
| 行为对抗 | `SqlDiagnosticsAdversarialTests` | 生成器诊断定位、重复运行诊断不丢失（不断言缓存命中）、开关切换、段映射空白行、CRLF、重复引用去重、`.editorconfig` 通道语义 |
| 调用形态 | `CompileLiteralAdversarialTests` | 条件访问、Provider 别名、命名实参乱序、原始字符串/常量折叠、泛型 Provider fail-open、severity 配置 |
| 真实 MSBuild | `scripts/verify-diagnostic-channels.cs`（6 场景自动探针） | 061 默认阻断、`NoWarn` 关闭、`PalORMSqlChecks=off`、063 的 `.editorconfig` |
| 门禁变异 | `doc-consistency-check --fix` 前的临时改动 | D20 四种坏输入 + 分组标题计数 + 转义竖线，必须报红后还原 |

## 2. 用例 schema

`SqlLexicalCase(Id, Dialect, Provider, Feature, Sql, ExpectedCode?, ExpectedLine?, ExpectedColumn?)`

- `Dialect`：`pg` / `mysql` / `sqlite` / `ansi`（覆盖统计用）。
- `Provider`：传给词法器的实际方言参数；`ansi` 为 null，其余与方言同名。
- `Feature`：矩阵特性名（如 `sq-backslash`、`dollar-quote`、`json-operator`）。
- 合法用例 `ExpectedCode` 为空；非法用例必须给码与原始 0 基行列。
- `Id` 唯一，格式 `<方言>.<特性>.<序号>` 或 `invalid.<L码>.<序号>`。

## 3. 覆盖规则

- `RequiredLegalCells` 是必填格清单。新增方言特性时同时补三条合法用例与清单条目，
  否则 `MatrixCoverage_EachRequiredCellHasThreeLegalCases` 报红。
- 目录与清单双向登记：合法用例的 (方言, 特性) 必须在必填清单里（孤儿用例报红），
  非法用例的检查码必须在 `RequiredInvalidCodes` 里；清单项重复也报红。
- `RequiredInvalidCodes` 覆盖 L1-L8，每码至少三条；新增检查项必须同时补码、用例与清单。
- 非法用例只允许出现声明码：额外出现其他检查码视为误报，`InvalidCases_HitExpectedCodeOnlyAtExpectedPosition` 报红。
- 覆盖守卫的判别力由 `CoverageGuard_ReportsSyntheticGapAndPassesSyntheticFull` 锁定：
  合成两条报缺、合成三条通过，不依赖真实目录规模。
- 合法用例零误报是硬判据；存量 `.sql` 只作回归样本，不作误报率分母（仓库只有 3 个文件）。

## 4. 诊断通道语义（2026-12-08 真实 MSBuild 实测）

| 诊断 | 通道 | 逐条关闭 | 整体关闭 |
|---|---|---|---|
| PALORM061/062 | 源生成器 | `<NoWarn>$(NoWarn);PALORM061</NoWarn>` | `<PalORMSqlChecks>off</PalORMSqlChecks>` |
| PALORM063 | 分析器 | `dotnet_diagnostic.PALORM063.severity = none` | 同上 |

Roslyn 不把源生成器诊断纳入 `.editorconfig` 严重度配置。不要给 061/062 写
`dotnet_diagnostic.PALORM061.severity`，它不会生效。该行为由
`EditorConfigSeverityNone_DoesNotSuppressGeneratorDiagnostic` 锁定；若 Roslyn 未来支持，
该测试会先红并提醒更新本表与发布说明。

## 5. 已知限制（不作为缺陷修复）

1. MySQL `NO_BACKSLASH_ESCAPES` 模式下 `\'` 不转义，词法器按默认模式判，登记为已知漏检。
2. MySQL `ANSI_QUOTES` 模式下 `"..."` 是标识符、反斜杠不是转义，词法器按默认字符串模式判，
   该模式下的引号配对可能漏报或误报。
3. PG `standard_conforming_strings=off`（旧版兼容设置）下普通 `'...'` 支持反斜杠转义，
   词法器只认 `E'...'` 前缀，该设置下可能误报未闭合。
4. `.sql` 含 U+2028/U+2029 等 Unicode 行分隔符时，行号按 `\n` 计，可能与 IDE 差一行。
5. `PalORMSqlChecks=full` 当前等价 `lexical`，L10 插值提示未实现。
6. `[SqlFile]` 指向空文件或纯空白文件不报 061，空串没有结构错误可判。
7. 生成器诊断与 `.editorconfig` 的通道差异是 Roslyn 行为，不是本次代码可修项。

## 6. 真实 MSBuild 复现

用脚本自动跑六个通道场景（每个场景独立临时项目，互不共享 bin/obj）：

```bash
dotnet run --file scripts/verify-diagnostic-channels.cs
# 保留临时项目现场排查：
dotnet run --file scripts/verify-diagnostic-channels.cs -- --keep
```

场景：061 默认 Error、`<NoWarn>` 关闭、`PalORMSqlChecks=off`、063 默认 Warning + `TreatWarningsAsErrors`、
063 的 `.editorconfig` none、061 的 `.editorconfig` none（预期仍失败，锁定 Roslyn 行为）。
脚本退出码 0 表示 6/6 符合预期；不符时打印实际输出。

手工复现方式（脚本不可用时）：在仓库外建临时项目，指向 `src/PalORM.Core`、`src/PalORM.Sqlite`
与 `src/PalORM.SourceGen`（后者 `OutputItemType="Analyzer"`），加
`AdditionalFiles Include="**/*.sql"` 与 `CompilerVisibleProperty`（`ProjectDir`、
`PalORMSqlChecks`），再用 `dotnet build` 分别验证三条关闭通道。临时项目不要放进仓库，
避免继承仓库 `.editorconfig` 与分析器设置。

## 7. 新增用例的检查清单

1. 是合法语料还是非法语料？合法必须零误报，非法必须给码与行列。
2. 属于哪个 (方言, 特性) 格？该格已有三条合法用例吗？
3. 是否与已有用例重复？重复的 oracle 不会增加判别力。
4. 如果修的是缺陷，先提交一条会红的用例，再改实现，最后确认用例转绿。
5. 如果改的是门禁，用变异探针证明旧实现会漏、新实现会红，再还原探针。

## 8. 运行命令

```bash
# 全量 SourceGen 套件（含本目录）
dotnet run --project test/PalORM.SourceGen.Tests -c Debug

# 只跑矩阵
dotnet run --project test/PalORM.SourceGen.Tests -c Debug --no-build -- \
  --treenode-filter "/*/*/SqlLexicalMatrixTests/*"

# 只跑行为对抗
dotnet run --project test/PalORM.SourceGen.Tests -c Debug --no-build -- \
  --treenode-filter "/*/*/SqlDiagnosticsAdversarialTests/*"

# 只跑 063 调用形态
dotnet run --project test/PalORM.SourceGen.Tests -c Debug --no-build -- \
  --treenode-filter "/*/*/CompileLiteralAdversarialTests/*"

# 文档门禁（D20 内联自检随每次运行执行）
dotnet run --file scripts/doc-consistency-check.cs
```

