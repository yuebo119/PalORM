using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>M1-03（7.8.0）：<c>Migrations/</c> 前缀下的 [SqlFile] 方法由源生成器自动收集为
/// 迁移脚本清单——版本名取文件名、down 为 <c>*.down.sql</c>、checksum 为方言段解析后
/// SQL 常量的 SHA-256（编译期固化）、Provider 归一化入清单；非 Migrations 路径不产生清单。</summary>
public sealed class MigrationManifestTests
{
    private const string ManifestHint = "PalORM_MigrationManifest.g.cs";

    private static string ProjectDir => Path.Combine(Path.GetTempPath(), "palorm-migration-manifest-tests");

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1308:NormalizeStringsToUppercase",
        Justification = "清单 checksum 契约为小写十六进制（生成器 ComputeSha256Hex 同口径），此处断言必须同形")]
    private static string Sha256Hex(string content)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [Test]
    public async Task UpScript_ProducesManifestEntryWithVersionNameChecksumAndSql()
    {
        const string source = """
            using PalORM;
            public static partial class Migrations
            {
                [SqlFile("Migrations/0001_init.sql")]
                public static partial string Up0001();
            }
            """;
        const string sql = "CREATE TABLE t (id INTEGER PRIMARY KEY);";
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = ProjectDir };
        var texts = new AdditionalText[]
        {
            new TestAdditionalText(Path.Combine(ProjectDir, "Migrations", "0001_init.sql"), sql),
        };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "MigUpConsumer", options, texts);

        await Assert.That(result.GeneratedSources.ContainsKey(ManifestHint)).IsTrue();
        string manifest = result.GeneratedSources[ManifestHint];
        await Assert.That(manifest).Contains("global::PalORM.MigrationRegistry.Register(");
        await Assert.That(manifest).Contains("\"0001_init\"");
        await Assert.That(manifest).Contains("\"0001_init.sql\"");
        await Assert.That(manifest).Contains("false");
        await Assert.That(manifest).Contains(Sha256Hex(sql));
        await Assert.That(manifest).Contains("CREATE TABLE t (id INTEGER PRIMARY KEY);");
        await Assert.That(manifest).Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]");
    }

    [Test]
    public async Task DownScript_WithProvider_ResolvesSectionAndNormalizesProvider()
    {
        const string source = """
            using PalORM;
            public static partial class Migrations
            {
                [SqlFile("Migrations/0002_x.down.sql", Provider = "mysql")]
                public static partial string Down0002();
            }
            """;
        const string fileContent = "-- @pg\nDROP INDEX a;\n-- @mysql\nDROP INDEX b ON t;\n-- @sqlite\nDROP INDEX c;";
        const string resolved = "DROP INDEX b ON t;";
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = ProjectDir };
        var texts = new AdditionalText[]
        {
            new TestAdditionalText(Path.Combine(ProjectDir, "Migrations", "0002_x.down.sql"), fileContent),
        };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "MigDownConsumer", options, texts);

        string manifest = result.GeneratedSources[ManifestHint];
        await Assert.That(manifest).Contains("\"0002_x\"");
        await Assert.That(manifest).Contains("\"0002_x.down.sql\"");
        await Assert.That(manifest).Contains("true");
        await Assert.That(manifest).Contains("\"mysql\"");
        await Assert.That(manifest).Contains(Sha256Hex(resolved));
        await Assert.That(manifest).Contains("DROP INDEX b ON t;");
    }

    [Test]
    public async Task NonMigrationSqlFile_DoesNotProduceManifest()
    {
        const string source = """
            using PalORM;
            public static partial class Queries
            {
                [SqlFile("Queries/get.sql")]
                public static partial string Get();
            }
            """;
        var options = new Dictionary<string, string> { ["build_property.ProjectDir"] = ProjectDir };
        var texts = new AdditionalText[]
        {
            new TestAdditionalText(Path.Combine(ProjectDir, "Queries", "get.sql"), "SELECT 1;"),
        };

        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(
            source, "MigNoManifestConsumer", options, texts);

        await Assert.That(result.GeneratedSources.ContainsKey(ManifestHint)).IsFalse();
    }
}
