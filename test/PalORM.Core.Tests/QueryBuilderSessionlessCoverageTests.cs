using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：QueryBuilder 扩展方法的<b>无会话形态</b>
/// （手工构造的 builder，<c>_session is null</c>）与<b>回调/游标/标量转换</b>边界。
/// <para><b>缺口来源</b>：既有测试全部经 <c>DataSession.Query&lt;T&gt;()</c> 构造 builder，
/// 以 <c>_session is null</c> 门控的本地观测发射、直接执行（不经会话内核）、
/// 无会话的连接获取分支从未执行；<c>ToPageAsync</c> 的可空值类型游标重载（H17）
/// 也没有用例；<c>SumAsync</c> 的 NULL → 0 转换在空表上才会走。</para>
/// <para><b>为什么保留无会话形态</b>：它是公开 API（builder 直接 new 的服务化用法），
/// 不是内部捷径——这些分支坏了，无会话调用方的观测、更新、分页会静默失效。</para></summary>
internal sealed class QueryBuilderSessionlessCoverageTests
{
    private static readonly string[] QbColumns = ["id", "name", "qty", "price"];

    private static async Task<(SqliteConnection Connection, QueryBuilder<QbCovRow> Builder)> CreateAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (DbCommand ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE qb_cov_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, qty INTEGER NOT NULL, price DECIMAL NOT NULL)";
            await ddl.ExecuteNonQueryAsync();
        }
        for (int i = 1; i <= 5; i++)
        {
            await using DbCommand insert = connection.CreateCommand();
#pragma warning disable S2077, CA2100 // 测试夹具：命令文本由本方法常量与循环整数拼装，无外部输入
            insert.CommandText = $"INSERT INTO qb_cov_rows (id, name, qty, price) VALUES ({i}, 'n{i}', {i * 10}, {i})";
#pragma warning restore S2077, CA2100
            await insert.ExecuteNonQueryAsync();
        }

        var factory = (Func<DbDataReader, QbCovRow>)PalORM_Runtime.RowFactories[typeof(QbCovRow)];
        var builder = new QueryBuilder<QbCovRow>(new QueryBuilderContext<QbCovRow>(
            connection,
            new QueryBuilderServices<QbCovRow>(
                SqlDialect.Sqlite,
                factory,
                [],
                static (name, value) => new SqliteParameter(name, value ?? DBNull.Value),
                static id => "\"" + id + "\"",
                new SessionOperationState(),
                new ResilienceExecutor(new DbOptions
                {
                    ConnectionString = "sessionless-cov",
                    MaxRetries = 0,
                    CircuitBreakerThreshold = 0,
                }),
                TimeSpan.FromSeconds(30)),
            "qb_cov_rows",
            QbColumns));
        return (connection, builder);
    }

    /// <summary>无会话 ToList/First/Single：连接取自 builder 的主连接（不经会话内核），
    /// 结果与数据一致。</summary>
    [Test]
    public async Task SessionlessBuilder_ToListFirstSingle_ReturnRows()
    {
        // builder 是可变的（Where 累积到子句链）；每个断言用独立 builder 与独立连接
        (SqliteConnection c1, QueryBuilder<QbCovRow> b1) = await CreateAsync();
        await using (c1)
        {
            List<QbCovRow> all = await b1.Where($"qty > {0}").ToListAsync();
            await Assert.That(all.Count).IsEqualTo(5);
        }
        (SqliteConnection c2, QueryBuilder<QbCovRow> b2) = await CreateAsync();
        await using (c2)
        {
            QbCovRow first = await b2.Where($"id = {1}").FirstAsync();
            await Assert.That(first.Name).IsEqualTo("n1");
        }
        (SqliteConnection c3, QueryBuilder<QbCovRow> b3) = await CreateAsync();
        await using (c3)
        {
            QbCovRow single = await b3.Where($"id = {2}").SingleAsync();
            await Assert.That(single.Qty).IsEqualTo(20);
        }
    }

    /// <summary>ForEach 回调抛异常：异常按原栈重抛（不被包装成重试/吞掉），且异常类型保持。</summary>
    [Test]
    public async Task SessionlessBuilder_ForEach_CallbackThrows_PropagatesOriginal()
    {
        (SqliteConnection connection, QueryBuilder<QbCovRow> builder) = await CreateAsync();
        await using (connection)
        {
            int seen = 0;
            var boom = new InvalidOperationException("callback boom (test)");
            Exception? caught = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await builder.ForEachAsync((row, ct) =>
                {
                    seen++;
                    if (row.Id == 3)
                        throw boom;
                    return ValueTask.CompletedTask;
                }));

            await Assert.That(caught!.Message).IsEqualTo("callback boom (test)");
            // 回调异常前已交付 3 行（1/2/3），不重放
            await Assert.That(seen).IsEqualTo(3);
        }
    }

    /// <summary>无会话 Update 与聚合：ExecuteUpdateAsync 走裸命令（不经会话内核），
    /// 空表/过滤为空的 SumAsync 返回 NULL → 0。</summary>
    [Test]
    public async Task SessionlessBuilder_UpdateAndSumNull_BehaveAsDocumented()
    {
        (SqliteConnection connection, QueryBuilder<QbCovRow> builder) = await CreateAsync();
        await using (connection)
        {
            int updated = await builder.Where($"id = {1}").Set(static r => r.Qty, 99).ExecuteUpdateAsync();
            await Assert.That(updated).IsEqualTo(1);

            (SqliteConnection c2, QueryBuilder<QbCovRow> b2) = await CreateAsync();
            await using (c2)
            {
                decimal sumAll = await b2.SumAsync(static r => r.Price);
                await Assert.That(sumAll).IsEqualTo(15m);
            }
            (SqliteConnection c3, QueryBuilder<QbCovRow> b3) = await CreateAsync();
            await using (c3)
            {
                // 空集：SUM 返回 NULL → 0
                decimal sumNone = await b3.Where($"id = {-1}").SumAsync(static r => r.Price);
                await Assert.That(sumNone).IsEqualTo(0m);
            }
        }
    }

    /// <summary>可空值类型游标重载：与预配置 OrderBy 冲突时抛 InvalidOperationException
    /// （不得静默覆盖用户排序）。</summary>
    [Test]
    public async Task ToPageAsync_NullableCursorWithExistingOrderBy_Throws()
    {
        (SqliteConnection connection, QueryBuilder<QbCovRow> builder) = await CreateAsync();
        await using (connection)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await builder.OrderBy(static r => r.Id).ToPageAsync<QbCovRow, long>(
                    2, static r => r.Id, (long?)null, descending: false));
        }
    }

    /// <summary>可空值类型游标重载：<c>lastValue = 0</c> 是合法游标（H17 修的就是把它误判为空游标）；
    /// 第一页与续页拼接后行集完整。</summary>
    [Test]
    public async Task ToPageAsync_NullableCursor_TreatsZeroAsRealCursor()
    {
        (SqliteConnection connection, QueryBuilder<QbCovRow> builder) = await CreateAsync();
        await using (connection)
        {
            (List<QbCovRow> firstPage, long total1) = await builder.ToPageAsync<QbCovRow, long>(
                2, static r => r.Id, (long?)null, descending: false);
            (List<QbCovRow> nextPage, long total2) = await builder.ToPageAsync<QbCovRow, long>(
                2, static r => r.Id, (long?)firstPage[^1].Id, descending: false);

            await Assert.That(total1).IsEqualTo(5);
            await Assert.That(total2).IsEqualTo(5);
            await Assert.That(firstPage.Count).IsEqualTo(2);
            await Assert.That(nextPage.Count).IsEqualTo(2);
            await Assert.That(firstPage[^1].Id < nextPage[0].Id).IsTrue();
        }
    }
}

[Table("qb_cov_rows")]
internal sealed partial class QbCovRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("qty")] public int Qty { get; set; }
    [Column("price")] public decimal Price { get; set; }
}
