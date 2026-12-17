using System.ComponentModel;

namespace PalORM;

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>M1（2026-12-17，7.8.0）：迁移脚本清单的进程级注册表。源生成器在 emit 阶段为每个
/// <c>Migrations/</c> 前缀下的 <c>[SqlFile]</c> 方法生成一条清单条目（版本、文件名、up/down、
/// 目标方言、checksum、解析后 SQL 常量），经生成类的 <c>[ModuleInitializer]</c> 在此登记；
/// <see cref="PalORM.MigrationRunner{TProvider}"/> 按程序集读取清单执行版本化迁移，零反射。
/// <para>checksum 是 Provider 段解析后 SQL 常量的 SHA-256（小写十六进制 64 字符），在编译期固化，
/// 运行期零计算。</para></para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MigrationRegistry
{
    /// <summary>一条已登记的迁移脚本（生成器 emit，运行时只读）。</summary>
    internal sealed record MigrationScript(
        string Version,
        string Name,
        bool IsDown,
        string? Provider,
        string Checksum,
        string Sql);

    private static readonly Lock Gate = new();
    private static readonly List<MigrationScript> Scripts = [];

    /// <summary>登记一条迁移脚本。由源生成器在模块初始化期调用；重复登记同一 (version, isDown, provider)
    /// 且内容不同的条目会在执行器选择清单时以明确异常拒绝（防止多程序集版本冲突静默覆盖）。</summary>
    /// <param name="version">版本名（脚本文件名去扩展名，如 <c>0001_init</c>）。</param>
    /// <param name="name">脚本文件名（如 <c>0001_init.sql</c>）。</param>
    /// <param name="isDown">false = up 脚本；true = down 脚本（<c>*.down.sql</c>）。</param>
    /// <param name="provider">目标方言（<c>pg</c>/<c>mysql</c>/<c>sqlite</c>）；null = 全部方言可用。</param>
    /// <param name="checksum">解析后 SQL 常量的 SHA-256（小写十六进制）。</param>
    /// <param name="sql">方言段解析后的 SQL 常量内容。</param>
    public static void Register(
        string version, string name, bool isDown, string? provider, string checksum, string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(checksum);
        ArgumentNullException.ThrowIfNull(sql);
        lock (Gate)
        {
            Scripts.Add(new MigrationScript(version, name, isDown, provider, checksum, sql));
        }
    }

    /// <summary>当前已登记脚本快照（执行器按方言过滤与排序）。</summary>
    internal static IReadOnlyList<MigrationScript> GetScripts()
    {
        lock (Gate)
        {
            return [.. Scripts];
        }
    }

    /// <summary>清空清单——测试隔离专用（进程级静态状态，调用方须串行）。</summary>
    internal static void ResetForTesting()
    {
        lock (Gate)
        {
            Scripts.Clear();
        }
    }
}
