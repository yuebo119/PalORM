using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("q12_grid")]
internal sealed partial class Q12GridRow
{
    [Key] public long Id { get; set; }
    [Column("token")] public Guid Token { get; set; }
}

/// <summary>Q12（2026-12-12 全量重读审计缺陷 L1/L2）：`QueryMultiple` 接入会话内核，
/// `GridReader` 持有收尾对象并在释放时收尾，观测移到租约获取之后。
/// <para><b>防什么</b>：① 原实现直读裸 reader——命令拦截器无事件、观测（Activity/指标）
/// 悬挂不收尾；② 观测在租约获取**之前**创建——租约获取失败时 Activity 已开不关（污染
/// Activity.Current 链）。现：有会话时 reader 由内核打开（OnExecuting 触发），GridReader
/// 在 Dispose 回填行数/失败，观测在租约后创建。</para>
/// <para><b>串行纪律</b>：ActivityListener 监听进程级静态 ActivitySource，并行测试的
/// Activity 会混入采集。</para></summary>
[NotInParallel]
public sealed class QueryMultipleKernelCompletionTests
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
                    if (activity.GetTagItem("db.operation.name") as string != "query_multiple") return;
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "连接所有权移交 DataSession（session 持有并在 DisposeAsync 释放），keeper 随元组移交测试的 await using。")]
    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Keeper)> OpenAsync(
        RecordingCommandInterceptor? interceptor = null)
    {
        string cs = $"Data Source=q12_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText =
                "CREATE TABLE q12_grid (id INTEGER PRIMARY KEY, token TEXT NOT NULL);" +
                "INSERT INTO q12_grid (id, token) VALUES (1, '00000000-0000-0000-0000-000000000001');";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var session = new DataSession<SqliteProvider>(
            conn,
            new DbOptions
            {
                ConnectionString = cs,
                CommandInterceptors = interceptor is null ? null : [interceptor],
            },
            [],
            null);
        return (session, keeper);
    }

    [Test]
    public async Task QueryMultiple_ReadFailure_NotifiesCommandFailed()
    {
        // Q12：读阶段失败（物化抛异常）必须触发命令级 OnFailed（原实现直读裸 reader，零事件）
        var interceptor = new RecordingCommandInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using (session)
        {
            // 注入坏行（Guid 列存非 GUID 文本）触发物化失败
            await using (SqliteCommand bad = keeper.CreateCommand())
            {
                bad.CommandText = "INSERT INTO q12_grid (id, token) VALUES (2, 'not-a-guid')";
                await bad.ExecuteNonQueryAsync();
            }
            await using GridReader grid = await session.QueryMultipleAsync<Q12GridRow>(
                $"SELECT id, token FROM q12_grid");
            await Assert.That(async () => await grid.ReadAsync<Q12GridRow>())
                .Throws<FormatException>();

            // 读失败后命令级 OnFailed 触发；OnExecuted 在 Dispose 成功收尾时才触发
            await Assert.That(interceptor.ExecutingCount).IsEqualTo(1);
            await Assert.That(interceptor.Failures.Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task QueryMultiple_Dispose_CompletesObservationWithTotalRows()
    {
        var interceptor = new RecordingCommandInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using (session)
        {
            using var activities = new ActivityCollector();
            GridReader grid = await session.QueryMultipleAsync<Q12GridRow>(
                $"SELECT id, token FROM q12_grid; SELECT id, token FROM q12_grid",
                enableTracing: true);
            // 第二查询集为空（无行）——行数累加仍应回填
            _ = await grid.ReadFirstAsync<Q12GridRow>();
            _ = await grid.ReadFirstAsync<Q12GridRow>();

            await Assert.That(activities.Outcomes()).IsEmpty()
                .Because("观测（Activity）在 Dispose 收尾前不得悬挂");

            await grid.DisposeAsync();

            // 有会话时观测由内核收尾对象承担
            await Assert.That(activities.Outcomes()).Contains("success");
        }

        await Assert.That(interceptor.ExecutingCount).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedCount).IsEqualTo(1);
        await Assert.That(interceptor.Rows[^1]).IsEqualTo(2)
            .Because("两个结果集各 1 行 → 累计行数 2");
    }
}
