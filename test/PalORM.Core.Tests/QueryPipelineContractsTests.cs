using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>QueryPipeline 契约补测（2026-12-06，T1-diff 缺口轮）：
/// ① 空管道执行为空操作；② 顺序回退通道（SQLite 无批处理管道）的三种结果读取；
/// ③ 重复执行、并行读作用域、Dispose 后执行的三个守卫；④ Dispose 幂等。</summary>
public sealed class QueryPipelineContractsTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=pipe_{Guid.NewGuid():N};Mode=Memory",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

    private static async Task SeedAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync($"CREATE TABLE pipeline_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO pipeline_rows (id, name) VALUES ({1L}, {"a"})");
        await session.ExecuteAsync($"INSERT INTO pipeline_rows (id, name) VALUES ({2L}, {"b"})");
    }

    [Test]
    public async Task EmptyPipeline_Execute_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        using QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();

        await pipeline.ExecuteAsync();

        await Assert.That(async () => await pipeline.ExecuteAsync())
            .Throws<InvalidOperationException>()
            .Because("空管道执行后即进入已执行态（单次语义仍成立）");
    }

    [Test]
    public async Task SequentialFallback_ReadsQueryFirstAndCount()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);
        using QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();

        PipelineQuery<PipelineRow, SqliteProvider> all =
            pipeline.Query(session.From<PipelineRow>().OrderBy(r => r.Id));
        PipelineFirst<PipelineRow, SqliteProvider> first =
            pipeline.QueryFirst(session.From<PipelineRow>().Where($"id = {1L}"));
        PipelineScalar<SqliteProvider> count = pipeline.Count(session.From<PipelineRow>());

        await pipeline.ExecuteAsync();

        await Assert.That(all.Value.Count).IsEqualTo(2);
        await Assert.That(first.Value).IsNotNull();
        await Assert.That(first.Value!.Name).IsEqualTo("a");
        await Assert.That(count.Value).IsEqualTo(2L);
    }

    [Test]
    public async Task Execute_Twice_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);
        using QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();
        _ = pipeline.Count(session.From<PipelineRow>());
        await pipeline.ExecuteAsync();

        await Assert.That(async () => await pipeline.ExecuteAsync())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task InsideParallelReads_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);
        using QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();
        _ = pipeline.Count(session.From<PipelineRow>());

        await using (session.ForParallelReads())
        {
            await Assert.That(async () => await pipeline.ExecuteAsync())
                .Throws<InvalidOperationException>();
        }
    }

    [Test]
    public async Task Disposed_Execute_ThrowsObjectDisposed()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();
        pipeline.Dispose();

        await Assert.That(async () => await pipeline.ExecuteAsync())
            .Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Dispose_Twice_IsIdempotent()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();
        pipeline.Dispose();
        pipeline.Dispose();

        await Assert.That(async () => await pipeline.ExecuteAsync())
            .Throws<ObjectDisposedException>()
            .Because("二次 Dispose 幂等，且释放态不可再执行");
    }
}

[Table("pipeline_rows")]
internal sealed partial class PipelineRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
