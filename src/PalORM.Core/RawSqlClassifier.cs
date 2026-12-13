namespace PalORM;

/// <summary>S04（2026-12-12 全量重读审计缺陷 4）：原始 SQL 对连接级会话状态的影响分类。
/// <para><b>为什么需要</b>：原始 SQL 入口此前无条件置「连接态未知」脏标记——只读语句
/// （<c>SELECT</c> 等）也让下一次池化租出多付一次 <c>RESET ALL</c>/<c>COM_RESET_CONNECTION</c>
/// 往返。按语句首关键字分类后，只读形态不置脏。</para>
/// <para><b>判定规则（保守优先）</b>：剥离前导注释与空白；首词为只读关键字且**无多语句**
/// （分号后无内容）才判只读；<c>WITH</c> 按主语句（CTE 定义之后的首词）判定；空串、无法
/// 识别的首词、含分号多语句、任何写/DDL/会话命令（<c>SET</c>/<c>CALL</c>/<c>DO</c>/
/// <c>COPY</c>/<c>PRAGMA</c> 等）一律判"可能改写"（置脏）。</para></summary>
internal static class RawSqlClassifier
{
    /// <summary>原始 SQL 是否可能改写连接级会话状态（true = 需要置脏）。
    /// 无法判定一律 true（宁多一次复位，不吞会话状态泄漏）。</summary>
    internal static bool MayMutateConnectionState(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return true;
        ReadOnlySpan<char> remaining = StripLeadingTrivia(sql.AsSpan());
        if (remaining.IsEmpty) return true;

        // 多语句：分号后只要还有非空白内容即视为可能改写（写语句可能在任何位置）。
        int semicolon = IndexOfStatementSeparator(remaining);
        ReadOnlySpan<char> firstStatement = semicolon >= 0 ? remaining[..semicolon] : remaining;
        if (semicolon >= 0 && !IsBlank(remaining[(semicolon + 1)..]))
            return true;

        if (StartsWithKeyword(firstStatement, "WITH"))
        {
            ReadOnlySpan<char> main = SkipCteDefinitions(firstStatement);
            return !IsReadOnlyVerb(main) || ContainsSecondStatement(main);
        }
        return !IsReadOnlyVerb(firstStatement);
    }

    /// <summary>剥离前导空白与注释（<c>--</c> 行注释、<c>/* ... */</c> 块注释，可连续出现）。</summary>
    private static ReadOnlySpan<char> StripLeadingTrivia(ReadOnlySpan<char> sql)
    {
        while (true)
        {
            sql = sql.TrimStart();
            if (TrySkipComment(sql, out ReadOnlySpan<char> rest))
            {
                sql = rest;
                continue;
            }
            return sql;
        }
    }

    /// <summary>跳过一条前导注释；未闭合的块注释返回 true 且 rest 为空（调用方判"无法判定"）。</summary>
    private static bool TrySkipComment(ReadOnlySpan<char> sql, out ReadOnlySpan<char> rest)
    {
        if (sql.Length >= 2 && sql[0] == '-' && sql[1] == '-')
        {
            int newline = sql.IndexOf('\n');
            rest = newline < 0 ? ReadOnlySpan<char>.Empty : sql[newline..];
            return true;
        }
        if (sql.Length >= 2 && sql[0] == '/' && sql[1] == '*')
        {
            int close = sql[2..].IndexOf("*/", StringComparison.Ordinal);
            rest = close < 0 ? ReadOnlySpan<char>.Empty : sql[(close + 4)..];
            return true;
        }
        rest = default;
        return false;
    }

    /// <summary>首个分号位置（不在字符串字面量内；字符串判断只处理单引号转义，够用即可——
    /// 误判只会多置脏，不会漏置脏）。</summary>
    private static int IndexOfStatementSeparator(ReadOnlySpan<char> sql)
    {
        bool inSingleQuote = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            if (inSingleQuote)
            {
                if (c == '\'') inSingleQuote = false;
                continue;
            }
            if (c == '\'')
            {
                inSingleQuote = true;
                continue;
            }
            if (c == ';') return i;
        }
        return -1;
    }

    private static bool ContainsSecondStatement(ReadOnlySpan<char> sql) => IndexOfStatementSeparator(sql) >= 0;

    private static bool IsBlank(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (!char.IsWhiteSpace(c)) return false;
        }
        return true;
    }

    /// <summary>首词是否等于给定关键字（大小写不敏感，词边界判定）。</summary>
    private static bool StartsWithKeyword(ReadOnlySpan<char> sql, string keyword)
    {
        ReadOnlySpan<char> span = sql.TrimStart();
        if (span.Length < keyword.Length) return false;
        if (!span[..keyword.Length].Equals(keyword, StringComparison.OrdinalIgnoreCase)) return false;
        return span.Length == keyword.Length || !IsIdentifierChar(span[keyword.Length]);
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>只读动词（首词判定）；<c>WITH</c> 在调用点单独处理。
    /// <c>VALUES</c>/<c>TABLE</c> 是 PG/SQLite 的只读查询形态；<c>EXPLAIN</c> 不执行原语句。</summary>
    private static bool IsReadOnlyVerb(ReadOnlySpan<char> statement)
    {
        ReadOnlySpan<char> span = statement.TrimStart();
        int end = 0;
        while (end < span.Length && IsIdentifierChar(span[end])) end++;
        if (end == 0) return false;
        ReadOnlySpan<char> verb = span[..end];
        if (verb.Equals("SELECT", StringComparison.OrdinalIgnoreCase)) return !ContainsSecondStatement(span);
        if (verb.Equals("VALUES", StringComparison.OrdinalIgnoreCase)) return !ContainsSecondStatement(span);
        if (verb.Equals("SHOW", StringComparison.OrdinalIgnoreCase)) return !ContainsSecondStatement(span);
        if (verb.Equals("DESCRIBE", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("DESC", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
        {
            return !ContainsSecondStatement(span);
        }
        return false;
    }

    /// <summary>跳过 <c>WITH [RECURSIVE] name [(cols)] AS (body), ...</c> 直到主语句。
    /// 括号按深度匹配；找不到主语句返回空 span（调用方判为"可能改写"）。</summary>
    private static ReadOnlySpan<char> SkipCteDefinitions(ReadOnlySpan<char> statement)
    {
        int i = "WITH".Length;
        SkipWhitespace(statement, ref i);
        if (i < statement.Length && statement[i..].StartsWith("RECURSIVE", StringComparison.OrdinalIgnoreCase))
        {
            i += "RECURSIVE".Length;
            SkipWhitespace(statement, ref i);
        }
        while (true)
        {
            if (!TrySkipOneCte(statement, ref i)) return ReadOnlySpan<char>.Empty;
            SkipWhitespace(statement, ref i);
            if (i < statement.Length && statement[i] == ',')
            {
                i++;
                SkipWhitespace(statement, ref i);
                continue;
            }
            return i < statement.Length ? statement[i..] : ReadOnlySpan<char>.Empty;
        }
    }

    /// <summary>跳过单个 <c>name [(cols)] AS (body)</c>；结构不符返回 false。</summary>
    private static bool TrySkipOneCte(ReadOnlySpan<char> statement, ref int i)
    {
        while (i < statement.Length && IsIdentifierChar(statement[i])) i++;
        SkipWhitespace(statement, ref i);
        if (i < statement.Length && statement[i] == '(')
        {
            if (!SkipBalancedParentheses(statement, ref i)) return false;
            SkipWhitespace(statement, ref i);
        }
        if (!(i + 2 <= statement.Length && statement[i..].StartsWith("AS", StringComparison.OrdinalIgnoreCase)))
            return false;
        i += 2;
        SkipWhitespace(statement, ref i);
        if (i >= statement.Length || statement[i] != '(') return false;
        return SkipBalancedParentheses(statement, ref i);
    }

    private static bool SkipBalancedParentheses(ReadOnlySpan<char> span, ref int index)
    {
        int depth = 0;
        while (index < span.Length)
        {
            char c = span[index];
            index++;
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return true;
            }
        }
        return false;   // 未闭合
    }

    private static void SkipWhitespace(ReadOnlySpan<char> span, ref int index)
    {
        while (index < span.Length && char.IsWhiteSpace(span[index])) index++;
    }
}
