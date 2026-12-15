using System.Text.RegularExpressions;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>V11（2026-12-10）：执行入口注册表与架构门禁——S01 统一模板落地期间的防漏网。
/// <para><b>两条机械判据</b>：① 每个已登记的执行内核方法体必须含其门禁调用（读内核
/// <c>EnterReadOnly</c>、写内核 <c>Enter()</c>），已迁移入口同时必须含模板调用——删掉任一
/// 接线即红；② 公开 Async 终结符必须与登记表双向一致（新增入口漏登记即红，防"执行骨架
/// 按入口复制"的放大链）。删除某入口的 <c>EnterReadOnly</c> 后本测试必须失败
/// （变异探针纪律，方案 §11.10）。</para>
/// <para><b>S01 租约形态（2026-12-10 第五批修正）</b>：Enter 族调用必须在 async 方法体内
/// （EC 包含绊线，ArchitectureInvariantTests），因此租约由各 async 入口取得、值移交
/// ExecutionTemplate 释放；模板本身不得调 Enter 族（其参数为已取得的租约）。</para></summary>
public sealed class ExecutionEntrypointRegistryTests
{
    /// <summary>执行内核/模板 → 门禁接线（源码文件 + 方法名 + 方法体内必须出现的片段）。
    /// 新增执行内核时必须在此登记（第二项测试会因反射覆盖缺失而红）。
    /// <para>第四列非 null 表示该入口已迁移到统一模板（必须同时含模板调用）；
    /// null 表示尚未迁移或为编排模板本身。</para></summary>
    private static readonly (string File, string Method, string Gate, string? Template)[] RegisteredKernels =
    [
        ("QueryBuilderExtensions.cs", "ExecuteQueryAsync", "EnterReadOnly", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteForEachAsync", "EnterReadOnly", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteQueryRowsAsync", "EnterReadOnly", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteAggregateScalarAsync", "EnterReadOnly", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteWriteCoreAsync", ".Enter()", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ToPageEntryAsync", "EnterReadOnly", null),
        ("QueryBuilderExtensions.cs", "ToKeysetPageEntryAsync", "EnterReadOnly", null),
        ("ExecutionTemplate.cs", "ExecuteEntryAsync", "using SessionOperationState.SessionOperationLease lease", null),
    ];

    /// <summary>public builder 公开终结符清单（反射抽取，与登记表双向对账）。</summary>
    private static readonly string[] RegisteredPublicTerminals =
    [
        "ToListAsync", "ForEachAsync", "FirstAsync", "FirstOrDefaultAsync",
        "SingleAsync", "SingleOrDefaultAsync", "ToPageAsync", "ToKeysetPageAsync",
        "ExecuteUpdateAsync", "ExecuteDeleteAsync",
        "CountAsync", "AnyAsync", "SumAsync", "MaxAsync", "MinAsync", "AvgAsync",
    ];

    [Test]
    public async Task RegisteredKernels_ContainTheirOperationGate()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "src", "PalORM.Core", "DataSession.cs")))
            directory = Path.GetDirectoryName(directory);
        await Assert.That(directory).IsNotNull().Because("未定位到 src/PalORM.Core");

        foreach ((string file, string method, string gate, string? template) in RegisteredKernels)
        {
            string source = await File.ReadAllTextAsync(Path.Combine(directory!, "src", "PalORM.Core", file));
            string body = ExtractMethodBody(source, method);
            await Assert.That(body.Length).IsGreaterThan(0)
                .Because($"内核 {method} 未在 {file} 找到（重命名/移动后需同步登记表）");
            await Assert.That(body.Contains(gate, StringComparison.Ordinal)).IsTrue()
                .Because($"执行内核 {method} 缺少门禁 {gate}——删除入口门禁必须使本测试红（V11 变异探针判据）");
            if (template is not null)
            {
                await Assert.That(body.Contains(template, StringComparison.Ordinal)).IsTrue()
                    .Because($"已迁移入口 {method} 缺少模板调用 {template}——绕过统一模板会脱离租约/观测/判死编排");
            }
        }
    }

    [Test]
    public async Task PublicBuilderTerminals_MatchRegistry()
    {
        string[] actual = [.. typeof(QueryBuilderExtensions)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(static method => method.Name.EndsWith("Async", StringComparison.Ordinal))
            .Select(static method => method.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)];

        string[] registered = [.. RegisteredPublicTerminals.OrderBy(static name => name, StringComparer.Ordinal)];

        string[] unregistered = [.. actual.Except(registered, StringComparer.Ordinal)];
        await Assert.That(string.Join(", ", unregistered)).IsEmpty()
            .Because("新增 builder 执行入口必须登记到 RegisteredPublicTerminals 并接线门禁（V11 防漏网）");

        string[] stale = [.. registered.Except(actual, StringComparer.Ordinal)];
        await Assert.That(string.Join(", ", stale)).IsEmpty()
            .Because("登记表含已删除的入口——登记与实现漂移");
    }

    /// <summary>从源码文本截出方法体（大括号配平；签名支持泛型参数与方法名跨行）。</summary>
    private static string ExtractMethodBody(string source, string methodName)
    {
        Match signature = Regex.Match(
            source,
            $@"(?:private|internal|public|protected)[^\n]*\b{Regex.Escape(methodName)}(?:<[^>]*>)?\s*\(",
            RegexOptions.CultureInvariant);
        if (!signature.Success) return string.Empty;

        int openBrace = source.IndexOf('{', signature.Index);
        if (openBrace < 0) return string.Empty;

        int depth = 0;
        for (int i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[openBrace..(i + 1)];
            }
        }
        return string.Empty;
    }
}
