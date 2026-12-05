using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-4 / T17（2026-12-06）：<c>WithCache</c> 的 key 契约与空值校验。
/// <para><b>防什么</b>：缓存键不含参数值——同一 key 用于不同参数值时第二次调用直接返回第一次
/// 的结果（false hit，静默数据错误）。框架不把参数值编入 key（那会改变全部既有 key 并使
/// 命中率依赖参数基数），改为在契约首句与校验上收紧：<c>WithCache(null/空白)</c> 抛异常
///（与 <c>WithMetrics(name)</c> 对齐），让"所有未命名查询共用一个桶"的极端形态不可表达。</para></summary>
public sealed class CacheKeyContractTests
{
    private static async Task<DataSession<SqliteProvider>> CreateAsync()
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync($"CREATE TABLE cache_rows (id INTEGER PRIMARY KEY, age INTEGER NOT NULL)");
        return session;
    }

    [Test]
    public async Task WithCache_NullKey_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await Assert.That(() => session.From<CacheRow>().WithCache(null!))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task WithCache_WhitespaceKey_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await Assert.That(() => session.From<CacheRow>().WithCache("   "))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task WithCache_ValidKey_StillWorks()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync($"INSERT INTO cache_rows (id, age) VALUES (1, 18)");
        List<CacheRow> first = await session.From<CacheRow>()
            .Where($"age > {0L}")
            .WithCache("cache_valid")
            .ToListAsync();
        List<CacheRow> second = await session.From<CacheRow>()
            .Where($"age > {0L}")
            .WithCache("cache_valid")
            .ToListAsync();
        await Assert.That(first.Count).IsEqualTo(1);
        await Assert.That(second.Count).IsEqualTo(1);
    }
}

[Table("cache_rows")]
internal sealed partial class CacheRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("age")] public long Age { get; set; }
}
