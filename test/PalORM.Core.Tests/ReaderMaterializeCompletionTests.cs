using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>Q01a（2026-12-12 全量重读审计缺陷 Q1 / L4）：读物化阶段失败的收尾契约。
/// <para><b>防什么</b>：列表/首行/流式三个入口在物化（含逐行读）阶段抛异常时，原实现只把
/// 异常抛给调用方——命令拦截器的 <see cref="ICommandInterceptor.OnFailed"/> 不触发、
/// <c>palorm.query.executions</c> 的 outcome 与 Activity 不收尾、连接判死也不置位
/// （全仓 <c>Completion.Fail</c> 此前只有存储过程一处调用，同族漏修反复出现）。</para>
/// <para><b>注入方式</b>：SQLite 动态类型允许向 TEXT 列写入任意字符串；实体 <see cref="Q01Row.Token"/>
/// 映射为 <see cref="Guid"/>，物化走 <c>GetGuid</c>，'not-a-guid' 解析抛
/// <see cref="FormatException"/>——真实驱动路径，不依赖故障注入包装。</para>
/// <para><b>为什么类级串行</b>：<see cref="ActivityListener"/> 监听进程级静态
/// <see cref="PalORMMetrics.ActivitySourceName"/>，并行测试的 Activity 会混入采集。</para>
/// <para><b>H16 边界</b>：流式入口的用户回调异常不是读阶段故障（该行已交付），保持
/// OnExecuted + 查询拦截器 OnError 的既有语义，不得误报命令 OnFailed。</para></summary>
[NotInParallel]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接与会话生命周期移交 Harness（DisposeAsync 释放）；与同目录拦截器测试同口径。")]
public sealed class ReaderMaterializeCompletionTests
{
    private sealed class RecordingCommandInterceptor : ICommandInterceptor
    {
        public int ExecutingCount;
        public int ExecutedCount;
        public List<int?> Rows { get; } = [];
        public List<Exception> Failures { get; } = [];

        public void OnExecuting(in CommandContext context) => ExecutingCount++;

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
            ExecutedCount++;
            Rows.Add(result.Rows);
        }

        public void OnFailed(in CommandContext context, Exception exception) => Failures.Add(exception);
    }

    private sealed class RecordingQueryInterceptor : IQueryInterceptor
    {
        public int BeforeCount;
        public int AfterCount;
        public List<Exception> Errors { get; } = [];

        public void OnBefore(QueryContext context) => BeforeCount++;

        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount) => AfterCount++;

        public void OnError(QueryContext context, Exception exception) => Errors.Add(exception);
    }

    /// <summary>收集 PalORM Activity 的结束结果——Stopped 触发即证明 Activity 已收尾。</summary>
    private sealed class ActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<string> _outcomes = [];

        public ActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == PalORMMetrics.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    string outcome = activity.GetTagItem("palorm.outcome") as string ?? "";
                    lock (_outcomes) _outcomes.Add(outcome);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public string[] Outcomes()
        {
            lock (_outcomes) return [.. _outcomes];
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed record Harness(
        DataSession<SqliteProvider> Session,
        SqliteConnection Keeper,
        RecordingCommandInterceptor CommandInterceptor,
        RecordingQueryInterceptor QueryInterceptor) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await Keeper.DisposeAsync();
        }
    }

    private static async Task<Harness> OpenAsync()
    {
        string cs = $"Data Source=q01mat_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText =
                "CREATE TABLE q01_rows (id INTEGER PRIMARY KEY, token TEXT NOT NULL);" +
                "INSERT INTO q01_rows (id, token) VALUES " +
                "(1, '00000000-0000-0000-0000-000000000001')," +
                "(2, 'not-a-guid');" +
                "CREATE TABLE q01_ok (id INTEGER PRIMARY KEY, token TEXT NOT NULL);" +
                "INSERT INTO q01_ok (id, token) VALUES " +
                "(1, '00000000-0000-0000-0000-000000000001')," +
                "(2, '00000000-0000-0000-0000-000000000002');";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var commandInterceptor = new RecordingCommandInterceptor();
        var queryInterceptor = new RecordingQueryInterceptor();
        var options = new DbOptions
        {
            ConnectionString = cs,
            CommandInterceptors = [commandInterceptor],
        };
        var session = new DataSession<SqliteProvider>(conn, options, [queryInterceptor], null);
        return new Harness(session, keeper, commandInterceptor, queryInterceptor);
    }

    [Test]
    public async Task ToList_MaterializationThrows_NotifiesFailed_AndEndsActivityAsError()
    {
        await using Harness h = await OpenAsync();
        using var activities = new ActivityCollector();

        await Assert.That(async () =>
                await h.Session.From<Q01Row>().Where($"id = {2L}").WithTracing().ToListAsync())
            .Throws<FormatException>();

        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.Failures[0]).IsTypeOf<FormatException>();
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(0);
        await Assert.That(activities.Outcomes()).Contains("error");
        await Assert.That(activities.Outcomes()).DoesNotContain("success");
    }

    [Test]
    public async Task FirstOrDefault_MaterializationThrows_NotifiesFailed()
    {
        await using Harness h = await OpenAsync();

        await Assert.That(async () =>
                await h.Session.From<Q01Row>().Where($"id = {2L}").FirstOrDefaultAsync())
            .Throws<FormatException>();

        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(0);
    }

    [Test]
    public async Task ForEach_MaterializationThrows_NotifiesFailed()
    {
        await using Harness h = await OpenAsync();

        await Assert.That(async () =>
                await h.Session.From<Q01Row>().Where($"id = {2L}")
                    .ForEachAsync(static (_, _) => ValueTask.CompletedTask))
            .Throws<FormatException>();

        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(0);
    }

    [Test]
    public async Task ForEach_CallbackThrows_KeepsH16Semantics_ExecutedThenQueryError()
    {
        await using Harness h = await OpenAsync();
        int callbacks = 0;

        await Assert.That(async () =>
                await h.Session.From<Q01OkRow>().OrderBy(static row => row.Id)
                    .ForEachAsync((_, _) => ++callbacks == 1
                        ? ValueTask.CompletedTask
                        : ValueTask.FromException(new InvalidOperationException("callback"))))
            .Throws<InvalidOperationException>();

        // 回调异常：第一行已成功交付——命令侧按成功收尾（Rows = 完成回调的行数 1），失败由
        // 查询拦截器 OnError 承担；不得误报命令 OnFailed（H16 迁移前语义）。
        await Assert.That(callbacks).IsEqualTo(2);
        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(0);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.Rows[0]).IsEqualTo(1);
        await Assert.That(h.QueryInterceptor.Errors.Count).IsEqualTo(1);
        await Assert.That(h.QueryInterceptor.AfterCount).IsEqualTo(0);
    }

    [Test]
    public async Task ToList_Success_StillNotifiesExecutedWithCount()
    {
        await using Harness h = await OpenAsync();

        List<Q01Row> rows = await h.Session.From<Q01Row>().Where($"id = {1L}").ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.ExecutingCount).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(0);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.Rows[0]).IsEqualTo(1);
        await Assert.That(h.QueryInterceptor.BeforeCount).IsEqualTo(1);
        await Assert.That(h.QueryInterceptor.AfterCount).IsEqualTo(1);
    }

    [Test]
    public async Task CompiledQuery_MaterializationThrows_NotifiesFailed()
    {
        await using Harness h = await OpenAsync();
        using CompiledQuery<Q01Row, SqliteProvider> plan = h.Session.Compile<Q01Row>(
            "SELECT id, token FROM q01_rows WHERE id = @p0", "@p0");

        await Assert.That(async () => await plan.ExecuteAsync([2L]))
            .Throws<FormatException>();

        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(0);
    }

    [Test]
    public async Task QueryPipeline_MaterializationThrows_NotifiesFailed()
    {
        await using Harness h = await OpenAsync();
        using QueryPipeline<SqliteProvider> pipeline = h.Session.CreatePipeline();
        _ = pipeline.Query(h.Session.From<Q01Row>().Where($"id = {2L}"));

        await Assert.That(async () => await pipeline.ExecuteAsync())
            .Throws<FormatException>();

        await Assert.That(h.CommandInterceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(h.CommandInterceptor.ExecutedCount).IsEqualTo(0);
    }
}

[Table("q01_rows")]
internal sealed partial class Q01Row
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("token")] public Guid Token { get; set; }
}

/// <summary>全好行表——流式回调用例只构造回调异常，避免坏行物化抢先抛出。</summary>
[Table("q01_ok")]
internal sealed partial class Q01OkRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("token")] public Guid Token { get; set; }
}
