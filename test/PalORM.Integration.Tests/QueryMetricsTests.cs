using System.Diagnostics.Metrics;
using PalORM.Testing;

// 本文件验证 builder 级 WithMetrics 指标通道（多结果集收尾 outcome）——
// 会话新入口不携带 builder 修饰，故保留旧宿主调用（预期 CS0618）。
#pragma warning disable CS0618

namespace PalORM.Integration.Tests;

/// <summary>查询指标契约——低基数 outcome 标签、错误/取消分类、GridReader 收尾（原 FinalTests 拆分，审计 TEST-012）。
/// MeterListener 是进程级广播：executions == 1 等精确计数断言要求组内串行（命名组隔离）。</summary>
[NotInParallel("PalORMMetrics")]
public sealed class QueryMetricsTests
{
    /// <summary>meter tag 过滤辅助（并发免疫修复，2026-09-28）：MeterListener 是进程级广播，
    /// 其他类的并行查询会 Record 进同一 instrument——精确计数/集合断言必须按本测试独有的
    /// palorm.query.name（R5 tag）过滤，否则全量混跑下被串扰（实测 2→3）。</summary>
    private static bool HasQueryName(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
            if (tag.Key == "palorm.query.name" && Equals(tag.Value, name))
                return true;
        return false;
    }

    [Test]
    public async Task WithMetrics_EmitsLowCardinalityOutcomeTags()
    {
        var tags = new List<KeyValuePair<string, object?>>();
        long executions = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PalORMMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, measurementTags, _) =>
        {
            if (instrument.Name != "palorm.query.executions") return;
            if (!HasQueryName(measurementTags, "user-supplied-name")) return;
            executions += measurement;
            foreach (KeyValuePair<string, object?> tag in measurementTags)
                tags.Add(tag);
        });
        listener.Start();
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();

        await db.From<Product>().WithMetrics("user-supplied-name").ToListAsync();

        await Assert.That(executions).IsEqualTo(1);
        await Assert.That(tags).Contains(new KeyValuePair<string, object?>("db.operation.name", "select"));
        await Assert.That(tags).Contains(new KeyValuePair<string, object?>("palorm.outcome", "success"));
        // v6.0 R5 契约反转：WithMetrics(name) 的 name 透传为业务维度 tag palorm.query.name
        //（ADR-M"若补 label 支持则保留"条款命中；低基数契约由 XML doc 载明——静态业务名）
        await Assert.That(tags).Contains(new KeyValuePair<string, object?>("palorm.query.name", "user-supplied-name"));
    }

    [Test]
    public async Task ToPageWithMetrics_RecordsCountAndSelectCommands()
    {
        var operations = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PalORMMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, measurementTags, _) =>
        {
            if (instrument.Name != "palorm.query.executions") return;
            if (!HasQueryName(measurementTags, "page")) return;
            foreach (KeyValuePair<string, object?> tag in measurementTags)
            {
                if (tag.Key == "db.operation.name" && tag.Value is string operation)
                    operations.Add(operation);
            }
        });
        listener.Start();
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        await db.InsertAsync(new Product { Name = "page", Price = 1m, Stock = 1 });

        await db.From<Product>().WithMetrics("page").ToPageAsync(10, product => product.Id);

        await Assert.That(operations).Contains("count");
        await Assert.That(operations).Contains("select");
        await Assert.That(operations.Count).IsEqualTo(2);
    }

    [Test]
    public async Task QueryMultipleMetrics_SessionEntry_CompletesWhenGridReaderIsDisposed()
    {
        // B3（7.2.0）：builder 旧宿主删除后，多结果集观测收归会话参数（metricsName/enableTracing）。
        long successCount = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PalORMMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, measurementTags, _) =>
        {
            if (instrument.Name != "palorm.query.executions") return;
            bool isSuccess = false;
            foreach (KeyValuePair<string, object?> tag in measurementTags)
                isSuccess |= tag.Key == "palorm.outcome" && Equals(tag.Value, "success");
            if (isSuccess && HasQueryName(measurementTags, "multiple")) successCount += measurement;
        });
        listener.Start();
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();

        GridReader reader = await db.QueryMultipleAsync<Product>(
            $"SELECT * FROM products", metricsName: "multiple");
        await Assert.That(successCount).IsEqualTo(0);
        await reader.DisposeAsync();

        await Assert.That(successCount).IsEqualTo(1);
    }

    [Test]
    public async Task QueryMultiple_UnregisteredType_RecordsErrorWithoutSuccess()
    {
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PalORMMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, measurementTags, _) =>
        {
            if (instrument.Name != "palorm.query.executions") return;
            string? outcome = null;
            foreach (KeyValuePair<string, object?> tag in measurementTags)
            {
                if (tag.Key == "palorm.outcome") outcome = tag.Value as string;
            }
            if (outcome is not null && HasQueryName(measurementTags, "multiple-error")) outcomes.Add(outcome);
        });
        listener.Start();
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();

        GridReader reader = await db.QueryMultipleAsync<Product>(
            $"SELECT 1", metricsName: "multiple-error");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await reader.ReadAsync<UnregisteredResult>());
        await reader.DisposeAsync();

        await Assert.That(outcomes).IsEquivalentTo(["error"]);
    }

    [Test]
    public async Task WithMetrics_RecordsErrorAndCancellationOutcomes()
    {
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PalORMMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, measurementTags, _) =>
        {
            if (instrument.Name != "palorm.query.executions") return;
            foreach (KeyValuePair<string, object?> tag in measurementTags)
            {
                if (tag.Key == "palorm.outcome" && tag.Value is string outcome)
                    outcomes.Add(outcome);
            }
        });
        listener.Start();
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();

        try
        {
            await db.From<Product>().Raw("INVALID SQL").WithMetrics("error-case").ToListAsync();
        }
        catch (Exception)
        {
            // 这里只验证执行管线的结果分类，数据库异常类型由 Provider 决定。
        }

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        try
        {
            await db.From<Product>().WithMetrics("cancel-case").ToListAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // S108: 测试期望取消——WithMetrics 必须把取消路径记为 cancelled/error。
        }

        await Assert.That(outcomes).Contains("error");
        await Assert.That(outcomes).Contains("cancelled");
    }

    // 无 RowFactory 的读取目标：触发 ReadAsync 的"未注册类型"错误路径（观测应记 error）
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
    Justification = "Negative-test fixture: passed only as a type argument (unregistered type path); never instantiated by design.")]
private sealed class UnregisteredResult;
}
