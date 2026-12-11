namespace PalORM.Core.Tests;

/// <summary>S04（2026-12-10）：形状缓存与格式化缓存的容量行为——满员拒写不失败、
/// 拒绝可观测（计数）、Clear 后归零。两个缓存都是进程级，本组串行执行并在用后清空。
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
    public async Task SqlShapeCache_Full_RejectsNewShapesWithoutFailing()
    {
        // SqlShapeCache 是进程级共享：并行测试也会写入（可能先填满）。断言只依赖
        // "拒写发生 + 不抛 + Clear 归零"，不依赖精确条目数（单跑时拒写恰为 1）。
        SqlShapeCache.Clear();
        try
        {
            for (int i = 0; i < SqlShapeCache.MaxEntries; i++)
                SqlShapeCache.Add(i, [], Fields, $"SELECT {i}");

            // 满员后继续 Add：不抛、计数递增
            SqlShapeCache.Add(SqlShapeCache.MaxEntries, [], Fields, "SELECT overflow");
            await Assert.That(SqlShapeCache.RejectionsForTests).IsGreaterThanOrEqualTo(1L);
        }
        finally
        {
            SqlShapeCache.Clear();
        }
        await Assert.That(SqlShapeCache.RejectionsForTests).IsEqualTo(0L);
    }

    [Test]
    public async Task FormattableCache_Full_ReturnsBuiltValueAndCountsRejection()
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

            // 满员拒写仍返回正确文本（逐次重建），计数可观测
            await Assert.That(overflow).IsEqualTo("SELECT overflow");
            await Assert.That(FormattableSqlFormatter.RejectionsForTests).IsGreaterThanOrEqualTo(1L);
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
