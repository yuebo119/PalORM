using System.Globalization;

namespace PalORM.Scaffold;

/// <summary>数据库类型 → C# 类型映射（按方言分支）。
/// <para>SQLite 弱类型：按类型亲和性分组成 INTEGER/REAL/TEXT/BLOB/NUMERIC。</para>
/// <para>PG/MySQL 强类型：剥离长度/精度与 unsigned 修饰后按精确类型名匹配。</para>
/// <para><b>unsigned 提升</b>：PalORM 的实体列白名单（PALORM016）不含 uint/ulong/ushort，
/// 生成无符号类型等于"生成即不可用"。因此 MySQL unsigned 整数一律提升为能覆盖原值域的
/// 有符号类型：tinyint→short、smallint→int、int→long、bigint→decimal。</para>
/// <para><b>数组回退</b>：PG 数组列（udt_name 形如 '_int4'）在主仓不是可直接映射的实体列
/// （PALORM016 仅放行 byte[] 单维数组；UNNEST 数组参数面向查询参数而非实体属性）。
/// 这类列回退 string 并由 <see cref="MapDetailed"/> 标记 IsFallback，生成器据此加人工确认注释。</para>
/// <para>未识别类型 fallback 到 string（PG/MySQL）或按亲和性猜（SQLite 极端情况）。
/// 可空列返回 nullable 形态（如 "long?"），由 EntityGenerator 决定是否加 ?。</para></summary>
internal static class TypeMapper
{
    /// <summary>把 DB 类型映射为 C# 类型（不含 ? 后缀）。
    /// 返回 (csharpType, isReferenceType)：isReferenceType=true 表示引用类型（string/byte[]），
    /// null 时天然可空；isReferenceType=false 表示值类型（long/int/decimal），null 时需 ?。</summary>
    public static (string CSharpType, bool IsReferenceType) Map(string dbType, SchemaDialect dialect)
    {
        (string csharpType, bool isReferenceType, _) = MapDetailed(dbType, dialect);
        return (csharpType, isReferenceType);
    }

    /// <summary>带回退标记的映射。IsFallback=true 表示数据库类型未识别（或属已知不支持面），
    /// 生成物需要人工确认——调用方应加注释而不是静默产出可疑实体。</summary>
    public static (string CSharpType, bool IsReferenceType, bool IsFallback) MapDetailed(
        string dbType, SchemaDialect dialect)
        => dialect == SchemaDialect.Sqlite
            ? MapSqlite(dbType)
            : MapRelational(dbType);

    // SQLite 类型亲和性——https://www.sqlite.org/datatype3.html#type_affinity
    private static (string, bool, bool) MapSqlite(string dbType)
    {
        string upper = dbType.ToUpper(CultureInfo.InvariantCulture);
        // SQLite "INTEGER" 亲和性（含 BIGINT/INT8/SMALLINT 等别名）
        if (upper.Contains("INT", StringComparison.Ordinal))
            return ("long", false, false);
        // REAL 亲和性
        if (upper.Contains("REAL", StringComparison.Ordinal)
            || upper.Contains("FLOA", StringComparison.Ordinal)
            || upper.Contains("DOUB", StringComparison.Ordinal))
            return ("double", false, false);
        // NUMERIC 亲和性（含 DECIMAL）——PalORM 默认 decimal 更安全
        if (upper.Contains("DECIMAL", StringComparison.Ordinal)
            || upper.Contains("NUMERIC", StringComparison.Ordinal))
            return ("decimal", false, false);
        // TEXT 亲和性（含 VARCHAR/CHAR/CLOB/TEXT）
        if (upper.Contains("CHAR", StringComparison.Ordinal)
            || upper.Contains("CLOB", StringComparison.Ordinal)
            || upper.Contains("TEXT", StringComparison.Ordinal))
            return ("string", true, false);
        // BLOB
        if (upper == "BLOB")
            return ("byte[]", true, false);
        // datetime/date 等用户惯例类型——SQLite 不原生支持但常用
        if (upper.Contains("DATE", StringComparison.Ordinal)
            || upper.Contains("TIME", StringComparison.Ordinal))
            return ("System.DateTime", false, false);
        // BOOLEAN affinity（SQLite 不原生支持但常用）
        if (upper.Contains("BOOL", StringComparison.Ordinal))
            return ("bool", false, false);
        // fallback：TEXT 亲和性默认（SQLite 未声明类型的列也是 NUMERIC 亲和外加可存任意值，
        // string 是对未知声明类型最不丢信息的表示）
        return ("string", true, false);
    }

    // PG/MySQL 精确类型映射——按 dbType 小写形态匹配，分派到 4 个类别辅助方法
    private static (string, bool, bool) MapRelational(string dbType)
    {
        (string baseType, bool isUnsigned) = Normalize(dbType);

        // PG 数组（udt_name '_int4'、data_type 'text[]'）——实体列不支持非 byte[] 数组
        if (baseType.StartsWith('_') || baseType.EndsWith("[]", StringComparison.Ordinal))
            return ("string", true, true);

        // bit(1) → bool（惯例），bit(n>1) → string（位串非布尔，避免数据丢失）
        if (baseType is "bit" or "varbit" or "bit varying")
        {
            // 从原始 dbType 提取长度：bit(1) → 1, bit(64) → 64
            int lenStart = dbType.IndexOf('(');
            if (lenStart >= 0)
            {
                string lenStr = dbType.AsSpan()[(lenStart + 1)..].SliceUntil(')').ToString().Trim();
                if (int.TryParse(lenStr, out int bitLen) && bitLen > 1)
                    return ("string", true, false);  // bit(n>1) 是位串，不是布尔
            }
            return ("bool", false, false);  // bit(1) 或无长度信息 → bool
        }

        // MySQL unsigned 整数：提升为覆盖完整值域的有符号类型（PALORM016 不支持无符号族）
        if (isUnsigned && TryUnsigned(baseType) is { } unsigned)
            return (unsigned.Type, unsigned.IsReference, false);

        if (TryNumeric(baseType) is { } numeric)
            return (numeric.Type, numeric.IsReference, false);
        if (TryDateTime(baseType) is { } dateTime)
            return (dateTime.Type, dateTime.IsReference, false);
        if (TryStringAndBinary(baseType) is { } text)
            return (text.Type, text.IsReference, false);

        // fallback：未识别类型（PG tsvector/domain/range、MySQL geometry 等）默认 string。
        // 运行时类型转换失败时回溯到此——EntityGenerator 据 IsFallback 加人工确认注释。
        return ("string", true, true);
    }

    /// <summary>剥离长度/精度括号段与 unsigned 修饰，返回基础类型名与 unsigned 标记。
    /// <para>例：'varchar(255)' → ('varchar', false)；'bigint(20) unsigned' → ('bigint', true)；
    /// 'timestamp(6) with time zone' → ('timestamp with time zone', false)。</para></summary>
    private static (string BaseType, bool IsUnsigned) Normalize(string dbType)
    {
        string raw = dbType.Trim().ToLowerInvariant();
        bool isUnsigned = raw.Contains(" unsigned", StringComparison.Ordinal);
        int parenStart = raw.IndexOf('(');
        if (parenStart >= 0)
        {
            int parenEnd = raw.IndexOf(')', parenStart);
            raw = parenEnd >= 0
                ? raw[..parenStart] + raw[(parenEnd + 1)..]
                : raw[..parenStart];
        }
        raw = raw.Replace(" unsigned", "", StringComparison.Ordinal).Trim();
        return (raw, isUnsigned);
    }

    // unsigned 整数提升：目标类型必须覆盖原值域且被 PALORM016 白名单接受
    private static (string Type, bool IsReference)? TryUnsigned(string t) => t switch
    {
        "tinyint" => ("short", false),                      // 0..255
        "smallint" or "int2" => ("int", false),             // 0..65535
        "mediumint" or "int" or "integer" or "int4" => ("long", false),  // 0..4294967295
        "bigint" or "int8" => ("decimal", false),           // 0..18446744073709551615（ulong 超 long）
        _ => null
    };

    // 数值类型：整数 + 浮点 + 精确小数 + 布尔
    private static (string Type, bool IsReference)? TryNumeric(string t) => t switch
    {
        "smallint" or "int2" => ("short", false),
        "integer" or "int" or "int4" => ("int", false),
        "bigint" or "int8" => ("long", false),
        "tinyint" => ("byte", false),  // MySQL tinyint(1) 常被当 bool，但显式 byte 更精确
        "real" or "float4" or "float" => ("float", false),
        "double precision" or "float8" or "double" => ("double", false),
        "decimal" or "numeric" or "money" => ("decimal", false),
        "boolean" or "bool" => ("bool", false),
        _ => null
    };

    // 日期/时间类型
    private static (string Type, bool IsReference)? TryDateTime(string t) => t switch
    {
        "date" => ("System.DateOnly", false),
        "time" or "time without time zone" => ("System.TimeOnly", false),
        "timetz" or "time with time zone" => ("System.TimeSpan", false),
        "timestamp" or "timestamp without time zone" => ("System.DateTime", false),
        "timestamptz" or "timestamp with time zone" or "datetime" => ("System.DateTime", false),
        "interval" => ("System.TimeSpan", false),
        _ => null
    };

    // 字符串/字节/特殊类型（uuid/json/xml/inet/enum）
    private static (string Type, bool IsReference)? TryStringAndBinary(string t) => t switch
    {
        "uuid" => ("System.Guid", false),
        "bytea" or "blob" or "binary" or "varbinary" or "tinyblob" or "mediumblob" or "longblob" => ("byte[]", true),
        "text" or "varchar" or "char" or "bpchar" or "character varying" or "character"
            or "tinytext" or "mediumtext" or "longtext" => ("string", true),
        // json/jsonb/xml/inet/cidr/enum/set 无内建 CLR 映射：string 是唯一不丢信息的表示，
        // 但其反序列化语义需调用方按业务决定，故不标 fallback（已知面，有意映射）
        "json" or "jsonb" or "xml" or "inet" or "cidr" or "enum" or "set" => ("string", true),
        _ => null
    };
}

/// <summary>ReadOnlySpan 辅助——截取到指定字符前。</summary>
internal static class SpanExtensions
{
    public static ReadOnlySpan<char> SliceUntil(this ReadOnlySpan<char> span, char delimiter)
    {
        int idx = span.IndexOf(delimiter);
        return idx < 0 ? span : span[..idx];
    }
}
