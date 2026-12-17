using System.Reflection;

namespace PalORM.Core.Tests;

/// <summary>ADR-M 弃用窗口的机械载体（2026-12-06 更新：v8 删除清单已提前到 7.2.0 执行）。
/// <para><b>指标</b>：已删除的公共成员不得回归——反射断言旧名不存在，防止误加回后
/// 再次进入"标 Obsolete → 删除"的循环；同时校验 ADR-M 记有执行窗口与 v9 退役计划。</para></summary>
public sealed class DeprecationContractTests
{
    /// <summary>ADR-M v8 删除清单（2026-12-06 在 7.2.0 执行）与 ADR-AA 7.8.0 移除清单
    /// （熔断与查询结果缓存）。类型级条目 MemberName 为空串。</summary>
    private static readonly (string TypeName, string MemberName)[] Removed =
    [
        ("QueryBuilder`1", "Include"),
        ("QueryBuilder`1", "ThenInclude"),
        ("QueryBuilder`1", "AsSplitQuery"),
        ("DataSession`1", "BulkUpdateBatchAsync"),
        ("QueryBuilderExtensions", "ExecuteNonQueryAsync"),
        ("QueryBuilderExtensions", "QueryMultipleAsync"),
        ("CacheStore", ""),
        ("DataSessionFactory`1", ""),
        ("ScopedQueryCache", ""),
        // ADR-AA（7.8.0）：熔断与查询结果缓存移除
        ("QueryBuilder`1", "WithCache"),
        ("DataSession`1", "WithCircuitBreaker"),
        ("DataSession`1", "EvictQueryCache"),
        ("DbOptions", "CircuitBreakerThreshold"),
        ("DbOptions", "CircuitBreakerResetAfter"),
        ("DbOptions", "CircuitBreakerScope"),
        ("DbOptions", "QueryCache"),
        ("IQueryCache", ""),
        ("BoundedQueryCache", ""),
        ("CircuitBreakerOpenException", ""),
        ("CircuitBreakerScope", ""),
        ("CircuitBreakerRegistry", ""),
    ];

    [Test]
    public async Task RemovedLegacyMembers_StayRemoved()
    {
        Assembly core = typeof(QueryBuilder<>).Assembly;
        List<string> regressions = [];

        foreach ((string typeName, string memberName) in Removed)
        {
            Type? owner = core.GetType($"PalORM.{typeName}", throwOnError: false);
            if (memberName.Length == 0)
            {
                bool visible = owner is not null && (owner.IsPublic || owner.IsNestedPublic);
                if (visible)
                {
                    regressions.Add($"{typeName}: 类型重新变为 public");
                }
                continue;
            }

            if (owner is null)
            {
                continue;
            }

            bool found = owner.GetMembers(
                BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Any(m => string.Equals(m.Name, memberName, StringComparison.Ordinal));
            if (found)
            {
                regressions.Add($"{typeName}.{memberName}: 旧名回归公共面");
            }
        }

        await Assert.That(string.Join("；", regressions)).IsEmpty()
            .Because("ADR-M v8 删除清单已在 7.2.0 执行，旧名与遗留类型不得重新出现在公共面");
    }

    [Test]
    public async Task V9Window_IsDocumentedInAdrM()
    {
        // 窗口声明与 ADR-M 对账：7.2.0 执行记录与 v9 接口退役计划必须同时在场。
        string adr = await ReadAdrMAsync();
        string[] required = ["7.2.0", "`IQueryInterceptor`", "v9"];
        string[] missing = [.. required.Where(token => !adr.Contains(token, StringComparison.Ordinal))];

        await Assert.That(string.Join(", ", missing)).IsEmpty()
            .Because("删除已在 7.2.0 执行，ADR-M 必须记录执行窗口与 v9 的接口退役计划");
    }

    private static async Task<string> ReadAdrMAsync()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !Directory.Exists(Path.Combine(directory, "docs", "adr")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        if (directory is null)
        {
            throw new InvalidOperationException($"未找到 docs/adr（从 {AppContext.BaseDirectory} 回溯）");
        }

        string path = Path.Combine(directory, "docs", "adr", "ADR-M-弃用清单与移除窗口.md");
        return await File.ReadAllTextAsync(path);
    }
}
