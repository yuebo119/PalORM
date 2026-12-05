# ADR-Y：内部契约的二进制稳定性与 ApiVersion 握手

- 状态：**已采纳**（2026-12-06，第三轮长期稳定性审计 D9/P1-8）
- 关联：`docs/架构不变量.md` I8 · `docs/架构与API长期稳定性方案-2026-12-06.md` §3.1 P1-8/P1-9 ·
  ADR-I（legacy 生成段）· ADR-J（legacy CreateTableSql 双轨）
- 代码真源：`PalORM_Runtime.ContractApiVersion`、`RegistryFragment.ApiVersion`、
  `src/PalORM.SourceGen/GeneratorContract.cs`、`scripts/internal-contract-scan.cs`、
  `scripts/semver-bump-check.cs`

## 背景

`PalORM.Core` 与 `PalORM.SourceGen` 是两个独立 NuGet 包。SourceGen 在用户程序集编译时发出代码，
这些代码直接引用 Core 的公开类型：`RegistryFragment`、`CrudMetadata`、`PalORM_Runtime`、
`EntityFeatures`、`ParameterNameCache` 等（当前名单 20 个，`internal-contract-types.txt`）。

这些类型在 public 面上但不是用户 API，此前有三个盲区：

1. **无版本握手**：`PalORM_Runtime.Register(RegistryFragment)` 不读取也不校验生成器版本。用户
   升级 Core 而未升级 SourceGen（或反之），删除过成员会让旧生成物在模块初始化期抛
   `MissingMethodException`，据此经 `ValidateRequiredKeys` 抛的 `NullReferenceException` 堆栈不
   指向用户代码。
2. **SemVer 盲区**：`semver-bump-check` 只读 surface 分片判定 MINOR；内部契约的删除或改签名不
   触发任何升版判定，发版判为 PATCH 而实际是 MAJOR。
3. **名单手工维护**：生成器实际引用面（167/223 = 74.9% 成员）与名单靠人工同步，已发生
   `EntityFeatures`、`ParameterNameCache.GetName` 两个引用项漏名单。

## 决策

### 1. 内部契约视为二进制契约

内部契约类型只允许**新增可选成员**。禁止删除、改名、改类型、改构造签名，禁止给新增成员加
`required`。违反即属 MAJOR 破坏。

### 2. 加法与减法分开判定

- **加法**（新增可选成员，默认值可空）：不改变 SemVer 段位，不递增协议版本。
- **减法/改形**（删除/改名/改类型/改构造签名/新增 `required`）：MAJOR，且必须递增协议版本。

### 3. ApiVersion 握手

- `PalORM_Runtime.ContractApiVersion`（当前 = 1）是运行时支持的协议版本；SourceGen 的
  `GeneratorContract.ApiVersion` 必须与其相等（`ContractApiVersionTests` 锁定）。
- 生成器在注册代码里写入 `RegistryFragment.ApiVersion = <当前版本>`。
- `Register` 校验：`0` = 旧生成器（未赋值）走兼容路径；非 0 且不等于运行时版本 → 抛
  `InvalidOperationException`，消息包含双方版本与「同时升级 Core 与 SourceGen 并重建」的指引。
- 取值策略：**单调递增的协议序号**（不是主版本号）。理由：协议变更与包版本解耦，跨 MINOR
  也可能发生；序号只增不减，判定简单。本轮起始值 1。

### 4. 名单双轨：自动扫描 + 人工确认

`scripts/internal-contract-scan.cs` 扫描 SourceGen 源码**字符串字面量**中的 `PalORM.<Type>` 引用
（只统计会进入用户程序集的发射面，SourceGen 自身编译期使用的类型不计），判据：

```
发射面 ⊆ internal-contract-types.txt ∪ 脚本内用户 API 白名单（每条带理由）
```

差集非空即失败，接入 pre-commit 契约段。新增白名单条目必须写明它在生成物里的角色；名单变更
须同提交重录快照分片（`--split`）。

### 5. SemVer 判定读 internal 分片

`semver-bump-check` 对所有 `*.internal.txt` 与上一版归档比对：「基线有、当前没有」的行即删除或
改形，要求 MAJOR。纯新增（加法）不触发。`required` 属性无法从快照行区分，由 ApiVersion 递增
规则与 `ContractApiVersionTests` 守护。

## 后果

- 用户混用 Core/SourceGen 版本时在模块初始化期得到可读异常，排查成本从「堆栈不指向用户代码」
  降为一条点名版本与升级动作的消息。
- 内部契约的删除在发版前被 `semver-bump-check` 拦为 MAJOR，不再静默走 PATCH。
- 新增发射类型未分类会被 pre-commit 拦住，名单不再依赖记忆。
- 代价：每次发布内部契约破坏性变更需要同时改两处版本常量；`ContractApiVersionTests` 会让漏改
  立即红。

## 不做

- 不为内部契约单独发包（`PalORM.Core.Contracts`）：会让用户多一个必须对齐的包，与「两个包已够
  难对齐」的现状相反。
- 不用 `AssemblyVersion` 做握手：Core 与 SourceGen 的程序集版本随每次发布变化，无法表达「协议
  兼容」这一粗粒度语义。
- 不把内部契约改 internal：生成代码在用户程序集编译，internal 不可达（旧生成物会
  `MissingMethod`）。
