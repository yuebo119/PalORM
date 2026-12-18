# PalORM API 能力矩阵

> 版本：v1.0（2026-12-05，API 设计审计 §7.4）。
> 口径：每个"不支持"组合必须在**入口**抛 `NotSupportedException`（消息含方言名与替代入口），
> 不允许落到驱动层报语法错。本文件是方法 × 方言的能力登记，变更时同步测试（`CapabilityMatrixTests`
> 与 `EntryGuardTests`）与本表。

## 不支持组合（入口拒绝）

| 方法 | SQLite | PostgreSQL | MySQL | 入口守卫位置 | 覆盖测试 |
|---|---|---|---|---|---|
| `StoredProc(name)` | ❌ 抛 `NotSupportedException` | ✅ | ✅ | `DataSession.Query.cs`（名称校验先于方言检查） | `EntryGuardTests.StoredProc_OnSqlite_ThrowsAtEntry`、`CapabilityContractTests(C-SPROC-01)` |
| `SqlAny.Of(values)`（7.9.0） | ❌ 格式化阶段抛 `NotSupportedException`（建议 `SqlIn.Values`） | ✅（类型化数组） | ❌ 格式化阶段抛 `NotSupportedException`（建议 `SqlIn.Values`） | `FormattableSqlFormatter.FormatCommandSql` | `NativeSqlParameterTests.SqlAny_OnSqlite_ThrowsNotSupportedWithSuggestion` |
| `SqlParam.WithProviderType(...)`（7.9.0） | ❌ 绑定期抛 `NotSupportedException`（建议 `WithDbType`） | ✅（jsonb/json/uuid/bytea/text/timestamptz） | ❌ 绑定期抛 `NotSupportedException`（建议 `WithDbType`） | `IDbProvider.ApplyParameterTypeHint`（PG/MySQL/SQLite 覆写） | `NativeSqlParameterTests.SqlParam_WithProviderType_OnSqlite_ThrowsNotSupported`、`MySqlAndSqliteProviders_ProviderHintsRejectedWithDialectHint` |
| `BulkInsertReturningAsync(entities)` | ✅ | ✅ | ❌ 抛 `NotSupportedException`（`LAST_INSERT_ID` 只保证首值） | `DataSession_Bulk.cs`（`SupportsReturningClause` 判定） | `CapabilityMatrixTests.MySql_BulkInsertReturning_ThrowsAtEntry` |
| `BulkUpdateSetBasedAsync(entities)` 于 `[ConcurrencyCheck]` 实体 | ✅（回退逐条，保留版本语义） | ❌ 抛 `NotSupportedException` | ❌ 抛 `NotSupportedException` | `DataSession_Bulk.cs`（`IncrementVersion` 判定） | `CapabilityMatrixTests.VersionedEntity_BulkUpdateSetBased_Throws`、`PALORM031` 编译期警告 |
| `QueryBuilder.ForUpdate()` / `ForShare()` | ❌ 构建期抛 `NotSupportedException`（无行锁） | ✅ | ✅ | `QueryBuilder.cs`（`ThrowIfRowLockUnsupported`） | `QueryBuilderGuardTests`、`AotTest` 行锁段 |
| `QueryBuilder` 聚合终结符带 `[Join/GroupBy/Having/OrderBy/Lock/Window/CTE]` 或 `Take/Skip/Select` | ❌ 构建期抛（全方言一致） | ❌ 同上 | ❌ 同上 | `QueryBuilder.cs`（`ThrowIfAggregateUnsupported`） | `AggregateTerminalTests.AggregateGuard_RejectsIncompatibleClauses` |
| `DataSession.QueryMultipleAsync` 的 builder 旧宿主带用户子句 | ❌ 抛 `InvalidOperationException`（ITM-332，全方言一致） | ❌ 同上 | ❌ 同上 | `QueryBuilderExtensions.cs`（`QueryMultipleCoreAsync`） | `QueryMultipleSessionEntryTests.LegacyBuilderEntry_StillEnforcesClauseGuard` |

## 支持但受限（入口可用）

| 能力 | 约束 | 说明 |
|---|---|---|
| `QueryBuilder.ToPageAsync` 键集分页 | 与预配置 `OrderBy` 互斥；`lastValue` 0 值的首页歧义用可空重载区分 | `InvalidOperationException` 在入口 |
| `WithTracing` / `WithMetrics` | 仅按查询开启，无全局开关 | 全局埋点走 `AddInterceptor` 或 OTel 订阅；见 API 参考 |
| `BulkDeleteAsync<T>(IReadOnlyList<object>)` | 值类型主键逐键装箱 | 优先泛型重载 `BulkDeleteAsync<T, TKey>` |
| `UpdateColumnsAsync` | 只按主键定位；并发令牌实体走版本化路径 | 条件更新用 `Set(...).ExecuteUpdateAsync()` |
| `QueryBuilder.Select` | 仅 `ToSql`/`AsDryRun` 预览 | 投影查询用 `QueryStructsAsync<T>` + `[Projection] struct` |
