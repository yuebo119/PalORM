using TUnit.Core;
using TUnit.Core.Interfaces;

// 真库并发 DDL 竞态（2026-12-14）：3 轮 CI 各命中不同测试——PG 23505
// pg_type_typname_nsp_index、MySQL Table already exists。CREATE/DROP 在 PG catalog 与
// MySQL 表命名空间上的引擎级竞态；NotInParallel 分组只能隔离已入组测试（15 个建表文件
// 未入组，仍与 ExtBulkTable 组并行）。Integration 项目整体串行以确定性规避；
// job timeout 30 分钟，全量串行预计 3 到 6 分钟，余量充足。
[assembly: ParallelLimiter<PalORM.Integration.Tests.SequentialParallelLimit>]

namespace PalORM.Integration.Tests;

/// <summary>Integration 项目并行度 1：真库并发 DDL 竞态的确定性规避。</summary>
public sealed class SequentialParallelLimit : IParallelLimit
{
    public int Limit => 1;
}
