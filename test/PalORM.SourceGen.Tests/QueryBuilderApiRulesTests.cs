using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen.Tests;

/// <summary>PALORM059/060 夹具（API-02/03，方案 §5.2/§7.5；P1-4 B 语义同步 2026-12-05）。
/// <para><b>规则语义</b>：059 拦"链式返回值作为语句丢弃且接收者为临时值"（可变 struct 在变量
/// 接收者上实际生效，不报）；060 在 Select 调用点提示"仅 ToSql/AsDryRun 预览"。两条都限定
/// PalORM.Core 程序集，用户扩展方法天然豁免。</para>
/// <para><b>反向验证</b>：正夹具必须报、负夹具必须不报（变量接收者、赋值、链式、扩展方法）；
/// 两侧都在夹具内，判据收窄不会退化为恒假。</para>
/// </summary>
public sealed class QueryBuilderApiRulesTests
{
    private const string EntityPrelude = """
        using PalORM;

        [Table("users")]
        public sealed class User
        {
            [Key] public long Id { get; set; }
            [Column("name")] public string Name { get; set; } = "";
        }
        """;

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeBodyAsync(string body)
    {
        string source = EntityPrelude + """

            public static class Probe
            {
                public static QueryBuilder<User> Fresh(QueryBuilder<User> b) => b;

                public static void M(QueryBuilder<User> builder)
                {
            """ + body + """
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);
        return diagnostics;
    }

    [Test]
    public async Task PALORM059_TemporaryReceiverAsStatement_Reports()
    {
        // 临时接收者（方法返回值）上的链式调用无效果：条件静默丢失。
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        Fresh(builder).Where($\"id > 0\");");

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM059")).IsEqualTo(1);
        await Assert.That(diagnostics.Single(d => d.Id == "PALORM059").Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
    }

    [Test]
    public async Task PALORM059_VariableReceiverAsStatement_DoesNotReport()
    {
        // B 语义（2026-12-05 A/B 实测定案）：变量接收者上的调用按 ref 修改接收者，实际生效。
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        builder.Where($\"id > 0\");");

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM059")).IsFalse();
    }

    [Test]
    public async Task PALORM059_PropertyReceiverAsStatement_Reports()
    {
        // 属性 getter 返回副本，调用不生效。
        string source = EntityPrelude + """

            public static class Probe
            {
                public static QueryBuilder<User> Cached { get; set; }

                public static void M()
                {
                    Cached.Where($"id > 0");
                }
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM059")).IsEqualTo(1);
    }

    [Test]
    public async Task PALORM059_AssignedResult_DoesNotReport()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        var kept = builder.Where($\"id > 0\");");

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM059")).IsFalse();
    }

    [Test]
    public async Task PALORM059_ChainedToTerminal_DoesNotReportInnerCall()
    {
        // 链式调用（父节点是 Invocation）不触发；终结符 ToSql 返回 string 不在判定面内。
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        string sql = builder.Where($\"id > 0\").ToSql();");

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM059")).IsFalse();
    }

    [Test]
    public async Task PALORM059_UserExtensionMethodAsStatement_DoesNotReport()
    {
        // 扩展方法定义在消费方程序集（ContainingAssembly != PalORM.Core）——程序集限定豁免。
        string source = EntityPrelude + """

            public static class Probe
            {
                public static void M(QueryBuilder<User> builder)
                {
                    builder.LocalExtension();
                }
            }

            public static class UserQueryExtensions
            {
                public static QueryBuilder<User> LocalExtension(this QueryBuilder<User> builder) => builder;
            }
            """;
        (ImmutableArray<Diagnostic> diagnostics, _) = await AnalyzerDiagnosticsTests.AnalyzeAsync(source);

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM059")).IsFalse();
    }

    [Test]
    public async Task PALORM060_SelectCall_ReportsWithoutDoubleReporting059()
    {
        // Select 作为语句：只出 060（能力边界提示），不重复出 059。
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        builder.Select(x => x.Id);");

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM060")).IsEqualTo(1);
        await Assert.That(diagnostics.Any(d => d.Id == "PALORM059")).IsFalse();
    }

    [Test]
    public async Task PALORM060_SelectInChain_Reports()
    {
        // 060 不受"是否为语句"限制：链式 Select 也提示能力边界。
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        var preview = builder.Select(x => x.Id).Take(1);");

        await Assert.That(diagnostics.Count(d => d.Id == "PALORM060")).IsEqualTo(1);
    }

    [Test]
    public async Task PALORM060_NonSelectCall_DoesNotReport()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeBodyAsync(
            "        var q = builder.Where($\"id > 0\");");

        await Assert.That(diagnostics.Any(d => d.Id == "PALORM060")).IsFalse();
    }
}
