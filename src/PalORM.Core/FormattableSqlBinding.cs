using System.Data;
using System.Data.Common;

namespace PalORM;

/// <summary>B（7.9.0）：单个 FormattableString 参数绑定描述——编号（绝对参数下标）、值来源与类型提示。
/// SQL 占位符与绑定计划由 <c>FormattableSqlFormatter.FormatCommandSql</c> 同一份扫描产出，禁止两套编号。</summary>
internal readonly record struct FormattableParameterSpec(
    int Index, object? Value, bool IsArray, Type? ArrayElementType, DbType? DbType, string? ProviderType);

/// <summary>T21：每个实参一段的绑定计划描述——集合展开保留源数组与起点，物化时才逐项读取，
/// 避免为每个元素构造并保存 48 字节参数描述与提前装箱；<see cref="FormattableBindPlan.Specs"/>
/// 仍可按需展开为原有逐参数数组，兼容既有测试与诊断入口。</summary>
internal readonly record struct FormattableBindSegment(
    int Index, object? Value, Array? Values, int Count, bool IsArray, Type? ArrayElementType,
    DbType? DbType, string? ProviderType);

/// <summary>B（7.9.0）：含包装类型 SQL 的有序绑定计划（参数个数可能大于实参个数）。</summary>
internal sealed class FormattableBindPlan
{
    private readonly FormattableBindSegment[] _segments;

    internal FormattableBindPlan(FormattableBindSegment[] segments, int count)
    {
        _segments = segments;
        Count = count;
    }

    internal FormattableBindPlan(FormattableParameterSpec[] specs)
    {
        _segments = new FormattableBindSegment[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            FormattableParameterSpec spec = specs[i];
            _segments[i] = new FormattableBindSegment(
                spec.Index, spec.Value, null, 1, spec.IsArray, spec.ArrayElementType,
                spec.DbType, spec.ProviderType);
        }
        Count = specs.Length;
    }

    internal FormattableBindSegment[] Segments => _segments;

    internal int Count { get; }

    /// <summary>按需展开为逐参数描述（测试/诊断用；热路径直接消费 <see cref="Segments"/>）。</summary>
    internal FormattableParameterSpec[] Specs
    {
        get
        {
            if (Count == 0) return [];
            var specs = new FormattableParameterSpec[Count];
            int index = 0;
            foreach (FormattableBindSegment segment in _segments)
            {
                if (segment.Values is { } values)
                {
                    for (int j = 0; j < values.Length; j++)
                    {
                        specs[index++] = new FormattableParameterSpec(
                            segment.Index + j, values.GetValue(j), false, null, null, null);
                    }
                }
                else
                {
                    specs[index++] = new FormattableParameterSpec(
                        segment.Index, segment.Value, segment.IsArray, segment.ArrayElementType,
                        segment.DbType, segment.ProviderType);
                }
            }
            return specs;
        }
    }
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
        foreach (FormattableBindSegment segment in plan.Segments)
        {
            if (segment.Values is { } values)
            {
                for (int j = 0; j < values.Length; j++)
                {
                    target.Add(factory.CreateParameter(
                        ParameterNameCache.GetName(segment.Index + j), values.GetValue(j)));
                }
            }
            else
            {
                target.Add(CreateParameter(
                    segment.Index, segment.Value, segment.IsArray, segment.ArrayElementType,
                    segment.DbType, segment.ProviderType, factory));
            }
        }
    }

    internal static DbParameter[] Materialize(FormattableBindPlan plan, in FormattableParameterFactory factory)
    {
        var parameters = new DbParameter[plan.Count];
        int index = 0;
        foreach (FormattableBindSegment segment in plan.Segments)
        {
            if (segment.Values is { } values)
            {
                for (int j = 0; j < values.Length; j++)
                {
                    parameters[index++] = factory.CreateParameter(
                        ParameterNameCache.GetName(segment.Index + j), values.GetValue(j));
                }
            }
            else
            {
                parameters[index++] = CreateParameter(
                    segment.Index, segment.Value, segment.IsArray, segment.ArrayElementType,
                    segment.DbType, segment.ProviderType, factory);
            }
        }
        return parameters;
    }

    internal static DbParameter CreateParameter(
        FormattableParameterSpec spec, in FormattableParameterFactory factory)
        => CreateParameter(
            spec.Index, spec.Value, spec.IsArray, spec.ArrayElementType, spec.DbType, spec.ProviderType, factory);

    internal static DbParameter CreateParameter(
        int index, object? value, bool isArray, Type? elementType, DbType? dbType, string? providerType,
        in FormattableParameterFactory factory)
    {
        string name = ParameterNameCache.GetName(index);
        if (isArray)
        {
            Array values = (Array)value!;
            DbParameter? parameter = factory.CreateTypedArrayParameter is { } typed
                ? typed(name, values, elementType!)
                : null;
            if (parameter is null)
            {
                throw new NotSupportedException(
                    $"SqlAny.Of is not supported for element type '{elementType!.Name}' by this " +
                    "provider. Use SqlIn.Values(values) or cast the values to a supported type.");
            }
            return parameter;
        }
        DbParameter created = factory.CreateParameter(name, value);
        if (dbType is { } genericDbType)
            created.DbType = genericDbType;
        if (providerType is { } providerSpecificType)
        {
            if (factory.ApplyTypeHint is null)
            {
                throw new NotSupportedException(
                    $"This provider does not support provider-specific parameter type hints " +
                    $"(requested '{providerSpecificType}'). Use SqlParam.WithDbType for generic DbType hints.");
            }
            factory.ApplyTypeHint(created, providerSpecificType);
        }
        return created;
    }
}
