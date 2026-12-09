// perf-gate-self-check.cs（2026-12-09）
// PerfGate 判定逻辑自检的 V14 存活载体。
//
// 为什么需要这一层：自检实现在 `tools/PalORM.PerfGate -- self-check`，因为它要调 IndexGate 的
// private 判定函数（Classify / LoadNoiseLevels / JudgeNoiseLevel）——file-based 脚本是独立程序集，
// 取不到 internal 实现。而 V14 存活监测面只认 `scripts/*.cs`（`dotnet run --file`）。
// 本脚本转调子命令并转发退出码，完成标记供 V14 判活。
//
// 判活的意义：门禁判定逻辑（噪声水位取当批还是窗口）被改回旧口径时，check-index 仍会绿——
// 只是判别力悄悄退化。`self-check` 的端到端断言是唯一能抓这个形态的载体（变异探针实测：
// 改回窗口口径后自检 10/11、exit 1）。没有本脚本，那次退化只能靠手工探针发现。
//
// 契约：0=自检全过（打印完成标记）；1=有断言失败；2=环境错（仓库根/dotnet/项目缺失）。
using System.Diagnostics;
using System.Text;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

Environment.CurrentDirectory = FindRepoRoot();

const string Project = "tools/PalORM.PerfGate";
if (!File.Exists(Path.Combine(Environment.CurrentDirectory, Project, "PalORM.PerfGate.csproj")))
{
    Console.Error.WriteLine($"错误: 缺 {Project}/PalORM.PerfGate.csproj");
    return 2;
}

var psi = new ProcessStartInfo("dotnet", $"run --project {Project} -c Release -- self-check")
{
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    UseShellExecute = false,
};

// 嵌套 dotnet 进程：MSBUILD 节点复用与构建输出不干扰本脚本的 stdout 判定，
// 故 build 输出全部吞掉，只转发子命令的判定行。
using var process = Process.Start(psi)
    ?? throw new InvalidOperationException("无法启动 dotnet 进程");

string stdout = await process.StandardOutput.ReadToEndAsync();
string stderr = await process.StandardError.ReadToEndAsync();
await process.WaitForExitAsync();

// 只转发含判定语义的行，构建噪音（"正在确定要还原的项目"等）不进 V14 输出
foreach (string line in stdout.Split('\n'))
{
    if (line.Contains("[SelfCheck]", StringComparison.Ordinal))
    {
        Console.WriteLine(line.TrimEnd('\r'));
    }
}

if (process.ExitCode != 0)
{
    Console.Error.WriteLine($"[perf-gate-self-check] 失败：判定逻辑自检未通过（exit={process.ExitCode}）");
    if (stderr.Length > 0)
    {
        Console.Error.WriteLine(stderr.TrimEnd());
    }

    return 1;
}

Console.WriteLine("[perf-gate-self-check] 完成：PerfGate 判定逻辑自检通过");
return 0;

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    Console.Error.WriteLine("错误: 未找到仓库根（PalORM.slnx 哨兵缺失）");
    Environment.Exit(2);
    return "";
}
