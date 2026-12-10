using System.Text.RegularExpressions;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>V11（2026-12-10）：执行入口注册表与架构门禁——S01 统一模板未落地期间的防漏网。
/// <para><b>两条机械判据</b>：① 每个已登记的执行内核方法体必须含其门禁调用（读内核
/// <c>EnterReadOnly</c>、写内核 <c>Enter()</c>）——删掉任一入口的门禁即红；② 公开 Async
/// 终结符必须与登记表双向一致（新增入口漏登记即红，防"执行骨架按入口复制"的放大链）。
/// 删除某入口的 <c>EnterReadOnly</c> 后本测试必须失败（变异探针纪律，方案 §11.10）。</para></summary>
public sealed class ExecutionEntrypointRegistryTests
{
    /// <summary>执行内核/模板 → 门禁标记（源码文件 + 方法名 + 方法体内必须出现的门禁接线）。
    /// 新增执行内核时必须在此登记（第二项测试会因反射覆盖缺失而红）。
    /// S01（2026-12-10）：ToList 已迁移到统一模板——门禁点收敛到 ExecutionTemplate.ExecuteEntryAsync，
    /// 入口方法体必须含模板调用（删模板的 EnterReadOnly 或删入口的模板调用都会使本测试红）。</summary>
    private static readonly (string File, string Method, string Gate)[] RegisteredKernels =
    [
        ("ExecutionTemplate.cs", "ExecuteEntryAsync", "EnterReadOnly"),
        ("QueryBuilderExtensions.cs", "ExecuteQueryAsync", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteForEachAsync", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ExecuteQueryRowsAsync", "ExecutionTemplate.ExecuteEntryAsync"),
        ("QueryBuilderExtensions.cs", "ToPageEntryAsync", "EnterReadOnly"),
        ("QueryBuilderExtensions.cs", "ExecuteWriteCoreAsync", ".Enter("),
        ("QueryBuilderExtensions.cs", "ExecuteAggregateScalarAsync", "ExecutionTemplate.ExecuteEntryAsync"),
    ];

    /// <summary>builder 公开终结符清单（反射抽取，与登记表双向对账）。</summary>
    private static readonly string[] RegisteredPublicTerminals =
    [
        "ToListAsync", "ForEachAsync", "FirstAsync", "FirstOrDefaultAsync",
        "SingleAsync", "SingleOrDefaultAsync", "ToPageAsync",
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

        foreach ((string file, string method, string gate) in RegisteredKernels)
        {
            string source = await File.ReadAllTextAsync(Path.Combine(directory!, "src", "PalORM.Core", file));
            string body = ExtractMethodBody(source, method);
            await Assert.That(body.Length).IsGreaterThan(0)
                .Because($"内核 {method} 未在 {file} 找到（重命名/移动后需同步登记表）");
            await Assert.That(body.Contains(gate, StringComparison.Ordinal)).IsTrue()
                .Because($"执行内核 {method} 缺少门禁 {gate}——删除入口门禁必须使本测试红（V11 变异探针判据）");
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
