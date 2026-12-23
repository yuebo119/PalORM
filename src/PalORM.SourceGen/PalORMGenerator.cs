using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PalORM.SourceGen;

/// <summary>PalORM 源生成器入口——IIncrementalGenerator。
/// <para><b>为什么用 IIncrementalGenerator 而非 ISourceGenerator</b>: 增量编译只重新生成变更的实体类型,
/// 避免全量重建——大型项目(100+实体)构建时间从 30s→2s。</para>
/// <para><b>Pipeline 设计</b>: ForAttributeWithMetadataName 收集所有 [Table] 类→逐模型独立生成→
/// Collect() 聚合生成 Registry(ModuleInitializer)。每个 Emitter 只处理自己的代码生成逻辑。</para>
/// <para><b>SqlFile 文件内容</b>: .sql 文件经 AdditionalFiles（targets 自动注入 **/*.sql）进入
/// 管线，内容成为增量缓存键——仅编辑 .sql 也重新生成（评审 2026-09-02，消除 ITM-585）。
/// 注：RS1041 只约束生成器 TFM，AdditionalTextsProvider 在 netstandard2.0 可用——旧注释
/// "RS1041 故不能用 AdditionalTexts"系误注，已随本重构更正。</para></summary>
[Generator]
public sealed class PalORMGenerator : IIncrementalGenerator
{
    /// <summary>PALORM045（评审 2026-09-02）：生成器 transform 失败面的兜底诊断。
    /// 正常构建下失败面对应的分析器诊断（PALORM015/016/022/042/043/044）多为 Error——
    /// 编译已失败，本 Warning 不改变结果；当分析器规则被 .editorconfig/ruleset 降级或关闭时，
    /// 实体被生成器静默跳过、编译期零反馈直到运行期 not registered——本诊断是该场景的
    /// 唯一编译期线索，故固定发射、不可关闭。位置为 None：兜底提示按实体名检索，
    /// 精确定位属分析器诊断职责（增量缓存键不能携带 Location）。</summary>
    internal static readonly DiagnosticDescriptor EntitySkippedByGenerator = new(
        id: "PALORM045",
        title: "Entity was skipped by the PalORM source generator",
        messageFormat: "Entity '{0}' was skipped by the PalORM source generator: {1}. "
            + "If no PALORM diagnostic marks the cause, an analyzer rule was probably suppressed via .editorconfig or a ruleset, and the entity would fail at runtime with 'not registered'.",
        category: "PalORM",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // ── 实体表模型 ──
        // 评审 2026-09-02：transform 返回 EntityModelResult（含失败原因）——失败实体经
        // PALORM045 兜底诊断显式呈现，成功模型进入下方 tableModels 管线（原行为不变）。
        var entityModels = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                "PalORM.TableAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,  // r15-N1：analyzer 含 record，生成器漏收致 [Table] record 静默跳过
                transform: static (ctx, _) => TableModel.FromContext(ctx))
            .WithComparer(EqualityComparer<EntityModelResult>.Default);

        var tableModels = entityModels
            .Where(static r => r.Model is not null)
            .Select(static (r, _) => r.Model!)
            // v5.0 优化：显式用值相等比较器——TableModel 是 sealed record（有 Equals/GetHashCode），
            // 但 Roslyn 增量管道默认用 ReferenceEqualityComparer，导致实体未变更时仍重新生成。
            // WithComparer 让管道用值相等判断，提高增量缓存命中率（大项目构建时间进一步降低）。
            .WithComparer(EqualityComparer<TableModel>.Default);

        // ── 方言选择性发射（GEN-008，2026-09-23）──
        // build_property.PalORMTargetDialects（逗号分隔：postgresql/mysql/sqlite）；缺省/空 = 三方言全发射。
        // 经 CompilerVisibleProperty 传入（同 PalORMAutoTagging）。未目标方言不发射 SQL 载荷，
        // 运行时取到即响亮失败（CommandSqlByDialect.Get 守卫）。
        // R3-S4（2026-10-12）：定义前移——CommandFactory 的逐模型发射也需要方言（PG 专属
        // 方法族门控），与 Registry 共用同一 provider。
        var dialectSelection = context.AnalyzerConfigOptionsProvider.Select(
            static (provider, _) => DialectSelection.Parse(
                provider.GlobalOptions.TryGetValue("build_property.PalORMTargetDialects", out string? v)
                    ? v
                    : null));

        // v5.0 优化：合并 3 次独立 RegisterSourceOutput 为 1 次（减少增量管道回调 3→1）。
        // RowFactory / CommandFactory / Migration 互不依赖，可在一个回调内生成全部源文件。
        context.RegisterSourceOutput(tableModels.Combine(dialectSelection), static (spc, pair) =>
        {
            spc.AddSource(CreateStableHintName("RowFactory", pair.Left.EntityTypeName), RowFactoryEmitter.Generate(pair.Left));
            spc.AddSource(CreateStableHintName("CommandFactory", pair.Left.EntityTypeName), CommandFactoryEmitter.Generate(pair.Left, pair.Right));
            spc.AddSource(CreateStableHintName("Migration", pair.Left.EntityTypeName), MigrationEmitter.Generate(pair.Left));
        });

        // Registry: ModuleInitializer (Phase 1)
        context.RegisterSourceOutput(tableModels.Collect().Combine(dialectSelection), static (spc, input) =>
        {
            spc.AddSource("PalORM_Registry.g.cs",
                RegistryEmitter.Generate(new EquatableArray<TableModel>(input.Left), input.Right));
        });

        // PALORM045 兜底（评审 2026-09-02）：transform 失败面显式呈现——正常构建下对应
        // 分析器诊断（多为 Error）先行阻断编译，本 Warning 无感；分析器规则被抑制时它是
        // 唯一编译期线索（否则实体静默不注册，运行期才报 not registered）。
        context.RegisterSourceOutput(
            entityModels.Where(static r => r.Model is null),
            static (spc, failure) => spc.ReportDiagnostic(Diagnostic.Create(
                EntitySkippedByGenerator, Location.None,
                failure.EntityDisplayName ?? "<unknown>",
                failure.FailureReason ?? "unknown reason")));

        // ── R1（v6.0）：[Projection] 只读物化模型（DTO/投影）──
        // 与实体管线同构：transform（ProjectionModel.FromContext）→ 逐模型 RowFactory →
        // Collect 聚合独立注册片段（只填 RowFactories，见 ProjectionEmitter）。
        // 投影不生成 CommandFactory/Migration、不进 TableNames（MigrateAsync 不建表）。
        var projectionModels = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                "PalORM.ProjectionAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax,
                transform: static (ctx, _) => ProjectionModel.FromContext(ctx))
            .WithComparer(EqualityComparer<ProjectionModelResult>.Default);

        context.RegisterSourceOutput(
            projectionModels.Where(static r => r.Model is not null),
            static (spc, result) => spc.AddSource(
                CreateStableHintName("RowFactory", result.Model!.EntityTypeName),
                ProjectionEmitter.GenerateRowFactory(result.Model)));

        context.RegisterSourceOutput(
            projectionModels.Collect(),
            static (spc, results) =>
            {
                ProjectionModel[] models = results
                    .Where(static r => r.Model is not null)
                    .Select(static r => r.Model!)
                    .ToArray();
                if (models.Length == 0) return;  // 无投影：零生成物（不发射空注册文件）
                spc.AddSource("PalORM_ProjectionRegistry.g.cs",
                    ProjectionEmitter.GenerateRegistry(new EquatableArray<ProjectionModel>(models)));
            });

        // 投影失败面同款 PALORM045 兜底（形态校验/互斥跳过可检索）。
        context.RegisterSourceOutput(
            projectionModels.Where(static r => r.Model is null),
            static (spc, failure) => spc.ReportDiagnostic(Diagnostic.Create(
                EntitySkippedByGenerator, Location.None,
                failure.EntityDisplayName ?? "<unknown>",
                failure.FailureReason ?? "unknown reason")));

        // ── SqlFile: [SqlFile("path.sql")] 特性 → 编译时嵌入 SQL (Phase 4) ──
        // 评审 2026-09-02：两阶段管线——ExtractMethodModel（transform，零 IO、缓存键=语法+符号）
        // 与 Render（RegisterSourceOutput，路径校验 + AdditionalFiles 内容查找）。.sql 内容经
        // AdditionalFiles 进缓存键：仅编辑 .sql 也重新生成（消除 ITM-585 陈旧缓存）。
        var sqlFileMethods = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                "PalORM.SqlFileAttribute",
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, _) => SqlFileEmitter.ExtractMethodModel(ctx))
            .Where(static m => m is not null)
            // ITM-653(r4)：模型为 record（值相等）——WithComparer+Collect 启用增量按值命中
            .WithComparer(EqualityComparer<SqlFileEmitter.SqlFileMethodModel?>.Default)
            .Collect();

        var sqlFileTexts = context.AdditionalTextsProvider
            .Where(static t => t.Path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(static (text, ct) => SqlFileEmitter.SqlFileContent.FromAdditionalText(text, ct))
            .Collect();

        var palormProjectDir = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue("build_property.ProjectDir", out string? dir)
                    ? dir : null);

        // 方案 §4.8：PalORMSqlChecks = off / lexical / full，默认 lexical。未声明或未知值
        // 一律按开启处理（fail-open：拼错开关名不应静默关闭检查）。
        var sqlChecksOption = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue("build_property.PalORMSqlChecks", out string? value)
                    ? value : null);

        context.RegisterSourceOutput(
            sqlFileMethods.Combine(sqlFileTexts).Combine(palormProjectDir).Combine(sqlChecksOption),
            static (spc, tuple) =>
            {
                (ImmutableArray<SqlFileEmitter.SqlFileMethodModel?> methods,
                    ImmutableArray<SqlFileEmitter.SqlFileContent> texts) = tuple.Left.Left;
                string? projectDir = tuple.Left.Right;
                bool sqlChecksEnabled = !string.Equals(tuple.Right, "off", StringComparison.OrdinalIgnoreCase);
                // 同一 .sql 可被多个 [SqlFile] 方法引用（同/异 Provider），同一位置的同一条
                // 诊断只报一次——否则错误列表出现重复条目，构建日志也被放大。
                var reportedDiagnostics = new HashSet<string>(StringComparer.Ordinal);
                List<SqlFileEmitter.SqlFileMigrationModel> migrations = [];
                bool hasMigrationFailure = false;
                foreach (SqlFileEmitter.SqlFileMethodModel? model in methods)
                {
                    if (model is null) continue;
                    SqlFileEmitter.SqlFileRenderResult render =
                        SqlFileEmitter.Render(model, texts, projectDir, sqlChecksEnabled);
                    if (render.Source is not null)
                        spc.AddSource(model.HintName, render.Source);
                    bool migrationSqlInvalid = render.IsMigrationDeclaration && HasMigrationSqlError(render.Issues);
                    if (render.IsMigrationDeclaration && (render.Migration is null || migrationSqlInvalid))
                        hasMigrationFailure = true;
                    if (render.IsMigrationDeclaration && render.Migration is null)
                    {
                        string failure = render.FailureMessage ?? "migration declaration could not be resolved";
                        string diagnosticKey = "migration-failure|" + model.RelativePath + "|" + failure;
                        if (reportedDiagnostics.Add(diagnosticKey))
                        {
                            spc.ReportDiagnostic(Diagnostic.Create(
                                SqlFileEmitter.InvalidSqlStructure,
                                Location.None,
                                $"SqlFile migration declaration '{model.RelativePath}' could not be resolved: {failure}"));
                        }
                    }
                    if (render.Migration is not null && !migrationSqlInvalid)
                        migrations.Add(render.Migration);

                    // 方案 §4.4：诊断定位到 .sql 文件（IDE 可跳转）；GenerateError 路径无
                    // 文件快照时不带位置。L1-L7 归 061，L8 归 062（L9 走既有 Obsolete 通道，
                    // 不进入本循环）。
                    foreach (SqlLexicalValidator.SqlIssue issue in render.Issues)
                    {
                        string key = (render.SqlFilePath ?? "") + "|" + issue.Offset + "|"
                            + issue.Code + "|" + issue.Message;
                        if (!reportedDiagnostics.Add(key)) continue;
                        DiagnosticDescriptor descriptor = issue.Code == "L8"
                            ? SqlFileEmitter.MalformedSqlPlaceholder
                            : SqlFileEmitter.InvalidSqlStructure;
                        spc.ReportDiagnostic(Diagnostic.Create(
                            descriptor, CreateSqlIssueLocation(render.SqlFilePath, issue), issue.Message));
                    }

                    if (render.ChecksDegraded
                        && reportedDiagnostics.Add((render.SqlFilePath ?? "") + "|degraded"))
                    {
                        // 方案 §4.6：超限文件只跑 L1/L2/L7——发 Info 让降级本身可见（不阻断）。
                        spc.ReportDiagnostic(Diagnostic.Create(
                            SqlFileEmitter.SqlChecksDegraded,
                            CreateSqlIssueLocation(render.SqlFilePath, default),
                            "file is larger than 256 KB, so only block-comment (L1), single-quote (L2) and control-character (L7) checks ran"));
                    }
                }
                // M1（2026-12-17）：Migrations/ 前缀脚本自动收集为迁移清单（无迁移脚本时不产生此生成物）。
                // M01：任一迁移声明解析失败时不发布残缺清单——错误已上报，避免部分版本进入生成物。
                if (migrations.Count > 0 && !hasMigrationFailure)
                {
                    spc.AddSource(
                        "PalORM_MigrationManifest.g.cs",
                        SqlFileEmitter.GenerateMigrationManifest(migrations));
                }
            });

        // ── SqlTemplate: [SqlTemplate("name")] → 预编译 SQL 常量 (Phase 5) ──
        // ITM-573：Collect 后按 (Namespace, TemplateName) 去重——两个方法挂同名模板此前
        // 各自生成同名字段（双 partial class → CS0102，错误指向 .g.cs 难定位）。
        // ITM-662：重名现在发射 PALORM041 Error 诊断（不再静默丢弃）——下方 RegisterSourceOutput 执行。
        var sqlTemplates = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                "PalORM.SqlTemplateAttribute",
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, ct) => SqlTemplateEmitter.Generate(ctx, ct))
            .Where(static m => m is not null)
            // ITM-653(r4)：SqlTemplateModel 为 record（值相等）——同上启用增量按值缓存
            .WithComparer(EqualityComparer<SqlTemplateEmitter.SqlTemplateModel?>.Default)
            .Collect();

        context.RegisterSourceOutput(sqlTemplates, static (spc, models) =>
        {
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models
                .OfType<SqlTemplateEmitter.SqlTemplateModel>()
                .OrderBy(static m => m.MethodIdentity, StringComparer.Ordinal))
            {
                // ITM-719(r20)：声明不受支持（关键字名/宿主形状/带参泛型）——报 PALORM046
                // 且不生成字段（生成物会不可编译，错误指向 .g.cs）。
                // ITM-900（r24 待办收口）：携带声明位置——Location.None 上报时 IDE 错误列表
                // 不可跳转（与 PALORM001-053 的带锚点口径对齐）
                if (model.InvalidReason is not null)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        SqlTemplateEmitter.InvalidSqlTemplateDeclaration,
                        model.DeclarationLocation?.ToLocation() ?? Location.None,
                        model.MethodIdentity, model.InvalidReason));
                    continue;
                }
                if (!emitted.Add($"{model.Namespace}.{model.TemplateName}"))
                {
                    // ITM-662：重名必须显式报错——静默 continue 让第二个模板的 SQL
                    // 永远不可用且用户不知情（拿错 SQL 族）。
                    spc.ReportDiagnostic(Diagnostic.Create(
                        SqlTemplateEmitter.DuplicateSqlTemplateName,
                        model.DeclarationLocation?.ToLocation() ?? Location.None,
                        model.TemplateName, model.Namespace));
                    continue;
                }
                spc.AddSource(
                    CreateStableHintName("SqlTemplate", model.MethodIdentity),
                    SqlTemplateEmitter.Render(model));
            }
        });

        // ── Auto Tagging Interceptor（6 个终态方法，opt-in）──
        // 4 个硬假设已验证通过（PoC 阶段）：
        //   A. CSharpExtensions.GetInterceptableLocation 在 Roslyn 5.6.0 可用（扩展方法，非 SemanticModel 实例方法）
        //   B. netstandard2.0 源生成器项目可调用该 API
        //   C. SyntaxProvider.CreateSyntaxProvider + 谓词正确检测调用点（targets=1 实测）
        //   D. net11 AOT publish 0 警告（Interceptors 与 NativeAOT 完全兼容）
        // 配置经 CompilerVisibleProperty ItemGroup 传递到 GlobalOptions["build_property.PalORMAutoTagging"]。
        var autoTaggingEnabled = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue("build_property.PalORMAutoTagging", out string? v)
                && string.Equals(v, "true", System.StringComparison.OrdinalIgnoreCase));

        // 检测 9 个终态方法调用点；transform 只回传语法节点（零语义工作）——语义提取
        // （GetOperation/GetInterceptableLocation）在输出段经 CompilationProvider 门控，
        // 开关关闭（默认态）对所有消费者零语义成本（EPSL 2026-10-11 审计 B 批 #3；transform
        // 拿不到 options 无法自行短路，取舍见 AutoTaggingEmitter.ExtractTargets 注释）。
        // 节点级缓存 = 引用相等（SyntaxNode 不覆写 Equals；GEN-014 的过度失效安全方向
        // 保持——节点一变即重收集）。
        var terminalCalls = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => AutoTaggingEmitter.IsTerminalCall(node),
            transform: static (ctx, _) => (InvocationExpressionSyntax)ctx.Node)
            .Collect();

        context.RegisterSourceOutput(
            autoTaggingEnabled.Combine(terminalCalls).Combine(context.CompilationProvider),
            static (spc, tuple) =>
            {
                if (!tuple.Left.Left) return;  // 开关关闭：零生成物、零语义查询
                spc.AddSource("PalORM_AutoTagging.g.cs",
                    AutoTaggingEmitter.Generate(AutoTaggingEmitter.ExtractTargets(
                        tuple.Left.Right, tuple.Right, spc.CancellationToken)));
            });
    }

    internal static string CreateStableHintName(string prefix, string symbolIdentity)
        => $"{prefix}_{SanitizeHintName(symbolIdentity)}_{ComputeStableHash(symbolIdentity):x8}.g.cs";

    /// <summary>PALORM061/062 的诊断位置：.sql 文件绝对路径 + 原始偏移与行列（方案 §4.4）。
    /// 无文件快照（GenerateError 路径不应带词法 Issue）时退回 Location.None。</summary>
    private static bool HasMigrationSqlError(EquatableArray<SqlLexicalValidator.SqlIssue> issues)
    {
        foreach (SqlLexicalValidator.SqlIssue issue in issues)
        {
            if (issue.Code != "L8")
                return true;
        }
        return false;
    }

    private static Location CreateSqlIssueLocation(string? sqlFilePath, SqlLexicalValidator.SqlIssue issue)
    {
        if (sqlFilePath is null || sqlFilePath.Length == 0)
            return Location.None;
        var span = new Microsoft.CodeAnalysis.Text.TextSpan(issue.Offset, Math.Max(1, issue.Length));
        var lineSpan = new Microsoft.CodeAnalysis.Text.LinePositionSpan(
            new Microsoft.CodeAnalysis.Text.LinePosition(issue.SourceLine, issue.SourceColumn),
            new Microsoft.CodeAnalysis.Text.LinePosition(issue.SourceLine, issue.SourceColumn + Math.Max(1, issue.Length)));
        return Location.Create(sqlFilePath, span, lineSpan);
    }

    internal static string CreateGeneratedTypeSuffix(string symbolIdentity)
        => $"{SanitizeHintName(symbolIdentity)}_{ComputeStableHash(symbolIdentity):x8}";

    private static string SanitizeHintName(string identity)
    {
        var result = new System.Text.StringBuilder(identity.Length);
        foreach (char character in identity)
            result.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        return result.ToString();
    }

    private static uint ComputeStableHash(string value)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;
        uint hash = offsetBasis;
        foreach (char character in value)
        {
            hash ^= character;
            hash *= prime;
        }

        return hash;
    }
}
