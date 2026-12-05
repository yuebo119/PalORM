# ADR-U：IQueryInterceptor 覆盖边界与 ICommandInterceptor 窗口

- 状态：**已实施（2026-12-05）：`ICommandInterceptor` 已落地（S2a/S2b/S2c，提交 74507d2/92537db 及 S2c 提交）**（原"7.0 候选、本版本不实现"作废）
- 适用范围：`src/PalORM.Core/IQueryInterceptor.cs`、README 中英文审计边界说明、`docs/架构与API终态方案-2026-12-05.md`

> **2026-12-05 修订说明**：原决策把 `ICommandInterceptor` 列为 7.0 候选，理由是"需要新的抽象、
> 性能预算与语义设计"。第二轮深度审计（`docs/架构与API终态方案-2026-12-05.md`）完成了三项设计，
> 并经用户裁决"按最优方案处理"，改为在 v8 之前实施：
> 1. 抽象：`CommandContext`（SQL、参数、命令种类、方言、事务态）与 `CommandResult`（耗时、行数），只读 struct；
> 2. 性能预算：空拦截器列表短路，有拦截器时每命令一次接口调用与一次 struct 复制；端到端门槛小于 1%；
> 3. 批量语义：按数据库命令计数，不逐行；批量族每批次一次事件。
> 原决策 1（`IQueryInterceptor` 名称不变）继续有效；原覆盖矩阵由入口级矩阵取代。
> 实施后 `IQueryInterceptor` 定位为"查询语义钩子"（携带物化行数与 `QueryContext`），
> `ICommandInterceptor` 定位为"命令审计入口"（覆盖全部执行路径，含写入、批量、存储过程）。
>
> **实施锚点**：`src/PalORM.Core/CommandInterceptor.cs`（公共契约）、
> `src/PalORM.Core/DataSession.Commands.cs`（五个统一执行内核）、
> `src/PalORM.Core/AuditCommandInterceptor.cs`（全路径审计实现）、
> `test/PalORM.Core.Tests/CommandInterceptorCoverageTests.cs`（覆盖矩阵，8 组入口族）、
> `test/PalORM.Core.Tests/CommandInterceptorCoreTests.cs`（内核触发语义 6 条）。
> **已知覆盖缺口**：Provider 内部 COPY 骨架（`MultiValueBulkInsert`/`RowPreparedBulkInsert`，
> 方案 §4.7 Provider 白名单）、`GridReader` 流式多结果集（无单一物化行数）、迁移 DDL 与会话
> setup（`InterceptInternalCommands=false` 时按设计不触发）。


## 背景

架构评审发现 `IQueryInterceptor` 的名称容易被理解为覆盖全部数据库命令。实际实现只覆盖
实体 SELECT 执行管线、`QueryBuilder` UPDATE 与 `ExecuteAsync`；实体 Insert/Update/Delete/Save、
Bulk 家族、存储过程与多结果集不经过拦截器。使用者若把它当作写审计入口，会得到不完整的审计记录。

## 决策

按评审 D1 推荐 C 处理：

1. 保持 `IQueryInterceptor` 名称不变，避免破坏现有实现者；
2. 在 XML 文档与 README 中英文写明覆盖矩阵与不覆盖入口；
3. 新增 `ICommandInterceptor` 列为 7.0 候选，本版本不实现。

`ICommandInterceptor` 的候选形态是在 ADO.NET 命令层统一拦截，覆盖全部命令。它需要新的
抽象、性能预算与语义设计（尤其是批量路径与事务内命令），不适合在 6.x 维护版本内引入。

## 覆盖矩阵

| 入口 | 覆盖 | 说明 |
|------|:--:|------|
| 实体 SELECT（ToListAsync/First/Single 族） | 是 | 查询执行管线统一通知 |
| `QueryBuilder` UPDATE | 是 | 更新语句执行前通知 |
| `ExecuteAsync` | 是 | 原始命令执行前通知 |
| 实体 Insert/Update/Delete/Save | 否 | 走 CRUD 专用路径 |
| Bulk 家族 | 否 | 批量路径按吞吐优化，不逐条通知 |
| 存储过程、多结果集 | 否 | 由 `StoredProc` / `QueryMultipleAsync` 处理 |

## 后果

- 现有实现者不受影响；使用者能从文档判断拦截器是否满足审计需求。
- 写审计场景需要数据库层审计或 OpenTelemetry（旧结论）；2026-12-05 起写审计可用
  `ICommandInterceptor`（`AuditCommandInterceptor` 为现成实现）。
- 批量路径的逐命令开销与拦截顺序已按方案 §4.4 落实：按数据库命令计数（不逐行）、
  空列表短路、Priority 升序；Provider 内部 COPY 骨架仍不在覆盖面内（白名单，见上）。