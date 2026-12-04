using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P-opt-2（2026-12-04）锁定：<c>GetByKeyManyAsync&lt;T, TKey&gt;</c> 类型化快路径在
/// 弹性配置下仍功能正确。
/// <para><b>改前形态</b>：<c>typedFastPathAllowed = !ResilienceConfigured &amp;&amp; …</c> 让默认配置
/// （<c>MaxRetries=3</c> + 熔断阈值 5）下 typed 路径整体失效，回退对象重载——20K 键多付约 640KB
/// 装箱（探针实测 55% 分配，1,800,692 对 1,160,664 B）。</para>
/// <para><b>改后</b>：弹性编排下沉到 Entry（<c>ExecuteReadWithResilienceAsync</c>），typed 路径与
/// 对象路径共用同一份重试/熔断/超时语义，零装箱与弹性正交。</para>
/// <para><b>本测试锁功能正确性</b>（弹性配置下 typed 结果完整、且与对象重载逐键一致）；分配收益
/// 由探针实测，不作单测断言（GC 分配量断言在并行测试下不稳定）。</para></summary>
internal sealed class GetByKeyManyResilienceTests
{
    [Test]
    public async Task ResilientTypedJsonEach_ReturnsAllRows_SameAsObjectOverload()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = "Data Source=:memory:",
                MaxRetries = 3,               // 弹性配置：改前会强制回退对象路径
                CircuitBreakerThreshold = 0,
            });
        await session.MigrateAsync();

        const int count = 2000;
        var rows = new List<ResilientKeyRow>(count);
        for (int i = 1; i <= count; i++) rows.Add(new ResilientKeyRow { Id = i, V = i });
        await session.BulkInsertAsync(rows);

        long[] keys = Enumerable.Range(1, count).Select(i => (long)i).ToArray();
        // 类型化（零装箱）路径：改后即使 MaxRetries>0 也走此路径
        var typed = await session.GetByKeyManyAsync<ResilientKeyRow, long>(keys);
        // 对象重载（装箱路径）：作为结果一致性对照
        var boxed = await session.GetByKeyManyAsync<ResilientKeyRow>(keys.Cast<object>().ToList());

        await Assert.That(typed.Count).IsEqualTo(count);
        await Assert.That(boxed.Count).IsEqualTo(count);
        await Assert.That(typed.Select(row => row.Id).Order().SequenceEqual(
            boxed.Select(row => row.Id).Order())).IsTrue();
    }
}

[Table("resilient_key_rows")]
internal sealed partial class ResilientKeyRow
{
    [Key(AutoIncrement = false)]
    public long Id { get; set; }

    [Column("v")]
    public int V { get; set; }
}
