namespace PalORM.SourceGen.Tests;

/// <summary>方案 §5.2/§5.4：三个裸串入口的统一注入责任契约段（T7）。
/// 只钉源码 XML doc 的关键词——文档承诺没有门禁必然回退。</summary>
public sealed class UnsafeSqlEntryContractTests
{
    [Test]
    [Arguments("src/PalORM.Core/DataSession.Compiled.cs",
        "public CompiledQuery<T, TProvider> Compile<T>(string sql")]
    [Arguments("src/PalORM.Core/QueryBuilder.cs",
        "public QueryBuilder<T> Raw(string literal)")]
    [Arguments("src/PalORM.Core/QueryBuilder.cs",
        "public QueryBuilder<T> UnsafeWindowOver(string func, string over)")]
    public async Task EntryXmlDoc_HasInjectionResponsibilityRemarks(string file, string signature)
    {
        string doc = DocCommentFor(Path.Combine(TestRepo.Root(), file), signature);

        await Assert.That(doc).IsNotEmpty()
            .Because($"{signature} 必须有紧邻的 XML doc");
        await Assert.That(doc).Contains("<remarks>");
        await Assert.That(doc).Contains("不转义");
        await Assert.That(doc).Contains("调用方责任");
        await Assert.That(doc).Contains("安全替代");
    }

    [Test]
    public async Task Readme_HasRawStringEntrySecuritySection()
    {
        string zh = await File.ReadAllTextAsync(Path.Combine(TestRepo.Root(), "README.md"));
        string en = await File.ReadAllTextAsync(Path.Combine(TestRepo.Root(), "README.en.md"));

        await Assert.That(zh).Contains("裸串入口与安全用法");
        await Assert.That(en).Contains("Raw-string entry points and safe usage");
    }

    /// <summary>取签名行之前最近的 XML doc 块（跳过特性/空行）。</summary>
    private static string DocCommentFor(string file, string signature)
    {
        string[] lines = File.ReadAllLines(file);
        int signatureIndex = Array.FindIndex(lines,
            line => line.Contains(signature, StringComparison.Ordinal));
        if (signatureIndex < 0) return "";

        int cursor = signatureIndex - 1;
        while (cursor >= 0 && !lines[cursor].TrimStart().StartsWith("///", StringComparison.Ordinal))
            cursor--;
        if (cursor < 0) return "";

        var doc = new List<string>();
        while (cursor >= 0 && lines[cursor].TrimStart().StartsWith("///", StringComparison.Ordinal))
        {
            doc.Add(lines[cursor]);
            cursor--;
        }
        doc.Reverse();
        return string.Join("\n", doc);
    }
}
