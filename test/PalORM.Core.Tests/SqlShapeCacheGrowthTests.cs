using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>
/// 审计 2026-09-19（dev@0e6a040）A1/A2 防线——SqlShapeCache 的容量纪律与哈希一致性。
/// <para><b>A1（SHAPE-001）</b>：Take/Skip 的值内联进 SQL 文本且进缓存键，而缓存只增不减——
/// 动态 OFFSET 分页（Skip 随页码无界）使进程级缓存无界增长。与 BoundedQueryCache 的
/// 1024 上限纪律（CacheStore.cs）对照，本缓存必须有同等上界。</para>
/// <para><b>A2（SHAPE-002）</b>：CloneForExecution 绕过 AddClause 直接重建子句链，
/// 克隆体 _shapeHash 丢失全部子句成分——同一形状经原生/克隆两条路径产生双份条目，
/// 同表不同 Where 的分页查询全部挤进同一残缺哈希桶。命中核对（Matches 全量比对）
/// 保证正确性，本测试钉住的是"同形状必须复用同一条目"的缓存契约。</para>
/// </summary>
[NotInParallel("SqlShapeCache")]
public sealed class SqlShapeCacheGrowthTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    [Test]
    public async Task DynamicSkipValues_ShareSingleCacheEntry()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        // SHAPE-010 参数化根解的收益证明：10,000 个不同 Skip 值的 SQL 文本恒同（值经 @pN
        // 绑定），缓存仅 1 个该形态条目——动态 OFFSET 分页不再产生形状膨胀。
        // PALORM005 豁免：ToSql() 是纯构建不打数据库
#pragma warning disable PALORM005
        for (int i = 0; i < 10_000; i++)
            _ = session.From<ShapeProbeEntity>().OrderBy(x => x.Id).Skip(i).Take(10).ToSql();

        // 探针：同形态任一页的 SQL（占位符文本全库唯一——表名唯一），断言仅 1 条缓存条目
        string pageAny = session.From<ShapeProbeEntity>().OrderBy(x => x.Id).Skip(9_999).Take(10).ToSql();
#pragma warning restore PALORM005

        await Assert.That(pageAny.Contains("@p", StringComparison.Ordinal)).IsTrue();
        await Assert.That(SqlShapeCache.Entries.Count(
            e => e.FullSql == pageAny)).IsEqualTo(1);
    }

    [Test]
    public async Task LimitValues_BindAsParameters_InDryRunSnapshot()
    {
        // 参数化行为断言：值必须进参数快照（丢值/错位即刻暴露）。
        // SQLite 方言文本形态：LIMIT @pN OFFSET @pM（take 先 skip 后），无子句参数 → 恰 2 个
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        DryRunResult dry = session.From<ShapeProbeEntity>()
            .OrderBy(x => x.Id).Skip(20).Take(10).AsDryRun();

        await Assert.That(dry.Sql).Contains("LIMIT @p");
        await Assert.That(dry.Sql).Contains("OFFSET @p");
        await Assert.That(dry.Parameters.Count).IsEqualTo(2);
        await Assert.That((int)dry.Parameters[0].Value!).IsEqualTo(10);
        await Assert.That((int)dry.Parameters[1].Value!).IsEqualTo(20);
    }

    [Test]
    public async Task ClonedBuilder_ReusesCacheEntryOfOriginalShape()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        // 防御性清空（M3-4 解耦后非必需——Tag 测试已自清；保留兜底并行组噪声）
        SqlShapeCache.Clear();
        QueryBuilder<ShapeProbeEntity> builder = session.From<ShapeProbeEntity>()
            .Where($"name = {"probe-a"}")
            .OrderBy(x => x.Id)
            .Take(5);

        string original = builder.ToSql();
        string cachedAgain = builder.ToSql();
        QueryBuilder<ShapeProbeEntity> clone = builder.CloneForExecution();
        string fromClone = clone.ToSql();

        // 克隆体与原生路径形状相同：SQL 相同；行为断言——缓存中同 SQL 文本的条目仅一条
        //（对并行测试噪声免疫：其它测试不可能产出本形状的 SQL 文本）
        await Assert.That(fromClone).IsEqualTo(original);
        await Assert.That(cachedAgain).IsEqualTo(original);
        await Assert.That(SqlShapeCache.Entries.Count(
            e => e.FullSql == original)).IsEqualTo(1);
    }

    [Test]
    public async Task DuplicateShape_SecondAdd_DoesNotConsumeCapacity()
    {
        // CACHE-001（2026-09-23）：Add 原实现计数先行且不查重——并发同形状双写会留下全等重复条目，
        // 侵蚀 1024 名额（计数到顶后新形状永远拒写，等于缓存冻结）。入队前查重后，同形状第二次写入
        // 不再占名额。直接调 Add 构造该场景：顺序构建会被 FindMatch 命中，走不到 Add。
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        SqlShapeCache.Clear();
#pragma warning disable PALORM005 // ToSql() 纯构建不打数据库
        QueryBuilder<ShapeProbeEntity> builder = session.From<ShapeProbeEntity>()
            .Where($"name = {"dup-probe"}");
        _ = builder.ToSql();
#pragma warning restore PALORM005
        QueryClause[] clauses = builder._materializedClauses!;
        var fields = new SqlShapeCache.ShapeFields(
            SqlDialect.Sqlite, false, false, false, "shape_probe", null, 0, typeof(ShapeProbeEntity));

        SqlShapeCache.Add(4242, clauses, fields, "SELECT dup-probe");
        SqlShapeCache.Add(4242, clauses, fields, "SELECT dup-probe");

        await Assert.That(SqlShapeCache.Entries.Count(
            e => e.FullSql == "SELECT dup-probe")).IsEqualTo(1);
    }

    [Test]
    public async Task FullCache_AddEvictsInsteadOfRejecting()
    {
        // Q05（2026-12-12 全量重读审计缺陷 Q6）：满员后新形状通过近似 LRU 淘汰旧条目入缓存
        // （原 A5 语义"拒写不建桶"随策略变更调整为"淘汰后建桶"——拒写只在淘汰失败时发生）。
        // 断言只依赖计数：进程级缓存同时被并行测试写入，淘汰目标与条目存活不确定。
        try
        {
            SqlShapeCache.Clear();
            var fields = new SqlShapeCache.ShapeFields(
                SqlDialect.Sqlite, false, false, false, "shape_probe", null, 0, typeof(ShapeProbeEntity));
            for (int i = 0; i < SqlShapeCache.MaxEntries; i++)
                SqlShapeCache.Add(100_000 + i, [], fields, $"SELECT fill-{i}");

            long rejectionsBefore = SqlShapeCache.RejectionsForTests;
            for (int i = 0; i < 100; i++)
                SqlShapeCache.Add(900_000 + i, [], fields, $"SELECT admitted-{i}");

            // 并发窗口内淘汰偶发失败（目标被同时移除）→ 少量拒写；断言远低于"全部拒写"
            // 的原语义（剔除基线读数，避免并行测试的既有拒写污染）。
            long delta = SqlShapeCache.RejectionsForTests - rejectionsBefore;
            await Assert.That(delta).IsLessThan(20L)
                .Because("满员后新形状主要经淘汰入缓存（原实现 100 条全部拒写）");
            await Assert.That(SqlShapeCache.TotalEntryCount)
                .IsLessThanOrEqualTo(SqlShapeCache.MaxEntries + 64);
        }
        finally { SqlShapeCache.Clear(); }
    }

    [Test]
    public async Task DynamicTagValues_NoRejectionAfterEvictionPolicy()
    {
        // Q05 收敛：Tag 的业务标识是裸文本子句，动态值每个都是新形状（A1 的残余无界源）。
        // 新语义：满员后照样接纳（淘汰冷条目），拒绝计数不再单调增长；总量恒有界。
        // M3-4：finally 自清——填满状态不外溢给组内后跑的测试。
        try
        {
            await using DataSession<SqliteProvider> session = await CreateSessionAsync();
#pragma warning disable PALORM005 // ToSql() 纯构建不打数据库
            // 洪流规模 2000：上限 1024 + 2000 流入 → 触发约千次淘汰（每次满员全表扫描），
            // 足以覆盖策略语义；原 10000 在并行污染（其它测试反复 Clear 共享缓存）下每次
            // 重建都触发满员扫描，全量套件实测挂起 4 分钟以上。
            long rejectionsBefore = SqlShapeCache.RejectionsForTests;
            for (int i = 0; i < 2_000; i++)
                _ = session.From<ShapeProbeEntity>().Where($"id > {i}").Tag($"biz-{i}").ToSql();
#pragma warning restore PALORM005

            long delta = SqlShapeCache.RejectionsForTests - rejectionsBefore;
            await Assert.That(delta).IsLessThan(1_000L)
                .Because("动态形状洪流主要经淘汰入缓存（原实现满员后的形状全部拒写）");
        }
        finally { SqlShapeCache.Clear(); }
    }
}

[Table("shape_probe")]
internal sealed partial class ShapeProbeEntity
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = string.Empty;
}
