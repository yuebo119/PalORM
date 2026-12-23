using System.Data;

namespace PalORM;

/// <summary>原生 SQL 插值洞：把运行时集合展开为 <c>IN (@p0, @p1, ...)</c> 占位符列表。
/// <para>用法：<c>$"SELECT * FROM t WHERE id IN ({SqlIn.Values(ids)})"</c>。值在调用时快照为类型化数组，
/// 逐项绑定为独立参数；空集合抛 <see cref="ArgumentException"/>，超绑定参数上限在格式化阶段抛。</para></summary>
public static class SqlIn
{
    /// <summary>包装集合并快照为数组。<paramref name="values"/> 不得为 null；空集合抛
    /// <see cref="ArgumentException"/>（<c>IN ()</c> 不是合法 SQL，请显式处理空列表或改用
    /// <c>QueryBuilder.WhereIn</c>）。</summary>
    public static SqlInValue<T> Values<T>(IEnumerable<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        T[] snapshot = values.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException(
                "SqlIn.Values received an empty collection; IN () is invalid SQL. Handle the empty case " +
                "explicitly (skip the predicate or return no rows) or use QueryBuilder.WhereIn, which applies " +
                "dialect-specific empty-list semantics.", nameof(values));
        }
        return new SqlInValue<T>(snapshot);
    }
}

/// <summary><see cref="SqlIn.Values{T}"/> 的返回值载体——经 <see cref="FormattableString"/> 插值洞传递，
/// 由 PalORM 格式化层识别并展开。使用方无需直接构造。</summary>
public readonly struct SqlInValue<T> : IFormattableSqlArgument
{
    internal readonly T[] Values;

    internal SqlInValue(T[] values) => Values = values;

    FormattableArgumentKind IFormattableSqlArgument.Kind => FormattableArgumentKind.InList;
    Array IFormattableSqlArgument.ValuesArray => Values;
    Type? IFormattableSqlArgument.ElementType => typeof(T);
    object? IFormattableSqlArgument.Value => null;
    DbType? IFormattableSqlArgument.DbType => null;
    string? IFormattableSqlArgument.ProviderType => null;
}

/// <summary>原生 SQL 插值洞：PostgreSQL 数组形态 <c>= ANY(@p0)</c>——SQL 文本与列表长度无关。
/// <para>用法：<c>$"SELECT * FROM t WHERE id = ANY({SqlAny.Of(ids)})"</c>。非 PostgreSQL 方言在格式化阶段抛
/// <see cref="NotSupportedException"/>；元素类型不受 Provider 数组白名单支持时抛
/// <see cref="NotSupportedException"/>。</para></summary>
public static class SqlAny
{
    /// <summary>包装集合并快照为数组，绑定为单个类型化数组参数。空集合抛
    /// <see cref="ArgumentException"/>（与 <see cref="SqlIn.Values{T}"/> 统一口径）。</summary>
    public static SqlAnyValue<T> Of<T>(IEnumerable<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        T[] snapshot = values.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException(
                "SqlAny.Of received an empty collection; handle the empty case explicitly or use " +
                "SqlIn.Values / QueryBuilder.WhereIn.", nameof(values));
        }
        return new SqlAnyValue<T>(snapshot);
    }
}

/// <summary><see cref="SqlAny.Of{T}"/> 的返回值载体——由 PalORM 格式化层识别为单个数组参数。</summary>
public readonly struct SqlAnyValue<T> : IFormattableSqlArgument
{
    internal readonly T[] Values;

    internal SqlAnyValue(T[] values) => Values = values;

    FormattableArgumentKind IFormattableSqlArgument.Kind => FormattableArgumentKind.AnyArray;
    Array IFormattableSqlArgument.ValuesArray => Values;
    Type? IFormattableSqlArgument.ElementType => typeof(T);
    object? IFormattableSqlArgument.Value => null;
    DbType? IFormattableSqlArgument.DbType => null;
    string? IFormattableSqlArgument.ProviderType => null;
}

/// <summary>原生 SQL 单参数类型提示——为单个插值洞指定 <see cref="DbType"/> 或 Provider 私有类型名。</summary>
public static class SqlParam
{
    /// <summary>以通用 <see cref="System.Data.DbType"/> 覆盖该参数的驱动类型推断。</summary>
    public static SqlParamValue<T> WithDbType<T>(T value, DbType dbType)
        => new(value, dbType, null);

    /// <summary>以 Provider 私有类型名（如 PostgreSQL 的 <c>"jsonb"</c>）提示该参数类型；
    /// 未知类型名在绑定阶段由 Provider 抛 <see cref="ArgumentException"/> 并列出支持项。</summary>
    public static SqlParamValue<T> WithProviderType<T>(T value, string providerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerType);
        return new SqlParamValue<T>(value, null, providerType);
    }
}

/// <summary><see cref="SqlParam"/> 的返回值载体——由 PalORM 格式化层识别为带类型提示的单参数。</summary>
public readonly struct SqlParamValue<T> : IFormattableSqlArgument
{
    internal readonly T Value;
    internal readonly DbType? DbTypeValue;
    internal readonly string? ProviderTypeName;

    internal SqlParamValue(T value, DbType? dbType, string? providerType)
    {
        Value = value;
        DbTypeValue = dbType;
        ProviderTypeName = providerType;
    }

    FormattableArgumentKind IFormattableSqlArgument.Kind => FormattableArgumentKind.ParamHint;
    Array? IFormattableSqlArgument.ValuesArray => null;
    Type? IFormattableSqlArgument.ElementType => null;
    object? IFormattableSqlArgument.Value => Value;
    DbType? IFormattableSqlArgument.DbType => DbTypeValue;
    string? IFormattableSqlArgument.ProviderType => ProviderTypeName;
}

/// <summary>插值实参包装种类的内部协议（公共包装结构体显式实现，不对用户暴露）。</summary>
internal enum FormattableArgumentKind : byte
{
    Value,
    InList,
    AnyArray,
    ParamHint,
}

/// <summary>内部协议：包装类型向格式化层暴露描述信息（值快照 / 元素类型 / 类型提示）。</summary>
internal interface IFormattableSqlArgument
{
    FormattableArgumentKind Kind { get; }
    Array? ValuesArray { get; }
    Type? ElementType { get; }
    object? Value { get; }
    DbType? DbType { get; }
    string? ProviderType { get; }
}
