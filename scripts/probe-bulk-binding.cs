// probe-bulk-binding.cs（V01 归档，自 tmp/probe-bulk-20261209 迁移）
// 探针：隔离 SQLite 行预编译批量插入中「委托间接层」与「内联赋值」的每行成本差。
// 与 PerfHub ADO 臂 / 产品 RowPreparedBulkInsert 同形态，只改绑定方式。
// 结论已入 .ai/perf-ledger.md：委托层 +2.5%（1213.5 → 1244.2 ns/行），归一空检查 +0.4%。
//
// 用法: dotnet run --file scripts/probe-bulk-binding.cs -- [rows] [rounds]
//       默认 rows=20000 rounds=7（与归档时的原始口径一致）
#:property ManagePackageVersionsCentrally=false
#:package Microsoft.Data.Sqlite@11.0.0

using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

int rows = args.Length > 0 && int.TryParse(args[0], out int r) ? r : 20_000;
int rounds = args.Length > 1 && int.TryParse(args[1], out int n) ? n : 7;

// 与 PerfHub Dataset 同列型：Id long, Name string, Qty int, Price decimal, Marker long
var data = new S1Row[rows];
for (int i = 0; i < data.Length; i++)
    data[i] = new S1Row { Id = i + 1, Name = "name-" + i, Qty = i % 97, Price = i * 1.25m, Marker = i * 3L };

string dbPath = Path.Combine(Path.GetTempPath(), "palorm-probe-" + Guid.NewGuid().ToString("N") + ".db");
string cs = "Data Source=" + dbPath;

using var keeper = new SqliteConnection(cs);
keeper.Open();
using (var mk = keeper.CreateCommand())
{
    mk.CommandText = "CREATE TABLE \"Probe\" (\"Id\" INTEGER PRIMARY KEY, \"Name\" TEXT NOT NULL, \"Qty\" INTEGER NOT NULL, \"Price\" TEXT NOT NULL, \"Marker\" INTEGER NOT NULL)";
    mk.ExecuteNonQuery();
}

const string Sql = "INSERT INTO \"Probe\" (\"Id\",\"Name\",\"Qty\",\"Price\",\"Marker\") VALUES (@p0,@p1,@p2,@p3,@p4)";

var inlineNs = new List<double>();
var delegateNs = new List<double>();
var delegateNormNs = new List<double>();

Action<DbParameter[], object, int> binder = static (pool, entity, off) =>
{
    S1Row row = (S1Row)entity;
    pool[off + 0].Value = (object)row.Id;
    pool[off + 1].Value = (object)row.Name;
    pool[off + 2].Value = (object)row.Qty;
    pool[off + 3].Value = (object)row.Price;
    pool[off + 4].Value = (object)row.Marker;
};

Action<DbConnection, DbTransaction, string, int[]>? noopNormalize = null; // 占位，保持臂间对称

for (int round = 0; round < rounds + 1; round++)
{
    // 交替顺序：偶数轮 ABC，奇数轮 CBA
    if (round % 2 == 0)
    {
        Run(inlineNs, InlineArm);
        Run(delegateNs, DelegateArm);
        Run(delegateNormNs, DelegateNormArm);
    }
    else
    {
        Run(delegateNormNs, DelegateNormArm);
        Run(delegateNs, DelegateArm);
        Run(inlineNs, InlineArm);
    }
    if (round == 0)
    {
        inlineNs.Clear(); delegateNs.Clear(); delegateNormNs.Clear(); // 预热轮不入样
    }
}

Console.WriteLine($"rows={rows} rounds={rounds} (median ns/row)");
Console.WriteLine($"inline       : {Median(inlineNs):F1} ns/row");
Console.WriteLine($"delegate     : {Median(delegateNs):F1} ns/row  (+{(Median(delegateNs) / Median(inlineNs) - 1) * 100:F2}%)");
Console.WriteLine($"delegate+norm: {Median(delegateNormNs):F1} ns/row  (+{(Median(delegateNormNs) / Median(inlineNs) - 1) * 100:F2}%)");

void Run(List<double> sink, Action<SqliteConnection, SqliteTransaction, S1Row[], int> body)
{
    SqliteConnection conn = keeper;
    using (var del = conn.CreateCommand()) { del.CommandText = "DELETE FROM \"Probe\""; del.ExecuteNonQuery(); }
    using var tx = conn.BeginTransaction();
    var sw = Stopwatch.StartNew();
    body(conn, tx, data, rows);
    sw.Stop();
    tx.Commit();
    sink.Add(sw.Elapsed.TotalNanoseconds / rows);
}

void InlineArm(SqliteConnection conn, SqliteTransaction tx, S1Row[] rows, int count)
{
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = Sql;
    var pool = new DbParameter[5];
    for (int i = 0; i < 5; i++)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "@p" + i;
        cmd.Parameters.Add(p);
        pool[i] = p;
    }
    for (int i = 0; i < count; i++)
    {
        S1Row row = rows[i];
        pool[0].Value = (object)row.Id;
        pool[1].Value = (object)row.Name;
        pool[2].Value = (object)row.Qty;
        pool[3].Value = (object)row.Price;
        pool[4].Value = (object)row.Marker;
        cmd.ExecuteNonQuery();
    }
}

void DelegateArm(SqliteConnection conn, SqliteTransaction tx, S1Row[] rows, int count)
{
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = Sql;
    var pool = new DbParameter[5];
    for (int i = 0; i < 5; i++)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "@p" + i;
        cmd.Parameters.Add(p);
        pool[i] = p;
    }
    for (int i = 0; i < count; i++)
    {
        binder(pool, rows[i], 0);
        cmd.ExecuteNonQuery();
    }
}

void DelegateNormArm(SqliteConnection conn, SqliteTransaction tx, S1Row[] rows, int count)
{
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = Sql;
    var pool = new DbParameter[5];
    for (int i = 0; i < 5; i++)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "@p" + i;
        cmd.Parameters.Add(p);
        pool[i] = p;
    }
    for (int i = 0; i < count; i++)
    {
        binder(pool, rows[i], 0);
        noopNormalize?.Invoke(conn, tx, Sql, null!);  // 模拟 RowPrepared 的 normalizeParameters?.Invoke
        cmd.ExecuteNonQuery();
    }
}

static double Median(List<double> values)
{
    var copy = new List<double>(values);
    copy.Sort();
    int mid = copy.Count / 2;
    return copy.Count % 2 == 0 ? (copy[mid - 1] + copy[mid]) / 2 : copy[mid];
}

file sealed class S1Row
{
    public long Id;
    public string Name = "";
    public int Qty;
    public decimal Price;
    public long Marker;
}
