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

            await Assert.That(SqlShapeCache.RejectionsForTests - rejectionsBefore).IsLessThan(10L)
                .Because("满员后新形状主要经淘汰入缓存（原实现 100 次全部拒写；并发窗口下淘汰偶发失败允许少量拒写）");
            await Assert.That(SqlShapeCache.TotalEntryCount)
                .IsLessThanOrEqualTo(SqlShapeCache.MaxEntries + 64)
                .Because("容量上界仍然有效（并发窗口允许少量超出）");
        }
        finally
        {
            SqlShapeCache.Clear();
        }
        await Assert.That(SqlShapeCache.RejectionsForTests).IsEqualTo(0L);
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

            long rejectionsBefore = FormattableSqlFormatter.RejectionsForTests;
            string overflow = FormattableSqlFormatter.FormatClauseCached(
                "SELECT overflow", 0, 0, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeNone);

            // 满员后淘汰入缓存：第一次返回正确文本，第二次同键命中同一实例（原实现每次重建）
            await Assert.That(overflow).IsEqualTo("SELECT overflow");
            string second = FormattableSqlFormatter.FormatClauseCached(
                "SELECT overflow", 0, 0, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeNone);
            await Assert.That(second).IsSameReferenceAs(overflow);
            await Assert.That(FormattableSqlFormatter.RejectionsForTests).IsEqualTo(rejectionsBefore);
        }
        finally
        {
            FormattableSqlFormatter.ClearForTests();
        }
        await Assert.That(FormattableSqlFormatter.RejectionsForTests).IsEqualTo(0L);
    }
}

[Table("shape_capacity_probe")]
public sealed class ShapeCacheCapacityProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
}
