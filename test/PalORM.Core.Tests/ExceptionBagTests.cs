using System.Text.RegularExpressions;

namespace PalORM.Core.Tests;

/// <summary>S06（2026-12-10）：异常保留统一语义——「首异常为主、后续清理异常挂 Data」。
/// ① <see cref="ExceptionBag.Attach"/> 的键语义（首次精确键、后续后缀、不覆盖）；
/// ② SessionBatch 的 finally 释放必须走挂链而非裸抛（源码对账，防回退为"覆盖主异常"）。</summary>
public sealed class ExceptionBagTests
{
    [Test]
    public async Task Attach_NullPrimary_PromotesCleanup()
    {
        var cleanup = new InvalidOperationException("cleanup");
        Exception result = ExceptionBag.Attach(null, cleanup);
        await Assert.That(result).IsSameReferenceAs(cleanup);
    }

    [Test]
    public async Task Attach_FirstUsesExactKey_SubsequentUsesSuffix()
    {
        var primary = new InvalidOperationException("primary");
        var first = new IOException("first");
        var second = new IOException("second");

        _ = ExceptionBag.Attach(primary, first, "PalORM.TestCleanup");
        _ = ExceptionBag.Attach(primary, second, "PalORM.TestCleanup");

        await Assert.That(primary.Data["PalORM.TestCleanup"]).IsSameReferenceAs(first);
        await Assert.That(primary.Data["PalORM.TestCleanup1"]).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Attach_SameReference_IsIgnored()
    {
        var primary = new InvalidOperationException("primary");
        Exception result = ExceptionBag.Attach(primary, primary);
        await Assert.That(result).IsSameReferenceAs(primary);
        await Assert.That(primary.Data.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SessionBatch_Finally_AttachesCleanupInsteadOfThrowing()
    {
        // 源码对账：两处 finally 释放（DbBatch 与共享命令）都必须用 catch-when(primary) 挂链，
        // 裸 await DisposeAsync() 会让清理异常覆盖在飞异常（S06 修复前形态）。
        string sourcePath = FindSourceFile("SessionBatch.cs");
        string source = await File.ReadAllTextAsync(sourcePath).ConfigureAwait(false);

        int attachCount = Regex.Count(source, @"ExceptionBag\.Attach\(primary, cleanup\)");
        await Assert.That(attachCount).IsGreaterThanOrEqualTo(2)
            .Because("DbBatch 与共享命令两处 finally 都必须挂链（S06 的两处修复点）；"
                + "删除任一 Attach（换回裸 await DisposeAsync）即红");
    }

    private static string FindSourceFile(string fileName)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "src", "PalORM.Core", fileName)))
            directory = Path.GetDirectoryName(directory);
        return directory is null
            ? throw new InvalidOperationException($"未找到 src/PalORM.Core/{fileName}")
            : Path.Combine(directory, "src", "PalORM.Core", fileName);
    }
}
