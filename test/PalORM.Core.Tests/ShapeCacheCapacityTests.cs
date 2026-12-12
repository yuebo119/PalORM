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
    public async Task SqlShapeCache_Full_EvictsLeastRecentlyUsed_InsteadOfRejecting()
    {
        SqlShapeCache.Clear();
        try
        {
            for (int i = 0; i < SqlShapeCache.MaxEntries; i++)
                SqlShapeCache.Add(i, [], Fields, $"SELECT {i}");

            // Q05：满员时先淘汰最久未访问的条目，新形状照常入缓存（原实现永久拒写）
            long rejectionsBefore = SqlShapeCache.RejectionsForTests;
            SqlShapeCache.Add(SqlShapeCache.MaxEntries, [], Fields, "SELECT overflow");

            await Assert.That(SqlShapeCache.FindMatch(SqlShapeCache.MaxEntries, [], Fields))
                .IsEqualTo("SELECT overflow");
            await Assert.That(SqlShapeCache.RejectionsForTests).IsEqualTo(rejectionsBefore);
            // 淘汰的是最早插入的冷条目
            await Assert.That(SqlShapeCache.FindMatch(0, [], Fields)).IsNull();
        }
        finally
        {
            SqlShapeCache.Clear();
        }
        await Assert.That(SqlShapeCache.RejectionsForTests).IsEqualTo(0L);
    }

    [Test]
    public async Task SqlShapeCache_Full_RecentlyHitShapeSurvivesEviction()
    {
        SqlShapeCache.Clear();
        try
        {
            for (int i = 0; i < SqlShapeCache.MaxEntries; i++)
                SqlShapeCache.Add(i, [], Fields, $"SELECT {i}");

            // 访问 0 号（Touch 刷新访问时间）后再插入新形状：淘汰的是别的冷条目
            await Assert.That(SqlShapeCache.FindMatch(0, [], Fields)).IsEqualTo("SELECT 0");
            SqlShapeCache.Add(SqlShapeCache.MaxEntries, [], Fields, "SELECT hot-overflow");

            await Assert.That(SqlShapeCache.FindMatch(0, [], Fields)).IsEqualTo("SELECT 0");
        }
        finally { SqlShapeCache.Clear(); }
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
