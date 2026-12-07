// test-package-contract.cs（自 test-package-contract.sh 迁移，脚本 C# 化整改方案 T3-3）
// 验证最终 NuGet 包的依赖契约，而不是源码 ProjectReference 假象。
// 仅验证公开发布的包（PalORM.Testing 是内部测试库，IsPackable=false，不在验证范围）。
// 版本从 Directory.Build.props 动态读取（与包版本同源，避免硬编码漂移）。
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// 输出统一 UTF-8 无 BOM + LF（bash 对拍字节兼容，跨平台一致）
Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

var repoRoot = FindRepoRoot();
Environment.CurrentDirectory = repoRoot;

// 从 Directory.Build.props 动态读取版本号（POSIX sed 等价：取首个 <Version> 匹配）
var propsText = File.ReadAllText("Directory.Build.props");
var versionMatch = new Regex("<Version>([^<]*)</Version>").Match(propsText);
if (!versionMatch.Success)
{
    Console.Error.WriteLine("FAIL 无法从 Directory.Build.props 读取 Version");
    return 1;
}
var version = versionMatch.Groups[1].Value;
Console.WriteLine($"INFO 检测到版本 {version}");

// 临时目录解析到物理路径再使用：macOS 的 /var 是指向 /private/var 的符号链接，
// SourceGen 用完整路径精确比较 ProjectDir 与 AdditionalFiles，两侧取到不同形态时
// [SqlFile] 报 "SQL file not found"（2026-12-08 osx-x64 CI 实测）。放在仓库内会继承
// 仓库 .editorconfig 使临时项目被 CA1515/IDE0161 判错，故仍在系统临时目录，只做路径解析。
var tmp = ResolvePhysicalPath(Path.Combine(Path.GetTempPath(), "pk-contract-" + Guid.NewGuid().ToString("N")[..8]));
try
{
    var packages = Path.Combine(tmp, "packages");
    var consumerDir = Path.Combine(tmp, "analyzer-consumer");
    Directory.CreateDirectory(packages);
    Directory.CreateDirectory(consumerDir);

    // 打包公开发布的 5 个项目（Testing 是内部库不打包）；pack 输出与 .sh 同样静默（>/dev/null）
    foreach (var project in new[] { "Core", "SourceGen", "Sqlite", "PostgreSql", "MySql" })
    {
        var code = RunDotnet($"pack src/PalORM.{project}/PalORM.{project}.csproj -c Release -o \"{packages}\" --nologo",
            inheritStdout: false, inheritStderr: true);
        if (code != 0)
        {
            return code;
        }
    }

    // 2026-12-06 增：nuspec 依赖版本与 CPM 对账。此前只验证包能加载，第三方依赖
    // 版本漂移（Npgsql/MySqlConnector/SQLite）要到发布后消费者侧才暴露。
    if (!VerifyNuspecDependencies(packages))
    {
        return 1;
    }

    File.WriteAllText(Path.Combine(consumerDir, "AnalyzerConsumer.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <OutputType>Exe</OutputType>
            <ImplicitUsings>disable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="PalORM.Core" Version="{version}" />
            <PackageReference Include="PalORM.SourceGen" Version="{version}"
                              OutputItemType="Analyzer"
                              ReferenceOutputAssembly="false" />
          </ItemGroup>
        </Project>
        """, new UTF8Encoding(false));

    // 评审 2026-09-02 第二批：SqlFile 包契约用例——包内 buildTransitive targets 必须自动把
    // **/*.sql 注入为 AdditionalFiles（否则生成器拿不到内容，partial 方法缺实现 → CS8795）。
    File.WriteAllText(Path.Combine(consumerDir, "Models.cs"), """
        [global::PalORM.Table("root_users")]
        public sealed partial class RootUser
        {
            [global::PalORM.Key]
            public long Id { get; set; }
            [global::PalORM.Column("name")] public string Name { get; set; } = "";
        }

        namespace Alpha
        {
            [global::PalORM.Table("alpha_users")]
            public sealed partial class User
            {
                [global::PalORM.Key]
                public long Id { get; set; }
                [global::PalORM.Column("name")] public string Name { get; set; } = "";
            }
        }

        namespace Beta
        {
            [global::PalORM.Table("beta_users")]
            public sealed partial class User
            {
                [global::PalORM.Key]
                public long Id { get; set; }
                [global::PalORM.Column("name")] public string Name { get; set; } = "";
            }
        }
        """, new UTF8Encoding(false));

    Directory.CreateDirectory(Path.Combine(consumerDir, "Queries"));
    File.WriteAllText(Path.Combine(consumerDir, "Queries", "Ping.sql"), "SELECT 1 AS ping;\n", new UTF8Encoding(false));

    File.WriteAllText(Path.Combine(consumerDir, "SqlFileQueries.cs"), """
        namespace FileQueries
        {
            public static partial class Ping
            {
                [global::PalORM.SqlFile("Queries/Ping.sql")]
                public static partial string Get();
            }
        }
        """, new UTF8Encoding(false));

    File.WriteAllText(Path.Combine(consumerDir, "Program.cs"), """
        internal static class Program
        {
            private static int Main()
            {
                global::System.Type[] expected =
                [
                    typeof(global::RootUser),
                    typeof(global::Alpha.User),
                    typeof(global::Beta.User)
                ];
                foreach (global::System.Type type in expected)
                {
                    if (!global::PalORM.PalORM_Runtime.TableNames.ContainsKey(type))
                        return 1;
                }

                // SqlFile 包契约：包 targets 注入 AdditionalFiles → 生成器嵌入 .sql 内容
                // （未注入时 partial 无实现，编译期 CS8795 直接失败，到不了这里）
                string ping = global::FileQueries.Ping.Get();
                if (!ping.Contains("SELECT 1 AS ping", global::System.StringComparison.Ordinal))
                    return 3;

                return expected[1] == expected[2] ? 2 : 0;
            }
        }
        """, new UTF8Encoding(false));

    // .sh 版经 cygpath 转 Windows 路径；C# 直接产出原生路径，无需转换
    var nugetConfig = $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <config>
            <add key="globalPackagesFolder" value="{tmp}\global-packages" />
          </config>
          <packageSources>
            <clear />
            <add key="local" value="{packages}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="local">
              <package pattern="PalORM.*" />
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """;
    File.WriteAllText(Path.Combine(consumerDir, "NuGet.config"), nugetConfig, new UTF8Encoding(false));

    var exitCode = RunDotnet(
        $"run --project \"{consumerDir}/AnalyzerConsumer.csproj\" -c Release --configfile \"{consumerDir}/NuGet.config\" --nologo",
        inheritStdout: true, inheritStderr: true);
    if (exitCode != 0)
    {
        return exitCode;
    }
    Console.WriteLine("PASS SourceGen 包加载、禁用隐式 using、实体身份契约与 SqlFile AdditionalFiles 注入");
    return 0;
}
finally
{
    // 等价 .sh 的 trap 'rm -rf "$TMP"' EXIT
    try
    {
        Directory.Delete(tmp, recursive: true);
    }
    catch (IOException)
    {
    }
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalORM.slnx")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    Console.Error.WriteLine("::error::未找到仓库根（PalORM.slnx）——请在仓库内运行");
    Environment.Exit(2);
    return "";
}

/// <summary>逐段解析路径中的符号链接，返回物理路径。macOS 的 /var → /private/var 会让
/// MSBuild 的 ProjectDir 与 AdditionalFiles 取到不同形态，SourceGen 的完整路径比较因此失败。
/// netstandard2.0 的生成器无法调用 File.ResolveLinkTarget，故在测试脚本侧规避；非 macOS 原样返回。</summary>
static string ResolvePhysicalPath(string path)
{
    string full = Path.GetFullPath(path);
    if (!OperatingSystem.IsMacOS())
    {
        return full;
    }
    string current = full.StartsWith('/') ? "/" : "";
    foreach (string part in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
        current = current == "/" ? "/" + part : Path.Combine(current, part);
        string? target = new DirectoryInfo(current).LinkTarget;
        if (target is not null)
        {
            current = target.StartsWith('/')
                ? target
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current)!, target));
        }
    }
    return current;
}

static int RunDotnet(string arguments, bool inheritStdout, bool inheritStderr)
{
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet", arguments)
    {
        UseShellExecute = false,
        RedirectStandardOutput = !inheritStdout,
        RedirectStandardError = !inheritStderr,
    };
    using var p = System.Diagnostics.Process.Start(psi)!;
    // 重定向流必须异步排空再 Wait，否则缓冲写满互等死锁
    var stdoutTask = !inheritStdout ? p.StandardOutput.ReadToEndAsync() : null;
    var stderrTask = !inheritStderr ? p.StandardError.ReadToEndAsync() : null;
    p.WaitForExit();
    if (stdoutTask is not null && !inheritStdout)
    {
        // 场景约定：stdout 静默即丢弃（.sh 的 >/dev/null）；stderr 未重定向则已直通
        _ = stdoutTask.Result;
    }
    if (stderrTask is not null)
    {
        Console.Error.Write(stderrTask.Result);
    }
    return p.ExitCode;
}

// nuspec 第三方依赖版本必须与 Directory.Packages.props 的 CPM 声明一致。
// 包间依赖（PalORM.*）跳过：其版本由本次 pack 统一派生。nuspec 版本可能是
// 精确值或范围（"[3.0.0, )" / "[3.0.0]"），统一取下限后精确比对。
static bool VerifyNuspecDependencies(string packagesDir)
{
    var cpm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var propsPath = Path.Combine(Environment.CurrentDirectory, "Directory.Packages.props");
    foreach (var pv in XDocument.Load(propsPath).Descendants()
                 .Where(e => e.Name.LocalName == "PackageVersion"))
    {
        var include = pv.Attribute("Include")?.Value;
        var ver = pv.Attribute("Version")?.Value;
        if (include is not null && ver is not null)
        {
            cpm[include] = ver;
        }
    }

    var problems = new List<string>();
    var packageCount = 0;
    var checkedDeps = 0;
    foreach (var nupkg in Directory.GetFiles(packagesDir, "*.nupkg"))
    {
        packageCount++;
        using var zip = ZipFile.OpenRead(nupkg);
        var entry = zip.Entries.FirstOrDefault(
            e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            problems.Add($"{Path.GetFileName(nupkg)} 内缺 .nuspec");
            continue;
        }
        using var stream = entry.Open();
        var nuspec = XDocument.Load(stream);
        foreach (var dep in nuspec.Descendants().Where(e => e.Name.LocalName == "dependency"))
        {
            var id = dep.Attribute("id")?.Value ?? "";
            var raw = dep.Attribute("version")?.Value ?? "";
            if (id.Length == 0 || id.StartsWith("PalORM.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            checkedDeps++;
            var lower = raw.Trim().TrimStart('[').TrimStart('(').TrimEnd(']').TrimEnd(')')
                .Split(',')[0].Trim();
            if (!cpm.TryGetValue(id, out var cpmVersion))
            {
                problems.Add($"{Path.GetFileName(nupkg)}: {id} {raw}（CPM 未登记）");
            }
            else if (!string.Equals(lower, cpmVersion, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{Path.GetFileName(nupkg)}: {id} {raw} ≠ CPM {cpmVersion}");
            }
        }
    }

    if (problems.Count == 0)
    {
        Console.WriteLine($"PASS nuspec 依赖与 CPM 版本一致（{packageCount} 包 / {checkedDeps} 条第三方依赖）");
        return true;
    }
    foreach (var p in problems)
    {
        Console.Error.WriteLine($"::error::nuspec 依赖不符：{p}");
    }
    Console.Error.WriteLine($"FAIL nuspec 依赖对账 {problems.Count} 项（改 CPM 或项目 PackageReference）");
    return false;
}
