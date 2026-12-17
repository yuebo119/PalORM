// verify-diagnostic-channels.cs
// 诊断通道真实 MSBuild 探针（2026-12-08 对抗轮）：把原先"仓库外手动建项目"的
// 061/063 通道验证固化成可重复脚本。每个场景一个独立临时项目，避免增量状态串扰。
//
// 覆盖：
//   1. PALORM061 默认 Error → 构建失败
//   2. <NoWarn>PALORM061</NoWarn> → 构建成功
//   3. <PalORMSqlChecks>off</PalORMSqlChecks> → 构建成功
//   4. PALORM063 默认 Warning + TreatWarningsAsErrors → 构建失败
//   5. dotnet_diagnostic.PALORM063.severity=none → 构建成功（分析器通道）
//   6. dotnet_diagnostic.PALORM061.severity=none → 仍失败（生成器诊断不参与 .editorconfig，
//      锁定 Roslyn 行为；若未来支持，本场景会红并提示更新发布说明）
//
// 用法: dotnet run --file scripts/verify-diagnostic-channels.cs [--keep]
// 退出码: 0=全场景符合预期；1=有场景不符；2=环境/用法错误
using System.Diagnostics;
using System.Text;

string repoRoot = FindRepoRoot();
bool keep = args.Contains("--keep", StringComparer.Ordinal);
string workRoot = Path.Combine(Path.GetTempPath(), "palorm-diag-channels-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workRoot);
Console.WriteLine($"探针目录: {workRoot}");
Console.WriteLine();

const string ProbeSource = """
    using PalORM;
    using PalORM.Sqlite;

    public static partial class Queries
    {
        [SqlFile("q.sql")]
        public static partial string Get();
    }

    public sealed class Row { public long Id { get; set; } }

    public static class Probe
    {
        public static void M(DataSession<SqliteProvider> session)
        {
            using var plan = session.Compile<Row>("SELECT 'oops");
        }
    }
    """;

var failures = new List<string>();
try
{
    RunScenario("061 默认 Error", sql: "SELECT 'open", noWarn: null, sqlChecks: null,
        editorConfig: null, treatWarningsAsErrors: false, expectSuccess: false, expectId: "PALORM061");
    RunScenario("061 NoWarn 关闭", sql: "SELECT 'open", noWarn: "PALORM061", sqlChecks: null,
        editorConfig: null, treatWarningsAsErrors: false, expectSuccess: true, expectId: null);
    RunScenario("061 总开关 off", sql: "SELECT 'open", noWarn: null, sqlChecks: "off",
        editorConfig: null, treatWarningsAsErrors: false, expectSuccess: true, expectId: null);
    RunScenario("063 默认 Warning + TreatWarningsAsErrors", sql: "SELECT 1;", noWarn: null, sqlChecks: null,
        editorConfig: null, treatWarningsAsErrors: true, expectSuccess: false, expectId: "PALORM063");
    RunScenario("063 editorconfig none", sql: "SELECT 1;", noWarn: null, sqlChecks: null,
        editorConfig: "[*.cs]\ndotnet_diagnostic.PALORM063.severity = none\n",
        treatWarningsAsErrors: true, expectSuccess: true, expectId: null);
    RunScenario("061 editorconfig none（Roslyn 不适用生成器诊断）", sql: "SELECT 'open", noWarn: null, sqlChecks: null,
        editorConfig: "[*.cs]\ndotnet_diagnostic.PALORM061.severity = none\n",
        treatWarningsAsErrors: false, expectSuccess: false, expectId: "PALORM061");
}
finally
{
    if (!keep)
    {
        try { Directory.Delete(workRoot, recursive: true); }
        catch (Exception ex) { Console.WriteLine($"清理失败（可忽略）: {ex.Message}"); }
    }
}

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("PASS 诊断通道 6/6 符合预期");
    return 0;
}
Console.WriteLine($"FAIL 诊断通道 {failures.Count} 项不符：{string.Join("；", failures)}");
return 1;

void RunScenario(
    string name, string sql, string? noWarn, string? sqlChecks, string? editorConfig,
    bool treatWarningsAsErrors, bool expectSuccess, string? expectId)
{
    string dir = Path.Combine(workRoot, Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    string csproj = BuildCsproj(noWarn, sqlChecks, treatWarningsAsErrors);
    File.WriteAllText(Path.Combine(dir, "Probe.csproj"), csproj, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dir, "Q.cs"), ProbeSource, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dir, "q.sql"), sql, new UTF8Encoding(false));
    if (editorConfig is not null)
    {
        File.WriteAllText(Path.Combine(dir, ".editorconfig"),
            "root = true\n\n" + editorConfig, new UTF8Encoding(false));
    }

    (int exitCode, string output) = RunBuild(dir);
    bool success = exitCode == 0;
    bool idSeen = expectId is null || output.Contains(expectId, StringComparison.Ordinal);
    bool matches = success == expectSuccess && idSeen;
    if (matches)
    {
        Console.WriteLine($"PASS {name}: exit={exitCode}{(expectId is null ? "" : $" 命中 {expectId}")}");
        return;
    }

    failures.Add($"{name}: 期望 exit={(expectSuccess ? 0 : "非0")} 且{(expectId is null ? "" : $"含 {expectId}，")}"
        + $"实际 exit={exitCode} idSeen={idSeen}");
    Console.WriteLine($"FAIL {name}");
    Console.WriteLine(Indent(output));
}

string BuildCsproj(string? noWarn, string? sqlChecks, bool treatWarningsAsErrors)
{
    var properties = new StringBuilder();
    properties.AppendLine("    <TargetFramework>net10.0</TargetFramework>");
    properties.AppendLine("    <Nullable>enable</Nullable>");
    properties.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
    properties.AppendLine("    <OutputType>Library</OutputType>");
    if (treatWarningsAsErrors)
        properties.AppendLine("    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>");
    if (noWarn is not null)
        properties.AppendLine($"    <NoWarn>$(NoWarn);{noWarn}</NoWarn>");
    if (sqlChecks is not null)
        properties.AppendLine($"    <PalORMSqlChecks>{sqlChecks}</PalORMSqlChecks>");
    string core = Path.Combine(repoRoot, "src", "PalORM.Core", "PalORM.Core.csproj");
    string sqlite = Path.Combine(repoRoot, "src", "PalORM.Sqlite", "PalORM.Sqlite.csproj");
    string sourceGen = Path.Combine(repoRoot, "src", "PalORM.SourceGen", "PalORM.SourceGen.csproj");
    return $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
        {properties}  </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="{core}" />
            <ProjectReference Include="{sqlite}" />
            <ProjectReference Include="{sourceGen}" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
          </ItemGroup>
          <ItemGroup>
            <AdditionalFiles Include="**/*.sql" />
            <CompilerVisibleProperty Include="ProjectDir" />
            <CompilerVisibleProperty Include="PalORMSqlChecks" />
          </ItemGroup>
        </Project>
        """;
}

static (int ExitCode, string Output) RunBuild(string dir)
{
    var startInfo = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = dir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    startInfo.ArgumentList.Add("build");
    startInfo.ArgumentList.Add("Probe.csproj");
    startInfo.ArgumentList.Add("-c");
    startInfo.ArgumentList.Add("Debug");
    startInfo.ArgumentList.Add("--nologo");
    startInfo.ArgumentList.Add("-v:q");

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("无法启动 dotnet build");
    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
    bool exited = process.WaitForExit(120_000);
    if (!exited)
    {
        try { process.Kill(entireProcessTree: true); }
        catch { /* 进程已退出 */ }
        process.WaitForExit(5_000);
    }
    string stdout = stdoutTask.GetAwaiter().GetResult();
    string stderr = stderrTask.GetAwaiter().GetResult();
    if (!exited)
    {
        return (-1, "dotnet build 超时（120s）\n" + stdout + stderr);
    }
    return (process.ExitCode, stdout + stderr);
}

static string Indent(string text)
    => string.Join("\n", text.Split('\n').Select(static line => "    " + line));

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
