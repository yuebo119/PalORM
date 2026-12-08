using System.Runtime.CompilerServices;

namespace PalORM.SourceGen.Tests;

/// <summary>测试系统共享支撑：仓库根定位、SQL 文本归一、失败消息格式化。
/// 此前四个测试文件各带一份 RepoRoot、三个文件各带一份 Describe、两个文件各带一份
/// Normalize，口径随文件漂移；统一到本类，新增测试只引用这里的实现。</summary>
internal static class TestRepo
{
    /// <summary>定位仓库根：优先 PALORM_REPO_ROOT，其次从调用文件向上找 PalORM.slnx。
    /// 调用方不传参数，CallerFilePath 自动取调用点文件路径。</summary>
    internal static string Root([CallerFilePath] string callerPath = "")
    {
        string? explicitRoot = Environment.GetEnvironmentVariable("PALORM_REPO_ROOT");
        if (!string.IsNullOrEmpty(explicitRoot) && File.Exists(Path.Combine(explicitRoot, "PalORM.slnx")))
            return explicitRoot;

        string dir = Path.GetDirectoryName(callerPath) ?? AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "PalORM.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? string.Empty;
        }
        throw new InvalidOperationException($"无法定位仓库根（起点 {callerPath}）");
    }
}

internal static class SqlTestText
{
    /// <summary>CRLF/CR → LF（与 SqlFileContent 的生产归一一致；无 CR 时原样返回）。</summary>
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
