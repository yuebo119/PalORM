namespace PalORM.SourceGen.Tests;

/// <summary>G-06（2026-12-04）：SqlFile/SqlTemplate 生成源码的关键字标识符转义——
/// C# 关键字命名空间/类型/方法名（<c>@namespace</c>/<c>@class</c>/<c>@select</c>）在符号模型上
/// 不带 <c>@</c>，发射前必须补回，否则生成物是 <c>namespace namespace;</c> 这类非法声明。</summary>
public sealed class KeywordIdentifierTests
{
    [Test]
    public async Task EscapeKeywordIdentifiers_HandlesSimpleDottedAndPlainNames()
    {
        await Assert.That(CSharpNaming.EscapeKeywordIdentifiers("class")).IsEqualTo("@class");
        await Assert.That(CSharpNaming.EscapeKeywordIdentifiers("My.class.Models"))
            .IsEqualTo("My.@class.Models");
        await Assert.That(CSharpNaming.EscapeKeywordIdentifiers("Models.Queries"))
            .IsEqualTo("Models.Queries");
        // 上下文关键字（select/var/value…）是合法标识符，无需 @；只有保留关键字才转义。
        await Assert.That(CSharpNaming.EscapeKeywordIdentifiers("select")).IsEqualTo("select");
        await Assert.That(CSharpNaming.EscapeKeywordIdentifiers("void")).IsEqualTo("@void");
    }

    [Test]
    public async Task SqlFile_KeywordNamespaceTypeAndMethod_EmitEscapedIdentifiers()
    {
        const string source = """
            using PalORM;
            namespace @namespace
            {
                public partial class @class
                {
                    [SqlFile("Queries/get.sql")]
                    public static partial string @void();
                }
            }
            """;
        string projectDir = Path.Combine(Path.GetTempPath(), "palorm-sqlfile-keyword-tests");
        string fullPath = Path.Combine(projectDir, "Queries", "get.sql");
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = projectDir };
        var texts = new Microsoft.CodeAnalysis.AdditionalText[]
        {
            new TestAdditionalText(fullPath, "SELECT 1;"),
        };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "SqlFileKeywordConsumer", options, texts);

        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlFile", System.StringComparison.Ordinal))];
        await Assert.That(generated).Contains("namespace @namespace;");
        await Assert.That(generated).Contains("partial class @class");
        await Assert.That(generated).Contains("string @void()");
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
    }

    [Test]
    public async Task SqlTemplate_KeywordNamespace_EmitsEscapedNamespace()
    {
        const string source = """
            using PalORM;
            namespace @namespace
            {
                public class Host
                {
                    [SqlTemplate("ActiveUsers")]
                    public static System.FormattableString Query() => $"SELECT * FROM users";
                }
            }
            """;

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "SqlTemplateKeywordConsumer");

        string generated = result.GeneratedSources[
            result.GeneratedSources.Keys.Single(k => k.StartsWith("SqlTemplate", System.StringComparison.Ordinal))];
        await Assert.That(generated).Contains("namespace @namespace;");
        await Assert.That(generated).Contains("public static readonly global::System.FormattableString ActiveUsers");
        await Assert.That(GeneratorTestHost.FormatErrors(result.OutputCompilation)).IsEmpty();
    }
}
