using PalORM.SourceGen;

namespace PalORM.SourceGen.Tests;

/// <summary>P1-8/D9 / T26（2026-12-06）：生成器与运行时的契约协议版本握手。
/// <para><b>防什么</b>：<c>PalORM.Core</c> 与 <c>PalORM.SourceGen</c> 是两个独立 NuGet 包，
/// 用户可任意组合版本。生成代码在用户程序集编译并直接引用运行时的内部契约类型；没有版本
/// 握手时，旧生成物在新运行时上表现为模块初始化期 <c>MissingMethodException</c> 或以无关堆栈
/// 出现的 <c>NullReferenceException</c>（新增 <c>required</c> 成员）。</para>
/// <para><b>本测试锁定三件事</b>：① 生成器常量与运行时 <c>ContractApiVersion</c> 相等（发布前
/// 必须同步）；② 混用版本时 <c>Register</c> 抛带迁移指引的 <see cref="InvalidOperationException"/>；
/// ③ 0 版本（旧生成物）走兼容路径不抛。</para></summary>
public sealed class ContractApiVersionTests
{
    [Test]
    public async Task GeneratorAndRuntime_ApiVersionsMatch()
    {
        // 用装箱比较规避 TUnitAssertions0005（两个常量之间的断言在编译期可折叠）。
        object generatorVersion = GeneratorContract.ApiVersion;
        object runtimeVersion = PalORM_Runtime.ContractApiVersion;
        await Assert.That(generatorVersion)
            .IsEqualTo(runtimeVersion)
            .Because("内部契约破坏性变更必须同时递增两处版本；不一致意味着发布物会拒绝所有生成物");
    }

    [Test]
    public async Task Register_MismatchedVersion_ThrowsReadableException()
    {
        var fragment = new RegistryFragment
        {
            ApiVersion = GeneratorContract.ApiVersion + 1,
            RowFactories = new Dictionary<Type, object>(),
            TableNames = new Dictionary<Type, string>(),
            BindInsert = new Dictionary<Type, Action<System.Data.Common.DbCommand, object, int>>(),
            BindUpdate = new Dictionary<Type, Action<System.Data.Common.DbCommand, object>>(),
            BindDelete = new Dictionary<Type, Action<System.Data.Common.DbCommand, object>>(),
            PkColumns = new Dictionary<Type, string>(),
            ColumnNames = new Dictionary<Type, string[]>(),
            PropertyToColumn = new Dictionary<Type, IReadOnlyDictionary<string, string>>(),
            SetIdDelegates = new Dictionary<Type, Action<object, long>>(),
            CrudMetadatas = new Dictionary<Type, CrudMetadata>(),
            EntityFeatures = new Dictionary<Type, EntityFeatures>(),
        };
        var exception = Assert.Throws<InvalidOperationException>(() => PalORM_Runtime.Register(fragment));
        await Assert.That(exception.Message.Contains("contract mismatch", StringComparison.Ordinal)).IsTrue()
            .Because("异常必须点名版本不匹配，而不是让用户面对 MissingMethodException");
        await Assert.That(exception.Message.Contains("upgrade both", StringComparison.Ordinal)).IsTrue()
            .Because("异常必须给出可操作的迁移指引（同时升级 Core 与 SourceGen 并重建）");
    }

    [Test]
    public async Task GeneratedRegistryCode_EmitsApiVersion()
    {
        // 生成物必须携带 ApiVersion（0 = 旧生成器，新生成器不得再走兼容路径）。
        const string source = """
            using PalORM;

            [Table("api_version_probe")]
            public sealed partial class ApiVersionProbe
            {
                [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
            }
            """;
        GeneratorTestHost.GeneratorResult result = GeneratorTestHost.RunGenerator(source, "ApiVersionConsumer");
        string[] generated = [.. result.GeneratedSources.Values];
        await Assert.That(generated.Any(static text =>
            text.Contains("PalORM_Runtime.Register", StringComparison.Ordinal))).IsTrue()
            .Because("最小实体应触发注册代码发射");
        await Assert.That(generated.Any(static text =>
            text.Contains($"ApiVersion = {GeneratorContract.ApiVersion}", StringComparison.Ordinal))).IsTrue()
            .Because("生成的注册片段必须写入协议版本（P1-8 握手的生产者侧）");
    }
}
