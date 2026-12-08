using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace PalORM.SourceGen.Tests;

/// <summary>快照/对称性测试共享的生成器宿主——与 GeneratorPhase2Tests 内私有助手同构，
/// 独立成类避免改动既有测试文件。</summary>
internal static class GeneratorTestHost
{
    internal sealed record GeneratorResult(
        CSharpCompilation OutputCompilation,
        IReadOnlyDictionary<string, string> GeneratedSources,
        ImmutableArray<Diagnostic> Diagnostics = default);

    internal static GeneratorResult RunGenerator(string source, string assemblyName = "SnapshotConsumer")
        => RunGenerator(source, assemblyName, analyzerConfigOptions: null);

    /// <summary>运行生成器，支持注入 analyzerConfigOptions（如 build_property.PalORMAutoTagging=true）。</summary>
    internal static GeneratorResult RunGenerator(
        string source,
        string assemblyName,
        IReadOnlyDictionary<string, string>? analyzerConfigOptions)
        => RunGenerator(source, assemblyName, analyzerConfigOptions, additionalTexts: null);

    /// <summary>运行生成器，支持注入 analyzerConfigOptions 与 AdditionalTexts
    /// （评审 2026-09-02：SqlFile 管线的 .sql 内容经 AdditionalFiles 进入缓存键，
    /// 本注入模拟 targets 自动注入的 **/*.sql）。</summary>
    internal static GeneratorResult RunGenerator(
        string source,
        string assemblyName,
        IReadOnlyDictionary<string, string>? analyzerConfigOptions,
        IEnumerable<AdditionalText>? additionalTexts)
    {
        CSharpCompilation compilation = CreateCompilation([source], assemblyName);

        // 构造 AnalyzerConfigOptionsProvider——源生成器经 context.AnalyzerConfigOptionsProvider 读取
        AnalyzerConfigOptionsProvider configProvider = TestConfigOptionsProvider.Create(
            analyzerConfigOptions ?? new Dictionary<string, string>());

        GeneratorDriver driver = CreateDriver(
            compilation,
            additionalTexts,
            configProvider);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out _);

        GeneratorDriverRunResult runResult = driver.GetRunResult();
        ThrowIfAnyGeneratorThrew(runResult);
        var generatedSources = runResult.Results
            .SelectMany(static result => result.GeneratedSources)
            .ToDictionary(
                static generated => generated.HintName,
                static generated => generated.SourceText.ToString(),
                StringComparer.Ordinal);
        // ITM-719：生成器自身上报的诊断（如 PALORM045/046）——供失败面断言
        ImmutableArray<Diagnostic> diagnostics = [.. runResult.Diagnostics];
        return new GeneratorResult((CSharpCompilation)outputCompilation, generatedSources, diagnostics);
    }

    /// <summary>统一 driver 构造：parseOptions 取自 compilation，生成器固定 PalORMGenerator。
    /// 三处内联复制（本类两处 + SqlDiagnosticsAdversarialTests）已收敛到此处。</summary>
    internal static GeneratorDriver CreateDriver(
        CSharpCompilation compilation,
        IEnumerable<AdditionalText>? additionalTexts,
        AnalyzerConfigOptionsProvider optionsProvider)
    {
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        return CSharpGeneratorDriver.Create(
            [new PalORMGenerator().AsSourceGenerator()],
            additionalTexts?.ToImmutableArray() ?? [],
            parseOptions: parseOptions,
            optionsProvider: optionsProvider);
    }

    /// <summary>生成器异常（CS8785 的根信号）必须让测试失败；空生成物不是合法结果。</summary>
    internal static void ThrowIfAnyGeneratorThrew(GeneratorDriverRunResult runResult)
    {
        foreach (GeneratorRunResult result in runResult.Results)
            TestGuards.ThrowIfGeneratorThrew(result.Exception, TestGuards.GeneratorName(result.Generator));
    }

    /// <summary>单趟运行并返回 SqlFile 生成源（指定 .sql 内容）。
    /// 评审 2026-09-02 第二批：锁定"内容→嵌入产物"的映射行为。增量失效本身由管线结构保证
    /// （SqlFileContent 值相等进入缓存键）；公共 Roslyn API 无 additional-text 变更注入面
    /// （GeneratorDriver 无 WithChangedAdditionalText，已实测 SDK 11 内置 Roslyn），故以
    /// 独立双跑锁定映射、不伪造增量断言。</summary>
    internal static string RunGeneratorWithSqlContent(
        string source,
        string assemblyName,
        IReadOnlyDictionary<string, string> analyzerConfigOptions,
        string sqlPath,
        string content)
    {
        CSharpCompilation compilation = CreateCompilation([source], assemblyName);
        AnalyzerConfigOptionsProvider configProvider = TestConfigOptionsProvider.Create(analyzerConfigOptions);

        GeneratorDriver driver = CreateDriver(
            compilation,
            [new TestAdditionalText(sqlPath, content)],
            configProvider);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        ThrowIfAnyGeneratorThrew(driver.GetRunResult());

        return driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .First(static generated => generated.HintName.StartsWith("SqlFile", StringComparison.Ordinal))
            .SourceText.ToString();
    }

    /// <summary>单源版本——委托给多语法树版本，两条路径共用同一套引用与选项。</summary>
    internal static CSharpCompilation CreateCompilation(string source, string assemblyName)
        => CreateCompilation([source], assemblyName);

    /// <summary>一实体一语法树的 compilation——增量缓存按语法树粒度生效，
    /// 单文件布局测不出真实工程的增量行为（见 RegistryIncrementalCostTests）。</summary>
    internal static CSharpCompilation CreateCompilation(IEnumerable<string> sources, string assemblyName)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview)
            .WithFeatures([new KeyValuePair<string, string>("InterceptorsNamespaces", "PalORM.Generated")]);

        return CSharpCompilation.Create(
            assemblyName,
            [.. sources.Select(text => CSharpSyntaxTree.ParseText(text, parseOptions))],
            TestReferences.PlatformAndPalORMReferences.DistinctBy(static reference => reference.Display, StringComparer.Ordinal),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    internal static string FormatErrors(Compilation compilation)
        => string.Join("\n", compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.ToString()));
}

/// <summary>
/// 测试用 AnalyzerConfigOptionsProvider——把字典转为 GlobalOptions 供源生成器读取。
/// 用于测试 PalORMAutoTagging 等 build_property 开关。
/// </summary>
internal sealed class TestConfigOptionsProvider : AnalyzerConfigOptionsProvider
{
    private readonly TestGlobalOptions _globalOptions;

    private TestConfigOptionsProvider(IReadOnlyDictionary<string, string> options)
    {
        _globalOptions = new TestGlobalOptions(options);
    }

    internal static TestConfigOptionsProvider Create(IReadOnlyDictionary<string, string> options)
        => new(options);

    public override AnalyzerConfigOptions GlobalOptions => _globalOptions;
    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => TestGlobalOptions.Empty;
    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => TestGlobalOptions.Empty;

    private sealed class TestGlobalOptions : AnalyzerConfigOptions
    {
        internal static readonly TestGlobalOptions Empty = new(new Dictionary<string, string>());
        private readonly IReadOnlyDictionary<string, string> _options;

        internal TestGlobalOptions(IReadOnlyDictionary<string, string> options)
        {
            _options = options;
        }

        public override bool TryGetValue(string key, out string value)
        {
            if (_options.TryGetValue(key, out string? v))
            {
                value = v;
                return true;
            }
            value = "";
            return false;
        }
    }
}

/// <summary>测试用 AdditionalText——内存内容模拟 targets 注入的 **/*.sql（零磁盘 IO）。</summary>
internal sealed class TestAdditionalText(string path, string content) : AdditionalText
{
    public override string Path { get; } = path;

    public override SourceText GetText(CancellationToken cancellationToken = default)
        => SourceText.From(content);
}
