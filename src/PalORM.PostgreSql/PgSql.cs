namespace PalORM.PostgreSql;

/// <summary>PostgreSQL 专有参数类型提示的强类型辅助——返回 Core 的 <see cref="SqlParamValue{T}"/>，
/// 供 <see cref="SqlParam.WithProviderType{T}"/> 在原生 SQL 中直接使用，Core 不引用 Npgsql 类型。</summary>
public static class PgSql
{
    /// <summary>把字符串参数提示为 JSONB（<c>jsonb</c>）。</summary>
    public static SqlParamValue<string?> Jsonb(string? value) => SqlParam.WithProviderType(value, "jsonb");

    /// <summary>把字符串参数提示为 JSON（<c>json</c>）。</summary>
    public static SqlParamValue<string?> Json(string? value) => SqlParam.WithProviderType(value, "json");

    /// <summary>把 Guid 参数提示为 UUID（<c>uuid</c>）。</summary>
    public static SqlParamValue<Guid?> Uuid(Guid? value) => SqlParam.WithProviderType(value, "uuid");

    /// <summary>把字节数组参数提示为 BYTEA（<c>bytea</c>）。</summary>
    public static SqlParamValue<byte[]?> Bytea(byte[]? value) => SqlParam.WithProviderType(value, "bytea");

    /// <summary>把字符串参数提示为 TEXT（<c>text</c>）。</summary>
    public static SqlParamValue<string?> Text(string? value) => SqlParam.WithProviderType(value, "text");

    /// <summary>把 DateTime 参数提示为 TIMESTAMPTZ（<c>timestamptz</c>）。</summary>
    public static SqlParamValue<DateTime?> Timestamptz(DateTime? value) => SqlParam.WithProviderType(value, "timestamptz");
}
