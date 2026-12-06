using System.Text;
using BenchmarkDotNet.Attributes;
using PalORM;
using PalORM.Sqlite;

namespace PalORM.Benchmarks;

// ═══════════════════════════════════════════════════════════════
// SQL 构建（零 I/O）
// v5.0 基准体系重构：拆自原 SqliteBenchmarks 之外的 SqlBuildBenchmarks（独立类）
// ═══════════════════════════════════════════════════════════════

[MemoryDiagnoser]
// P0 修复：SqlBuild 是 nanosecond 级，原 3/5/10 在慢机上 Error/Mean 达 14%。
// 提升至 5/10/15 严格配置 + Throughput 模式（多次调用取均值降低单次抖动）。
[SimpleJob(launchCount: BenchmarkConfig.PrecisionLaunch,
           warmupCount: BenchmarkConfig.PrecisionWarmup,
           iterationCount: BenchmarkConfig.PrecisionIterations,
           invocationCount: BenchmarkConfig.PrecisionInvocations)]
public class SqlBuildBenchmarks
{
    private DataSession<SqliteProvider>? _db;
    private QueryBuilder<BenchOrder> _simpleBuilder;
    private QueryBuilder<BenchOrder> _complexBuilder;

    [GlobalSetup]
    public async Task Setup()
    {
        _db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions { ConnectionString = "Data Source=:memory:" });
        _simpleBuilder = _db.From<BenchOrder>();
        _complexBuilder = _db.From<BenchOrder>()
            .Where($"status = {"active"}")
            .OrderBy(o => o.id, descending: true)
            .Take(100)
            .Skip(10);
    }

    [Benchmark(Baseline = true)]
    public string StringBuilder_BuildSql()
    {
        var sb = new StringBuilder(256);
        sb.Append("SELECT \"bench_orders\".\"id\", \"bench_orders\".\"status\", \"bench_orders\".\"total\", \"bench_orders\".\"created_at\" ");
        sb.Append("FROM \"bench_orders\" ");
        sb.Append("WHERE \"bench_orders\".\"status\" = @p0 ");
        sb.Append("ORDER BY \"bench_orders\".\"id\" DESC ");
        sb.Append("LIMIT 100 OFFSET 10 ");
        return sb.ToString().TrimEnd();
    }

    [Benchmark]
    public string PalORM_BuildSql_Simple()
        => _simpleBuilder.ToSql();

    [Benchmark]
    public string PalORM_BuildSql_Complex()
        => _complexBuilder.ToSql();

    // P-04（2026-12-04）：段级快路径专项。直接调 Format 绕过 ShapeCache——ToSql 路径
    // 在形状缓存命中后不再进 Format，测不到段级快路径本身的收益/退化。
    private const string FormatLongColumnsSql =
        "SELECT col_01, col_02, col_03, col_04, col_05, col_06, col_07, col_08, col_09, col_10, " +
        "col_11, col_12, col_13, col_14, col_15, col_16, col_17, col_18, col_19, col_20, " +
        "col_21, col_22, col_23, col_24, col_25, col_26, col_27, col_28, col_29, col_30 " +
        "FROM big_table WHERE alpha = {0} AND beta = {1}";

    [Benchmark]
    public string PalORM_Format_LongColumns()
        => FormattableSqlFormatter.Format(FormatLongColumnsSql, 0, 2);
}
