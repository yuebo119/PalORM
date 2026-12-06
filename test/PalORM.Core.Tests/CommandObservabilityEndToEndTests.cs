using System.Diagnostics.Metrics;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-6 / T21-T23（2026-12-06）：观测单点与 provider 名统一。
/// <para><b>防什么</b>：builder 的 <c>WithTracing</c>/<c>WithMetrics</c> 与
/// <c>DbOptions.EnableCommandTracing/EnableCommandMetrics</c> 原为加法关系——双开关同开时
/// 同一 SQL 产生 2 个 Activity、指标各记两次；builder 层 provider 名小写、内核层 PascalCase，
/// 按 provider 分组的看板出现两条序列。</para>
/// <para><b>验收</b>：开关开启后 instrument 有样本、关闭后无样本；双开关同开只产生一份样本；
/// provider 标签为小写方言名。</para>
/// <para><b>为什么类级串行</b>：<see cref="MeterListener"/> 监听进程级静态 Meter——并行测试
/// 的命令样本会混入采集，只有串行窗口内的样本可归属。窗口极短（毫秒级），对套件时长无感。</para></summary>
[NotInParallel]
public sealed class CommandObservabilityEndToEndTests
{
    private sealed record Sample(string Instrument, string Operation, string Provider, string Outcome, string? Name);

    private sealed class SampleCollector : IDisposable
    {
        private readonly MeterListener _listener;
        public List<Sample> Samples { get; } = [];

        public SampleCollector()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == PalORMMetrics.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                },
            };
            _listener.SetMeasurementEventCallback<long>(Record);
            _listener.SetMeasurementEventCallback<double>(OnDouble);
            _listener.Start();
        }

        private void Record(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags,
            object? state)
        {
            if (instrument.Name == "palorm.query.executions")
                Samples.Add(ToSample(instrument.Name, tags));
        }

        private void OnDouble(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags,
            object? state)
        {
            if (instrument.Name == "palorm.query.duration")
                Samples.Add(ToSample(instrument.Name, tags));
        }

        private static Sample ToSample(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string operation = "";
            string provider = "";
            string outcome = "";
            string? queryName = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                switch (tag.Key)
                {
                    case "db.operation.name": operation = tag.Value as string ?? ""; break;
                    case "db.system.name": provider = tag.Value as string ?? ""; break;
                    case "palorm.outcome": outcome = tag.Value as string ?? ""; break;
                    case "palorm.query.name": queryName = tag.Value as string; break;
                }
            }
            return new Sample(name, operation, provider, outcome, queryName);
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task<DataSession<SqliteProvider>> CreateAsync(bool commandMetrics)
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            EnableCommandMetrics = commandMetrics,
        });
        await session.ExecuteAsync($"CREATE TABLE obs_rows (id INTEGER PRIMARY KEY, score INTEGER NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO obs_rows (id, score) VALUES (1, 10)");
        return session;
    }

    [Test]
    public async Task BuilderMetrics_SingleToggle_EmitsExactlyOneSamplePerCommand()
    {
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: false);

        _ = await session.From<ObsRow>()
            .Where($"score > {0L}")
            .WithMetrics("obs_query")
            .ToListAsync();

        Sample[] counter = [.. collector.Samples.Where(static s => s.Instrument == "palorm.query.executions")];
        await Assert.That(counter.Length).IsEqualTo(1)
            .Because("一条命令只应产生一份 executions 样本（原 builder 手写 + 内核并行时双开关会翻倍）");
        await Assert.That(counter[0].Operation).IsEqualTo("select");
        await Assert.That(counter[0].Provider).IsEqualTo("sqlite")
            .Because("provider 名按 OTel 约定取小写方言名（T22）");
        await Assert.That(counter[0].Name).IsEqualTo("obs_query")
            .Because("builder 业务名透传为 palorm.query.name");
        await Assert.That(counter[0].Outcome).IsEqualTo("success");
    }

    [Test]
    public async Task BothSwitchesOn_SameCommand_StillExactlyOneSample()
    {
        // 双开关同开（会话级 + builder 级）——合并为一份样本，不翻倍。
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: true);

        _ = await session.From<ObsRow>()
            .Where($"score > {0L}")
            .WithMetrics("obs_double")
            .ToListAsync();

        Sample[] counter = [.. collector.Samples.Where(
            static s => s.Instrument == "palorm.query.executions" && s.Name == "obs_double")];
        await Assert.That(counter.Length).IsEqualTo(1)
            .Because("双开关同开时同一命令只发一份样本（P1-6：原实现翻倍）；按业务名过滤排除夹具建表样本");
    }

    [Test]
    public async Task SessionSwitchOnly_EmitsSample()
    {
        // 会话级开关单独开启（builder 未开）——内核仍发射。
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: true);

        _ = await session.GetAllAsync<ObsRow>();

        await Assert.That(collector.Samples.Exists(static s => s.Instrument == "palorm.query.executions")).IsTrue();
    }

    [Test]
    public async Task AllSwitchesOff_EmitsNoSamples()
    {
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: false);

        _ = await session.From<ObsRow>().ToListAsync();
        _ = await session.GetAllAsync<ObsRow>();

        await Assert.That(collector.Samples.Count).IsEqualTo(0)
            .Because("开关全关时不应有指标样本");
    }

    [Test]
    public async Task BuilderTracingOnly_StillObservesExactlyOnce()
    {
        // tracing 单独开启时 Activity 由内核发射；这里用 metrics 侧断言"观测未被拆成两份实现"
        // ——WithTracing 与 WithMetrics 各自独立，但两者共用同一观测对象。
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: false);

        _ = await session.From<ObsRow>().WithTracing().WithMetrics("obs_mixed").ToListAsync();

        await Assert.That(collector.Samples.Count(static s => s.Instrument == "palorm.query.executions")).IsEqualTo(1);
    }

    [Test]
    public async Task QueryPipeline_BatchObservation_DoesNotMultiplyPerQuery()
    {
        // QueryPipeline 的批级观测：真批（Provider 支持）一次执行一份样本；SQLite 回退顺序执行时
        // 逐命令一份。两个入队查询无论如何都不得出现 4 份（双开关翻倍形态）。
        using var collector = new SampleCollector();
        await using DataSession<SqliteProvider> session = await CreateAsync(commandMetrics: false);

        using QueryPipeline<SqliteProvider> pipeline = session.CreatePipeline();
        PipelineQuery<ObsRow, SqliteProvider> q1 = pipeline.Query(session.From<ObsRow>().WithMetrics("p1"));
        PipelineScalar<SqliteProvider> c1 = pipeline.Count(session.From<ObsRow>().WithMetrics("p2"));
        await pipeline.ExecuteAsync();
        _ = q1.Value;
        _ = c1.Value;

        Sample[] counter = [.. collector.Samples.Where(static s => s.Instrument == "palorm.query.executions")];
        await Assert.That(counter.Length).IsBetween(1, 2)
            .Because("两条入队查询的批执行至多两份样本（真批一份；SQLite 顺序回退逐条一份）；"
                + "出现 4 份即双开关翻倍回归");
        await Assert.That(counter.All(static s => s.Operation == "query_pipeline")).IsTrue()
            .Because("管道级观测名保持既有 query_pipeline 口径（T21：指标项名不变）");
    }
}

[Table("obs_rows")]
internal sealed partial class ObsRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("score")] public long Score { get; set; }
}
