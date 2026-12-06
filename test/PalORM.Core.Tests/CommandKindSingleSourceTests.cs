using System.Text.RegularExpressions;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-5 / T19-T20（2026-12-06）：命令分类单一事实源。
/// <para><b>防什么</b>：<see cref="CommandKind"/> 有三套来源——builder 的 DELETE 上报 Update、
/// 聚合上报 Select、<c>Raw</c> 落到 "other"、<c>Ddl</c>/<c>HealthCheck</c> 无生产者。
/// 按 Kind 做审计看板时删除被计入更新、聚合被计入查询，迁移 DDL 进入用户审计。</para>
/// <para><b>本测试两个判据</b>：① 每个枚举值都有观测名映射（漏映射即抛，不再静默归 other）；
/// ② 每个枚举值在 src 内至少有一个生产者（<c>CommandKind.X</c> 字面量）——新增枚举值而不接线
/// 会在这里失败。</para></summary>
public sealed class CommandKindSingleSourceTests
{
    [Test]
    public async Task EveryCommandKind_HasOperationNameMapping()
    {
        string[] missing = [.. Enum.GetValues<CommandKind>()
            .Where(kind => !TryGetOperationName(kind, out _))
            .Select(static kind => kind.ToString())];
        await Assert.That(string.Join(", ", missing)).IsEmpty()
            .Because("CommandKind 新增值必须同步 CommandOperationName（缺失即抛实测）");
    }

    [Test]
    public async Task OperationNames_AreStableAndDistinct()
    {
        // 既有名称逐位锁定（T21：PerfHub 指标项名不变）——改名会破坏看板与账本。
        (CommandKind Kind, string Name)[] expected =
        [
            (CommandKind.Select, "select"),
            (CommandKind.Insert, "insert"),
            (CommandKind.Update, "update"),
            (CommandKind.Delete, "delete"),
            (CommandKind.Upsert, "upsert"),
            (CommandKind.Aggregate, "aggregate"),
            (CommandKind.BulkInsert, "bulk_insert"),
            (CommandKind.BulkUpdate, "bulk_update"),
            (CommandKind.BulkDelete, "bulk_delete"),
            (CommandKind.BulkMerge, "bulk_merge"),
            (CommandKind.Ddl, "ddl"),
            (CommandKind.Setup, "setup"),
            (CommandKind.StoredProcedure, "stored_procedure"),
            (CommandKind.HealthCheck, "health_check"),
            (CommandKind.Raw, "raw"),
        ];
        foreach ((CommandKind kind, string name) in expected)
        {
            bool ok = TryGetOperationName(kind, out string? mapped);
            await Assert.That(ok).IsTrue().Because($"{kind} 应有观测名映射");
            await Assert.That(mapped).IsEqualTo(name).Because($"{kind} 的观测名必须保持既有取值");
        }
        await Assert.That(expected.Length).IsEqualTo(Enum.GetValues<CommandKind>().Length);
    }

    [Test]
    public async Task EveryCommandKind_HasAtLeastOneProducerInSource()
    {
        string sourceDir = FindSourceDirectory("PalORM.Core");
        // 排除枚举定义与映射实现本身——它们不是生产者。
        string[] producerFiles = [.. Directory
            .GetFiles(sourceDir, "*.cs", SearchOption.AllDirectories)
            .Where(static path => !path.EndsWith("CommandInterceptor.cs", StringComparison.Ordinal))];
        string combined = string.Join("\n", producerFiles
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(static path => File.ReadAllText(path)));
        // 去注释：/// 与 // 行内的 CommandKind.X 不算生产者（B13 门禁正则匹配注释）。
        combined = Regex.Replace(combined, @"///[^\n]*", string.Empty);
        combined = Regex.Replace(combined, @"//[^\n]*", string.Empty);

        string[] missing = [.. Enum.GetNames<CommandKind>()
            .Where(name => !combined.Contains($"CommandKind.{name}", StringComparison.Ordinal))];
        await Assert.That(string.Join(", ", missing)).IsEmpty()
            .Because("每个 CommandKind 至少一个生产者（如 Ddl=迁移建表/索引、HealthCheck=HealthCheckAsync）；"
                + "新增枚举值而未接线会让审计按 Kind 过滤永久落空");
    }

    private static bool TryGetOperationName(CommandKind kind, out string? name)
    {
        try
        {
            name = DataSession<SqliteProvider>.CommandOperationName(kind);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            name = null;
            return false;
        }
    }

    private static string FindSourceDirectory(string project)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "src", project, $"{project}.csproj")))
            directory = Path.GetDirectoryName(directory);
        return directory is null
            ? throw new InvalidOperationException($"未找到 src/{project}（从 {AppContext.BaseDirectory} 回溯）")
            : Path.Combine(directory, "src", project);
    }
}
