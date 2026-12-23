// architecture-guard.cs（S3，2026-12-05；方案《架构与API终态方案》§4.2 I1 / §4.7 门禁）
// 统一执行内核的唯一性门禁：PalORM.Core 内除白名单外不得直接调用 DbCommand/DbBatch 的
// Execute* 方法——参数归一、命令拦截、判死置位、同步/异步分流、观测必须在五个内核里实现一次
// （历史连续五次漏路径：DEC-4 / FLT4-3 / FLT4-4 / R1 / C4）。
//
// 用法：
//   dotnet run --file scripts/architecture-guard.cs            # 扫描（0=通过，1=违规）
//   dotnet run --file scripts/architecture-guard.cs -- --self-check  # 内嵌好/坏夹具自证判据
//
// 白名单（文件 → 理由）见 Whitelist。新增直调点只能登记到白名单并写理由，不接受静默豁免。
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding(false);
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });

if (args.Length > 0 && args[0] == "--self-check")
    return SelfCheck();

string root = FindRepoRoot();
string coreDir = Path.Combine(root, "src", "PalORM.Core");
if (!Directory.Exists(coreDir))
{
    Console.WriteLine($"FAIL  architecture-guard：目录不存在 {coreDir}");
    return 2;
}

var violations = new List<string>();
int scanned = 0;
foreach (string path in TrackedCoreFiles())
{
    string name = Path.GetFileName(path);
    scanned++;
    if (Whitelist.ContainsKey(name)) continue;
    foreach ((int line, string text) in DirectExecuteCalls(File.ReadAllText(path)))
        violations.Add($"{name}:{line}: {text}");
}

if (violations.Count > 0)
{
    Console.WriteLine($"FAIL  architecture-guard：{violations.Count} 处白名单外的直接执行调用（必须走 DataSession.Commands.cs 的内核）");
    foreach (string v in violations) Console.WriteLine($"  {v}");
    return 1;
}

Console.WriteLine($"PASS  architecture-guard：{scanned} 个源文件，白名单外零直接执行调用（内核唯一性成立）");
return 0;

int SelfCheck()
{
    // 夹具①：白名单外直调必须检出（坏输入 → 必红）。
    string bad = """
        private async ValueTask<int> Fake(DbCommand command, CancellationToken ct)
            => await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        """;
    List<(int Line, string Text)> badHits = DirectExecuteCalls(bad);
    if (badHits.Count != 1)
    {
        Console.WriteLine($"FAIL  architecture-guard self-check：坏夹具应命中 1 处，实际 {badHits.Count}");
        return 1;
    }

    // 夹具②：注释与字符串里的调用形态不得命中（剥离注释；行内字符串中的文字不参与判据——
    // 判据是「调用形态」，注释剥离已覆盖误报主因（B13））。
    string comments = """
        // command.ExecuteNonQueryAsync(ct) 是历史写法，已迁移。
        /// <summary>内部调用 command.ExecuteReaderAsync(ct) 的旧路径已删除。</summary>
        """;
    if (DirectExecuteCalls(comments).Count != 0)
    {
        Console.WriteLine("FAIL  architecture-guard self-check：注释夹具误报");
        return 1;
    }

    // 夹具③：白名单文件真实存在（防止改名后门禁静默放行整个文件集）。
    string rootPath = FindRepoRoot();
    string corePath = Path.Combine(rootPath, "src", "PalORM.Core");
    foreach (string file in Whitelist.Keys)
    {
        if (!File.Exists(Path.Combine(corePath, file)))
        {
            Console.WriteLine($"FAIL  architecture-guard self-check：白名单文件不存在 {file}（改名后须同步门禁）");
            return 1;
        }
    }

    Console.WriteLine($"PASS  architecture-guard self-check：坏夹具命中 1、注释零误报、白名单 {Whitelist.Count} 个文件均存在");
    return 0;
}

static List<(int Line, string Text)> DirectExecuteCalls(string source)
{
    var hits = new List<(int, string)>();
    string[] lines = source.Replace("\r\n", "\n").Split('\n');
    bool inBlockComment = false;
    for (int i = 0; i < lines.Length; i++)
    {
        string line = lines[i];
        string trimmed = line.TrimStart();
        if (inBlockComment)
        {
            if (trimmed.Contains("*/", StringComparison.Ordinal)) inBlockComment = false;
            continue;
        }
        if (trimmed.StartsWith("/*", StringComparison.Ordinal))
        {
            if (!trimmed.Contains("*/", StringComparison.Ordinal)) inBlockComment = true;
            continue;
        }
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
        // 行尾注释剥离：只保留 // 前的代码段（URL 等含 // 的字面量不在执行调用形态内）
        int commentIndex = line.IndexOf("//", StringComparison.Ordinal);
        string code = commentIndex >= 0 ? line[..commentIndex] : line;
        if (ExecuteCallPattern.IsMatch(code))
            hits.Add((i + 1, code.Trim()));
    }
    return hits;
}

/// <summary>F-03（2026-12-20）：门禁输入集合取 git ls-files（已纳管）的 src/PalORM.Core 顶层 .cs，
/// 未跟踪文件不参与。</summary>
static IEnumerable<string> TrackedCoreFiles()
{
    var psi = new System.Diagnostics.ProcessStartInfo("git", "ls-files -z -- src/PalORM.Core")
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
        .Where(static f => f.StartsWith("src/PalORM.Core/", StringComparison.Ordinal)
            && f.EndsWith(".cs", StringComparison.Ordinal)
            && f.Count(static c => c == '/') == 2
            && File.Exists(f))];
}

static string FindRepoRoot()
{
    string? dir = AppContext.BaseDirectory;
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir, "PalORM.ci.slnf"))) return dir;
        dir = Path.GetDirectoryName(dir);
    }
    return Environment.CurrentDirectory;
}

partial class Program
{
    internal static readonly Regex ExecuteCallPattern = new(
        @"\.(ExecuteNonQueryAsync|ExecuteReaderAsync|ExecuteScalarAsync|ExecuteNonQuery|ExecuteReader|ExecuteScalar)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static readonly Dictionary<string, string> Whitelist = new(StringComparer.Ordinal)
    {
        ["DataSession.Commands.cs"] = "统一执行内核（五个内核 + 同步执行原语）——I1 的唯一实现点",
        ["DataSession.Schema.cs"] = "迁移 DDL 与 schema 检查（方案 §4.3 豁免通道：Kind=Ddl，默认不触发用户拦截器）",
        ["DataSession.Migrations.cs"] = "M1 迁移版本表读取与 schema 差异生成器目录查询（只读信息模式查询：版本表已应用集合/列集/索引名；与 DataSession.Schema.cs 同口径）",
        ["DataSession.Transactions.cs"] = "事务控制语句 BEGIN/COMMIT/ROLLBACK（方案 §4.7 白名单）",
        ["DataSession.cs"] = "会话 setup SQL、连接重建 setup、健康检查探针（Kind=Setup/HealthCheck）",
        ["DataSession_Bulk.cs"] = "引擎能力探测 SQL（本地能力判定，Kind=Setup + isInternal）",
        ["DataSession.JsonTable.cs"] = "MySQL JSON_TABLE 引擎能力探测 SQL（Kind=Setup，同 json_each 探测口径；键集读写走内核）",
        ["MultiValueBulkInsert.cs"] = "Provider COPY 骨架（方案 §4.7 Provider 白名单；由 Provider 内部调用，无会话上下文）",
        ["RowPreparedBulkInsert.cs"] = "Provider COPY 骨架（同上）",
        ["QueryBuilderExtensions.cs"] = "无会话直连形态（builder 直连/GridReader 流式集）——无 IQuerySessionResilience 可注入",
        ["StoredProcBuilder.cs"] = "无执行委托的裸构造形态（测试/直接构造；DataSession 路径已注入内核委托）",
        ["ConnectionValidator.cs"] = "池化会话租出前的裸连接探活（2026-12-10 R1）——会话尚未建立、无 IQuerySessionResilience 可注入；PG/MySQL 共用一条 SELECT 1",
    };
}
