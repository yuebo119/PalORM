using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F03（2026-12-09，P1-01）：builder 聚合六终结符与 ToList 同骨架——操作租约、
/// 读连接归还、查询拦截器三段式。原实现三者皆缺：并行读作用域内聚合泄漏池连接、
/// 并发聚合与 ToList 撞共享连接 DataReader、拦截器看不到聚合事件。</summary>
public sealed class AggregateGateTests
{
    private sealed class RecordingInterceptor : IQueryInterceptor
    {
        public int BeforeCount;
        public int AfterCount;
        public int ErrorCount;

        public void OnBefore(QueryContext context) => BeforeCount++;

        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount) => AfterCount++;

        public void OnError(QueryContext context, Exception exception) => ErrorCount++;
    }

    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=palorm_par_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();
        await session.ExecuteAsync(
            $"INSERT INTO agg_gate_probe (id, amount) VALUES ({1L}, {1.5}), ({2L}, {2.5})");
        return session;
    }

    [Test]
    public async Task Aggregate_NotifiesQueryInterceptors()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var recorder = new RecordingInterceptor();
        _ = session.AddInterceptor(recorder);

        long count = await session.From<AggregateGateProbe>().CountAsync();

        await Assert.That(count).IsEqualTo(2L);
        await Assert.That(recorder.BeforeCount).IsEqualTo(1);
        await Assert.That(recorder.AfterCount).IsEqualTo(1);
        await Assert.That(recorder.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task ParallelReadScope_Aggregate_ReturnsConnectionToPool()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        int before;
        int during;
        await using (session.ForParallelReads())
        {
            _ = await session.From<AggregateGateProbe>().CountAsync();
            // 聚合执行期间的池内空闲连接（聚合借出后应归还）
            during = IdleParallelReadCount(session);
        }
        before = IdleParallelReadCount(session);

        // 作用域退出后池被统一释放；关键断言是"聚合归还了借出的连接"（during == 1），
        // 修复前聚合不归还 → 池内 0 条，连接在作用域内泄漏
        await Assert.That(during).IsEqualTo(1);
        await Assert.That(before).IsEqualTo(0);
    }

    [Test]
    public async Task ConcurrentAggregateAndToList_DoesNotOpenSecondReader()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        Task<List<AggregateGateProbe>> listTask =
            session.From<AggregateGateProbe>().ToListAsync().AsTask();
        Task<long> countTask = Task.Run(async () =>
            await session.From<AggregateGateProbe>().CountAsync());

        var faults = new List<Exception>();
        try { await Task.WhenAll(listTask, countTask); }
        catch (Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
                faults.Add(current);
            if (exception is AggregateException aggregate)
                faults.AddRange(aggregate.Flatten().InnerExceptions);
        }

        foreach (Exception fault in faults)
        {
            await Assert.That(fault.Message)
                .DoesNotContain("already open DataReader")
                .Because("聚合持操作租约后，并发读要么被门禁明确拒绝要么串行执行，不得撞共享连接 reader");
        }
    }

    /// <summary>并行读池内空闲连接数（internal 字段；读取只作断言，不改状态）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011",
        Justification = "只读反射读取并行读池计数做断言，不修改会话状态。")]
    private static int IdleParallelReadCount(DataSession<SqliteProvider> session)
    {
        object? stack = typeof(DataSession<SqliteProvider>)
            .GetField("_idleParallelReadConnections",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(session);
        return stack is System.Collections.ICollection collection ? collection.Count : 0;
    }
}

[Table("agg_gate_probe")]
public sealed class AggregateGateProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("amount")] public double Amount { get; set; }
}
