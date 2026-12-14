using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S08a（2026-12-10）：COUNT/聚合/Any 接入形状缓存后的隔离与命中语义——
/// ① 四种语句（SELECT/COUNT/聚合/Any）靠 BuildKind 区分，同 builder 的不同语句不得互串；
/// ② 同一 builder 重复调用返回同一文本实例（命中特征）。
/// SQL 逐字节一致由既有大量 SQL 断言与 Integration 真库用例覆盖。
/// <para>Q05（2026-12-12）：类级串行 key 与其它形状缓存测试统一——本组依赖「缓存条目仍在」
/// 才能断言同一实例；并行执行的 ShapeCacheCapacityTests/SqlShapeCacheGrowthTests 会 Clear()
/// 全局缓存，命中断言被清空打断（原缺 key，全量套件偶发红）。</para></summary>
[NotInParallel("SqlShapeCache")]
public sealed class SqlShapeCacheS08Tests
{
    private static async Task<(DataSession<SqliteProvider> Session, QueryBuilder<S08Probe> Builder)> CreateAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=s08_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();
        QueryBuilder<S08Probe> builder = session.From<S08Probe>().Where($"id > {0L}");
        return (session, builder);
    }

    [Test]
    public async Task BuildKinds_AreIsolatedAndCached()
    {
        (DataSession<SqliteProvider> session, QueryBuilder<S08Probe> builder) = await CreateAsync();
        await using (session)
        {
            string select = builder.BuildSql();
            string count = builder.BuildCountSql();
            string any = builder.BuildAnySql();
            string sum = builder.BuildAggregateSql("SUM", "Amount");

            // 四种语句文本互不相同（BuildKind 隔离；若误共享会返回他种语句文本）
            await Assert.That(count).IsNotEqualTo(select);
            await Assert.That(any).IsNotEqualTo(select);
            await Assert.That(sum).IsNotEqualTo(select);
            await Assert.That(sum).IsNotEqualTo(count);

            // 重复调用命中缓存：返回同一字符串实例
            await Assert.That(builder.BuildCountSql()).IsSameReferenceAs(count);
            await Assert.That(builder.BuildAnySql()).IsSameReferenceAs(any);
            await Assert.That(builder.BuildAggregateSql("SUM", "Amount")).IsSameReferenceAs(sum);
            await Assert.That(builder.BuildSql()).IsSameReferenceAs(select);
        }
    }

    [Test]
    public async Task DifferentAggregateFunctions_DoNotShareEntries()
    {
        (DataSession<SqliteProvider> session, QueryBuilder<S08Probe> builder) = await CreateAsync();
        await using (session)
        {
            string sum = builder.BuildAggregateSql("SUM", "Amount");
            string max = builder.BuildAggregateSql("MAX", "Amount");

            // AggregateSpec 进形状键：同子句不同函数不得互串
            await Assert.That(max).IsNotEqualTo(sum);
            await Assert.That(max).Contains("MAX(");
            await Assert.That(sum).Contains("SUM(");
        }
    }
}

[Table("s08_probe")]
public sealed class S08Probe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("amount")] public double Amount { get; set; }
}
