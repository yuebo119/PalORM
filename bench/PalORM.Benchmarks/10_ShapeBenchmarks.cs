using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Microsoft.Data.Sqlite;
using PalORM;
using PalORM.Sqlite;

namespace PalORM.Benchmarks;

// ═══════════════════════════════════════════════════════════════
// 数据形状敏感性基准——S3 Sparse（null 密度）与 S5 LongText（长文本）。
//
// 维度 5 的覆盖账（报告 12 维总览）：S1/S2 由 PerfHub 覆盖（读/写全操作，
// 三方言 × 两档），S4 二进制由 08_Binary 派生形状覆盖（256B/64KB）。本类补齐
// S3/S5 的读路径物化与参数绑定差异，使维度 5 从「部分」变为「已测」。
//
// 操作选择：只做 GetByKey/GetAll/Insert 三操作。原因——
//  · 形状敏感性主要体现在「读物化按行字节量」与「参数绑定值大小」，三类操作即可覆盖；
//  · Insert 写入主表会增长行数、污染 GetAll 基线，故插入行 id 从 1_000_000 起，
//    由 [IterationCleanup] 在测量外删除（GetAll/GetByKey 期间表恒为 1_000 行）。
// 行数档：1_000（全项目统一档位，S5 单行 2KB 正文，1_000 行内存库约 2MB）。
// ═══════════════════════════════════════════════════════════════

[MemoryDiagnoser]
[SimpleJob(launchCount: BenchmarkConfig.StandardLaunch, warmupCount: BenchmarkConfig.StandardWarmup, iterationCount: BenchmarkConfig.StandardIterations)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[SuppressMessage("Performance", "CA1812", Justification = "BenchmarkDotNet creates instances via reflection.")]
[SuppressMessage("Security", "CA2100", Justification = "Seed data uses compile-time constants.")]
public class ShapeBenchmarks : IAsyncDisposable
{
    /// <summary>行数档（[Params] 让结果库信封的 Tier 标注真实档位——TierOf 读第一个 int 参数）。</summary>
    [Params(1_000)]
    public int Rows { get; set; }

    /// <summary>Insert 基准的 id 起点：与种子行（1..1000）不重叠，Cleanup 按此下界删除。</summary>
    private const long InsertIdFloor = 1_000_000;

    // 单迭代内的调用次数（InvocationCount）：单次操作仅 ~70-450µs，IterationCount=3 时
    // 全迭代窗口不足 1ms，比例噪声足以把 1.0× 推成 2×（门禁假红）。按操作成本分档提高
    // 单迭代采样量，每操作语义与基线同口径（每次调用仍新建连接/会话，结果按操作数折算）。
    private const int GetByKeyInvocationCount = 256;
    private const int GetAllInvocationCount = 16;
    private const int InsertInvocationCount = 128;

    private SqliteConnection? _keeper;
    private readonly DbOptions _options = new() { ConnectionString = BenchmarkConfig.SqliteCs };
    private long _counter;
    private long _insertSeq = InsertIdFloor;

    [GlobalSetup]
    public async Task Setup()
    {
        _keeper = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        await using DataSession<SqliteProvider> session =
            await DataSession<SqliteProvider>.CreateAsync(_options);
        // 唯一权威种子入口（StandardShapes：确定性行内容 + MigrateAsync 建表）
        await StandardShapes.SeedAsync<BenchSparse>(session, Rows);
        await StandardShapes.SeedAsync<BenchText>(session, Rows);
    }

    [IterationCleanup]
    public void CleanupInsertedRows()
    {
        using var cmd = _keeper!.CreateCommand();
        cmd.CommandText =
            "DELETE FROM bench_s3_sparse WHERE id >= 1000000; DELETE FROM bench_s5_text WHERE id >= 1000000";
        cmd.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        if (_keeper is not null) await _keeper.DisposeAsync();
    }

    /// <summary>可空值 → 参数值：null 转 DBNull（ADO 臂可空列绑定）。</summary>
    private static object Db(object? value) => value ?? DBNull.Value;

    private long NextId() => BenchmarkConfig.NextId(ref _counter);
    private long NextInsertId() => Interlocked.Increment(ref _insertSeq);

    // ═══════ S3 Sparse：主键 + 4 可空列，确定性 70% null ═══════

    [InvocationCount(GetByKeyInvocationCount), Benchmark(Baseline = true), BenchmarkCategory("S3-Sparse")]
    public async Task<BenchSparse?> ADO_NET_S3_GetByKey()
    {
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, qty, price, marker FROM bench_s3_sparse WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", NextId());
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return new BenchSparse
        {
            Id = r.GetInt64(0),
            Name = await r.IsDBNullAsync(1).ConfigureAwait(false) ? null : r.GetString(1),
            Qty = await r.IsDBNullAsync(2).ConfigureAwait(false) ? null : r.GetInt32(2),
            Price = await r.IsDBNullAsync(3).ConfigureAwait(false) ? null : r.GetDecimal(3),
            Marker = await r.IsDBNullAsync(4).ConfigureAwait(false) ? null : r.GetInt64(4)
        };
    }

    [InvocationCount(GetByKeyInvocationCount), Benchmark, BenchmarkCategory("S3-Sparse")]
    public async Task<BenchSparse?> PalORM_S3_GetByKey()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        return await db.GetAsync<BenchSparse>(NextId());
    }

    [InvocationCount(GetAllInvocationCount), Benchmark, BenchmarkCategory("S3-Sparse")]
    public async Task<List<BenchSparse>> ADO_NET_S3_GetAll()
    {
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, qty, price, marker FROM bench_s3_sparse";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<BenchSparse>(Rows);
        while (await r.ReadAsync())
        {
            list.Add(new BenchSparse
            {
                Id = r.GetInt64(0),
                Name = await r.IsDBNullAsync(1).ConfigureAwait(false) ? null : r.GetString(1),
                Qty = await r.IsDBNullAsync(2).ConfigureAwait(false) ? null : r.GetInt32(2),
                Price = await r.IsDBNullAsync(3).ConfigureAwait(false) ? null : r.GetDecimal(3),
                Marker = await r.IsDBNullAsync(4).ConfigureAwait(false) ? null : r.GetInt64(4)
            });
        }
        return list;
    }

    [InvocationCount(GetAllInvocationCount), Benchmark, BenchmarkCategory("S3-Sparse")]
    public async Task<List<BenchSparse>> PalORM_S3_GetAll()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        return await db.From<BenchSparse>().ToListAsync();
    }

    [InvocationCount(InsertInvocationCount), Benchmark, BenchmarkCategory("S3-Sparse")]
    public async Task<int> ADO_NET_S3_Insert()
    {
        long id = NextInsertId();
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        // 与 PalORM 臂同形：确定性 70% null 的稀疏行（id 落在 InsertIdFloor 以上）
        BenchSparse row = BenchSparse.Seed(id - 1);
        cmd.CommandText = "INSERT INTO bench_s3_sparse (id, name, qty, price, marker) VALUES (@id, @name, @qty, @price, @marker)";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@name", Db(row.Name));
        cmd.Parameters.AddWithValue("@qty", Db(row.Qty));
        cmd.Parameters.AddWithValue("@price", Db(row.Price));
        cmd.Parameters.AddWithValue("@marker", Db(row.Marker));
        return await cmd.ExecuteNonQueryAsync();
    }

    [InvocationCount(InsertInvocationCount), Benchmark, BenchmarkCategory("S3-Sparse")]
    public async Task<int> PalORM_S3_Insert()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        long id = NextInsertId();
        _ = await db.InsertAsync(BenchSparse.Seed(id - 1)).ConfigureAwait(false);
        return 1;
    }

    // ═══════ S5 LongText：主键 + 64 字符摘要 + 2000 字符正文 ═══════

    [InvocationCount(GetByKeyInvocationCount), Benchmark(Baseline = true), BenchmarkCategory("S5-Text")]
    public async Task<BenchText?> ADO_NET_S5_GetByKey()
    {
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, summary, body FROM bench_s5_text WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", NextId());
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return new BenchText { Id = r.GetInt64(0), Summary = r.GetString(1), Body = r.GetString(2) };
    }

    [InvocationCount(GetByKeyInvocationCount), Benchmark, BenchmarkCategory("S5-Text")]
    public async Task<BenchText?> PalORM_S5_GetByKey()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        return await db.GetAsync<BenchText>(NextId());
    }

    [InvocationCount(GetAllInvocationCount), Benchmark, BenchmarkCategory("S5-Text")]
    public async Task<List<BenchText>> ADO_NET_S5_GetAll()
    {
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, summary, body FROM bench_s5_text";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<BenchText>(Rows);
        while (await r.ReadAsync())
        {
            list.Add(new BenchText { Id = r.GetInt64(0), Summary = r.GetString(1), Body = r.GetString(2) });
        }
        return list;
    }

    [InvocationCount(GetAllInvocationCount), Benchmark, BenchmarkCategory("S5-Text")]
    public async Task<List<BenchText>> PalORM_S5_GetAll()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        return await db.From<BenchText>().ToListAsync();
    }

    [InvocationCount(InsertInvocationCount), Benchmark, BenchmarkCategory("S5-Text")]
    public async Task<int> ADO_NET_S5_Insert()
    {
        long id = NextInsertId();
        // 与 StandardShapes.BenchText.Seed 同构的长文本行（Insert 臂测长文本绑定成本）
        BenchText row = BenchText.Seed(id - 1);
        using var c = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO bench_s5_text (id, summary, body) VALUES (@id, @summary, @body)";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@summary", row.Summary);
        cmd.Parameters.AddWithValue("@body", row.Body);
        return await cmd.ExecuteNonQueryAsync();
    }

    [InvocationCount(InsertInvocationCount), Benchmark, BenchmarkCategory("S5-Text")]
    public async Task<int> PalORM_S5_Insert()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        long id = NextInsertId();
        _ = await db.InsertAsync(BenchText.Seed(id - 1)).ConfigureAwait(false);
        return 1;
    }
}
