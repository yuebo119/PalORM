using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using PalORM;
using PalORM.Sqlite;

namespace PalORM.AotPerf;

/// <summary>AOT 生产模式性能夹具的实体（SourceGen 生成 CRUD 快路径，零反射）。</summary>
[Table("perf_row")]
internal sealed partial class PerfRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("value")] public long Value { get; set; }
}

/// <summary>AOT 生产模式性能夹具：与 PerfHub 同口径的 6 个核心操作，输出机器可读 JSON。
/// <para><b>公平性约束</b>：本文件在两分支逐字节相同；TFM 与 AOT 工具链由各自 SDK 决定；
/// 两侧同用 SQLite 文件库、同种子规模、同迭代数、同测量顺序（先读后写，避免累积改变读基数）。</para>
/// <para><b>测量纪律</b>：每项固定预热 + 固定迭代，逐样本记录后取中位；分配取每操作增量。
/// 输出含 runtime / aot / cpuModel，供跨 runner 对比时披露硬件差异。</para></summary>
internal static class Program
{
    private const int SeedRows = 2_000;

    private static async Task<int> Main()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"aotperf-{Environment.ProcessId}.db");
        var options = new DbOptions { ConnectionString = $"Data Source={dbPath}" };
        var results = new List<OpResult>();
        try
        {
            await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(options).ConfigureAwait(false);
            await db.MigrateAsync().ConfigureAwait(false);

            List<PerfRow> seed = new(SeedRows);
            for (int i = 1; i <= SeedRows; i++)
            {
                seed.Add(new PerfRow { Id = i, Name = "row-" + i.ToString(CultureInfo.InvariantCulture), Value = i * 3L });
            }

            await db.BulkInsertAsync(seed).ConfigureAwait(false);

            // 读项在写项之前：写项会改变行数，先测读保证基数恒为 SeedRows。
            results.Add(await MeasureAsync("GetByKey", 200, 20_000, async i =>
            {
                PerfRow? row = await db.GetAsync<PerfRow>((i % SeedRows) + 1).ConfigureAwait(false);
                if (row is null)
                {
                    throw new InvalidOperationException("GetByKey returned null");
                }
            }).ConfigureAwait(false));

            results.Add(await MeasureAsync("Count", 100, 5_000, async _ =>
            {
                long n = await db.CountAsync<PerfRow>().ConfigureAwait(false);
                if (n != SeedRows)
                {
                    throw new InvalidOperationException("Count mismatch");
                }
            }).ConfigureAwait(false));

            results.Add(await MeasureAsync("QueryAll", 20, 200, async _ =>
            {
                List<PerfRow> rows = await db.From<PerfRow>().ToListAsync().ConfigureAwait(false);
                if (rows.Count != SeedRows)
                {
                    throw new InvalidOperationException("QueryAll mismatch");
                }
            }).ConfigureAwait(false));

            results.Add(await MeasureAsync("Update", 100, 2_000, async i =>
            {
                var row = new PerfRow { Id = (i % SeedRows) + 1, Name = "row-updated", Value = i };
                int affected = await db.UpdateAsync(row).ConfigureAwait(false);
                if (affected != 1)
                {
                    throw new InvalidOperationException("Update mismatch");
                }
            }).ConfigureAwait(false));

            results.Add(await MeasureAsync("Insert", 100, 2_000, async i =>
            {
                PerfRow row = await db.InsertAsync(new PerfRow
                {
                    Name = "ins-" + i.ToString(CultureInfo.InvariantCulture),
                    Value = i,
                }).ConfigureAwait(false);
                if (row.Id <= SeedRows)
                {
                    throw new InvalidOperationException("Insert id mismatch");
                }
            }).ConfigureAwait(false));

            results.Add(await MeasureAsync("BulkInsert", 10, 50, async i =>
            {
                List<PerfRow> batch = new(1_000);
                long baseId = 1_000_000L + (i * 1_000L);
                for (int j = 0; j < 1_000; j++)
                {
                    batch.Add(new PerfRow { Id = baseId + j, Name = "bulk", Value = j });
                }

                long n = await db.BulkInsertAsync(batch).ConfigureAwait(false);
                if (n != 1_000)
                {
                    throw new InvalidOperationException("BulkInsert mismatch");
                }
            }).ConfigureAwait(false));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }

        WriteJson(results);
        return 0;
    }

    private static async Task<OpResult> MeasureAsync(string name, int warmup, int iterations, Func<int, Task> action)
    {
        for (int i = 0; i < warmup; i++)
        {
            await action(i).ConfigureAwait(false);
        }

        double[] samples = new double[iterations];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            await action(i).ConfigureAwait(false);
            samples[i] = (Stopwatch.GetTimestamp() - t0) * (1_000_000_000.0 / Stopwatch.Frequency);
        }

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Array.Sort(samples);
        return new OpResult(
            name,
            samples[iterations / 2],
            samples.Average(),
            (allocAfter - allocBefore) / (double)iterations);
    }

    private static void WriteJson(List<OpResult> results)
    {
        using Stream stdout = Console.OpenStandardOutput();
        using var writer = new Utf8JsonWriter(stdout, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("runtime", Environment.Version.ToString());
        writer.WriteString("os", RuntimeInformation.OSDescription);
        writer.WriteString("arch", RuntimeInformation.ProcessArchitecture.ToString());
        writer.WriteBoolean("aot", !RuntimeFeature.IsDynamicCodeSupported);
        writer.WriteNumber("processorCount", Environment.ProcessorCount);
        writer.WriteString("cpuModel", ReadCpuModel());
        writer.WriteStartArray("ops");
        foreach (OpResult r in results)
        {
            writer.WriteStartObject();
            writer.WriteString("name", r.Name);
            writer.WriteNumber("medianNs", Math.Round(r.MedianNs, 1));
            writer.WriteNumber("meanNs", Math.Round(r.MeanNs, 1));
            writer.WriteNumber("allocBytes", Math.Round(r.AllocBytes, 1));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static string ReadCpuModel()
    {
        try
        {
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.Ordinal))
                {
                    int colon = line.IndexOf(':', StringComparison.Ordinal);
                    return colon >= 0 ? line[(colon + 1)..].Trim() : line;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return "unknown";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private readonly record struct OpResult(string Name, double MedianNs, double MeanNs, double AllocBytes);
}
