// run-adversarial.cs — 对抗测试聚合入口（2026-12-08）
// 目的：三套对抗测试散在三个项目（按执行环境分层），记三条命令容易漏跑。本脚本按
// 「SourceGen → Core → Integration」顺序串行执行，输出逐套耗时与退出码，任一红即 exit 1。
// 默认 Integration 走 SQLite-only 通道（--treenode-filter 排除 ExternalDatabase，不需要容器）；
// --with-external 跑 PG/MySQL 全量（需真库，CI 用该形态）。
// 用法：dotnet run --file scripts/run-adversarial.cs [-- --with-external] [--configuration Release]
// 退出码：0=全绿；1=有套件失败；2=用法错。
using System.Diagnostics;
using System.Globalization;
using System.Text;

Console.OutputEncoding = new UTF8Encoding(false);

bool withExternal = false;
string configuration = "Debug";
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--with-external":
            withExternal = true;
            break;
        case "--configuration" when i + 1 < args.Length:
            configuration = args[++i];
            break;
        case "--help" or "-h":
            Console.WriteLine("用法：dotnet run --file scripts/run-adversarial.cs [-- --with-external] [--configuration Release]");
            return 0;
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}（可用：--with-external / --configuration <Debug|Release>）");
            return 2;
    }
}

string root = FindRepoRoot();
string sqliteOnlyFilter = "/*/*/*/*[Category!=ExternalDatabase]";
(string Name, string Project, string? Filter)[] suites =
[
    ("SourceGen（词法矩阵 / fuzz / 诊断覆盖 / 对抗）", "test/PalORM.SourceGen.Tests", null),
    ("Core（边界 / 护栏 / 并发 / 故障注入）", "test/PalORM.Core.Tests", null),
    (withExternal
        ? "Integration（真库全量：PG + MySQL + SQLite）"
        : "Integration（SQLite-only；加 --with-external 跑真库全量）",
        "test/PalORM.Integration.Tests",
        withExternal ? null : sqliteOnlyFilter),
];

Console.WriteLine("═══════ 对抗测试聚合入口 ═══════");
Console.WriteLine($"配置：{configuration}　Integration：{(withExternal ? "真库全量" : "SQLite-only")}");
Console.WriteLine();

var results = new List<(string Name, int ExitCode, double Seconds)>();
foreach ((string name, string project, string? filter) in suites)
{
    Console.WriteLine($"▶ {name}");
    var clock = Stopwatch.StartNew();
    int exitCode = RunSuite(root, project, configuration, filter, out string failure);
    clock.Stop();
    results.Add((name, exitCode, clock.Elapsed.TotalSeconds));
    string status = exitCode == 0 ? "PASS" : "FAIL";
    Console.WriteLine($"  {status}　{clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s"
        + (exitCode == 0 ? "" : $"　{failure}"));
    Console.WriteLine();
}

Console.WriteLine("═══════ 汇总 ═══════");
foreach ((string name, int exitCode, double seconds) in results)
{
    Console.WriteLine($"{(exitCode == 0 ? "PASS" : "FAIL")}　{seconds.ToString("0.0", CultureInfo.InvariantCulture),7}s　{name}");
}

int failed = results.Count(static result => result.ExitCode != 0);
Console.WriteLine(failed == 0
    ? "全部套件通过"
    : $"{failed} 套件失败（退出码非 0；详情见上方各套件输出）");
return failed == 0 ? 0 : 1;

static int RunSuite(string root, string project, string configuration, string? filter, out string failure)
{
    failure = "";
    var psi = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = root,
        UseShellExecute = false,
    };
    psi.ArgumentList.Add("run");
    psi.ArgumentList.Add("--project");
    psi.ArgumentList.Add(project);
    psi.ArgumentList.Add("-c");
    psi.ArgumentList.Add(configuration);
    if (filter is not null)
    {
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("--treenode-filter");
        psi.ArgumentList.Add(filter);
    }

    using Process? process = Process.Start(psi);
    if (process is null)
    {
        failure = "无法启动 dotnet";
        return -1;
    }
    // 30 分钟上限：挂死的测试不应让聚合入口无限等待（真库慢用例也在分钟级）。
    if (!process.WaitForExit(TimeSpan.FromMinutes(30)))
    {
        process.Kill(entireProcessTree: true);
        failure = "超时（30 分钟）";
        return -1;
    }
    if (process.ExitCode != 0) failure = $"退出码 {process.ExitCode}";
    return process.ExitCode;
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    Console.Error.WriteLine("::error::未找到仓库根（PalORM.slnx）——请在仓库内运行");
    Environment.Exit(2);
    return "";
}
