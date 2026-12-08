using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>测试系统共享支撑：仓库根定位、SQL 文本归一、失败消息格式化。
/// 此前四个测试文件各带一份 RepoRoot、三个文件各带一份 Describe、两个文件各带一份
/// Normalize，口径随文件漂移；统一到本类，新增测试只引用这里的实现。</summary>
internal static class TestRepo
{
    /// <summary>定位仓库根：优先 PALORM_REPO_ROOT，其次从调用文件向上找 PalORM.slnx，
    /// 最后从 BaseDirectory 上溯（变异测试/复制重编译时编译期路径失效，与 Core 侧
    /// RepoPaths 同口径）。三处都失败时响亮报错，不静默扫 0 个文件。</summary>
    internal static string Root([CallerFilePath] string callerPath = "")
    {
        string? explicitRoot = Environment.GetEnvironmentVariable("PALORM_REPO_ROOT");
        if (!string.IsNullOrEmpty(explicitRoot) && File.Exists(Path.Combine(explicitRoot, "PalORM.slnx")))
            return explicitRoot;

        string dir = Path.GetDirectoryName(callerPath) ?? string.Empty;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "PalORM.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? string.Empty;
        }

        dir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "PalORM.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? string.Empty;
        }

        throw new InvalidOperationException(
            $"无法定位仓库根（起点 {callerPath}、BaseDirectory {AppContext.BaseDirectory}）");
    }
}

/// <summary>编译引用单一事实源：TPA 逐次读取 + MetadataReference.CreateFromFile 在数百次
/// 编译构造里重复执行，且两处宿主（分析器/生成器）各自复制同一段；统一为进程级 Lazy。
/// MetadataReference 不可变、跨编译复用安全。</summary>
internal static class TestReferences
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> PlatformAndPalORM = new(
        static () =>
        {
            string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            return
            [
                .. trustedAssemblies.Select(static path => MetadataReference.CreateFromFile(path)),
                MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location),
            ];
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>TPA + PalORM 运行时程序集（实体/特性/DataSession 的符号来源）。</summary>
    internal static ImmutableArray<MetadataReference> PlatformAndPalORMReferences => PlatformAndPalORM.Value;

    /// <summary>PALORM063 夹具：Compile&lt;T&gt; 的 Provider 推断需要真实 SqliteProvider 程序集。</summary>
    private static readonly Lazy<ImmutableArray<MetadataReference>> Analyzer = new(
        static () =>
        [
            .. PlatformAndPalORM.Value,
            MetadataReference.CreateFromFile(typeof(PalORM.Sqlite.SqliteProvider).Assembly.Location),
        ],
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static ImmutableArray<MetadataReference> AnalyzerReferences => Analyzer.Value;
}

internal static class SqlTestText
{    /// <summary>CRLF/CR → LF（与 SqlFileContent 的生产归一一致；无 CR 时原样返回）。</summary>
    internal static string NormalizeNewlines(string content)
        => content.Contains('\r', StringComparison.Ordinal)
            ? content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : content;

    /// <summary>失败消息里的可读转义：C0、DEL、C1 都转成 \uXXXX，避免控制字符破坏日志。</summary>
    internal static string Escape(string sql)
        => string.Concat(sql.Select(static ch =>
            ch < ' ' || (ch >= '\x7F' && ch <= '\x9F')
                ? $"\\u{(int)ch:X4}"
                : ch.ToString()));
}

internal static class SqlIssueFormatting
{
    /// <summary>问题列表的单行描述：码@行:列 消息；顺序与词法器输出一致。</summary>
    internal static string Describe(this IEnumerable<SqlLexicalValidator.SqlIssue> issues)
        => string.Join("; ", issues.Select(static issue =>
            $"{issue.Code}@{issue.SourceLine}:{issue.SourceColumn} {issue.Message}"));
}
