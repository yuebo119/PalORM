using Microsoft.CodeAnalysis.CSharp;

namespace PalORM.SourceGen;

/// <summary>G-06（2026-12-04）：生成源码中的 C# 标识符转义——命名空间/类型/方法名来自符号模型，
/// 关键字标识符（如 <c>@class</c>/<c>@select</c>）在符号上是不带 <c>@</c> 的名字，直接拼进
/// 生成源码会得到 <c>namespace class;</c> / <c>partial class class</c> 这类非法声明（错误落在
/// .g.cs，正是 ITM-573 家族要消灭的形态）。本方法按 <c>.</c> 分段给关键字加 <c>@</c> 前缀；
/// 普通标识符原样返回（生成文本零漂移）。</summary>
internal static class CSharpNaming
{
    /// <summary>逐段转义点分隔的标识符串（命名空间全名/类型全名/单标识符均适用）。</summary>
    internal static string EscapeKeywordIdentifiers(string value)
    {
        if (value.IndexOf('.') < 0)
            return Escape(value);
        string[] segments = value.Split('.');
        for (int i = 0; i < segments.Length; i++)
            segments[i] = Escape(segments[i]);
        return string.Join(".", segments);
    }

    private static string Escape(string identifier)
        => SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;
}
