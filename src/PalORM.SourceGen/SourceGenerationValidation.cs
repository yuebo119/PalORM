using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace PalORM.SourceGen;

internal static class SourceGenerationValidation
{
    /// <summary>索引名长度上限——最严方言口径（PG NAMEDATALEN-1 = 63）<b>字节</b>。
    /// 单一真源：分析器 PALORM052 与生成器 PALORM020/052 自守卫共用（G-05/G-06）。</summary>
    internal const int MaxIndexNameLength = 63;

    /// <summary>G06（2026-12-09，P1-20）：标识符长度按 <b>UTF-8 字节数</b>计——PG 的
    /// NAMEDATALEN-1 是 63 字节上限（多字节字符占 2-4 字节），字符数判定会放行 40 个 CJK
    /// 字符（120 字节）的索引名，迁移期被服务端截断（截断后可能撞名）或报 1059。
    /// 生成器自守卫与分析器 PALORM052 共用本单点。</summary>
    internal static int Utf8ByteCount(string value) => System.Text.Encoding.UTF8.GetByteCount(value);

    internal static bool ExceedsMaxIndexNameLength(string name)
        => Utf8ByteCount(name) > MaxIndexNameLength;

    /// <summary>C# 特性类名后缀——`IsPalORMAttribute` 的短名匹配用它代替字符串拼接（G-02）。</summary>
    private const string AttributeSuffix = "Attribute";

    internal static bool IsSupportedEntity(INamedTypeSymbol type)
    {
        if (type.IsGenericType
            || type.ContainingType is not null
            || type.IsAbstract
            || type.IsStatic
            // G03（2026-12-09，P1-17）：file-local 类型不可作为生成实体——生成物位于另一文件，
            // 跨文件的 `new FileLocalEntity` / 类型名引用是 CS0234/CS0246；此前静默进入生成
            // 导致整实体编译失败。拒绝后由 PALORM042 定位报错。
            || type.IsFileLocal
            || (type.TypeKind != TypeKind.Struct && !HasPublicParameterlessConstructor(type)))
        {
            return false;
        }

        // G02（2026-12-09，P1-16）：required 非映射成员——RowFactory 用对象初始化器逐列赋值，
        // 未映射成员不在初始化器内 → CS9035。R3 裁决 A（required 的语义就是必须初始化，
        // 生成器不伪造值）：生成器拒绝，PALORM042 定位报错（该描述符的语义即"实体无法被
        // 源生成处理"，与 required 非映射成员吻合）。
        if (HasUnmappedRequiredMember(type))
            return false;

        // ITM-617：setter 校验走基类链（与列收集同源）——声明成员判定会让基类 get-only/
        // protected-set 属性流入 ColumnModel，生成 `entity.Prop = ...` 的 RowFactory 不可编译。
        return EnumerateMappedProperties(type)
            .All(static property => property.SetMethod is
            {
                DeclaredAccessibility: Accessibility.Public
                    or Accessibility.Internal
            });
    }

    /// <summary>G02：沿基类链查找 required 且 [NotMapped] 的实例属性（含派生类覆盖语义）。</summary>
    private static bool HasUnmappedRequiredMember(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            foreach (ISymbol member in current.GetMembers())
            {
                if (member is not IPropertySymbol property) continue;
                if (property.IsStatic || property.IsIndexer || property.IsImplicitlyDeclared
                    || !property.CanBeReferencedByName) continue;
                if (!seen.Add(property.Name)) continue;
                if (property.IsRequired && IsNotMapped(property))
                    return true;
            }
        }
        return false;
    }

    internal static bool CanGenerateEntity(INamedTypeSymbol type)
    {
        if (!IsSupportedEntity(type))
            return false;

        // 恰好一个 [Key]（ITM-311）：无主键会生成 "DELETE FROM t WHERE " 畸形 SQL；
        // 复合主键的 BindDelete 会把同一 key 绑到所有参数——两者都不能只依赖可被
        // .editorconfig 降级的 PALORM001/019，生成器必须自守卫。
        // ITM-559：计数走基类链（与 TableModel.GetMappableProperties 的列收集一致）——
        // 只查声明成员会让基类 [Key] 实体被跳过且 PALORM001 误报"无 [Key]"。
        List<IPropertySymbol> keyProperties = EnumerateMappedProperties(type)
            .Where(static property => property.GetAttributes().Any(static attribute =>
                IsPalORMAttribute(attribute, PalORMAttributeNames.Key)))  // ITM-512
            .ToList();
        if (keyProperties.Count != 1)
            return false;

        // 主键属性必须可被生成代码正常赋值（ITM-504）：自增主键 SetId 生成 `entity.Id = id`，
        // init-only setter 会产生 CS8852（生成物编译失败，用户难定位）。要求 PK setter 非 init。
        // ITM-560：可空值类型主键（long?/Guid?）会让 BindDelete 的精确拆箱分支生成
        // `((long)key) is null` 等不编译代码（CS0037/CS8117）——一并拒绝。
        // 两种形态均由 PALORM022 在编译期给出定位诊断（此前静默跳过，运行期才报 not registered）。
        IPropertySymbol keyProperty = keyProperties[0];
        if (keyProperty.SetMethod is null || keyProperty.SetMethod.IsInitOnly)
            return false;
        if (keyProperty.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return false;

        // 审计 2026-09-19 GEN-011（M6）：并发令牌镜像 PALORM012/013 口径的生成器自守卫——
        // [Key] 有双层防线（上文注释），令牌族此前只有分析器一层；被 .editorconfig 降级时
        // 坏令牌穿透到 GenerateIncrementVersionBody 的 `entity.X++`，产出落在 .g.cs 的
        // CS0019/CS8852（ITM-640 家族要消灭的形态），多令牌则 FirstOrDefault 静默只递增其一。
        List<IPropertySymbol> concurrencyTokens = EnumerateMappedProperties(type)
            .Where(static property => property.GetAttributes().Any(static attribute =>
                IsPalORMAttribute(attribute, PalORMAttributeNames.ConcurrencyCheck)))  // ITM-512
            .ToList();
        if (concurrencyTokens.Count > 1)
            return false;
        if (concurrencyTokens.Count == 1)
        {
            IPropertySymbol token = concurrencyTokens[0];
            if (token.SetMethod is null || token.SetMethod.IsInitOnly)
                return false;
            if (token.NullableAnnotation == NullableAnnotation.Annotated
                || token.Type.SpecialType is not SpecialType.System_Int32
                    and not SpecialType.System_Int64)
                return false;
        }

        // ITM-617：OwnedJson/值映射校验走基类链（同上）——声明成员判定会漏检基类的
        // int[]/TimeSpan/非法 OwnedJson 属性，使其未经校验流入列收集。
        foreach (IPropertySymbol property in EnumerateMappedProperties(type))
        {
            if (IsNotMapped(property))
                continue;

            AttributeData? ownedJson = property.GetAttributes().FirstOrDefault(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "PalORM.OwnedJsonAttribute");
            if (ownedJson is not null
                && property.Type.SpecialType != SpecialType.System_String
                && (ownedJson.ConstructorArguments.FirstOrDefault().Value is not INamedTypeSymbol contextType
                    || contextType.IsGenericType
                    || contextType.ContainingType is not null
                    || !IsValidOwnedJsonContext(contextType, property.Type)))
            {
                return false;
            }

            if (!HasValidValueMapping(property))
                return false;
        }

        return true;
    }

    internal static bool HasValidValueMapping(IPropertySymbol property)
        => HasValidValueMapping(property, property.GetAttributes());

    /// <summary>G-01（2026-12-04）：特性集已由调用方物化时复用，避免重复 GetAttributes()。</summary>
    internal static bool HasValidValueMapping(
        IPropertySymbol property, ImmutableArray<AttributeData> attributes)
    {
        bool isOwnedJson = attributes.Any(static attribute =>
            IsPalORMAttribute(attribute, PalORMAttributeNames.OwnedJson));
        AttributeData? converter = GetConverterAttribute(attributes);
        if (isOwnedJson)
            return converter is null;

        if (converter is null)
        {
            ITypeSymbol unwrapped = UnwrapNullable(property.Type);
            // ITM-553（v6.1）：枚举属性按 StoreAs 策略映射（缺省=字符串），provider 类型由
            // TableModel 覆写为 string/int/long 后走既有读/写表达式——此处放行枚举本体。
            // converter 的 provider 侧仍不接受枚举（读/写表达式的枚举强转只在无 converter
            // 路径生成，见 RowFactoryEmitter/CommandFactoryEmitter 的 EnumStorage 分支）。
            return unwrapped.TypeKind == TypeKind.Enum
                || IsSupportedProviderType(unwrapped);
        }

        return TryGetConverterTypes(
                property,
                converter,
                out _,
                out ITypeSymbol? providerType)
            && providerType is not null
            && providerType.NullableAnnotation != NullableAnnotation.Annotated
            && SymbolEqualityComparer.Default.Equals(
                providerType,
                UnwrapNullable(providerType))
            && IsSupportedProviderType(providerType);
    }

    internal static bool TryGetConverterTypes(
        IPropertySymbol property,
        AttributeData converter,
        out INamedTypeSymbol? converterType,
        out ITypeSymbol? providerType)
    {
        converterType = converter.ConstructorArguments.FirstOrDefault().Value as INamedTypeSymbol;
        providerType = null;
        bool isSameAssembly = converterType is not null
            && SymbolEqualityComparer.Default.Equals(
                converterType.ContainingAssembly,
                property.ContainingAssembly);
        if (converterType is null
            || converterType.IsAbstract
            || converterType.IsGenericType
            || converterType.ContainingType is not null
            || converterType.DeclaredAccessibility != Accessibility.Public
                && !(isSameAssembly
                    && converterType.DeclaredAccessibility
                        == Accessibility.Internal))
        {
            return false;
        }

        bool hasAccessibleConstructor = converterType.IsValueType
            || converterType.InstanceConstructors.Any(constructor =>
                constructor.Parameters.Length == 0
                && (constructor.DeclaredAccessibility
                        == Accessibility.Public
                    || isSameAssembly
                        && constructor.DeclaredAccessibility
                            == Accessibility.Internal));
        if (!hasAccessibleConstructor)
            return false;

        INamedTypeSymbol? contract = converterType.AllInterfaces.FirstOrDefault(interfaceType =>
            interfaceType.OriginalDefinition.MetadataName == "IValueConverter`2"
            && interfaceType.OriginalDefinition.ContainingNamespace.ToDisplayString() == "PalORM"
            && SymbolEqualityComparer.Default.Equals(interfaceType.TypeArguments[0], property.Type));
        if (contract is null)
            return false;

        providerType = contract.TypeArguments[1];
        return true;
    }

    internal static AttributeData? GetConverterAttribute(IPropertySymbol property)
        => GetConverterAttribute(property.GetAttributes());

    /// <summary>G-01（2026-12-04）：特性集已物化时复用——原先每次调用都重新取 GetAttributes()。</summary>
    internal static AttributeData? GetConverterAttribute(ImmutableArray<AttributeData> attributes)
        => attributes.FirstOrDefault(static attribute =>
            IsPalORMAttribute(attribute, PalORMAttributeNames.Converter));

    internal static ITypeSymbol UnwrapNullable(ITypeSymbol type)
        => type is INamedTypeSymbol namedType
            && namedType.OriginalDefinition.SpecialType
                == SpecialType.System_Nullable_T
            && namedType.TypeArguments.Length == 1
                ? namedType.TypeArguments[0]
                : type;

    // ITM-512：注解匹配必须校验命名空间为 PalORM，否则混挂 EF Core/DataAnnotations 的
    // 同名 [Table]/[Column]/[Key]/[ForeignKey]/[Required] 等会被误判为 PalORM 注解。
    // shortName 传短名（如 "Table"）——同时接受 "Table" 与 "TableAttribute" 两种写法。
    // G-02（2026-12-04）：判据改为符号级命名空间检查（Name + 父级全局），省去
    // ToDisplayString() 的格式化分配；后缀匹配用长度 + StartsWith/EndsWith 代替
    // shortName + "Attribute" 的每次拼接。语义与旧实现逐条等价：
    // ToDisplayString() == "PalORM" 当且仅当 Name == "PalORM" 且其父命名空间为全局。
    internal static bool IsPalORMAttribute(AttributeData? attribute, string shortName)
        => attribute?.AttributeClass is { } cls
            && IsPalORMNamespace(cls.ContainingNamespace)
            && (cls.Name == shortName || HasAttributeSuffix(cls.Name, shortName));

    private static bool IsPalORMNamespace(INamespaceSymbol? ns)
        => ns is { Name: "PalORM" } && ns.ContainingNamespace.IsGlobalNamespace;

    private static bool HasAttributeSuffix(string name, string shortName)
        => name.Length == shortName.Length + AttributeSuffix.Length
            && name.StartsWith(shortName, StringComparison.Ordinal)
            && name.EndsWith(AttributeSuffix, StringComparison.Ordinal);

    internal static bool IsNotMapped(IPropertySymbol property)
        => property.GetAttributes().Any(static attribute =>
            IsPalORMAttribute(attribute, PalORMAttributeNames.NotMapped));

    /// <summary>S-03：沿基类链判定实体是否携带指定 PalORM 特性。
    /// <para><b>为什么不能只用 GetAttributes()</b>：Roslyn 的 <c>INamedTypeSymbol.GetAttributes()</c>
    /// 只返回<b>本类声明</b>上的特性，不返回基类上的——<c>AttributeUsage(Inherited = true)</c>
    /// 只影响反射层解析，不影响符号模型。派生实体在基类标注 <c>[TenantAware]</c>/<c>[SoftDelete]</c>
    /// 时，生成器与分析器必须显式沿 <see cref="ITypeSymbol.BaseType"/> 链收集，否则软删/租户语义
    /// 在派生类上静默消失。</para>
    /// <para>遍历口径与 <see cref="EnumerateMappedProperties"/> 的基类链一致（到 object 为止）。</para></summary>
    internal static bool HasPalORMAttributeInHierarchy(INamedTypeSymbol type, string shortName)
    {
        for (INamedTypeSymbol? current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            foreach (AttributeData attribute in current.GetAttributes())
            {
                if (IsPalORMAttribute(attribute, shortName))
                    return true;
            }
        }
        return false;
    }

    /// <summary>SQL 标识符安全快检（编译期镜像运行时 <c>PalORM.IdentifierSafety</c> 拒绝范围）：
    /// 空/空白，或含 C0 控制字符（U+0000-U+001F）、DEL（U+007F）、C1 控制字符（U+0080-U+009F）。
    /// 分析器 PALORM043 与 TableModel 发射前守卫共用本判定——netstandard2.0 不能引用 Core，
    /// 数值范围靠本单点 + IdentifierConsistencyTests 跨程序集锁定防漂移。</summary>
    internal static bool HasUnsafeSqlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return true;
        foreach (char ch in identifier)
        {
            if (ch < ' ' || (ch >= '\x7F' && ch <= '\x9F'))
                return true;
        }
        return false;
    }

    /// <summary>括号配对词法扫描——跳过字符串/引用标识符/注释内的括号。
    /// <para>ITM-741(r20)：原实现只识别单引号字符串，双引号标识符（PG/SQLite）、反引号标识符
    /// （MySQL）与 <c>--</c>/<c>/* */</c> 注释内的括号会被误计入配对——合法计算列被拒或非法表达式放行。
    /// 现按 SQL 词法跳过各区间（不验证其闭合性，只保证括号不计入）。</para>
    /// <para>ITM-753(r21)：补三类漏判方言形态——① MySQL 反斜杠转义单引号 <c>'it\'s'</c>；
    /// ② 方括号标识符 <c>[we(ird]</c>（SQLite/T-SQL）；③ PG dollar-quoting <c>$$a(b$$</c>。
    /// 三者此前被当作未闭合区间吞掉后续括号，导致合法计算列被判不平衡（PALORM044 Error 误拒）。</para>
    /// <para><b>G17（2026-12-09，P2）</b>：[Computed] 表达式三方言共用，反斜杠语义随方言不同——
    /// MySQL 默认把 <c>\'</c> 当转义，PG 标准字符串（standard_conforming_strings=on）不转义。
    /// 原实现固定按 MySQL 语义扫描，PG 合法表达式 <c>'a\' || 'b'</c> 被误判未闭合（PALORM044 误拒）。
    /// 现两级尝试：MySQL 语义优先，未闭合时按标准 SQL 语义复扫——两种合法方言形态都放行，
    /// 仅两种语义都不闭合才拒绝。</para></summary>
    internal static bool IsBalancedParentheses(string expression)
        => IsBalancedParenthesesCore(expression, backslashEscapes: true)
            || IsBalancedParenthesesCore(expression, backslashEscapes: false);

    private static bool IsBalancedParenthesesCore(string expression, bool backslashEscapes)
    {
        int depth = 0;
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            // 单引号字符串——SQL 以 '' 续写；MySQL 还支持反斜杠转义 \'（G17：按调用方语义开关）
            if (c == '\'')
            {
                i++;
                bool closed = false;
                while (i < expression.Length)
                {
                    if (backslashEscapes && expression[i] == '\\' && i + 1 < expression.Length) { i += 2; continue; }  // MySQL \'
                    if (expression[i] == '\'')
                    {
                        if (i + 1 < expression.Length && expression[i + 1] == '\'') { i += 2; continue; }
                        closed = true;
                        break;
                    }
                    i++;
                }
                // ITM-817（r23 实修）：未闭合字符串 fail-closed——原形态吞到末尾使后续全部
                // 括号不计，畸形表达式可能因恰好抵消被放行（PALORM044 漏拦，坏 DDL 晚失败在迁移期）。
                if (!closed) return false;
                continue;
            }
            // dollar-quoting（PG）：$$...$$ 或 $tag$...$tag$——内部括号全部跳过
            if (c == '$' && TrySkipDollarQuoted(expression, ref i, out bool dollarUnterminated))
            {
                // ITM-888（r24，ITM-817 补全）：未闭合 dollar-quote fail-closed——原实现吞到
                // 末尾仍返回 true，畸形 $tag$(1+1 因后续括号抵消过平衡检查，坏 DDL 晚失败在
                // 迁移期（正是 ITM-817 要消灭的形态；与单引号/注释/标识符的未闭合处理对齐）。
                if (dollarUnterminated) return false;
                continue;
            }
            // 双引号标识符（PG/SQLite，"" 续写）、反引号标识符（MySQL，`` 续写）、方括号（SQLite/T-SQL）
            if (c is '"' or '`' or '[')
            {
                char close = c == '[' ? ']' : c;
                i++;
                bool closed = false;
                while (i < expression.Length)
                {
                    if (expression[i] == close)
                    {
                        if (close != ']' && i + 1 < expression.Length && expression[i + 1] == close)
                        { i += 2; continue; }  // 双写引用符续写
                        closed = true;
                        break;
                    }
                    i++;
                }
                // ITM-817：未闭合标识符 fail-closed（同单引号字符串）
                if (!closed) return false;
                continue;
            }
            // 行注释 -- 到行尾
            if (c == '-' && i + 1 < expression.Length && expression[i + 1] == '-')
            {
                while (i < expression.Length && expression[i] is not ('\n' or '\r')) i++;
                continue;
            }
            // 块注释 /* ... */
            if (c == '/' && i + 1 < expression.Length && expression[i + 1] == '*')
            {
                i += 2;
                bool closed = false;
                while (i + 1 < expression.Length
                       && !(expression[i] == '*' && expression[i + 1] == '/')) i++;
                if (i + 1 < expression.Length) { closed = true; }
                i++;  // 跳过收尾 '*'（未闭合时越界自止）
                // ITM-817：未闭合块注释 fail-closed（同字符串/标识符）
                if (!closed) return false;
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')') { depth--; if (depth < 0) return false; }
        }
        return depth == 0;
    }

    /// <summary>ITM-753：PG dollar-quoting 跳过。命中时把 <paramref name="i"/> 推进到闭合 tag 末尾，
    /// 返回 true；非 dollar-quote 起始则返回 false（i 不变）。
    /// <paramref name="unterminated"/> 为 true 表示识别为 dollar-quote 但找不到闭合 tag
    /// （ITM-888：调用方据此 fail-closed——返回值 true/false 无法与"非 dollar-quote 起始"区分）。</summary>
    private static bool TrySkipDollarQuoted(string expression, ref int i, out bool unterminated)
    {
        unterminated = false;
        int open = i + 1;
        // tag 由字母/数字/下划线组成（可空 → $$）
        while (open < expression.Length
               && (char.IsLetterOrDigit(expression[open]) || expression[open] == '_')) open++;
        if (open >= expression.Length || expression[open] != '$') return false;
        // netstandard2.0 无 Range/Index——用 Substring
        string tag = expression.Substring(i, open + 1 - i);  // 含首尾 $，如 "$$" 或 "$tag$"
        int close = expression.IndexOf(tag, open + 1, StringComparison.Ordinal);
        if (close < 0)
        {
            // 未闭合：i 吞到末尾（调用方随即 return false，i 值不再被消费）
            i = expression.Length;
            unterminated = true;
            return true;
        }
        i = close + tag.Length - 1;
        return true;
    }

    /// <summary>沿基类链枚举可映射属性（ITM-559，与 TableModel.GetMappableProperties 同一
    /// 隐藏语义：派生类同名属性覆盖基类）。排除 static/索引器/[NotMapped]。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "EnumerateMappedProperties 走基类链 + 派生类覆盖语义，循环内多分支是必要的"
            + "（跳过 static/索引器/[NotMapping]/覆盖同名属性）。复杂度源于 Roslyn 符号模型遍历本身。")]
    internal static IEnumerable<IPropertySymbol> EnumerateMappedProperties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            foreach (ISymbol member in current.GetMembers())
            {
                if (member is not IPropertySymbol property) continue;
                if (property.IsStatic || property.IsIndexer || property.IsImplicitlyDeclared || !property.CanBeReferencedByName) continue;
                if (!seen.Add(property.Name)) continue;
                if (IsNotMapped(property)) continue;
                yield return property;
            }
        }
    }

    private static bool IsSupportedProviderType(ITypeSymbol type)
    {
        // 仅放行元素为 System.Byte 的一维数组——四环契约（读取 GetFieldValue/参数绑定/
        // 三方言 BLOB DDL/BulkInsert）已全部可证明；其余数组（int[]/string[]/多维数组）
        // 无 BLOB 语义与 DDL 契约，仍拒绝。
        if (type is IArrayTypeSymbol arrayType)
            return arrayType.ElementType.SpecialType == SpecialType.System_Byte
                && arrayType.Rank == 1;

        if (type is INamedTypeSymbol namedType
            && namedType.OriginalDefinition.SpecialType
                == SpecialType.System_Nullable_T)
        {
            return false;
        }

        if (type.SpecialType is
            SpecialType.System_Int64
            or SpecialType.System_Int32
            or SpecialType.System_Int16
            or SpecialType.System_Byte
            or SpecialType.System_String
            or SpecialType.System_Char
            or SpecialType.System_Boolean
            or SpecialType.System_Decimal
            or SpecialType.System_Double
            or SpecialType.System_Single
            or SpecialType.System_DateTime)
        {
            return true;
        }

        return type.ToDisplayString() is
            "System.Guid"
            or "System.DateTimeOffset"
            or "System.DateOnly"
            or "System.TimeOnly";
    }

    private static bool HasPublicParameterlessConstructor(
        INamedTypeSymbol type)
        => type.InstanceConstructors.Any(static constructor =>
            constructor.Parameters.Length == 0
            && constructor.DeclaredAccessibility == Accessibility.Public);

    /// <summary>A-04（7.9.0）：[Projection] 形态校验——类无公有参数less构造时允许构造器物化
    ///（参数less路径仍要求可写属性；构造器路径的列覆盖与类型兼容由
    /// <see cref="ResolveProjectionConstructor"/> 校验）。</summary>
    internal static bool IsSupportedProjection(INamedTypeSymbol type)
    {
        if (type.IsGenericType
            || type.ContainingType is not null
            || type.IsAbstract
            || type.IsStatic
            || type.IsFileLocal
            || HasUnmappedRequiredMember(type))
        {
            return false;
        }
        if (type.TypeKind == TypeKind.Struct || HasPublicParameterlessConstructor(type))
        {
            return EnumerateMappedProperties(type)
                .All(static property => property.SetMethod is
                {
                    DeclaredAccessibility: Accessibility.Public
                        or Accessibility.Internal
                });
        }
        return true;
    }

    /// <summary>A-04：投影构造器选取结果。<see cref="ColumnOrder"/> 为构造参数顺序对应的列下标；
    /// <see cref="Error"/> 非空表示无可用构造器或多构造器歧义（PALORM067）。</summary>
    internal sealed record ProjectionConstructorPlan(int[]? ColumnOrder, string? Error);

    /// <summary>A-04：无公有参数less构造的类投影选取构造器。返回 null 表示走既有
    /// 对象初始化器路径（非类、或存在公有参数less构造）。</summary>
    internal static ProjectionConstructorPlan? ResolveProjectionConstructor(
        INamedTypeSymbol type,
        IReadOnlyList<IPropertySymbol> properties,
        IReadOnlyList<string> columnNames)
    {
        if (type.TypeKind != TypeKind.Class || HasPublicParameterlessConstructor(type))
            return null;
        IMethodSymbol[] publicConstructors = type.InstanceConstructors
            .Where(static constructor => !constructor.IsStatic
                && constructor.DeclaredAccessibility == Accessibility.Public)
            .ToArray();
        string mappedColumns = string.Join(", ", columnNames);
        if (publicConstructors.Length == 0)
        {
            return new ProjectionConstructorPlan(null,
                $"type has no public constructors; mapped columns are ({mappedColumns}). "
                + "Add a public parameterless constructor, or a public constructor whose parameters match the mapped column names and property types");
        }

        var usable = new List<(IMethodSymbol Constructor, int[] Order)>();
        string? firstReason = null;
        foreach (IMethodSymbol constructor in publicConstructors)
        {
            (int[]? order, string? reason) = TryMatchConstructor(constructor, properties, columnNames);
            if (order is not null)
            {
                usable.Add((constructor, order));
            }
            else
            {
                firstReason ??= reason;
            }
        }
        if (usable.Count == 0)
        {
            return new ProjectionConstructorPlan(null,
                $"no public constructor matches all mapped columns ({mappedColumns}): {firstReason}");
        }
        if (usable.Count > 1)
        {
            return new ProjectionConstructorPlan(null,
                $"{usable.Count} public constructors match all mapped columns ({mappedColumns}); "
                + "remove the ambiguity or add a public parameterless constructor to select property materialization");
        }
        return new ProjectionConstructorPlan(usable[0].Order, null);
    }

    private static (int[]? Order, string? Reason) TryMatchConstructor(
        IMethodSymbol constructor,
        IReadOnlyList<IPropertySymbol> properties,
        IReadOnlyList<string> columnNames)
    {
        IParameterSymbol[] parameters = constructor.Parameters.ToArray();
        string signature = constructor.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var matchedColumns = new HashSet<int>();
        var order = new int[parameters.Length];
        for (int position = 0; position < parameters.Length; position++)
        {
            IParameterSymbol parameter = parameters[position];
            if (parameter.RefKind != RefKind.None)
                return (null, $"constructor '{signature}' parameter '{parameter.Name}' must be passed by value");
            int columnIndex = -1;
            for (int i = 0; i < columnNames.Count; i++)
            {
                if (string.Equals(columnNames[i], parameter.Name, StringComparison.OrdinalIgnoreCase))
                {
                    columnIndex = i;
                    break;
                }
            }
            if (columnIndex < 0)
                return (null, $"constructor '{signature}' parameter '{parameter.Name}' does not match any mapped column");
            if (!matchedColumns.Add(columnIndex))
                return (null, $"constructor '{signature}' binds column '{columnNames[columnIndex]}' more than once");
            IPropertySymbol property = properties[columnIndex];
            if (!SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type))
            {
                return (null, $"constructor '{signature}' parameter '{parameter.Name}' type "
                    + $"'{parameter.Type.ToDisplayString()}' is not compatible with property type "
                    + $"'{property.Type.ToDisplayString()}'");
            }
            if (property.NullableAnnotation == NullableAnnotation.Annotated
                && parameter.NullableAnnotation != NullableAnnotation.Annotated)
            {
                return (null, $"constructor '{signature}' parameter '{parameter.Name}' is non-nullable "
                    + $"but column '{columnNames[columnIndex]}' maps to nullable property '{property.Name}'");
            }
            order[position] = columnIndex;
        }
        if (matchedColumns.Count != columnNames.Count)
        {
            string missing = string.Join(", ", columnNames
                .Where((_, i) => !matchedColumns.Contains(i)));
            return (null, $"constructor '{signature}' does not cover mapped column(s) {missing}");
        }
        return (order, null);
    }

    internal static bool IsValidOwnedJsonContext(
        INamedTypeSymbol contextType,
        ITypeSymbol propertyType)
    {
        bool derivesFromJsonContext = false;
        for (INamedTypeSymbol? current = contextType; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "System.Text.Json.Serialization.JsonSerializerContext")
            {
                derivesFromJsonContext = true;
                break;
            }
        }

        return derivesFromJsonContext && contextType.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString()
                == "System.Text.Json.Serialization.JsonSerializableAttribute"
            && attribute.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol registeredType
            && SymbolEqualityComparer.Default.Equals(registeredType, propertyType));
    }
}
