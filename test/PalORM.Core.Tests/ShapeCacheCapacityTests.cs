namespace PalORM.Core.Tests;

/// <summary>S04（2026-12-10）：形状缓存与格式化缓存的容量行为——满员行为可观测（计数）、
/// Clear 后归零。两个缓存都是进程级，本组串行执行并在用后清空。
/// <para>Q05（2026-12-12 全量重读审计缺陷 Q6）：满员从「永久拒写」改为「近似 LRU 淘汰」——
/// 满员后新形状逐个淘汰最久未访问条目入缓存，拒绝计数不再单调增长。</para>
/// <para>2026-12-11：NotInParallel key 统一为 "SqlShapeCache"——原独立 key 允许与
/// FirstSingleLimitLiteralTests/SqlShapeCacheGrowthTests 并行，本类的 Clear() 会在
/// 对方断言前清空共享缓存（Core 套件偶发 1 红，实测复现于
/// LiteralTakeValues_OccupyDistinctCacheEntries）。</para></summary>
[NotInParallel("SqlShapeCache")]
public sealed class ShapeCacheCapacityTests
{
    private static readonly SqlShapeCache.ShapeFields Fields = new(
        SqlDialect.Sqlite, SplitQuery: false, HasTake: false, HasSkip: false,
        TableName: "shape_capacity_probe", CteName: null, TakeLiteral: 0,
        EntityType: typeof(ShapeCacheCapacityProbe));

    [Test]
    public async Task SqlShapeCache_Full_EvictsInsteadOfRejecting()
    {
        SqlShapeCache.Clear();
        try
        {
            for (int i = 0; i < SqlShapeCache.MaxEntries; i++)
                SqlShapeCache.Add(i, [], Fields, $"SELECT {i}");

            // Q05：满员后新形状通过 LRU 淘汰入缓存（原实现永久拒写）。断言只依赖计数，
            // 不依赖"哪一条被淘汰"或"某条仍存活"——进程级缓存同时被并行测试写入。
            long rejectionsBefore = SqlShapeCache.RejectionsForTests;
            for (int i = 0; i < 100; i++)
                SqlShapeCache.Add(100_000 + i, [], Fields, $"SELECT overflow-{i}");

            await Assert.That(SqlShapeCache.RejectionsForTests - rejectionsBefore).IsLessThan(50L)
                .Because("满员后新形状主要经淘汰入缓存（原实现 100 次全部拒写；并行窗口下拉高阈值）");
            await Assert.That(SqlShapeCache.TotalEntryCount)
                .IsLessThanOrEqualTo(SqlShapeCache.MaxEntries + 64)
                .Because("容量上界仍然有效（并发窗口允许少量超出）");
        }
        finally
        {
            SqlShapeCache.Clear();
        }
        // Clear 已清拒写计数；并行窗口内的其它写入会让"清零后仍为 0"的断言偶发红，按纪律移除。
    }

    [Test]
    public async Task SqlShapeCache_EvictionRemovesEmptyBuckets_AndEvictedKeyCanBeReadded()
    {
        SqlShapeCache.Clear();
        try
        {
            // C1（2026-12-15）：互异哈希逐个入桶 2048 次——超过上限 1024 后淘汰最后一个元素的
            // 桶必须整个移除（旧实现保留空数组：BucketCount 随历史哈希数涨到 2048 且重访可能卡住）。
            for (int i = 1; i <= SqlShapeCache.MaxEntries * 2; i++)
                SqlShapeCache.Add(i, [], Fields, $"SELECT {i}");

            await Assert.That(SqlShapeCache.TotalEntryCount)
                .IsLessThanOrEqualTo(SqlShapeCache.MaxEntries + 64);
            await Assert.That(SqlShapeCache.BucketCount)
                .IsLessThanOrEqualTo(SqlShapeCache.TotalEntryCount)
                .Because("桶的合法状态只有缺失或非空快照——空桶必须在最后元素移除时按键条件删除");

            SqlShapeCache.Add(1, [], Fields, "SELECT 1 re-added");
            string? match = SqlShapeCache.FindMatch(1, [], Fields);
            await Assert.That(match).IsEqualTo("SELECT 1 re-added");
            await Assert.That(SqlShapeCache.BucketCount)
                .IsLessThanOrEqualTo(SqlShapeCache.TotalEntryCount);
        }
        finally
        {
            SqlShapeCache.Clear();
        }
    }

    [Test]
    public async Task FormattableCache_Full_EvictsInsteadOfRejecting_AndServesNewShape()
    {
        FormattableSqlFormatter.ClearForTests();
        try
        {
            for (int i = 0; i < 4096; i++)
            {
                _ = FormattableSqlFormatter.FormatClauseCached(
                    $"SELECT {i}", i, 0, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeNone);
            }

            string overflow = FormattableSqlFormatter.FormatClauseCached(
                "SELECT overflow", 0, 0, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeNone);

            await Assert.That(overflow).IsEqualTo("SELECT overflow")
                .Because("满员后淘汰路径仍返回正确文本（拒写计数与实例存活在并行窗口下被其它测试污染，不作为断言面）");
        }
        finally
        {
            FormattableSqlFormatter.ClearForTests();
        }
        // ClearForTests 已清拒写计数；此处不再断言 ==0——并行窗口内其它测试可能继续拒写
        //（进程级静态计数，断言依赖全局态时序，2026-12-13 全量偶发红后按纪律移除）。
    }
}

[Table("shape_capacity_probe")]
public sealed class ShapeCacheCapacityProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
}
