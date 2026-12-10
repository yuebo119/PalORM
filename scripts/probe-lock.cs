// probe-lock.cs（V01 归档，自 tmp/probe-lock 迁移）
// 探针：SessionOperationState.HasUsableTransaction 的两种实现成本对比。
// A: lock(_sync) { return _tx is not null; }           （现状）
// B: Volatile.Read(_tx) is null ? false : lock fallback（建议）
// 结论已入 .ai/perf-ledger.md：lock 5.18 ns/call，无锁 0.30 ns/call，差 4.89 ns。
//
// 用法: dotnet run --file scripts/probe-lock.cs -- [iterations] [rounds]
//       默认 iterations=10000000 rounds=7（与归档时的原始口径一致）
using System.Diagnostics;

int n = args.Length > 0 && int.TryParse(args[0], out int parsedN) ? parsedN : 10_000_000;
int rounds = args.Length > 1 && int.TryParse(args[1], out int parsedRounds) ? parsedRounds : 7;

var s = new State();

// 预热
for (int i = 0; i < Math.Min(100_000, n); i++) { _ = s.Locked(); _ = s.VolatileFast(); }

var a = new List<double>();
var b = new List<double>();
for (int round = 0; round < rounds; round++)
{
    if (round % 2 == 0)
    {
        a.Add(Time(() => { int x = 0; for (int i = 0; i < n; i++) x += s.Locked(); return x; }));
        b.Add(Time(() => { int x = 0; for (int i = 0; i < n; i++) x += s.VolatileFast(); return x; }));
    }
    else
    {
        b.Add(Time(() => { int x = 0; for (int i = 0; i < n; i++) x += s.VolatileFast(); return x; }));
        a.Add(Time(() => { int x = 0; for (int i = 0; i < n; i++) x += s.Locked(); return x; }));
    }
}

double al = Median(a), bl = Median(b);
Console.WriteLine($"lock 版      : {al:F2} ns/call");
Console.WriteLine($"volatile 版  : {bl:F2} ns/call");
Console.WriteLine($"差值         : {al - bl:F2} ns/call");

double Time(Func<int> body)
{
    var sw = Stopwatch.StartNew();
    int sink = body();
    sw.Stop();
    GC.KeepAlive(sink);
    return sw.Elapsed.TotalNanoseconds / n;
}

static double Median(List<double> values)
{
    var copy = new List<double>(values);
    copy.Sort();
    return copy[copy.Count / 2];
}

file sealed class State
{
    private readonly Lock _sync = new();
    private object? _tx = Init();

    private static object? Init() => null;

    public int Locked()
    {
        lock (_sync)
        {
            return _tx is null ? 0 : 1;
        }
    }

    public int VolatileFast()
    {
        if (Volatile.Read(ref _tx) is null)
            return 0;
        lock (_sync)
        {
            return _tx is null ? 0 : 1;
        }
    }
}
