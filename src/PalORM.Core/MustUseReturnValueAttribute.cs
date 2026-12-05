namespace System.Diagnostics.CodeAnalysis;

/// <summary>Internal polyfill: 标记"返回值必须被使用"的链式 API。
/// <para><b>为什么自建</b>（2026-12-05 实测）：net11.0 的 <c>System.Private.CoreLib</c> 中
/// <c>System.Diagnostics.CodeAnalysis</c> 命名空间<b>不存在</b> <c>MustUseReturnValueAttribute</c>
/// （反射枚举仅 DoesNotReturn/DoesNotReturnIf 等；临时探针编译报 CS0246）。该特性属
/// JetBrains 注解族，不是 BCL 成员。自建 internal 同名类型保留方案 §4.1 的标注形态，
/// 且不新增公共 API 面。</para>
/// <para><b>契约</b>：本特性是元数据标记，Roslyn 编译器不消费，CI 门禁由分析器
/// PALORM059（链式返回值丢弃）承担；IDE 侧（ReSharper/Rider 按全限定名识别）可读到标注。</para>
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Constructor, Inherited = false)]
internal sealed class MustUseReturnValueAttribute : Attribute
{
}
