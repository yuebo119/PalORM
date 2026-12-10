namespace PalORM.SourceGen;

/// <summary>SQL 文本形态检查器（PALORM061/062 的判定内核，2026-12-07 方案 §4）。
/// <para><b>为什么自研</b>：运行在 Roslyn 生成器进程内、目标 netstandard2.0、禁 IO 与外部进程
/// （RS1035）、零第三方依赖——Python 系 linter、T-SQL ScriptDom、CI 级 Semgrep/CodeQL 都进不了
/// 编译期诊断通道。范围压到最小：线性单遍状态机，只做定界符配对与字符类别判断，不做语法分析、
/// 不做关键字校验。</para>
/// <para><b>检查项</b>：L1 块注释未闭合 / L2 单引号 / L3 双引号 / L4 反引号 / L5 圆括号不配对 /
/// L6 美元引号（仅 pg）/ L7 控制字符 / L8 占位符形态（PALORM062，Warning）。方言参数见
/// <see cref="DialectProfile"/>——未指定 Provider 时取最严子集（MySQL 风格反斜杠转义会报未闭合，
/// 修法是声明 Provider 段而不是放宽词法器）。</para>
/// <para><b>失败语义</b>：词法器异常时放行原文并跳过检查（fail-open）——见 <see cref="ValidateSafely"/>；
/// 诊断消息只描述形态与位置，不嵌入 SQL 原文（构建日志会持久化消息，原文可能含敏感数据）。</para></summary>
internal static class SqlLexicalValidator
{
    /// <summary>大文件降级阈值（方案 §4.6）：超过后只做 L1/L2/L7。现有最大 .sql 为 114 字节，
    /// 256KB 留出约 2300 倍余量；超限文件多为数据导出，L7 是安全项不降级，L1/L2 成本最低。</summary>
    internal const int LargeFileThreshold = 256 * 1024;

    /// <summary>单条检查结果。Offset/Length 指向 SQL 文本（由 Render 回算为原始文件偏移），
    /// Code 为检查项编号（L1-L8），SourceLine/SourceColumn 为 0 基原始行列。</summary>
    internal readonly record struct SqlIssue(
        int Offset,
        int Length,
        string Code,
        string Message,
        int SourceLine,
        int SourceColumn);

    /// <summary>词法状态（正常 / 单引号 / 双引号 / 反引号 / 方括号 / 行注释 / 块注释 / 美元引号）。</summary>
    private enum LexState
    {
        Normal,
        SingleQuote,
        DoubleQuote,
        Backtick,
        /// <summary>G16（2026-12-09）：方括号标识符 <c>[a(b]</c>（SQLite/T-SQL）——原词法器
        /// 不识别，内含括号计入 L5 配对、引号内容被当普通字符，合法 SQL 误报 L2/L5。</summary>
        Bracket,
        LineComment,
        BlockComment,
        DollarQuote,
    }

    /// <summary>方言语义参数表（方案 §4.3）。未指定 Provider 时全部取最严/不识别。</summary>
    private readonly struct DialectProfile
    {
        public DialectProfile(
            bool backslashEscapesInSingleQuote,
            bool escapeStringPrefix,
            bool nestedBlockComments,
            bool hashLineComments,
            bool lineCommentRequiresWhitespace,
            bool backticks,
            bool dollarQuotes,
            bool doubleQuoteBackslashEscapes)
        {
            BackslashEscapesInSingleQuote = backslashEscapesInSingleQuote;
            EscapeStringPrefix = escapeStringPrefix;
            NestedBlockComments = nestedBlockComments;
            HashLineComments = hashLineComments;
            LineCommentRequiresWhitespace = lineCommentRequiresWhitespace;
            Backticks = backticks;
            DollarQuotes = dollarQuotes;
            DoubleQuoteBackslashEscapes = doubleQuoteBackslashEscapes;
        }

        /// <summary>单引号内反斜杠转义（MySQL 默认模式；NO_BACKSLASH_ESCAPES 为已知漏检）。</summary>
        public bool BackslashEscapesInSingleQuote { get; }

        /// <summary>PG 的 E'...' 前缀字符串支持反斜杠转义（普通 '...' 不开启）。</summary>
        public bool EscapeStringPrefix { get; }

        public bool NestedBlockComments { get; }
        public bool HashLineComments { get; }
        public bool LineCommentRequiresWhitespace { get; }
        public bool Backticks { get; }
        public bool DollarQuotes { get; }

        /// <summary>双引号字符串内的反斜杠转义（MySQL 默认模式下 "..." 是字符串且支持 \"）。
        /// PG/SQLite 的双引号是标识符，反斜杠不是转义（U&amp; 语句除外，不影响引号配对）。</summary>
        public bool DoubleQuoteBackslashEscapes { get; }

        public static DialectProfile For(string? provider)
            => provider switch
            {
                "pg" => new DialectProfile(false, true, true, false, false, false, true, false),
                "mysql" => new DialectProfile(true, false, false, true, true, true, false, true),
                "sqlite" => new DialectProfile(false, false, false, false, false, true, false, false),
                _ => new DialectProfile(false, false, false, false, false, false, false, false),
            };
    }

    /// <summary>Provider 名归一（与 <see cref="SqlFileEmitter"/> 段解析同一白名单）。
    /// 返回 pg/mysql/sqlite；未指定或不识别返回 null。</summary>
    internal static string? NormalizeProvider(string? provider)
        => provider?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "postgresql" or "pg" => "pg",
            "mysql" or "my" => "mysql",
            "sqlite" or "sq" => "sqlite",
            _ => null,
        };

    /// <summary>扫描入口（fail-open 包装）：任何异常都放行原文并返回空结果，不阻断构建。
    /// 扫描函数独立成 <see cref="ValidateCore"/>，异常路径由测试直接验证本包装。</summary>
    internal static EquatableArray<SqlIssue> ValidateSafely(Func<EquatableArray<SqlIssue>> scan)
    {
        try
        {
            return scan();
        }
        catch
        {
            // fail-open：词法器缺陷不得阻断用户构建（方案 §4.6）。诊断缺失由单元测试暴露。
            return default;
        }
    }

    /// <summary>线性扫描。lineMap 为 Resolved 行号 → 原始文件行号（0 基）；缺失时按同一行号处理。
    /// largeFileMode 只保留 L1/L2/L7（安全项与最低成本项）。</summary>
    internal static EquatableArray<SqlIssue> Validate(
        string sql,
        string? provider,
        int[]? lineMap,
        bool largeFileMode = false)
        => ValidateSafely(() => ValidateCore(sql, provider, lineMap, largeFileMode));

    /// <summary>扫描内核。internal 供 fuzz 测试直接打异常路径（<see cref="Validate"/> 的
    /// fail-open 包装会吞掉异常，无法观察崩溃）。生产调用仍走 <see cref="Validate"/>。</summary>
    internal static EquatableArray<SqlIssue> ValidateCore(
        string sql,
        string? provider,
        int[]? lineMap,
        bool largeFileMode)
    {
        int length = sql.Length;
        if (length == 0)
            return default;

        DialectProfile dialect = DialectProfile.For(provider);
        int[] lineStarts = ComputeLineStarts(sql);
        List<SqlIssue>? issues = null;

        // 圆括号：栈记录未闭合 '(' 的位置；栈空时遇 ')' 立即报 L5。
        List<int>? parenStack = null;

        LexState state = LexState.Normal;
        int delimiterStart = -1;
        int blockDepth = 0;
        string dollarTag = "";
        bool singleQuoteBackslash = false;

        int i = 0;
        while (i < length)
        {
            char current = sql[i];

            // L7：控制字符全位置检查（字符串/注释内同样拒绝）。放行 \t \n \r——
            // IdentifierSafety.IsControlChar 连 \n 一起拒，多行 .sql 会全报，故放行名单不同。
            if (IsForbiddenControlChar(current))
            {
                Add(ref issues, sql, lineStarts, lineMap, i, 1, "L7",
                    "SQL contains control character U+" + ((int)current).ToString("X4")
                    + "; only tab, line feed and carriage return are allowed.");
            }

            switch (state)
            {
                case LexState.Normal:
                    switch (current)
                    {
                        case '\'':
                            state = LexState.SingleQuote;
                            delimiterStart = i;
                            singleQuoteBackslash = dialect.BackslashEscapesInSingleQuote
                                || (dialect.EscapeStringPrefix && IsEscapeStringPrefix(sql, i));
                            i++;
                            break;

                        case '"':
                            state = LexState.DoubleQuote;
                            delimiterStart = i;
                            i++;
                            break;

                        case '`' when dialect.Backticks:
                            state = LexState.Backtick;
                            delimiterStart = i;
                            i++;
                            break;

                        // G16（2026-12-09）：方括号标识符（SQLite/T-SQL）——`[` 到 `]` 的内容
                        // 全部跳过（括号/引号不计入词法），`]]` 按 T-SQL 转义处理。
                        case '[':
                            state = LexState.Bracket;
                            delimiterStart = i;
                            i++;
                            break;

                        case '-' when i + 1 < length && sql[i + 1] == '-'
                            && (!dialect.LineCommentRequiresWhitespace
                                || i + 2 >= length
                                || char.IsWhiteSpace(sql[i + 2])):
                            state = LexState.LineComment;
                            i += 2;
                            break;

                        case '#' when dialect.HashLineComments:
                            state = LexState.LineComment;
                            i++;
                            break;

                        case '/' when i + 1 < length && sql[i + 1] == '*':
                            state = LexState.BlockComment;
                            delimiterStart = i;
                            blockDepth = 1;
                            i += 2;
                            break;

                        case '$' when dialect.DollarQuotes:
                            if (TryReadDollarTag(sql, i, out string tag, out int afterTag))
                            {
                                state = LexState.DollarQuote;
                                delimiterStart = i;
                                dollarTag = tag;
                                i = afterTag;
                            }
                            else
                            {
                                i++;
                            }
                            break;

                        case '(' when !largeFileMode:
                            (parenStack ??= []).Add(i);
                            i++;
                            break;

                        case ')' when !largeFileMode:
                            if (parenStack is null || parenStack.Count == 0)
                            {
                                Add(ref issues, sql, lineStarts, lineMap, i, 1, "L5",
                                    "SQL has a closing parenthesis ')' without a matching '('.");
                            }
                            else
                            {
                                parenStack.RemoveAt(parenStack.Count - 1);
                            }
                            i++;
                            break;

                        case '@':
                            i = CheckPlaceholder(sql, i, largeFileMode, provider, ref issues, lineStarts, lineMap);
                            break;

                        default:
                            i++;
                            break;
                    }
                    break;

                case LexState.SingleQuote:
                    if (singleQuoteBackslash && current == '\\')
                    {
                        i += 2;  // 反斜杠转义：跳过下一个字符（'\'' 不闭合）
                    }
                    else if (current == '\'')
                    {
                        if (i + 1 < length && sql[i + 1] == '\'')
                            i += 2;  // '' 转义
                        else
                        {
                            state = LexState.Normal;
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    break;

                case LexState.DoubleQuote:
                    if (dialect.DoubleQuoteBackslashEscapes && current == '\\')
                    {
                        i += 2;  // MySQL \" 不闭合（默认模式）
                    }
                    else if (current == '"')
                    {
                        if (i + 1 < length && sql[i + 1] == '"')
                            i += 2;  // "" 转义
                        else
                        {
                            state = LexState.Normal;
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    break;

                case LexState.Backtick:
                    if (current == '`')
                    {
                        if (i + 1 < length && sql[i + 1] == '`')
                            i += 2;
                        else
                        {
                            state = LexState.Normal;
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    break;

                case LexState.Bracket:
                    if (current == ']')
                    {
                        if (i + 1 < length && sql[i + 1] == ']')
                            i += 2;  // T-SQL ]] 转义
                        else
                        {
                            state = LexState.Normal;
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    break;

                case LexState.LineComment:
                    if (current == '\n')
                        state = LexState.Normal;
                    i++;
                    break;

                case LexState.BlockComment:
                    if (current == '*' && i + 1 < length && sql[i + 1] == '/')
                    {
                        blockDepth--;
                        i += 2;
                        if (blockDepth == 0)
                            state = LexState.Normal;
                    }
                    else if (dialect.NestedBlockComments
                        && current == '/' && i + 1 < length && sql[i + 1] == '*')
                    {
                        blockDepth++;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                    break;

                case LexState.DollarQuote:
                    if (current == '$')
                    {
                        string closing = "$" + dollarTag + "$";
                        if (MatchesAt(sql, i, closing))
                        {
                            i += closing.Length;
                            state = LexState.Normal;
                        }
                        else
                        {
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    break;
            }
        }

        // EOF 未闭合定界符（L1/L2/L3/L4/L6）。
        switch (state)
        {
            case LexState.SingleQuote:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L2",
                    "SQL single-quoted string is not closed.");
                break;
            case LexState.DoubleQuote when !largeFileMode:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L3",
                    "SQL double-quoted identifier/string is not closed.");
                break;
            case LexState.Backtick when !largeFileMode:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L4",
                    "SQL backtick-quoted identifier is not closed.");
                break;
            // G16（2026-12-09）：方括号标识符未闭合——复用 L4（标识符未闭合）码，消息按方括号形态
            case LexState.Bracket when !largeFileMode:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L4",
                    "SQL bracket-quoted identifier is not closed.");
                break;
            case LexState.BlockComment:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L1",
                    "SQL block comment is not closed.");
                break;
            case LexState.DollarQuote when !largeFileMode:
                Add(ref issues, sql, lineStarts, lineMap, delimiterStart, 1, "L6",
                    "SQL dollar-quoted string is not closed.");
                break;
        }

        if (!largeFileMode && parenStack is { Count: > 0 })
        {
            Add(ref issues, sql, lineStarts, lineMap, parenStack[0], 1, "L5",
                "SQL has " + parenStack.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " unclosed '(' parenthesis/parentheses.");
        }

        return issues is null ? default : new EquatableArray<SqlIssue>(issues.ToArray());
    }

    /// <summary>L8 占位符形态：PalORM 统一 @pN；'@' 后必须是字母或下划线。
    /// 排除 PG 运算符 @&gt; / @? / @@、MySQL 用户变量与 '-'、空白形态——这些不是占位符。
    /// MySQL 还接受引号包裹的用户变量（@'my-var'、@"my-var"、@`my-var`），三种引号形态
    /// 由后续状态机按字符串/标识符正常配对，不能在这里报 062。
    /// 只在 Normal 状态调用（字符串/注释中的 '@' 不参与判定）。</summary>
    private static int CheckPlaceholder(
        string sql,
        int at,
        bool largeFileMode,
        string? provider,
        ref List<SqlIssue>? issues,
        int[] lineStarts,
        int[]? lineMap)
    {
        if (largeFileMode)
            return at + 1;

        int next = at + 1;
        if (next >= sql.Length)
        {
            Add(ref issues, sql, lineStarts, lineMap, at, 1, "L8", MalformedPlaceholderMessage);
            return next;
        }

        char following = sql[next];
        bool validStart = char.IsLetter(following) || following == '_';
        bool excludedForm = following is '>' or '?' or '@' or '-' || char.IsWhiteSpace(following);
        bool mysqlQuotedUserVariable = provider == "mysql" && following is '\'' or '"' or '`';
        // PG 的 @ 是绝对值前缀运算符：@5、@(-5)、@+5、@"col"、@'x'、@~5 都是合法 SQL。
        // 这些操作数起始字符不能被当成"非法占位符"，否则合法 PG SQL 会被 062 误报。
        bool pgPrefixOperatorOperand = provider == "pg"
            && (char.IsDigit(following) || following is '(' or '[' or '"' or '\'' or '+' or '~');
        if (!validStart && !excludedForm && !mysqlQuotedUserVariable && !pgPrefixOperatorOperand)
        {
            Add(ref issues, sql, lineStarts, lineMap, at, 1, "L8", MalformedPlaceholderMessage);
        }
        return next;
    }

    private const string MalformedPlaceholderMessage =
        "SQL placeholder is malformed: '@' must be followed by a letter or underscore "
        + "(PalORM binds parameters as @pN).";

    /// <summary>L7 谓词：NUL、DEL、C1、其余 C0；放行 \t \n \r（与 IdentifierSafety.IsControlChar
    /// 同谓词、不同放行名单，方案 §4.2 L7；一致性由测试锁定）。</summary>
    internal static bool IsForbiddenControlChar(char ch)
        => (ch < ' ' && ch != '\t' && ch != '\n' && ch != '\r')
        || (ch >= '\x7F' && ch <= '\x9F');

    /// <summary>PG 的 E'...' 前缀判定：E/e 紧邻引号，且再前一个字符不是标识符字符
    /// （排除 `SE'...'` 这类标识符后缀）。</summary>
    private static bool IsEscapeStringPrefix(string sql, int quoteIndex)
    {
        if (quoteIndex == 0)
            return false;
        char previous = sql[quoteIndex - 1];
        if (previous is not ('E' or 'e'))
            return false;
        if (quoteIndex == 1)
            return true;
        char beforePrevious = sql[quoteIndex - 2];
        return !(char.IsLetterOrDigit(beforePrevious) || beforePrevious == '_');
    }

    /// <summary>读取 $tag$ 起始定界符：tag 为空或以字母/下划线开头、后接字母数字/下划线。</summary>
    private static bool TryReadDollarTag(string sql, int start, out string tag, out int afterTag)
    {
        tag = "";
        afterTag = start;
        int end = sql.IndexOf('$', start + 1);
        if (end < 0)
            return false;

        int tagLength = end - start - 1;
        for (int k = 0; k < tagLength; k++)
        {
            char ch = sql[start + 1 + k];
            bool valid = k == 0
                ? char.IsLetter(ch) || ch == '_'
                : char.IsLetterOrDigit(ch) || ch == '_';
            if (!valid)
                return false;
        }

        tag = tagLength == 0 ? "" : sql.Substring(start + 1, tagLength);
        afterTag = end + 1;
        return true;
    }

    private static bool MatchesAt(string sql, int index, string value)
    {
        if (index + value.Length > sql.Length)
            return false;
        for (int k = 0; k < value.Length; k++)
        {
            if (sql[index + k] != value[k])
                return false;
        }
        return true;
    }

    private static int[] ComputeLineStarts(string sql)
    {
        int count = 1;
        foreach (char ch in sql)
        {
            if (ch == '\n')
                count++;
        }

        var starts = new int[count];
        int index = 1;
        for (int k = 0; k < sql.Length; k++)
        {
            if (sql[k] == '\n')
                starts[index++] = k + 1;
        }
        return starts;
    }

    private static void Add(
        ref List<SqlIssue>? issues,
        string sql,
        int[] lineStarts,
        int[]? lineMap,
        int offset,
        int length,
        string code,
        string message)
    {
        int resolvedLine = LineOf(lineStarts, offset);
        int sourceLine = lineMap is not null && resolvedLine < lineMap.Length
            ? lineMap[resolvedLine]
            : resolvedLine;
        int column = Math.Max(0, offset - lineStarts[resolvedLine]);
        (issues ??= []).Add(new SqlIssue(offset, length, code, message, sourceLine, column));
    }

    /// <summary>offset 所在行（0 基）——lineStarts 有序，二分查找。</summary>
    private static int LineOf(int[] lineStarts, int offset)
    {
        int low = 0;
        int high = lineStarts.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (lineStarts[middle] <= offset)
                low = middle;
            else
                high = middle - 1;
        }
        return low;
    }
}
