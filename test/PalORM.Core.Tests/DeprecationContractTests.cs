using System.Reflection;

namespace PalORM.Core.Tests;

/// <summary>方案 §8.2「废弃替代率」指标的机械载体（2026-12-06）。
/// <para><b>指标定义</b>：带 <c>[Obsolete]</c> 的成员中有明确替代入口的比例，目标 100%。
/// 人工核对会在新增废弃项时漏掉消息里的替代指引（用户看到 CS0618 却不知改用什么），
/// 本测试把「有替代」定义成可判定的形态：Obsolete 消息必须含替代入口的名字。</para>
/// <para><b>范围</b>：v7.x 新增三项（CacheStore / DataSessionFactory / ScopedQueryCache）与
/// v8 删除清单里的六个旧名。新增 Obsolete 项时在此登记期望的替代关键词。</para></summary>
public sealed class DeprecationContractTests
{
    /// <summary>声明类型名（PalORM 命名空间内的元数据名，含泛型元数）→ 成员名（空串 = 类型级）→
    /// 消息中必须出现的替代入口关键词。</summary>
    private static readonly (string TypeName, string MemberName, string Keyword)[] Expectations =
    [
        // v7.x 新增（2026-12-06）
        ("CacheStore", "TryGet", "DbOptions.QueryCache"),
        ("CacheStore", "Set", "DbOptions.QueryCache"),
        ("CacheStore", "Clear", "DbOptions.QueryCache"),
        ("DataSessionFactory`1", "", "DataSessionPool"),
        ("ScopedQueryCache", "", "DbOptions.QueryCache"),
        // v8 删除清单既有六项（QueryBuilder 实例方法 / 扩展方法 / DataSession 批量方法）
        ("QueryBuilder`1", "Include", "JoinRelated"),
        ("QueryBuilder`1", "ThenInclude", "ThenJoinRelated"),
        ("QueryBuilder`1", "AsSplitQuery", "SplitJoinQuery"),
        ("DataSession`1", "BulkUpdateBatchAsync", "BulkUpdateSetBasedAsync"),
        ("QueryBuilderExtensions", "ExecuteNonQueryAsync", "ExecuteUpdateAsync"),
        ("QueryBuilderExtensions", "QueryMultipleAsync", "DataSession.QueryMultipleAsync"),
    ];

    [Test]
    public async Task EveryDeprecatedMember_NamesItsReplacementInObsoleteMessage()
    {
        Assembly core = typeof(QueryBuilder<>).Assembly;
        List<string> violations = [];

        foreach ((string typeName, string memberName, string keyword) in Expectations)
        {
            Type? owner = core.GetType($"PalORM.{typeName}", throwOnError: false);
            if (owner is null)
            {
                violations.Add($"{typeName}: 类型不存在");
                continue;
            }
            ObsoleteAttribute? obsolete = memberName.Length == 0
                ? owner.GetCustomAttribute<ObsoleteAttribute>(inherit: false)
                : FindOnMember(owner, memberName);
            string label = memberName.Length == 0 ? typeName : $"{typeName}.{memberName}";
            if (obsolete is null)
            {
                violations.Add($"{label}: 未标 [Obsolete]（清单与源码漂移）");
                continue;
            }
            if (string.IsNullOrWhiteSpace(obsolete.Message)
                || !obsolete.Message.Contains(keyword, StringComparison.Ordinal))
            {
                violations.Add($"{label}: 消息未指名替代入口「{keyword}」（当前：{obsolete.Message}）");
            }
        }

        await Assert.That(string.Join("；", violations)).IsEmpty()
            .Because("废弃替代率目标是 100%——用户看到 CS0618 必须能直接知道改用什么");
    }

    [Test]
    public async Task V8AndV9Windows_AreDocumentedInAdrM()
    {
        // 窗口声明与 ADR-M 对账：三项 v7.x 标注必须出现在 ADR-M 的 v7.x→v8→v9 表里。
        string adr = await ReadAdrMAsync();
        string[] required =
        [
            "`CacheStore`", "`DataSessionFactory<T>`", "`ScopedQueryCache`",
            "`IQueryInterceptor`", "v9",
        ];
        string[] missing = [.. required.Where(token => !adr.Contains(token, StringComparison.Ordinal))];
        await Assert.That(string.Join(", ", missing)).IsEmpty()
            .Because("代码里的 Obsolete 标注必须在 ADR-M 有对应窗口记录（v8 删除 / v9 接口退役）");
    }

    private static ObsoleteAttribute? FindOnMember(Type owner, string memberName)
    {
        foreach (MemberInfo candidate in owner.GetMembers(
            BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (!string.Equals(candidate.Name, memberName, StringComparison.Ordinal)) continue;
            return candidate.GetCustomAttribute<ObsoleteAttribute>(inherit: false);
        }
        return null;
    }

    private static async Task<string> ReadAdrMAsync()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !Directory.Exists(Path.Combine(directory, "docs", "adr")))
            directory = Path.GetDirectoryName(directory);
        if (directory is null)
            throw new InvalidOperationException($"未找到 docs/adr（从 {AppContext.BaseDirectory} 回溯）");
        string path = Path.Combine(directory, "docs", "adr", "ADR-M-弃用清单与移除窗口.md");
        return await File.ReadAllTextAsync(path);
    }
}
