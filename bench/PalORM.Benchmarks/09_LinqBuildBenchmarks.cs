using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Microsoft.Data.Sqlite;
using PalORM;
using PalORM.Sqlite;

namespace PalORM.Benchmarks;

// ═══════════════════════════════════════════════════════════════
// 查询构建与 LINQ 管线微基准（2026-10-31 极致性能轮）
//
// 目的：把「From<T> 构建 / Where / OrderBy / 执行」的每查询固定成本
// 拆成可复现的 BDN 条目，用于后续字符串重载、链上哈希、延迟文本、
// 单租约与健康路径扁平化的 A/B 判据。
//
// 口径：shared-cache 内存库（BenchmarkConfig.SqliteCs），SeedRows 种子行；
// Build 组只构 builder 不执行，Query 组执行单行查询，Session 组对比
// per-op 会话与 DataSessionPool 租还。
// ═══════════════════════════════════════════════════════════════

[MemoryDiagnoser]
[SimpleJob(launchCount: BenchmarkConfig.FastLaunch,
           warmupCount: BenchmarkConfig.FastWarmup,
           iterationCount: BenchmarkConfig.FastIterations)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[SuppressMessage("Performance", "CA1812", Justification = "BenchmarkDotNet creates instances via reflection.")]
[SuppressMessage("Security", "CA2100", Justification = "Seed data uses compile-time constants.")]
public class LinqBuildBenchmarks : IAsyncDisposable
{
    private SqliteConnection? _keeper;
    private DataSession<SqliteProvider>? _db;
    private DataSession<SqliteProvider>? _dbSyncRowRead;
    private DataSessionPool<SqliteProvider>? _pool;
    private CompiledQuery<BenchOrder, SqliteProvider>? _plan;
    private readonly object?[] _compiledArgs = [1L];
    private readonly DbOptions _options = new() { ConnectionString = BenchmarkConfig.SqliteCs };

    [GlobalSetup]
    public async Task Setup()
    {
        _keeper = BenchmarkConfig.OpenSqlite(BenchmarkConfig.SqliteCs);
        await BenchmarkConfig.SeedSqliteAsync(_keeper);
        _db = await DataSession<SqliteProvider>.CreateAsync(_options);
        // M07：同步行读开关的开启态会话（同连接串，只有 UseSynchronousRowRead 不同）
        _dbSyncRowRead = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = BenchmarkConfig.SqliteCs, UseSynchronousRowRead = true });
        _pool = DataSessionPool<SqliteProvider>.Create(_options, maxIdleSize: 2);
        _plan = _db.Compile<BenchOrder>(
            "SELECT id, status, total, created_at FROM bench_orders WHERE id = @p0", "@p0");
    }

    public async ValueTask DisposeAsync()
    {
        _plan?.Dispose();
        if (_dbSyncRowRead is not null) await _dbSyncRowRead.DisposeAsync();
        if (_db is not null) await _db.DisposeAsync();
        if (_pool is not null) await _pool.DisposeAsync();
        if (_keeper is not null) await _keeper.DisposeAsync();
    }

    // ─── 构建链（不触库）───────────────────────────────────────

    [Benchmark(Baseline = true), BenchmarkCategory("Build")]
    public void From_Only()
    {
        var builder = _db!.From<BenchOrder>();
        GC.KeepAlive(builder);
    }

    [Benchmark, BenchmarkCategory("Build")]
    public void From_Where()
    {
        var builder = _db!.From<BenchOrder>().Where($"id = {1}");
        GC.KeepAlive(builder);
    }

    [Benchmark, BenchmarkCategory("Build")]
    public void From_Where_OrderBy_Expression()
    {
        var builder = _db!.From<BenchOrder>().Where($"id = {1}").OrderBy(o => o.id);
        GC.KeepAlive(builder);
    }

    [Benchmark, BenchmarkCategory("Build")]
    public void From_Where_OrderBy_String()
    {
        var builder = _db!.From<BenchOrder>().Where($"id = {1}").OrderBy("id");
        GC.KeepAlive(builder);
    }

    // ─── 执行（单行）──────────────────────────────────────────

    [Benchmark(Baseline = true), BenchmarkCategory("Query")]
    public async Task<BenchOrder?> GetAsync_One()
        => await _db!.GetAsync<BenchOrder>(1);

    [Benchmark, BenchmarkCategory("Query")]
    public async Task<List<BenchOrder>> ToList_Where()
        => await _db!.From<BenchOrder>().Where($"id = {1}").ToListAsync();

    [Benchmark, BenchmarkCategory("Query")]
    public async Task<List<BenchOrder>> ToList_Where_OrderBy()
        => await _db!.From<BenchOrder>().Where($"id = {1}").OrderBy(o => o.id).Take(10).ToListAsync();

    [Benchmark, BenchmarkCategory("Query")]
    public async Task<List<BenchOrder>> Compiled_ToList_Where()
        => await _plan!.ExecuteAsync(_compiledArgs);

    // ─── 会话生命周期（同一查询，两种会话形态）──────────────────

    [Benchmark(Baseline = true), BenchmarkCategory("Session")]
    public async Task<BenchOrder?> PerOp_GetAsync()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(_options);
        return await db.GetAsync<BenchOrder>(1);
    }

    [Benchmark, BenchmarkCategory("Session")]
    public async Task<BenchOrder?> Pooled_GetAsync()
    {
        await using var db = await _pool!.RentAsync();
        return await db.GetAsync<BenchOrder>(1);
    }

    // ─── M07（2026-12-12 全量重读审计测量 7）：四个执行开关的开/关对照 ──────
    // 口径：同一单行查询形态；每个 Category 内 ADO 手写命令是对照实现（Baseline），
    // 开关开/关各一条——开与关的差值即该开关的每查询成本，与 ADO 的差值即产品税。
    // 同步行读、查询管道、读连接路由、编译查询此前没有成对/对照测量（测量 7）。

    [Benchmark(Baseline = true), BenchmarkCategory("Switch-SyncRowRead")]
    public async Task<long?> Ado_ReadOne_SyncRowRead()
        => await AdoReadOneAsync();

    [Benchmark, BenchmarkCategory("Switch-SyncRowRead")]
    public async Task<BenchOrder?> PalORM_SyncRowRead_On()
        => await _dbSyncRowRead!.GetAsync<BenchOrder>(1);

    [Benchmark, BenchmarkCategory("Switch-SyncRowRead")]
    public async Task<BenchOrder?> PalORM_SyncRowRead_Off()
        => await _db!.GetAsync<BenchOrder>(1);

    [Benchmark(Baseline = true), BenchmarkCategory("Switch-Pipeline")]
    public async Task<long?> Ado_ReadOne_Pipeline()
        => await AdoReadOneAsync();

    [Benchmark, BenchmarkCategory("Switch-Pipeline")]
    public async Task<BenchOrder?> PalORM_Pipeline_On()
    {
        using QueryPipeline<SqliteProvider> pipeline = _db!.CreatePipeline();
        PipelineFirst<BenchOrder, SqliteProvider> query =
            pipeline.QueryFirst(_db.From<BenchOrder>().Where($"id = {1}"));
        await pipeline.ExecuteAsync();
        return query.Value;
    }

    [Benchmark, BenchmarkCategory("Switch-Pipeline")]
    public async Task<BenchOrder?> PalORM_Pipeline_Off()
        => await _db!.From<BenchOrder>().Where($"id = {1}").FirstOrDefaultAsync();

    [Benchmark(Baseline = true), BenchmarkCategory("Switch-ReadRoute")]
    public async Task<long?> Ado_ReadOne_ReadRoute()
        => await AdoReadOneAsync();

    [Benchmark, BenchmarkCategory("Switch-ReadRoute")]
    public async Task<BenchOrder?> PalORM_ForRead_On()
        => await _db!.From<BenchOrder>().Where($"id = {1}").ForRead().FirstOrDefaultAsync();

    [Benchmark, BenchmarkCategory("Switch-ReadRoute")]
    public async Task<BenchOrder?> PalORM_ForRead_Off()
        => await _db!.From<BenchOrder>().Where($"id = {1}").FirstOrDefaultAsync();

    [Benchmark(Baseline = true), BenchmarkCategory("Switch-CompiledQuery")]
    public async Task<long?> Ado_ReadOne_Compiled()
        => await AdoReadOneAsync();

    [Benchmark, BenchmarkCategory("Switch-CompiledQuery")]
    public async Task<List<BenchOrder>> PalORM_CompiledQuery()
        => await _plan!.ExecuteAsync(_compiledArgs);

    [Benchmark, BenchmarkCategory("Switch-CompiledQuery")]
    public async Task<List<BenchOrder>> PalORM_AdHocQuery()
        => await _db!.From<BenchOrder>().Where($"id = {1}").ToListAsync();

    /// <summary>四个开关 Category 的 ADO 对照——同一手写单行查询。</summary>
    private async Task<long?> AdoReadOneAsync()
    {
        await using SqliteCommand cmd = _keeper!.CreateCommand();
        cmd.CommandText = "SELECT id FROM bench_orders WHERE id = 1";
        return (long?)await cmd.ExecuteScalarAsync();
    }
}
