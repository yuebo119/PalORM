using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Bench.Shared;
using PalORM.Sqlite;

namespace PalORM.Benchmarks;

// ─────────────────────────────────────────────────────────────────────────────
// 长稳测试（维度 10：30 分钟级持续负载——抓内存泄漏/吞吐衰减/池耗尽，规范 §1）。
// 由 --stability <秒> 调用；全量 30 分钟档属 CI/手动（run-full-perf 不含），
// 本模式 3–5 分钟即可当衰减初筛。与 --workload 的分工：workload 测扩展曲线（每档
// 3 秒），stability 测时间维度的稳定性（单档长跑 + 区间采样）。
// ─────────────────────────────────────────────────────────────────────────────

internal static class StabilityHarness
{
    /// <summary>每 worker 的环形样本缓冲容量（2 的幂，互锁计数取模）。逐操作只写定长数组，
    /// 不再入并发队列：2026-12-11 探针实测 ConcurrentQueue 逐操作入队 + 每窗口
    /// SelectMany/OrderBy 全量物化会让托管堆 60→103MB、WS 105→213MB（90s），
    /// 长稳 WS 告警（+30~40%）是该采样路径的伪影而非产品泄漏（同负载无采样时 WS 恒定 47MB）。</summary>
    private const int SampleCapacity = 1 << 14;

    private sealed record StabilityOptions(int Seconds, int Threads, long Rows, double WriteRatio);

    [SuppressMessage("Globalization", "CA1303",
        Justification = "稳定性测试的控制台输出是机器可读报告，固定文本。")]
    public static async Task RunAsync(int seconds, string dialect)
    {
        var options = new StabilityOptions(seconds, Threads: 4, Rows: 10_000, WriteRatio: 0.20);
        string dbPath = Path.Combine(Path.GetTempPath(), $"palorm-stability-{Environment.ProcessId}.db");
        try
        {
            var sessionOptions = new DbOptions
            {
                ConnectionString = $"Data Source={dbPath}",
                MaxRetries = 0,
                CircuitBreakerThreshold = 0
            };
            await using DataSession<SqliteProvider> setup = await DataSession<SqliteProvider>.CreateAsync(sessionOptions).ConfigureAwait(false);
            await setup.ExecuteAsync(FormattableStringFactory.Create("PRAGMA journal_mode=WAL")).ConfigureAwait(false);
            await StandardShapes.SeedAsync<BenchNarrow>(setup, options.Rows).ConfigureAwait(false);
            await setup.DisposeAsync().ConfigureAwait(false);
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[stability] 种子 S1 × {options.Rows:N0}，{options.Threads} 线程 × {options.Seconds}s，读写比 {1 - options.WriteRatio:P0}/{options.WriteRatio:P0}"));
            Log("[stability] 窗口=10s；输出：窗口 ops/s · p95 · 累计分配 MB · Gen0/1/2 · 工作集 MB");

            var sessions = new DataSession<SqliteProvider>[options.Threads];
            // 每 worker 定长环形样本缓冲（互锁下标写）：2026-12-11 探针实测，
            // 逐操作 ConcurrentQueue 入队 + 每窗口 SelectMany/OrderBy 全量物化会让
            // 托管堆 60→103MB、WS 105→213MB（90s），长稳 WS 告警（+30~40%）是该
            // 采样路径的伪影而非产品泄漏（同负载无采样时产品臂 WS 恒定 47MB）。
            long[][] sampleBuffers = [.. Enumerable.Range(0, options.Threads).Select(static _ => new long[SampleCapacity])];
            long[] sampleCounts = new long[options.Threads];
            for (int t = 0; t < options.Threads; t++)
            {
                sessions[t] = await DataSession<SqliteProvider>.CreateAsync(sessionOptions).ConfigureAwait(false);
                _ = await sessions[t].ScalarAsync<long>(FormattableStringFactory.Create("SELECT 1")).ConfigureAwait(false);
            }

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(options.Seconds));
            Task[] workers = [.. sampleBuffers.Select((buffer, t) => Task.Run(() => StabilityWorker(
                sessions[t], buffer, sampleCounts, t, options, stop.Token)))];

            // 区间采样器：每 10s 汇总窗口样本与资源指标
            long totalAllocBase = GC.GetTotalAllocatedBytes(precise: true);
            var samplesPerWindow = new List<(int Window, long Ops, double P95Micros, double AllocMb, int Gen0, int Gen1, int Gen2, double WorkingSetMb)>();
            int windowCount = 0;
            long[] windowCountBase = new long[options.Threads];
            int lastGen0 = GC.CollectionCount(0), lastGen1 = GC.CollectionCount(1), lastGen2 = GC.CollectionCount(2);
            var samplingStopwatch = Stopwatch.StartNew();
            void SampleWindow()
            {
                windowCount++;
                long windowOps = 0;
                for (int t = 0; t < options.Threads; t++)
                {
                    long count = Volatile.Read(ref sampleCounts[t]);
                    windowOps += count - windowCountBase[t];
                    windowCountBase[t] = count;
                }
                double p95 = 0;
                if (windowOps > 0)
                {
                    // p95 取各 worker 环形缓冲的最近样本（每线程至多 SampleCapacity 条；
                    // 只展示不门禁，窗口内尾部近似不影响判读口径）
                    long[] all = new long[options.Threads * SampleCapacity];
                    int n = 0;
                    for (int t = 0; t < options.Threads; t++)
                    {
                        long count = Volatile.Read(ref sampleCounts[t]);
                        int take = (int)Math.Min(count, SampleCapacity);
                        Array.Copy(sampleBuffers[t], 0, all, n, take);
                        n += take;
                    }
                    Array.Sort(all, 0, n);
                    p95 = all[(int)(n * 0.95)] / 1000.0;
                }
                double allocMb = (GC.GetTotalAllocatedBytes(precise: true) - totalAllocBase) / 1048576.0;
                int gen0 = GC.CollectionCount(0) - lastGen0; lastGen0 += gen0;
                int gen1 = GC.CollectionCount(1) - lastGen1; lastGen1 += gen1;
                int gen2 = GC.CollectionCount(2) - lastGen2; lastGen2 += gen2;
                double workingSet = Environment.WorkingSet / 1048576.0;
                samplesPerWindow.Add((windowCount, windowOps, p95, allocMb, gen0, gen1, gen2, workingSet));
                Log(string.Create(CultureInfo.InvariantCulture,
                    $"[stability] w{windowCount,3}  ops={windowOps / 10.0,9:F0}/s  p95={p95,6:F3}ms  alloc={allocMb,8:F1}MB  gen0/1/2={gen0}/{gen1}/{gen2}  ws={workingSet,7:F0}MB"));
            }

            using var sampler = new Timer(_ => SampleWindow(), null,
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

            await Task.WhenAll(workers).ConfigureAwait(false);
            samplingStopwatch.Stop();
            await sampler.DisposeAsync().ConfigureAwait(false);
            foreach (DataSession<SqliteProvider> session in sessions) await session.DisposeAsync().ConfigureAwait(false);

            ReportTrend(samplesPerWindow, options);
        }        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
            File.Delete(dbPath + "-wal");
            File.Delete(dbPath + "-shm");
        }
    }

    /// <summary>衰减判定：前 1/3 vs 后 1/3 的窗口吞吐与工作集趋势——
    /// 吞吐跌 >20% 或工作集单调增 >30% 即标记（初筛阈值，非门禁）。</summary>
    private static void ReportTrend(
        List<(int Window, long Ops, double P95Micros, double AllocMb, int Gen0, int Gen1, int Gen2, double WorkingSetMb)> samples,
        StabilityOptions options)
    {
        if (samples.Count < 3)
        {
            Log("[stability] 窗口数不足 3，趋势判定跳过（延长时长）");
            // 仍要登记：短跑批次也是"跑过了"的事实，缺登记会让结果库看起来没跑过
            WriteEnvelope(samples, 0, 0, options, "窗口数不足，趋势判定跳过");
            return;
        }
        int third = samples.Count / 3;
        double firstThird = samples.Take(third).Average(static s => (double)s.Ops);
        double lastThird = samples.Skip(samples.Count - third).Average(static s => (double)s.Ops);
        double throughputDelta = (lastThird - firstThird) / firstThird * 100;
        double wsFirst = samples.Take(third).Average(static s => s.WorkingSetMb);
        double wsLast = samples.Skip(samples.Count - third).Average(static s => s.WorkingSetMb);
        double wsDelta = (wsLast - wsFirst) / wsFirst * 100;

        Log(string.Create(CultureInfo.InvariantCulture,
            $"[stability] 趋势：前1/3 {firstThird:F0} ops/窗口 → 后1/3 {lastThird:F0}（{throughputDelta:+0.0;-0.0}%）· 工作集 {wsFirst:F0}→{wsLast:F0}MB（{wsDelta:+0.0;-0.0}%）"));
        string verdict;
        if (throughputDelta < -20)
        {
            verdict = "⚠ 吞吐衰减超 20%——需排查";
        }
        else if (wsDelta > 30)
        {
            verdict = "⚠ 工作集增长超 30%——疑似泄漏，需排查";
        }
        else
        {
            verdict = "✓ 无衰减迹象（初筛）";
        }
        Log($"[stability] 判定：{verdict}");
        WriteEnvelope(samples, throughputDelta, wsDelta, options, verdict);
    }

    /// <summary>结果库信封（规范 v2 §6）：长稳节的指标进 sections（吞吐衰减与工作集增量是核心判据）。</summary>
    private static void WriteEnvelope(
        List<(int Window, long Ops, double P95Micros, double AllocMb, int Gen0, int Gen1, int Gen2, double WorkingSetMb)> samples,
        double throughputDelta, double wsDelta, StabilityOptions options, string verdict)
    {
        var envelope = new PerfResultEnvelope
        {
            Harness = "benchmarks",
            Version = Environment.GetEnvironmentVariable("PALORM_BENCH_VERSION") ?? "HEAD",
            Label = "stability",
            DetailPath = "（长稳无独立明细产物：窗口样本只打印到控制台）",
            Environment = PerfResultWriter.CaptureEnvironment("PalORM.Benchmarks --stability"),
            Regime = new PerfResultRegime
            {
                ConnectionConfig = BenchmarkConfig.RegimeFileDb,
                SessionLifecycle = "per-request（每 worker 一条会话，窗口间复用）",
                Health = "unknown"
            }
        };

        envelope.Sections.Add(new PerfResultSection
        {
            Kind = "stability",
            Dialect = "sqlite",
            Label = options.Seconds.ToString(CultureInfo.InvariantCulture) + "s",
            Note = verdict,
            Metrics = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["windows"] = samples.Count,
                ["throughputDeltaPercent"] = throughputDelta,
                ["workingSetDeltaPercent"] = wsDelta,
                ["threads"] = options.Threads,
                ["rows"] = options.Rows,
                ["writeRatio"] = options.WriteRatio,
                ["p95MicrosLast"] = samples.Count > 0 ? samples[^1].P95Micros : 0,
                ["workingSetMbLast"] = samples.Count > 0 ? samples[^1].WorkingSetMb : 0
            }
        });

        string? path = PerfResultWriter.Write(envelope);
        Log(path is null
            ? "[stability] 结果库信封写入失败（不影响本次测量）"
            : $"[stability] 结果库信封已写入 {path}");
    }

    private static async Task StabilityWorker(
        DataSession<SqliteProvider> session,
        long[] sampleBuffer,
        long[] sampleCounts,
        int threadIndex,
        StabilityOptions options,
        CancellationToken stop)
    {
#pragma warning disable S2245, CA5394 // 可复现负载用确定性种子 Random；加密强度与基准目标无关
        var random = new Random(42 + threadIndex);
        string quotedId = SqliteProvider.QuoteIdentifier("Id");
        string quotedTable = SqliteProvider.QuoteIdentifier("bench_s1_narrow");
        var stopwatch = new Stopwatch();
#pragma warning disable PALORM005 // 循环体就是"每操作一次数据库调用"的待测负载，不是可合并的 N+1
        while (!stop.IsCancellationRequested)
        {
            long id = random.NextInt64(1, options.Rows + 1);
            bool write = random.NextDouble() < options.WriteRatio;
            stopwatch.Restart();
            if (write)
            {
                // 幂等 SET（不是 qty+1）：累加会让 WAL 无限增长——衰减来自负载自身状态
                // 而非被测系统；稳定性要的是平稳态（规范 §2 确定性种子同纪律）
                await session.ExecuteAsync(FormattableStringFactory.Create(
                    $"UPDATE {quotedTable} SET qty = {1} WHERE {quotedId} = {id}"),
                    CancellationToken.None) // 在飞操作完成后再观察停止信号，保证样本完整
                    .ConfigureAwait(false);
            }
            else
            {
                // step12 形态复核：单键直查改用专用 GetAsync（README 推荐形态；原链式
                // FirstOrDefault 多付查询构建器与列表物化，同口径实测约 +880B/-25~30%）
                _ = await session.GetAsync<BenchNarrow>(id, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            stopwatch.Stop();
            // 环形缓冲定长写入（互锁计数取模）：不分配、无界增长为零
            long count = Interlocked.Increment(ref sampleCounts[threadIndex]);
            sampleBuffer[(int)(count & (SampleCapacity - 1))] = (long)(stopwatch.Elapsed.TotalMilliseconds * 1000);
        }
#pragma warning restore PALORM005
#pragma warning restore S2245, CA5394
    }

    private static void Log(string message) => Console.WriteLine(message);
}
