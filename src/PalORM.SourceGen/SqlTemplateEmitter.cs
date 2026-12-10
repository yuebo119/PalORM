using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PalORM.SourceGen;

/// <summary>[SqlTemplate("name")] 源生成器——为高频查询生成静态 FormattableString 常量。
/// 与 AsPrepared() 配合时，执行管线在参数绑定后调用 DbCommand.PrepareAsync。
/// SQL 提取走 Roslyn 语法树而非文本扫描（ITM-411：注释中的 $" 误取、\" 截断、
/// 插值洞引用方法参数生成 CS0103 三类脆弱一并消除）。</summary>
internal static class SqlTemplateEmitter
{
    /// <summary>PALORM041：[SqlTemplate] 同名模板冲突——同命名空间内模板名必须唯一；
    /// 去重静默丢弃会让用户拿到另一段 SQL 而不自知（ITM-662，改显式报错）。
    /// 评审 2026-09-02：category 由 "PalORM.Usage" 归一为 "PalORM"（其余 36 条均为此值，
    /// 同一 ID 前缀不应分裂两个 category）。</summary>
    internal static readonly DiagnosticDescriptor DuplicateSqlTemplateName = new(
        id: "PALORM041",
        title: "Duplicate SqlTemplate name",
        messageFormat: "Duplicate [SqlTemplate] name '{0}' in namespace '{1}': template names must be unique within a namespace",
        category: "PalORM",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>PALORM046（ITM-719）：[SqlTemplate] 名称非法或宿主形状不受支持——生成物会不可编译
    /// （错误指向 .g.cs，正是 ITM-573 家族要消灭的形态）。<c>SyntaxFacts.IsValidIdentifier</c>
    /// 对 C# 关键字返回 true（已实测 <c>"class"</c>），关键字名会生成 <c>FormattableString class = ...</c>。</summary>
    internal static readonly DiagnosticDescriptor InvalidSqlTemplateDeclaration = new(
        id: "PALORM046",
        title: "Invalid SqlTemplate declaration",
        messageFormat: "[SqlTemplate] on '{0}' is not supported: {1}",
        category: "PalORM",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>H25（2026-12-03）：值相等的诊断位置快照，替代强引用 Roslyn <see cref="Location"/>
    /// 以防钉死 SyntaxTree 破坏增量生成器缓存。</summary>
    internal readonly record struct LocationInfo(
        string FilePath,
        Microsoft.CodeAnalysis.Text.TextSpan TextSpan,
        Microsoft.CodeAnalysis.Text.LinePositionSpan LineSpan)
    {
        public static LocationInfo? From(Location? location)
        {
            if (location is null || location == Location.None || location.SourceTree is null)
                return null;
            return new LocationInfo(
                location.SourceTree.FilePath,
                location.SourceSpan,
                location.GetLineSpan().Span);
        }

        public Location ToLocation()
            => Location.Create(FilePath, TextSpan, LineSpan);
    }

    /// <summary>单个模板的生成模型——生成器端按 (Namespace, TemplateName) 聚合去重
    /// （ITM-573/662/719：<paramref name="InvalidReason"/> 非 null 时报 PALORM046）。</summary>
    internal sealed record SqlTemplateModel(
        string Namespace, string TemplateName, string Literal, string MethodIdentity,
        string? InvalidReason = null,
        LocationInfo? DeclarationLocation = null,
        EquatableArray<string>? AdditionalUsings = null);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "Roslyn 语法树提取插值串——多分支守卫是必要的（属性过滤/语法节点判定/方法参数绑定验证）。"
            + "拆分会让单遍语法扫描逻辑跨方法跳跃。")]
    internal static SqlTemplateModel? Generate(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method)
            return null;

        var attr = method.GetAttributes().FirstOrDefault(a =>
            a.AttributeClass?.Name is "SqlTemplateAttribute" or "SqlTemplate"
            && a.AttributeClass?.ContainingNamespace?.ToDisplayString() is "PalORM");
        if (attr?.ConstructorArguments.Length != 1)
            return null;

        string templateName = attr.ConstructorArguments[0].Value?.ToString() ?? "";
        string methodIdentity = method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string ns = method.ContainingNamespace?.IsGlobalNamespace == true
            ? "PalORM.Generated"
            : method.ContainingNamespace?.ToDisplayString() ?? "PalORM.Generated";
        LocationInfo? declarationLocation = LocationInfo.From(method.Locations.FirstOrDefault());

        // ITM-719(r20)：IsValidIdentifier 对 C# 关键字返回 true（探针实测 "class"=true）——
        // 关键字名会生成 `FormattableString class = ...`，错误落在 .g.cs。显式报诊断。
        // ITM-900：InvalidReason 分支统一入口——携带声明位置（诊断可跳转）
        SqlTemplateModel Invalid(string reason) => new(ns, templateName, "", methodIdentity, reason, declarationLocation);

        if (string.IsNullOrEmpty(templateName)
            || !SyntaxFacts.IsValidIdentifier(templateName))
            // G12（2026-12-09，P2）：非法模板名显式定位诊断——原实现静默不生成（用户以为合法）。
            return Invalid("the template name must be a non-empty valid C# identifier (it becomes a generated field name)");
        if (SyntaxFacts.GetKeywordKind(templateName) != SyntaxKind.None)
            return Invalid($"'{templateName}' is a C# keyword and cannot be used as a generated field name");
        // 2026-10-22 终审 P2-10：Render 的宿主类名固定为 SqlTemplates，同名字段会 CS0542。
        if (string.Equals(templateName, "SqlTemplates", StringComparison.Ordinal))
            return Invalid("'SqlTemplates' conflicts with the generated host class name");

        // ITM-719(r20)：方法须为无参非泛型（生成字段是 static readonly const）。
        // G12（2026-12-09，P2）：去掉 record/struct 宿主拒绝——模板常量发射在
        // <c>public static partial class SqlTemplates</c>（命名空间级，与宿主类型无关），
        // 宿主为 record/struct 时同样可用；原拒绝属过度限制。
        if (method.Parameters.Length != 0)
            return Invalid("the method must have no parameters (the generated field is a static readonly const)");
        if (method.IsGenericMethod)
            return Invalid("the method must not be generic (the generated field is a static readonly const)");
        // ITM-754(r21)：生成类名硬编码为 SqlTemplates（Render）。同命名空间若已存在**非 partial**
        // 的同名类型，生成的 partial 声明会报 CS0260（错误仍落在 .g.cs，正是 ITM-573 家族要消灭的形态）。
        // 探针实证：`public class SqlTemplates {}` + 任意 [SqlTemplate] → CS0260 且无 PALORM046。
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName($"{ns}.SqlTemplates") is { } existing
            && existing.DeclaringSyntaxReferences
                .Select(static r => r.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .Any(static t => !t.Modifiers.Any(SyntaxKind.PartialKeyword)))
            return Invalid($"the namespace '{ns}' already declares a non-partial type named 'SqlTemplates', "
                + "which conflicts with the generated partial declaration (rename it or make it partial)");

        var syntaxRef = method.DeclaringSyntaxReferences.FirstOrDefault();
        if (syntaxRef?.GetSyntax(ct) is not MethodDeclarationSyntax methodSyntax)
            return null;

        // ITM-521：取 return 语句（含表达式体箭头 =>）中的插值串，而非方法体首个插值串。
        // 方法体前置日志/诊断的插值（如 logger.LogDebug($"...")）会污染"首个"选择，
        // 提升为模板常量后语义错误。以 return/箭头表达式的插值为准。
        InterpolatedStringExpressionSyntax? interpolated = FindReturnedInterpolatedString(methodSyntax);
        if (interpolated is null)
            return null;

        // ITM-573：插值洞引用非静态可解析符号（方法参数、局部变量、实例成员）时，
        // 提升为静态字段会产生 CS0103/CS0120——语义模型逐符号判定，命中即拒绝生成
        // （此前只查参数名集合，局部变量漏网，生成物编译失败且错误指向 .g.cs 难定位）。
        SemanticModel semanticModel = ctx.SemanticModel;
        // G04（2026-12-09，P1-18）：洞表达式引用任意类型/静态成员时，生成文件必须补全其
        // 命名空间 using（原实现只 `using System;`——`new StringBuilder()`/`File.Exists`
        // 会以 CS0103 落在 .g.cs）。
        SortedSet<string>? additionalUsings = null;
        foreach (var interpolation in interpolated.Contents.OfType<InterpolationSyntax>())
        {
            foreach (var identifier in interpolation.Expression
                // r14-S2：泛型调用的方法名是 GenericNameSyntax 非 IdentifierNameSyntax——
                // .OfType<IdentifierNameSyntax>() 漏枚举，{M<int>()} 三代同漏。并集两形态
                .DescendantNodesAndSelf().OfType<SyntaxNode>()
                .Where(n => n is IdentifierNameSyntax or GenericNameSyntax))
            {
                // G04：`this.X`/`base.X` 在生成物（namespace 级静态类静态字段）内必为
                // CS0026/CS1511——显式拒绝并定位到方法（原实现走"限定引用放行"分支）。
                if (identifier.Parent is MemberAccessExpressionSyntax
                    { Expression: ThisExpressionSyntax or BaseExpressionSyntax } thisBase)
                {
                    return Invalid($"'{thisBase.Expression}' member access is not supported in SQL templates "
                        + "(the template is lifted to a static field of a generated static class)");
                }

                ISymbol? symbol = semanticModel.GetSymbolInfo(identifier, ct).Symbol;
                // r11.5-D1(P2)：所在类静态成员的非限定引用（{TablePrefix}）同样在生成物
                // SqlTemplates（namespace 级静态类）内不可解析——CS0103 仍是 ITM-573 要
                // 消除的"错误指向 .g.cs"形态。放行的静态成员仅限生成类自身可解析的：
                // 限定引用（{Repos.X}/{Math.PI}——右 identifier 父为 MemberAccess，全部放行）
                if (symbol is ILocalSymbol or IParameterSymbol
                    || (symbol is IFieldSymbol or IPropertySymbol && !symbol.IsStatic)
                    // r5-A3：实例方法调用（{GetId()}）漏滤会生成静态类内 CS0120——
                    || (symbol is IMethodSymbol invokedMethod && !invokedMethod.IsStatic)
                    // r11.5-D1：非限定静态引用（{TablePrefix}——identifier 直接为洞表达式，
                    // 非 X.Y 成员访问的右操作数）在生成类 SqlTemplates 内不可解析。
                    // 限定引用（{Repos.TablePrefix}/{Math.PI}）的右 identifier 父节点是
                    // MemberAccess，不受本分支影响（保持放行）
                    || (symbol is (IFieldSymbol or IPropertySymbol) and { IsStatic: true }
                        && identifier.Parent is not MemberAccessExpressionSyntax)
                    // r13-A（D-1 同族方法分支）：非限定静态方法调用（{M()}）——同类静态
                    // 方法用户源码可解析，生成到 SqlTemplates 同样 CS0103
                    || (symbol is IMethodSymbol and { IsStatic: true }
                        && identifier.Parent is not MemberAccessExpressionSyntax))
                {
                    return null;
                }

                // G04：收集洞引用符号的命名空间（跳过 System 与全局），供生成物补 using
                if (symbol is not null && symbol.ContainingNamespace is { IsGlobalNamespace: false } symbolNamespace)
                {
                    string namespaceText = symbolNamespace.ToDisplayString();
                    if (namespaceText != "System")
                        (additionalUsings ??= new SortedSet<string>(StringComparer.Ordinal)).Add(namespaceText);
                }
            }
        }

        // 原样搬运插值表达式语法——转义、嵌套引号、插值洞由 Roslyn 保证合法。
        // ITM-720(r20)：`ToFullString` 含首尾 trivia，`return // c⏎ $"..."` 或 `$"..." // c`
        // 会把行注释一并带进初始值，生成的 `= $"..." // c;` 使分号被注释掉（语法错误落 .g.cs）。
        // 用 `ToString()` 只取插值串本体（不含外层 trivia），并在无 trivia 后 Trim。
        string literal = interpolated.ToString().Trim();
        return new SqlTemplateModel(ns, templateName, literal, methodIdentity,
            DeclarationLocation: declarationLocation,
            AdditionalUsings: additionalUsings is { Count: > 0 }
                ? new EquatableArray<string>(additionalUsings.ToArray())
                : null);
    }

    /// <summary>渲染单个模板文件（去重后由生成器逐个调用）。</summary>
    internal static string Render(SqlTemplateModel model)
    {
        // G04：洞引用的命名空间逐行输出（System 恒有；其余来自 AdditionalUsings，排序去重）
        var usings = new System.Text.StringBuilder("using System;\n");
        if (model.AdditionalUsings is { } extraUsings)
        {
            foreach (string extraNamespace in extraUsings.AsSpan())
                usings.Append("using ").Append(extraNamespace).Append(";\n");
        }
        return $@"// <auto-generated/>
#nullable enable
// r13-B + M14（2026-12-03）：限定引用依赖 using System 解析（{{Math.PI}}/{{DayOfWeek.Monday}}），
// 改为文件级 using System 避免 global using 污染消费程序集全局命名空间。
// G04（2026-12-09）：洞引用的其它命名空间（System.Text/System.IO 等）按符号收集后补齐。
{usings}
namespace {CSharpNaming.EscapeKeywordIdentifiers(model.Namespace)};

/// <summary>编译期 SQL 模板——与 QueryBuilder.AsPrepared() 配合调用 DbCommand.PrepareAsync。</summary>
public static partial class SqlTemplates
{{
    /// <summary>模板: {model.TemplateName}</summary>
    public static readonly global::System.FormattableString {model.TemplateName} = {model.Literal};
}}
";
    }

    /// <summary>取方法返回值中的插值串（ITM-521）：仅接受"返回表达式直接是单个插值串"
    /// 的单一形态。ITM-661：条件表达式（b ? $"A" : $"B"）或多 return 会静默取首个、
    /// 模板与运行时方法语义分叉——改为整体返回 null（模板不生成、方法保持手写实现），
    /// 永不生成错误 SQL。前置日志插值不再可达（只取直接表达式，不搜索子树）。</summary>
    private static InterpolatedStringExpressionSyntax? FindReturnedInterpolatedString(
        MethodDeclarationSyntax methodSyntax)
    {
        // 表达式体方法（箭头语法）——返回表达式必须直接是插值串
        if (methodSyntax.ExpressionBody is { } arrow)
        {
            return arrow.Expression as InterpolatedStringExpressionSyntax;
        }

        // 块体方法：恰一个 return 语句且其表达式直接是插值串
        ReturnStatementSyntax? singleReturn = null;
        foreach (var returnStatement in methodSyntax.DescendantNodes().OfType<ReturnStatementSyntax>())
        {
            if (singleReturn is not null) return null;  // 多 return：跳过生成
            singleReturn = returnStatement;
        }
        return singleReturn?.Expression as InterpolatedStringExpressionSyntax;
    }
}
