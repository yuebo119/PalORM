using System.Text.RegularExpressions;

namespace PalORM.Core.Tests;

/// <summary>F07（2026-12-09，P1-05）：单行写复用槽淘汰命令释放失败时只清本槽——
/// Upsert 晋升路径原实现误清 Update 槽、Update 路径误清 Upsert 槽（槽位互换）：
/// 被误清槽的健康命令被无谓丢弃，而本槽的坏命令反而留在槽位。
/// 直接触发该 catch 需要"槽内淘汰命令 Dispose 抛异常"的驱动级故障注入；此处用方法体
/// 文本对账锁定（同 PoolResetCompletenessTests 的源码对账先例）：回归互换即红。</summary>
public sealed class CrudSlotCleanupTests
{
    [Test]
    public async Task UpsertAndUpdateSlotCleanup_ClearsOwnSlotOnly()
    {
        string sourcePath = FindSourceFile("DataSession.Crud.cs");
        string source = await File.ReadAllTextAsync(sourcePath).ConfigureAwait(false);

        string upsertBody = ExtractMethodBody(source, "TryAcquireUpsertCommand");
        string updateBody = ExtractMethodBody(source, "TryAcquireUpdateCommand");

        await Assert.That(upsertBody.Length).IsGreaterThan(0);
        await Assert.That(updateBody.Length).IsGreaterThan(0);

        await Assert.That(upsertBody.Contains("_reusableUpsert.Clear()", StringComparison.Ordinal))
            .IsTrue().Because("Upsert 晋升路径的淘汰失败只清 Upsert 槽");
        await Assert.That(upsertBody.Contains("_reusableUpdate.Clear()", StringComparison.Ordinal))
            .IsFalse().Because("不得误清 Update 槽（槽位互换即 P1-05）");

        await Assert.That(updateBody.Contains("_reusableUpdate.Clear()", StringComparison.Ordinal))
            .IsTrue().Because("Update 晋升路径的淘汰失败只清 Update 槽");
        await Assert.That(updateBody.Contains("_reusableUpsert.Clear()", StringComparison.Ordinal))
            .IsFalse().Because("不得误清 Upsert 槽（槽位互换即 P1-05）");
    }

    /// <summary>从源码文本截出方法体（大括号配平；签名匹配"访问修饰符 … 方法名("）。</summary>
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

    private static string FindSourceFile(string fileName)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "src", "PalORM.Core", fileName)))
            directory = Path.GetDirectoryName(directory);
        return directory is null
            ? throw new InvalidOperationException($"未找到 src/PalORM.Core/{fileName}（从 {AppContext.BaseDirectory} 回溯）")
            : Path.Combine(directory, "src", "PalORM.Core", fileName);
    }
}
