// check-sdk.cs（2026-11-09 综合根治方案 ENV-2）
// 本机 SDK 与 global.json 钉版一致性校验——本机 SDK 随系统更新漂移、仓库钉版零容忍，
// 任何一次系统级 SDK 更新都会让本地开发断链（CI 按 global.json 现装所以 CI 绿本地红）。
// 本门禁让漂移在提交前立即可见，而不是等构建失败才发现。
// 钉版策略按 global.json 的 rollForward 判定：
//   disable       → 精确匹配（主线 dev/main：钉版目的就是规则集完全一致）；
//   latestFeature → 同 major.minor 且 feature band ≥ 钉版 band（NET10 分支：global.json 是
//                   band 锚点，CI/本机装 10.0.403/10.0.404 而钉 10.0.401 属预期合法态）；
//   其余取值       → 「同 major.minor + 不低于钉版」宽松兜底。
// 契约：0=匹配；1=不匹配（打印 dotnet-install 命令）；2=环境错（dotnet 不可用 / global.json 解析失败）。
// --self-check：内嵌好/坏夹具自证判据（两种策略各含匹配态与不匹配态）。
using System.Diagnostics;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

if (args.Length == 1 && args[0] == "--self-check")
{
    var goodDisable = Evaluate("11.0.100-rc.3.26522.148", "disable", new List<string> { "10.0.403", "11.0.100-rc.3.26522.148" });
    var badDisable = Evaluate("9.9.9", "disable", new List<string> { "11.0.100-rc.3.26522.148" });
    var goodFeature = Evaluate("10.0.401", "latestFeature", new List<string> { "10.0.404" });
    var badLowBand = Evaluate("10.0.401", "latestFeature", new List<string> { "10.0.204" });
    var ok = goodDisable && !badDisable && goodFeature && !badLowBand;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  check-sdk --self-check：disable 匹配={(goodDisable ? "exit 0" : "exit 1")}，disable 不匹配={(badDisable ? "exit 0" : "exit 1")}，latestFeature 同 band 更高 patch={(goodFeature ? "exit 0" : "exit 1")}，latestFeature 更低 band={(badLowBand ? "exit 0" : "exit 1")}");
    return ok ? 0 : 1;
}

Environment.CurrentDirectory = FindRepoRoot();
var globalJsonPath = Path.Combine(Environment.CurrentDirectory, "global.json");
if (!File.Exists(globalJsonPath))
{
    Console.WriteLine("SKIP  check-sdk：仓库根无 global.json");
    return 0;
}

string pinned;
string rollForward;
try
{
    using var doc = JsonDocument.Parse(File.ReadAllText(globalJsonPath));
    var sdk = doc.RootElement.GetProperty("sdk");
    pinned = sdk.GetProperty("version").GetString() ?? "";
    rollForward = sdk.TryGetProperty("rollForward", out var rf) ? rf.GetString() ?? "" : "";
}
catch (Exception ex)
{
    Console.WriteLine($"FAIL  check-sdk：global.json 解析失败——{ex.Message}");
    return 2;
}

if (pinned.Length == 0)
{
    Console.WriteLine("SKIP  check-sdk：global.json 未声明 sdk.version");
    return 0;
}

string installedRaw;
try
{
    var psi = new ProcessStartInfo("dotnet", "--list-sdks")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
    };
    using var p = Process.Start(psi);
    if (p is null)
    {
        Console.WriteLine("FAIL  check-sdk：无法启动 dotnet");
        return 2;
    }
    Task<string> stderrDrain = p.StandardError.ReadToEndAsync();
    installedRaw = p.StandardOutput.ReadToEnd();
    _ = stderrDrain.GetAwaiter().GetResult();
    p.WaitForExit();
}
catch (Exception ex)
{
    Console.WriteLine($"FAIL  check-sdk：dotnet 不可用——{ex.Message}");
    return 2;
}

var installed = new List<string>();
foreach (var line in installedRaw.Split('\n'))
{
    var first = line.Split(' ')[0].Trim();
    if (first.Length > 0) installed.Add(first);
}

var match = Evaluate(pinned, rollForward, installed);

if (match)
{
    Console.WriteLine($"PASS  check-sdk：{pinned} 已安装（rollForward={rollForward}）");
    return 0;
}

var major = pinned.Split('.')[0];
Console.WriteLine($"FAIL  check-sdk：global.json 钉 {pinned}（rollForward={rollForward}），本机未安装");
Console.WriteLine("      本机已安装：" + (installed.Count > 0 ? string.Join(", ", installed) : "(无)"));
Console.WriteLine("      安装命令（官方 dotnet-install）：");
Console.WriteLine($"        powershell -c \"iwr https://dot.net/v1/dotnet-install.ps1 -OutFile $env:TEMP\\dotnet-install.ps1; & $env:TEMP\\dotnet-install.ps1 -Version {pinned}\"");
Console.WriteLine($"      或：winget install Microsoft.DotNet.SDK.{major}");
Console.WriteLine("      安装后重跑本脚本确认。CI 按 global-json-file 现装，与本机对齐后两边一致。");
return 1;

// disable → 精确匹配；latestFeature → 同 major.minor 且 feature band ≥ 钉版 band；
// 其余取值按「同 major.minor + 不低于钉版」宽松兜底。
static bool Evaluate(string pinned, string rollForward, List<string> installed)
{
    if (rollForward == "disable") return installed.Contains(pinned);

    var core = pinned.Split('-')[0].Split('.');
    if (core.Length < 3) return installed.Contains(pinned);
    var prefix = core[0] + "." + core[1] + ".";
    var pinnedBand = int.TryParse(core[2], out var pinnedThird) ? pinnedThird / 100 : -1;

    foreach (var candidate in installed)
    {
        if (candidate == pinned) return true;
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal)) continue;
        if (!VersionAtLeast(candidate, pinned)) continue;
        if (rollForward != "latestFeature") return true;

        var c = candidate.Split('-')[0].Split('.');
        if (c.Length >= 3 && int.TryParse(c[2], out var cThird)
            && (pinnedBand < 0 || cThird / 100 >= pinnedBand))
        {
            return true;
        }
    }
    return false;
}

static bool VersionAtLeast(string candidate, string pinned)
{
    var c = candidate.Split('-')[0].Split('.');
    var p = pinned.Split('-')[0].Split('.');
    for (var i = 0; i < Math.Min(c.Length, p.Length); i++)
    {
        if (!int.TryParse(c[i], out var ci) || !int.TryParse(p[i], out var pi)) return true;
        if (ci != pi) return ci > pi;
    }
    return true;
}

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
