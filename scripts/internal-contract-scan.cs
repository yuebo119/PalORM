// internal-contract-scan.cs（T27，2026-12-06，方案 docs/架构与API长期稳定性方案-2026-12-06.md §P1-9）
//
// 内部契约名单的自动扫描面：生成器在用户程序集里发射的代码引用了哪些 PalORM 类型？
// 这些类型是 Core/SourceGen 两个独立 NuGet 包之间的二进制契约，必须被分类——
// 要么在 bench/baselines/public-api/internal-contract-types.txt（内部契约，SemVer 按 MAJOR 守护），
// 要么在下面的用户 API 发射白名单（生成代码合法引用的公开 API，带理由）。
//
// 判据（--check，可进 pre-commit）：
//   发射面（SourceGen 源码字符串字面量中的 PalORM.<Type> 引用）
//     ⊆ 内部契约名单 ∪ 用户 API 发射白名单
//   差集非空 = 新发射的类型未被分类 → exit 1，输出差集供评审（人工确认后补名单或白名单）。
//
// 为什么必须只看字符串字面量：SourceGen 自身源码也引用 PalORM 类型（如 IdentifierSafety 用于
// 编译期校验），那不是发射面；只有 Append/AppendLine 的字符串内容会进入用户程序集。
//
// 用法：dotnet run --file scripts/internal-contract-scan.cs [--check]
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

bool check = args.Contains("--check", StringComparer.Ordinal);
string repoRoot = FindRepoRoot();
string sourceGenDir = Path.Combine(repoRoot, "src", "PalORM.SourceGen");
string listPath = Path.Combine(repoRoot, "bench", "baselines", "public-api", "internal-contract-types.txt");

if (!Directory.Exists(sourceGenDir))
{
    Console.Error.WriteLine($"::error::缺少 {sourceGenDir}");
    return 2;
}
if (!File.Exists(listPath))
{
    Console.Error.WriteLine($"::error::缺少内部契约名单 {listPath}");
    return 2;
}

// 生成代码合法引用的用户 API（新增条目须写明理由：它们在生成物里承担什么角色）。
Dictionary<string, string> userApiWhitelist = new(StringComparer.Ordinal)
{
    ["DataSession"] = "生成物在扩展方法/会话钩子里取会话类型",
    ["QueryBuilder"] = "生成的查询扩展与 builder 交互",
    ["GridReader"] = "生成的多结果集读取器类型",
    ["IDbProvider"] = "泛型约束 where TProvider : IDbProvider",
    ["IValueConverter"] = "列转换器接口（用户实现）",
    ["TableAttribute"] = "DDL 生成读取列映射",
    ["ProjectionAttribute"] = "结构体投影识别",
    ["OwnedJsonAttribute"] = "JSON 列判定",
    ["SqlFileAttribute"] = "外部 SQL 文件绑定",
    ["SqlTemplateAttribute"] = "SQL 模板绑定",
};

// 非类型名（命名空间段出现在字符串里时排除）。
HashSet<string> namespaceSegments = new(StringComparer.Ordinal)
{
    "Core", "SourceGen", "Generators", "Generated", "Usage", "MySql", "PostgreSql", "Sqlite",
    "Internal", "Annotations", "Metadata", "Diagnostics",
};

// 名单是全名（PalORM.Xxx），扫描面是短名——归一后比对。
HashSet<string> internalTypes = [.. File.ReadLines(listPath)
    .Select(static line => line.Trim())
    .Where(static line => line.Length > 0 && !line.StartsWith('#'))
    .Select(static line => line.StartsWith("PalORM.", StringComparison.Ordinal)
        ? line["PalORM.".Length..]
        : line)];

// 只解析 C# 字符串字面量内容：@"..." / "..."（emitter 的 Append/AppendLine 载荷）。
Regex stringLiteral = new("\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.Compiled | RegexOptions.CultureInvariant);
Regex palormType = new(@"PalORM\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

Dictionary<string, int> emitted = new(StringComparer.Ordinal);
foreach (string file in TrackedFiles("src/PalORM.SourceGen").Where(static path => path.EndsWith(".cs", StringComparison.Ordinal)))
{
    string source = File.ReadAllText(file);
    foreach (Match literal in stringLiteral.Matches(source))
    {
        foreach (Match match in palormType.Matches(literal.Value))
        {
            string name = match.Groups[1].Value;
            if (namespaceSegments.Contains(name)) continue;
            emitted[name] = emitted.GetValueOrDefault(name) + 1;
        }
    }
}

List<string> unclassified = [.. emitted.Keys
    .Where(name => !internalTypes.Contains(name) && !userApiWhitelist.ContainsKey(name))
    .OrderBy(static name => name, StringComparer.Ordinal)];

Console.WriteLine($"内部契约扫描：发射面引用 {emitted.Count} 个 PalORM 类型"
    + $"（内部契约 {emitted.Keys.Count(internalTypes.Contains)} / 用户 API 白名单 "
    + $"{emitted.Keys.Count(userApiWhitelist.ContainsKey)} / 未分类 {unclassified.Count}）");

if (unclassified.Count > 0)
{
    Console.Error.WriteLine("::error::以下类型被生成器发射但未分类（内部契约名单与用户 API 白名单都没有）：");
    foreach (string name in unclassified)
        Console.Error.WriteLine($"  {name}（引用 {emitted[name]} 次）");
    Console.Error.WriteLine("分类方法：生成代码在用户程序集编译并直接引用它 → 属内部契约，"
        + "加入 bench/baselines/public-api/internal-contract-types.txt；若是合法的用户 API 引用，"
        + $"加入本脚本的 userApiWhitelist 并写明理由。名单/白名单变更须同提交重录快照分片（--split）。");
    if (check) return 1;
}
else
{
    Console.WriteLine("PASS 发射面全部已分类（内部契约名单 ∪ 用户 API 白名单）");
}

if (check) return 0;
// 非 --check 模式：打印引用面明细供评审。
foreach ((string name, int count) in emitted.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
{
    string category = internalTypes.Contains(name) ? "internal-contract"
        : userApiWhitelist.TryGetValue(name, out string? reason) ? $"user-api（{reason}）"
        : "UNCLASSIFIED";
    Console.WriteLine($"  {name,-28} x{count,-3} {category}");
}
return 0;

/// <summary>F-03（2026-12-20）：门禁输入集合取 git ls-files（已纳管），未跟踪文件不参与。</summary>
static IEnumerable<string> TrackedFiles(string pattern)
{
    var psi = new System.Diagnostics.ProcessStartInfo("git", $"ls-files -z -- {pattern}")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    using var process = System.Diagnostics.Process.Start(psi)!;
    Task<string> stderrDrain = process.StandardError.ReadToEndAsync();
    string output = process.StandardOutput.ReadToEnd();
    _ = stderrDrain.GetAwaiter().GetResult();
    process.WaitForExit();
    return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
        .Select(static f => f.Replace('\\', '/'))
        .Where(static f => !f.Contains("obj/") && !f.Contains("bin/"))
        .Where(File.Exists)];
}

static string FindRepoRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "PalORM.slnx"))) return directory.FullName;
        directory = directory.Parent;
    }
    string current = Directory.GetCurrentDirectory();
    if (File.Exists(Path.Combine(current, "PalORM.slnx"))) return current;
    Console.Error.WriteLine("::error::未找到仓库根（PalORM.slnx）——请在仓库内运行");
    Environment.Exit(2);
    return "";
}
