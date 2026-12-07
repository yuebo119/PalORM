using System.Xml.Linq;

namespace PalORM.AotProbe;

/// <summary>Manifest 新鲜度门禁：把"库升级即触发重测"的纪律从注释变成硬断言。
/// <para>背景：2026-11-22 主仓升级 PalORM 7.x（.NET 11 GA 线）后，manifest 仍钉 6.8.0，
/// 实测数据停在 2026-10-29——矩阵报告与仓库版本脱节 40 天而无人发现。本类在 run 前
/// 比对 manifest 的 PalORM 条目与 Directory.Build.props 的 Version，不一致直接失败。</para>
/// <para>豁免：<c>--allow-stale</c>（历史重放/对照旧数据）。豁免是显式的，复审时可见。</para></summary>
internal static class ManifestFreshness
{
    /// <summary>PalORM 条目的包版本（manifest 中 PalORM.Core 的 PkgRef.Version）。</summary>
    internal static string ManifestPalormVersion()
        => AotProbeManifest.Libraries
            .First(library => library.Id == "palorm")
            .Packages
            .First(package => package.Name == "PalORM.Core")
            .Version;

    /// <summary>纯判定（可自证）：仓库版本与 manifest 版本是否一致。</summary>
    internal static (bool Fresh, string Message) Check(string repoVersion, string manifestVersion)
    {
        if (string.Equals(repoVersion.Trim(), manifestVersion.Trim(), StringComparison.Ordinal))
        {
            return (true, $"manifest 版本与仓库一致：{repoVersion}");
        }

        return (false,
            $"manifest 的 PalORM 版本 {manifestVersion} 与仓库 Directory.Build.props Version {repoVersion} 不一致。"
            + "按版本策略（库升级即触发重测）需更新 tools/AotProbe/shared/AotProbeManifest.cs 并重跑矩阵；"
            + "仅重放历史数据时加 --allow-stale。");
    }

    /// <summary>读仓库版本并校验；返回 null 表示通过，否则返回失败消息。</summary>
    internal static string? Ensure(string repoRoot)
    {
        string propsPath = Path.Combine(repoRoot, "Directory.Build.props");
        if (!File.Exists(propsPath))
        {
            return $"找不到 {propsPath}——无法校验 manifest 新鲜度（拒绝在未知版本上出结论）";
        }

        string? repoVersion = XDocument.Load(propsPath)
            .Descendants("Version")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);
        if (repoVersion is null)
        {
            return $"{propsPath} 未声明 <Version>——无法校验 manifest 新鲜度";
        }

        (bool fresh, string message) = Check(repoVersion, ManifestPalormVersion());
        return fresh ? null : $"{message}（manifest {AotProbeManifest.ManifestVersion}）";
    }
}
