using System.Globalization;
using System.Text;

namespace PalORM.Scaffold;

/// <summary>从 <see cref="SchemaTable"/> 生成 PalORM 实体类 C# 代码。
/// <para>与方言解耦——只接收 SchemaTable DTO，不知道来源是 SQLite/PG/MySQL。
/// 类型映射委托给 <see cref="TypeMapper"/>。</para>
/// <para><b>生成规则</b>：</para>
/// <list type="bullet">
/// <item>表名 → 类名（snake_case → PascalCase）</item>
/// <item>列名 → 属性名（snake_case → PascalCase）；数字开头加 _ 前缀；与类名同名时加 Value 后缀（CS0542）</item>
/// <item>列名与属性名不同时加 [Column("原名")]</item>
/// <item>每个主键列加 [Key]（复合主键全部标注）；自增 PK 加 [Key(AutoIncrement = true)]，
/// SQLite AUTOINCREMENT 列另加 PreventIdReuse</item>
/// <item>生成物带 #nullable enable；可空列（含引用类型 string/byte[]）加 ? 后缀——驱动 IsDBNull 守卫</item>
/// <item>引用类型默认值 = default!（非 null 模式）</item>
/// <item>值类型可空列加 ? 后缀</item>
/// <item>未识别类型回退 string 时，属性上方加人工确认注释</item>
/// </list></summary>
internal static class EntityGenerator
{

    /// <summary>生成单个实体类的 C# 代码。</summary>
    public static string Generate(SchemaTable table, SchemaDialect dialect, string targetNamespace)
    {
        string className = ClassName(table.Name);
        int keyCount = table.Columns.Count(static column => column.IsPrimaryKey);
        var sb = new StringBuilder();
        // #nullable enable：可空注解驱动 PalORM 生成物的 IsDBNull 守卫（ITM-312）——
        // 缺省上下文里可空列读 NULL 会绕过守卫直接抛 SqlNullValueException
        sb.Append("#nullable enable\nusing PalORM;\n\nnamespace ").Append(targetNamespace).Append(";\n\n");
        // 不可用形态必须在生成物里写明（PALORM001/PALORM019 是编译期 error，用户拿到即知）
        if (keyCount == 0)
        {
            sb.Append("// 警告：该表未声明主键——PalORM 实体需要 [Key]（PALORM001），生成物需手工补主键\n");
        }
        else if (keyCount > 1)
        {
            sb.Append("// 警告：该表为复合主键（").Append(keyCount)
                .Append(" 列）——PalORM 只支持单主键（PALORM019），生成物需手工改造（单代理键或拆分实体）\n");
        }
        sb.Append("[Table(\"").Append(table.Name).Append("\")]\n");
        sb.Append("public partial class ").Append(className).Append("\n{\n");

        for (int i = 0; i < table.Columns.Count; i++)
            AppendColumn(sb, table.Columns[i], dialect, className);

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>生成单个属性行（含回退注释与主键注解）。</summary>
    private static void AppendColumn(StringBuilder sb, SchemaColumn col, SchemaDialect dialect, string className)
    {
        string propertyName = PropertyName(col.Name, className);
        (string csharpType, bool isReferenceType, bool isFallback) = TypeMapper.MapDetailed(col.DbType, dialect);

        // 列名与属性名不同时加 [Column("原名")]（比较未转义名：@class 与 class 是同一标识符）
        bool needsColumnAttr = !string.Equals(col.Name, ToPascalCase(col.Name), StringComparison.Ordinal);
        // 可空列加 ? 后缀——引用（string/byte[]）与值类型一致：#nullable enable 下
        // 可空注解是 RowFactory 生成 IsDBNull 守卫的判据，非空注解读 NULL 会炸
        bool needsNullableSuffix = col.IsNullable && !col.IsPrimaryKey;

        string fullType = needsNullableSuffix ? csharpType + "?" : csharpType;

        // 回退类型必须在属性上方写明——静默生成的 string 属性可能吞掉数值/结构语义
        if (isFallback)
        {
            sb.Append("    // 待人工确认：数据库类型 \"").Append(col.DbType)
                .Append("\" 未识别，已回退为 string\n");
        }

        sb.Append("    ");
        if (col.IsPrimaryKey)
            sb.Append(KeyAnnotation(col, csharpType));
        // [Column] 与 [Key] 独立：主键列名与属性名不同时同样需要列映射。
        if (needsColumnAttr)
            sb.Append("[Column(\"").Append(col.Name).Append("\")] ");
        sb.Append("public ").Append(fullType).Append(' ').Append(propertyName).Append(" { get; set; }");
        if (isReferenceType)
            sb.Append(" = default!;");
        sb.Append('\n');
    }

    /// <summary>主键注解。KeyAttribute.AutoIncrement 默认 true：非自增主键必须显式 false，
    /// 否则字符串/Guid 主键触发 PALORM022，应用赋值的 int/long 主键被排除出 INSERT。
    /// short/byte 键不支持自增（PALORM022）——映射为窄整型的自增列同样必须显式 false。</summary>
    private static string KeyAnnotation(SchemaColumn col, string csharpType)
    {
        bool autoIncrement = col.IsAutoIncrement && csharpType is not ("short" or "byte");
        if (!autoIncrement)
            return "[Key(AutoIncrement = false)] ";
        return col.PreventIdReuse
            ? "[Key(AutoIncrement = true, PreventIdReuse = true)] "
            : "[Key(AutoIncrement = true)] ";
    }

    /// <summary>snake_case → PascalCase（如 user_name → UserName）。
    /// 也处理已 PascalCase 输入（不改大小写）。</summary>
    internal static string ToPascalCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        // 不含下划线且首字母大写——已是 PascalCase，直接返回
        if (!name.Contains('_', StringComparison.Ordinal) && char.IsUpper(name[0]))
            return name;

        string[] parts = name.Split('_');
        var result = new char[name.Length];
        int index = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) continue;
            result[index++] = char.ToUpper(part[0], CultureInfo.InvariantCulture);
            for (int j = 1; j < part.Length; j++)
                result[index++] = char.ToLower(part[j], CultureInfo.InvariantCulture);
        }
        return new string(result, 0, index);
    }

    /// <summary>表名 → 类名（PascalCase + 数字前缀转义），生成器与输出文件名共用的单一实现。</summary>
    internal static string ClassName(string tableName) => EscapeIdentifier(ToPascalCase(tableName));

    /// <summary>属性名：PascalCase 化 + 数字前缀转义 + 类名冲突规避。
    /// <para>C# 大小写敏感且 PascalCase 首字母必大写，故 PascalCase 结果不可能命中全小写的保留关键字；
    /// 真实冲突是「成员名不能与包含类型同名」（CS0542，例如表 user + 列 user）。</para></summary>
    internal static string PropertyName(string columnName, string className)
    {
        string name = EscapeIdentifier(ToPascalCase(columnName));
        // CS0542：成员名与类名相同——加 Value 后缀保留可读性，原名仍由 [Column] 映射
        return string.Equals(name, className, StringComparison.Ordinal) ? name + "Value" : name;
    }

    /// <summary>C# 标识符转义：数字开头加 _ 前缀（PascalCase 结果已排除关键字冲突）。</summary>
    internal static string EscapeIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        return char.IsDigit(name[0]) ? "_" + name : name;
    }
}
