using System.Data;
using System.Data.Common;

namespace PalORM;

/// <summary>B（7.9.0）：单个 FormattableString 参数绑定描述——编号（绝对参数下标）、值来源与类型提示。
/// SQL 占位符与绑定计划由 <c>FormattableSqlFormatter.FormatCommandSql</c> 同一份扫描产出，禁止两套编号。</summary>
internal readonly record struct FormattableParameterSpec(
    int Index, object? Value, bool IsArray, Type? ArrayElementType, DbType? DbType, string? ProviderType);

/// <summary>B（7.9.0）：含包装类型 SQL 的有序绑定计划（参数个数可能大于实参个数）。</summary>
internal sealed class FormattableBindPlan(FormattableParameterSpec[] specs)
{
    internal FormattableParameterSpec[] Specs { get; } = specs;

    internal int Count => Specs.Length;
}

/// <summary>B（7.9.0）：格式化结果——最终 SQL 文本与（可空的）绑定计划。无包装类型时
/// <see cref="Plan"/> 为 null，走既有按实参下标绑定与形状缓存。</summary>
internal readonly struct FormattableCommandSql(
    FormattableString source, string sql, FormattableBindPlan? plan)
{
    internal FormattableString Source { get; } = source;
    internal string Sql { get; } = sql;
    internal FormattableBindPlan? Plan { get; } = plan;
    internal bool HasPlan => Plan is not null;
}

/// <summary>B（7.9.0）：参数创建上下文——QueryBuilder 等不持有 TProvider 泛型参数的调用面
/// 用委托携带 Provider 能力（创建参数 / 类型化数组 / 类型提示）。</summary>
internal readonly record struct FormattableParameterFactory(
    Func<string, object?, DbParameter> CreateParameter,
    Func<string, Array, Type, DbParameter?>? CreateTypedArrayParameter,
    Action<DbParameter, string>? ApplyTypeHint);

/// <summary>B（7.9.0）：绑定计划 → DbParameter 的统一物化点。</summary>
internal static class FormattableBinding
{
    internal static void AddParameters(
        DbParameterCollection target, FormattableBindPlan plan, in FormattableParameterFactory factory)
    {
        FormattableParameterSpec[] specs = plan.Specs;
        for (int i = 0; i < specs.Length; i++)
            target.Add(CreateParameter(specs[i], factory));
    }

    internal static DbParameter[] Materialize(FormattableBindPlan plan, in FormattableParameterFactory factory)
    {
        FormattableParameterSpec[] specs = plan.Specs;
        var parameters = new DbParameter[specs.Length];
        for (int i = 0; i < specs.Length; i++)
            parameters[i] = CreateParameter(specs[i], factory);
        return parameters;
    }

    internal static DbParameter CreateParameter(
        FormattableParameterSpec spec, in FormattableParameterFactory factory)
    {
        string name = ParameterNameCache.GetName(spec.Index);
        if (spec.IsArray)
        {
            Array values = (Array)spec.Value!;
            DbParameter? parameter = factory.CreateTypedArrayParameter is { } typed
                ? typed(name, values, spec.ArrayElementType!)
                : null;
            if (parameter is null)
            {
                throw new NotSupportedException(
                    $"SqlAny.Of is not supported for element type '{spec.ArrayElementType!.Name}' by this " +
                    "provider. Use SqlIn.Values(values) or cast the values to a supported type.");
            }
            return parameter;
        }
        DbParameter created = factory.CreateParameter(name, spec.Value);
        if (spec.DbType is { } dbType)
            created.DbType = dbType;
        if (spec.ProviderType is { } providerType)
        {
            if (factory.ApplyTypeHint is null)
            {
                throw new NotSupportedException(
                    $"This provider does not support provider-specific parameter type hints " +
                    $"(requested '{providerType}'). Use SqlParam.WithDbType for generic DbType hints.");
            }
            factory.ApplyTypeHint(created, providerType);
        }
        return created;
    }
}
