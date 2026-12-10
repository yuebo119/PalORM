// BulkProductProbe（V01 归档，自 tmp/probe-bulk-real 迁移）
// 对照探针：产品 BulkInsertAsync（RowPreparedBulkInsert）vs 官方形态手写循环。
// 同会话、同连接、同事务（自开）、同 5 列参数池、同 SQL 文本。
// 结论已入 .ai/perf-ledger.md：分配逐字节相同（775.0 B/行），固定开销 50µs/次，
// 产品/手写比值 1.06~1.70 漂移，归因需 ETW——无产品侧可优化项。
//
// 用法: dotnet run --project bench/crossbench/BulkProductProbe -c Release -- [rows] [rounds]
//       默认 rows=20000 rounds=7（与归档时的原始口径一致）
using System.Data.Common;
using System.Diagnostics;
using PalORM;
using PalORM.Sqlite;

int rows = args.Length > 0 && int.TryParse(args[0], out int parsedRows) ? parsedRows : 20_000;
int rounds = args.Length > 1 && int.TryParse(args[1], out int parsedRounds) ? parsedRounds : 7;

var data = new Row[rows];
for (int i = 0; i < rows; i++)
    data[i] = new Row { Id = i + 1, Name = "name-" + i, Qty = i % 97, Price = i * 1.25m, Marker = i * 3L };

string dbPath = Path.Combine(Path.GetTempPath(), "palorm-bulk-real-" + Guid.NewGuid().ToString("N") + ".db");
var options = new DbOptions
{
    ConnectionString = "Data Source=" + dbPath,
    MaxRetries = 0,
    CircuitBreakerThreshold = 0,
};

await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(options);
await session.MigrateAsync();

if (Environment.GetEnvironmentVariable("PROBE_PRODUCT_ONLY") == "1")
{
    for (int i = 0; i < 400; i++)
    {
        await ClearAsync();
        await session.BulkInsertAsync(data);
    }
    Console.WriteLine("product-only done");
    return;
}

const string InsertSql = "INSERT INTO \"Row\" (\"Id\",\"Name\",\"Qty\",\"Price\",\"Marker\") VALUES (@p0,@p1,@p2,@p3,@p4)";

var product = new List<double>();
var productAlloc = new List<long>();
var hand = new List<double>();
var handAlloc = new List<long>();

for (int round = 0; round < rounds + 1; round++)
{
    if (round % 2 == 0)
    {
        await RunProductAsync();
        await RunHandAsync();
    }
    else
    {
        await RunHandAsync();
        await RunProductAsync();
    }
    if (round == 0)
    {
        product.Clear();
        hand.Clear();
        productAlloc.Clear();
        handAlloc.Clear();
    }
}

Console.WriteLine($"rows={rows} rounds={rounds} (median µs total / ns per row)");
double pm = Median(product), hm = Median(hand);
Console.WriteLine($"product BulkInsertAsync : {pm:F0} µs  ({pm * 1000 / rows:F0} ns/row)");
Console.WriteLine($"handwritten loop        : {hm:F0} µs  ({hm * 1000 / rows:F0} ns/row)");
Console.WriteLine($"product / hand          : {pm / hm:F3}x");

// 固定开销探针：同会话下用 1 行数据调用，测每次 BulkInsertAsync 的一次性成本
var oneRow = new[] { data[0] };
double fixedSum = 0;
for (int i = 0; i < 5; i++)
{
    await ClearAsync();
    var swFix = Stopwatch.StartNew();
    await session.BulkInsertAsync(oneRow);
    swFix.Stop();
    if (i > 0) fixedSum += swFix.Elapsed.TotalMicroseconds;
}
Console.WriteLine($"product fixed overhead (1 row, avg of 4): {fixedSum / 4:F0} µs/call");

// 反射检查：注册表中的 CrudMetadata 是否携带 BindInsertValues（池化路径前提）
{
    var asm = typeof(DataSession<SqliteProvider>).Assembly;
    var runtime = asm.GetType("PalORM.PalORM_Runtime")!;
    var prop = runtime.GetProperty("CrudMetadatas", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
    var dict = prop.GetValue(null)!;
    var tryGet = dict.GetType().GetMethod("TryGetValue", new[] { typeof(Type), typeof(PalORM.CrudMetadata).MakeByRefType() })!;
    object?[] reflArgs = { typeof(Row), null };
    bool ok = (bool)tryGet.Invoke(dict, reflArgs)!;
    var md = (PalORM.CrudMetadata)reflArgs[1]!;
    Console.WriteLine($"registry TryGetValue={ok} BindInsertValues={(md.BindInsertValues is null ? "NULL" : "present")} InitInsertParameters={(md.InitInsertParameters is null ? "NULL" : "present")}");

    var rpType = asm.GetType("PalORM.RowPreparedBulkInsert")!;
    var cacheField = rpType.GetField("SingleRowSqlCache", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
    var cacheObj = cacheField.GetValue(null)!;
    var enumObj = ((System.Collections.IEnumerable)cacheObj).GetEnumerator();
    while (enumObj.MoveNext())
    {
        var kv = enumObj.Current!;
        var valProp = kv.GetType().GetProperty("Value")!;
        Console.WriteLine("product SQL: " + valProp.GetValue(kv));
    }
}

Action<DbParameter[], object, int> replicaBinder = static (pool, obj, off) =>
{
    Row row = (Row)obj;
    pool[off + 0].Value = (object)row.Id;
    pool[off + 1].Value = (object)row.Name;
    pool[off + 2].Value = (object)row.Qty;
    pool[off + 3].Value = (object)row.Price;
    pool[off + 4].Value = (object)row.Marker;
};

async Task RunReplicaAsync(IReadOnlyList<Row> entities)
{
    await using DbTransaction tx = await session.BeginTransactionAsync();
    DbConnection conn = session.GetRawConnection();
    await using DbCommand cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandTimeout = 30;
    cmd.CommandText = InsertSql;
    var pool = new DbParameter[5];
    for (int i = 0; i < 5; i++)
    {
        DbParameter p = cmd.CreateParameter();
        p.ParameterName = "@p" + i;
        cmd.Parameters.Add(p);
        pool[i] = p;
    }
    pool[0].DbType = System.Data.DbType.Int64;
    pool[1].DbType = System.Data.DbType.String;
    pool[2].DbType = System.Data.DbType.Int32;
    pool[3].DbType = System.Data.DbType.Decimal;
    pool[4].DbType = System.Data.DbType.Int64;
    long total = 0;
    foreach (Row entity in entities)
    {
        replicaBinder(pool, entity, 0);
        total += await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }
    await tx.CommitAsync();
    if (total != entities.Count) throw new InvalidOperationException("replica mismatch");
}

// 复刻产品循环（foreach + 委托 + normalize?）对照手写 for 循环
var replica = new List<double>();
for (int round = 0; round < rounds + 1; round++)
{
    await ClearAsync();
    long a0r = GC.GetAllocatedBytesForCurrentThread();
    var swR = Stopwatch.StartNew();
    await RunReplicaAsync(data);
    swR.Stop();
    _ = a0r;
    replica.Add(swR.Elapsed.TotalMicroseconds);
    if (round == 0) replica.Clear();
}
Console.WriteLine($"replica product loop    : {Median(replica):F0} µs  ({Median(replica) * 1000 / rows:F0} ns/row)");


Console.WriteLine($"product alloc           : {MedianLong(productAlloc)} B  ({MedianLong(productAlloc) / rows:F1} B/row)");
Console.WriteLine($"hand alloc              : {MedianLong(handAlloc)} B  ({MedianLong(handAlloc) / rows:F1} B/row)");

try { File.Delete(dbPath); } catch { }

async Task RunProductAsync()
{
    await ClearAsync();
    long a0 = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    long n = await session.BulkInsertAsync(data);
    sw.Stop();
    if (n != rows) throw new InvalidOperationException($"product inserted {n}");
    product.Add(sw.Elapsed.TotalMicroseconds);
    productAlloc.Add(GC.GetAllocatedBytesForCurrentThread() - a0);
}

async Task RunHandAsync()
{
    await ClearAsync();
    long a0 = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    await using (DbTransaction tx = await session.BeginTransactionAsync())
    {
        DbConnection conn = session.GetRawConnection();
        await using DbCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = InsertSql;
        var pool = new DbParameter[5];
        for (int i = 0; i < 5; i++)
        {
            DbParameter p = cmd.CreateParameter();
            p.ParameterName = "@p" + i;
            cmd.Parameters.Add(p);
            pool[i] = p;
        }
        for (int i = 0; i < data.Length; i++)
        {
            Row row = data[i];
            pool[0].Value = (object)row.Id;
            pool[1].Value = (object)row.Name;
            pool[2].Value = (object)row.Qty;
            pool[3].Value = (object)row.Price;
            pool[4].Value = (object)row.Marker;
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
    sw.Stop();
    hand.Add(sw.Elapsed.TotalMicroseconds);
    handAlloc.Add(GC.GetAllocatedBytesForCurrentThread() - a0);
}

async Task ClearAsync()
{
    await using DbCommand del = session.GetRawConnection().CreateCommand();
    del.CommandText = "DELETE FROM \"Row\"";
    await del.ExecuteNonQueryAsync();
}

static long MedianLong(List<long> values)
{
    var copy = new List<long>(values);
    copy.Sort();
    return copy[copy.Count / 2];
}

static double Median(List<double> values)
{
    var copy = new List<double>(values);
    copy.Sort();
    int mid = copy.Count / 2;
    return copy.Count % 2 == 0 ? (copy[mid - 1] + copy[mid]) / 2 : copy[mid];
}

[Table("Row")]
public sealed class Row
{
    [Key(AutoIncrement = false)]
    [Column("Id")]
    public long Id { get; set; }

    [Column("Name")]
    public string Name { get; set; } = "";

    [Column("Qty")]
    public int Qty { get; set; }

    [Column("Price")]
    public decimal Price { get; set; }

    [Column("Marker")]
    public long Marker { get; set; }
}
