using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace PalORM.Core.Tests;

/// <summary>公共 API 约定的反射门禁（API-01/API-05，方案 §7.3）。
/// <para><b>为什么靠反射</b>：链式方法的清单不手工维护——任何人新增返回
/// <c>QueryBuilder&lt;T&gt;</c> 的公开方法而漏标 <c>[MustUseReturnValue]</c> 时，
/// 本测试直接变红，清单随源码自动扩展。</para>
/// <para><b>特性身份</b>：<c>MustUseReturnValueAttribute</c> 是 Core 内的 internal
/// polyfill（net11.0 BCL 无此类型，见方案 §4.1 实测修正）。断言按
/// <see cref="MemberInfo.GetCustomAttributes(bool)"/> 的运行时类型匹配，
/// 不依赖调用方 using。</para>
/// </summary>
public sealed class PublicApiConventionTests
{
    private static readonly Type _mustUseReturnValueType = typeof(MustUseReturnValueAttribute);

    private static bool ReturnsQueryBuilder(MethodInfo method)
        => method.ReturnType.IsGenericType
            && method.ReturnType.GetGenericTypeDefinition() == typeof(QueryBuilder<>);

    private static bool HasMustUseReturnValue(MemberInfo member)
        => member.GetCustomAttributes(inherit: false).Any(a => a.GetType() == _mustUseReturnValueType);

    /// <summary>所有返回 <c>QueryBuilder&lt;T&gt;</c> 的公开实例方法必须标
    /// <c>[MustUseReturnValue]</c>——链式调用丢弃返回值即条件静默丢失（P1-01）。</summary>
    [Test]
    public async Task QueryBuilderChainMethods_AllCarryMustUseReturnValue()
    {
        MethodInfo[] chainMethods = typeof(QueryBuilder<>)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static m => !m.IsSpecialName)
            .Where(ReturnsQueryBuilder)
            .ToArray();

        await Assert.That(chainMethods.Length).IsEqualTo(44);

        string[] missing = chainMethods
            .Where(m => !HasMustUseReturnValue(m))
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(string.Join(", ", missing)).IsEmpty();
    }

    /// <summary>反向验证（方案 §7.5）：判定逻辑对未标注成员必须返回 false，
    /// 证明上面的漏标检测不是恒真断言。</summary>
    [Test]
    public async Task ConventionCheck_DetectsUnannotatedMember()
    {
        MethodInfo unannotated = typeof(string).GetMethod(nameof(ToString), Type.EmptyTypes)!;
        await Assert.That(HasMustUseReturnValue(unannotated)).IsFalse();
    }
}
