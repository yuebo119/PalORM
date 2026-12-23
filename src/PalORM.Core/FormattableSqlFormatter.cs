using System.Runtime.CompilerServices;
using System.Text;

namespace PalORM;

/// <summary>将复合格式项映射为数据库参数名，不格式化参数值。
/// <para><b>格式说明符契约（v7.2.1 显式化）</b>: 插值项的格式说明符（如 <c>{0:N2}</c> 的
/// <c>:N2</c>）被<b>有意忽略</b>——参数化路径下值恒以原始对象绑定（驱动负责类型转换），
/// 数据库侧不存在 .NET 格式化语义；alignment（<c>{0,5}</c> 逗号后）仍校验合法性但同样不参与
/// 输出。该契约由 QueryExecutionTests.FormatFormattableSql_ValidCompositeFormat 锁定。</para></summary>
internal static class FormattableSqlFormatter
{
    // S1994/S127（for 循环体内修改 stop 变量）在此抑制：
    //   - `{{`/`}}` 转义符需跳过第二个字符
    //   - `{N}` 占位符解析后需把游标直接跳到结束花括号位置
    // 这些是单遍扫描复合格式串的标准实现（与 BCL StringBuilder.AppendFormat 内部模式一致），
    // 末尾的自增不会破坏正确性--每次循环内已先调整 index 到目标位置。
    // T1 形状缓存：格式化输出是（Format 文本, baseIndex, ArgumentCount）的**纯函数**，
    // 而 Format 文本是编译期 ldstr 常量——同一调用点每次返回同一实例。以
    // （值相等文本, 槽位偏移, 参数个数）为键缓存输出，命中时复用同一 SQL 文本实例。
    // 实测收益为每次查询 −40 B（输出串实例复用）+ 省去复合格式扫描——远小于立项时
    // 的预估（−36%），因为格式扫描本身已走 ValueStringBuilder 栈分配、几乎零分配，
    // 可省的只有输出串。保留原因：正收益、零行为变化、缓存命中还省扫描时间；
    // 键不含参数值——编译期参数化保证值只进 @pN 占位，同形状 ⇒ 同 SQL 文本。
    // 容量以应用内"不同查询形状数"为界（有限且通常很小），与既有静态缓存同纪律；
    // 放在非泛型类避免按 T 分片（S2743）。
    // CACHE-001（2026-09-23）：键空间 = Format × BaseIndex × ArgumentCount。Format 由调用点决定
    // （有限），但 BaseIndex 是运行期参数偏移（QueryBuilder 按子句前累积参数数传入），动态集合大小
    // 会让同一格式串产生不同键——因此"有限键集"只对单看 Format 成立，需要显式上限兜底。
    private const int MaxEntries = 4096;

    // OPT-12（2026-12-03）：合并 FormattableSqlFormatter 与 QueryBuilderShared.ClauseText 为单一有界表；
    // prefixFlags 位编码：0=裸格式化，1=括号包裹，2=AND+括号，3=OR+括号，4=HAVING+空格，5=HAVING AND+空格。
    // 命中路径由两次 ConcurrentDictionary 查找合并为一次，且天然有界根治 M10。
    internal const byte ClauseModeNone = 0;
    internal const byte ClauseModeParen = 1;
    internal const byte ClauseModeAndParen = 2;
    internal const byte ClauseModeOrParen = 3;
    internal const byte ClauseModeHaving = 4;
    internal const byte ClauseModeHavingAnd = 5;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (string Format, int BaseIndex, int ArgumentCount, SqlDialect Dialect, byte ClauseMode),
        FormattableEntry> ShapeCache = new();

    /// <summary>Q05（2026-12-12 全量重读审计缺陷 Q6）：缓存条目携带访问时间戳——近似 LRU
    /// 淘汰依据（命中路径一次 Volatile 写，无锁无分配）。</summary>
    private sealed class FormattableEntry(string value)
    {
        internal string Value { get; } = value;

        private long _lastAccessTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        internal long LastAccessTicks => System.Threading.Volatile.Read(ref _lastAccessTicks);

        internal void Touch()
        {
            // 单调递增（与 SqlShapeCache 同口径）：同一 tick 内的访问必须严格区分先后。
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long previous = System.Threading.Volatile.Read(ref _lastAccessTicks);
            System.Threading.Volatile.Write(ref _lastAccessTicks, now > previous ? now : previous + 1);
        }
    }

    /// <summary>PT-4（2026-12-03）：容量近似计数——替代每次未命中调用的 <c>ShapeCache.Count</c>
    /// （ConcurrentDictionary 的全分段锁扫描）。满员拒写替代整体清空：清空会让临界状态下
    /// 全部形状反复重建（抖动），而拒写只让新形状逐次重建、既有条目继续命中（与
    /// <c>SqlShapeCache</c> 同纪律）。并发窗口下可略超上限，偏差量为并发 Add 数，无害。</summary>
    private static int _shapeCacheCount;

    /// <summary>S04（2026-12-10）：满员拒写计数（同 SqlShapeCache 纪律）——指标
    /// <c>palorm.cache.format.rejections</c> 与测试读数。</summary>
    private static long _rejections;

    private static readonly System.Diagnostics.Metrics.Counter<long> _rejectionCounter =
        PalORMMetrics.Meter.CreateCounter<long>(
            "palorm.cache.format.rejections",
            description: "Formattable SQL cache writes rejected because the entry limit was reached");

    /// <summary>S04：进程内累计拒绝次数（测试观测点）。</summary>
    internal static long RejectionsForTests => System.Threading.Volatile.Read(ref _rejections);

    /// <summary>S04：清空形状缓存与计数（测试隔离专用，非线程安全）。</summary>
    internal static void ClearForTests()
    {
        ShapeCache.Clear();
        System.Threading.Volatile.Write(ref _shapeCacheCount, 0);
        System.Threading.Volatile.Write(ref _rejections, 0);
    }

    /// <summary>带形状缓存的格式化入口——QueryBuilder 热路径经此调用。
    /// P2-11：方言进键（MySQL 反斜杠转义改变引号状态机输出）。</summary>
    internal static string FormatCached(string format, int baseIndex, int argumentCount, SqlDialect dialect)
        => FormatClauseCached(format, baseIndex, argumentCount, dialect, ClauseModeNone);

    /// <summary>OPT-12（2026-12-03）：单表缓存格式化并一步产出带前缀/括号的最终子句文本。</summary>
    internal static string FormatClauseCached(
        string format, int baseIndex, int argumentCount, SqlDialect dialect, byte clauseMode)
    {
        var key = (format, baseIndex, argumentCount, dialect, clauseMode);
        if (ShapeCache.TryGetValue(key, out FormattableEntry? cached))
        {
            cached.Touch();   // Q05：记录访问时间（LRU 淘汰依据）
            return cached.Value;
        }
        string built = BuildClauseValue(key);
        // Q05：满员先按近似 LRU 淘汰最久未访问条目；并发窗口下目标可能被同时移除，
        // 重试一次再决定拒写。
        if (System.Threading.Volatile.Read(ref _shapeCacheCount) >= MaxEntries
            && !TryEvictOne() && !TryEvictOne())
        {
            System.Threading.Interlocked.Increment(ref _rejections);
            _rejectionCounter.Add(1);
            return built;
        }
        if (ShapeCache.TryAdd(key, new FormattableEntry(built)))
            System.Threading.Interlocked.Increment(ref _shapeCacheCount);
        return built;
    }

    /// <summary>Q05：近似 LRU 淘汰——扫描全部条目找访问时间最小者并按 (键, 值) CAS 移除。
    /// 只在满员且未命中的写入路径调用（≤ MaxEntries 一次扫描），命中路径只有一次 Volatile 写。</summary>
    private static bool TryEvictOne()
    {
        (string Format, int BaseIndex, int ArgumentCount, SqlDialect Dialect, byte ClauseMode) oldestKey = default;
        FormattableEntry? oldest = null;
        long oldestTicks = long.MaxValue;
        foreach (System.Collections.Generic.KeyValuePair<
            (string Format, int BaseIndex, int ArgumentCount, SqlDialect Dialect, byte ClauseMode),
            FormattableEntry> pair in ShapeCache)
        {
            long ticks = pair.Value.LastAccessTicks;
            if (ticks >= oldestTicks) continue;
            oldestTicks = ticks;
            oldest = pair.Value;
            oldestKey = pair.Key;
        }
        if (oldest is null) return false;
        // (键, 值) 形态的 TryRemove 是 CAS 语义：并发替换为新条目时不移除。
        if (!ShapeCache.TryRemove(
            new System.Collections.Generic.KeyValuePair<
                (string, int, int, SqlDialect, byte), FormattableEntry>(oldestKey, oldest)))
        {
            return false;
        }
        System.Threading.Interlocked.Decrement(ref _shapeCacheCount);
        return true;
    }

    /// <summary>PT-4：格式化与子句模式包装的纯函数体（缓存未命中与满员拒写路径共用）。</summary>
    private static string BuildClauseValue(
        (string Format, int BaseIndex, int ArgumentCount, SqlDialect Dialect, byte ClauseMode) k)
        => ApplyClauseMode(Format(k.Format, k.BaseIndex, k.ArgumentCount, k.Dialect), k.ClauseMode, k.Dialect);

    /// <summary>B（7.9.0）：子句模式包装（括号/AND/OR/HAVING 前缀与尾注释换行）——缓存路径与
    /// 含包装类型的描述符路径共用同一实现。</summary>
    internal static string ApplyClauseMode(string formatted, byte clauseMode, SqlDialect dialect)
    {
        if (clauseMode == ClauseModeNone)
            return formatted;
        if (string.IsNullOrWhiteSpace(formatted))
            return string.Empty;
        ThrowIfLeadingClauseKeyword(formatted);
        return clauseMode switch
        {
            ClauseModeParen => string.Concat("(", formatted, CloseParenthesisSuffix(formatted, dialect)),
            ClauseModeAndParen => string.Concat("AND (", formatted, CloseParenthesisSuffix(formatted, dialect)),
            ClauseModeOrParen => string.Concat("OR (", formatted, CloseParenthesisSuffix(formatted, dialect)),
            // Q2（2026-12-15）：单次 Having 谓词为一个整体——与 Where 同款加括号，
            // 多次 Having 的 AND 组合才符合 "(A OR B) AND C" 的布尔优先级。
            ClauseModeHaving => string.Concat("HAVING (", formatted, CloseParenthesisSuffix(formatted, dialect)),
            ClauseModeHavingAnd => string.Concat("AND (", formatted, CloseParenthesisSuffix(formatted, dialect)),
            _ => formatted,
        };
    }

    /// <summary>P0-1（2026-12-14）：Where/Having 的条件本体不得带逻辑或 SQL 关键字前缀。
    /// 条件文本由调用方以 <c>FormattableString</c> 传入、本方法统一加括号或 AND/HAVING 前缀；
    /// 本体自带 <c>AND x</c> 会产出 <c>(AND x)</c> 这类语法错误（SQLite 报 near "AND"）。
    /// 构建期给出明确异常，避免到数据库才失败。</summary>
    private static void ThrowIfLeadingClauseKeyword(string formatted)
    {
        ReadOnlySpan<char> trimmed = formatted.AsSpan().TrimStart();
        if (HasKeywordPrefix(trimmed, "AND") || HasKeywordPrefix(trimmed, "OR")
            || HasKeywordPrefix(trimmed, "WHERE") || HasKeywordPrefix(trimmed, "HAVING"))
            throw new ArgumentException(
                "Query clause must not start with a logical/SQL keyword (AND/OR/WHERE/HAVING): "
                + "Where()/Having() wrap the condition and add the prefix automatically. "
                + "Pass the condition body only (e.g. Where($\"name = {value}\")); use OrWhere() for OR groups.");
    }

    private static bool HasKeywordPrefix(ReadOnlySpan<char> text, string keyword)
    {
        if (text.Length < keyword.Length) return false;
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) return false;
        if (text.Length == keyword.Length) return true;
        char next = text[keyword.Length];
        return !char.IsLetterOrDigit(next) && next != '_';
    }

    /// <summary>P-04（2026-12-04）：快路径的批次判定——引号外遇到这些起始字符时必须落回
    /// 逐字符状态机。集合与 <see cref="Format(string, int, int, SqlDialect)"/> 的全部分支起始字符一一对应：行注释
    /// <c>-</c>（<c>--</c>）与 MySQL <c>#</c>、块注释 <c>/</c>（<c>/*</c>）、<c>{{</c>/<c>}}</c>
    /// 转义、引号 <c>'</c> <c>"</c>、保留名拦截 <c>@</c>，以及占位符 <c>{</c> 与孤立 <c>}</c>。
    /// 不在集合内的字符在状态机里只有"原样落盘"一条出路，故整段批量 Append 输出逐位不变。
    /// <para>内联是收益成立的前提（探针实测，2026-12-04）：未内联时每字符一次方法调用的开销
    /// 抵消并超过整段 Append 的收益，快路径反而慢 0.7%~16.2%；<c>AggressiveInlining</c> 后
    /// 转为快 31%~50%（六种 SQL 形状，分配不变）。</para></summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFormatSpecial(char c, SqlDialect dialect)
        => c is '-' or '/' or '{' or '}' or '\'' or '"' or '@'
            || (dialect == SqlDialect.MySql && c == '#');

    /// <summary>H18①（2026-12-03）：闭合括号前检查尾随行注释（-- 或 MySQL #），
    /// 若末行存在行注释且未换行则补 <c>\n</c>，防止自动拼接的闭括号被注释吞掉。</summary>
    internal static string CloseParenthesisSuffix(string sql, SqlDialect dialect)
    {
        int lastNewLine = sql.LastIndexOf('\n');
        ReadOnlySpan<char> lastLine = lastNewLine >= 0 ? sql.AsSpan(lastNewLine + 1) : sql.AsSpan();
        if (lastLine.Contains("--", StringComparison.Ordinal)
            || (dialect == SqlDialect.MySql && lastLine.IndexOf('#') >= 0))
        {
            return "\n)";
        }
        return ")";
    }

    /// <summary>Q03：SQL 片段控制字符守卫（Raw/UnsafeWindowOver/格式串入口共用的单点实现）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "格式化入口热路径：LINQ Any 每次分配委托+迭代器；手写循环零分配（同 QueryBuilder.ThrowIfContainsControlChar 口径）。")]
    private static void ThrowIfForbiddenControlChar(string fragment)
    {
        foreach (char ch in fragment)
        {
            if (!IdentifierSafety.IsForbiddenSqlFragmentChar(ch))
            {
                continue;
            }
            throw new ArgumentException(
                $"SQL fragment contains forbidden control character U+{(int)ch:X4}: NUL, C0 (except tab/line-feed/"
                + "carriage-return), DEL and C1 can truncate or re-delimit the statement at the driver or server "
                + "C layer; remove the character (line breaks are allowed).", nameof(fragment));
        }
    }

    /// <summary>便捷重载——委托给纯字符串签名版本（保持既有调用点与契约测试不变）。</summary>
    internal static string Format(FormattableString sql, int baseIndex = 0, SqlDialect dialect = SqlDialect.Sqlite)
        => Format(sql.Format, baseIndex, sql.ArgumentCount, dialect);

    /// <summary>把复合格式串格式化为参数化 SQL——<b>纯函数</b>：输出仅由
    /// （<paramref name="format"/>，<paramref name="baseIndex"/>，<paramref name="argumentCount"/>）决定，
    /// 与参数值无关（值只进 @pN 占位）。纯函数性是 QueryBuilder 形状缓存（T1）的正确性前提。</summary>
    internal static string Format(string format, int baseIndex, int argumentCount, SqlDialect dialect = SqlDialect.Sqlite)
        => FormatCore(format, baseIndex, argumentCount, dialect, starts: null, widths: null);

    /// <summary>B（7.9.0）：是否含任意包装类型实参（SqlIn/SqlAny/SqlParam）。无包装时调用方走
    /// 既有缓存/绑定路径，保持默认零回归。</summary>
    internal static bool HasWrapperArguments(FormattableString sql)
    {
        for (int i = 0; i < sql.ArgumentCount; i++)
        {
            if (sql.GetArgument(i) is IFormattableSqlArgument)
                return true;
        }
        return false;
    }

    /// <summary>B（7.9.0）：带包装类型的格式化单点入口——产出最终 SQL 与同一份绑定计划。
    /// 无包装类型时委托既有缓存入口（<c>Plan</c> 为 null）。方言/空集/超限守卫在
    /// 命令创建之前抛出，错误不落到驱动层。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "包装参数按类型线性展开并在同一遍确定边界与上限；拆分需重复扫描 FormattableString 参数。")]
    internal static FormattableCommandSql FormatCommandSql(
        FormattableString sql, int baseIndex, SqlDialect dialect, byte clauseMode = ClauseModeNone)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentOutOfRangeException.ThrowIfNegative(baseIndex);

        int argumentCount = sql.ArgumentCount;
        bool hasWrapper = false;
        long next = 0;
        // 预扫只读取包装种类/数组长度/前缀并校验，不读取元素、不构造计划对象：
        // 超限列表在逐项装箱与 SQL 展开前失败，合法列表一次申请准确长度的计划数组。
        for (int i = 0; i < argumentCount; i++)
        {
            object? argument = sql.GetArgument(i);
            if (argument is not IFormattableSqlArgument wrapper)
            {
                next++;
                continue;
            }
            hasWrapper = true;
            switch (wrapper.Kind)
            {
                case FormattableArgumentKind.InList:
                {
                    if (wrapper.ValuesArray is not { } values)
                    {
                        throw new ArgumentException(
                            "SqlInValue is not initialized; create it with SqlIn.Values(values).");
                    }
                    next += values.Length;
                    break;
                }
                case FormattableArgumentKind.AnyArray:
                {
                    if (dialect != SqlDialect.PostgreSql)
                    {
                        throw new NotSupportedException(
                            $"SqlAny.Of requires the PostgreSQL dialect (current dialect: {dialect.GetName()}). " +
                            "Use SqlIn.Values(values) for IN (...) expansion on this dialect.");
                    }
                    if (wrapper.ValuesArray is not { } values)
                    {
                        throw new ArgumentException(
                            "SqlAnyValue is not initialized; create it with SqlAny.Of(values).");
                    }
                    if (values.Length == 0)
                    {
                        throw new ArgumentException(
                            "SqlAny.Of received an empty collection; handle the empty case explicitly or use " +
                            "SqlIn.Values / QueryBuilder.WhereIn.");
                    }
                    next++;
                    break;
                }
                default:
                    next++;
                    break;
            }
        }

        if (!hasWrapper)
        {
            return new FormattableCommandSql(
                sql,
                FormatClauseCached(sql.Format, baseIndex, argumentCount, dialect, clauseMode),
                null);
        }

        long totalLong = baseIndex + next;
        int limit = SqlLimits.MaxBindParametersFor(dialect);
        if (totalLong > limit)
        {
            throw new ArgumentException(
                $"The expanded FormattableString binds {totalLong} parameters (including {baseIndex} existing " +
                $"placeholders), exceeding the {limit} bind-parameter limit for {dialect.GetName()}. " +
                "On PostgreSQL use SqlAny.Of(values) with = ANY(...); for large key sets use " +
                "QueryBuilder.WhereIn or a temp table.");
        }

        int total = (int)next;
        int[] starts = new int[argumentCount];
        int[] widths = new int[argumentCount];
        var segments = new FormattableBindSegment[argumentCount];
        int nextIndex = 0;
        for (int i = 0; i < argumentCount; i++)
        {
            object? argument = sql.GetArgument(i);
            starts[i] = nextIndex;
            switch (argument)
            {
                case IFormattableSqlArgument { Kind: FormattableArgumentKind.InList } inList:
                {
                    Array values = inList.ValuesArray!;
                    segments[i] = new FormattableBindSegment(
                        baseIndex + nextIndex, null, values, values.Length, false, null, null, null);
                    widths[i] = values.Length;
                    nextIndex += values.Length;
                    break;
                }
                case IFormattableSqlArgument { Kind: FormattableArgumentKind.AnyArray } any:
                {
                    Array values = any.ValuesArray!;
                    segments[i] = new FormattableBindSegment(
                        baseIndex + nextIndex, values, null, 1, true, any.ElementType, null, null);
                    widths[i] = 1;
                    nextIndex += 1;
                    break;
                }
                case IFormattableSqlArgument { Kind: FormattableArgumentKind.ParamHint } hinted:
                {
                    segments[i] = new FormattableBindSegment(
                        baseIndex + nextIndex, hinted.Value, null, 1, false, null,
                        hinted.DbType, hinted.ProviderType);
                    widths[i] = 1;
                    nextIndex += 1;
                    break;
                }
                default:
                    segments[i] = new FormattableBindSegment(
                        baseIndex + nextIndex, argument, null, 1, false, null, null, null);
                    widths[i] = 1;
                    nextIndex += 1;
                    break;
            }
        }

        string expanded = FormatCore(sql.Format, baseIndex, argumentCount, dialect, starts, widths);
        string finalSql = ApplyClauseMode(expanded, clauseMode, dialect);
        return new FormattableCommandSql(sql, finalSql, new FormattableBindPlan(segments, total));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S127:DoNotUpdateLoopVariableInLoopBody",
        Justification = "Composite format scan requires cursor adjustment for escapes and placeholders.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S1994:ForLoopConditionChanged",
        Justification = "Same as S127 - composite format scan requires index manipulation.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "Single-pass composite format scan - three branches (escape/placeholder/literal) + validation.")]
    private static string FormatCore(
        string format, int baseIndex, int argumentCount, SqlDialect dialect,
        int[]? starts, int[]? widths)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfNegative(baseIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(argumentCount);

        // Q03（2026-12-12 缺陷 4）：SQL 片段的控制字符防线统一在格式化入口执行——覆盖
        // Where/OrWhere/Having/With/AddJoin 的格式串（Raw/UnsafeWindowOver 在各自入口用同一
        // 谓词）。放行换行/回车/制表（合法 SQL 空白，多行片段）；拒绝 NUL、其余 C0、DEL 与
        // C1（驱动 C 层截断/定界向量，NUL 截断 ITM-584 已实测）。
        ThrowIfForbiddenControlChar(format);

        // v4.1：删除丢弃的 CompositeFormat.Parse（纯浪费），改用 ValueStringBuilder（栈分配 + ArrayPool 兜底）
        var sb = new ValueStringBuilder(stackalloc char[256]);
        // SQL 引号状态机（ITM-546/902 的统一化，C17 2026-10-12 全量审读重构）：
        // 同一时刻至多一种引号活跃（'…' 字面量 / "…" 引用标识符），活跃引号内的另一种
        // 引号是普通数据。原双布尔独立跟踪：'{"a":1}' 里的 " 会打开标识符态且永不关闭，
        // 扫描状态卡死——其后裸 @pN 拦截与占位符替换对剩余文本全部失真。
        // 引号内：''/"" 成对续写，其余字符（含 @pN、非数字花括号与 JSON 文本）一律原样透传；
        // 数字花括号（{0}/{0,5}/{0:X}）是未转义的插值洞，H14（2026-12-06）起抛 FormatException
        //（旧行为透传为字面量 + 参数仍绑定 = 值静默丢失，无任何信号）。
        // 引号外：{N}→@pN 替换、裸 @pN 拦截、孤立 } 拒绝。{{ }} 转义全局生效
        //（与旧实现一致——引号内需要单个花括号仍用 '{{'/'}}' 转义）。
        char activeQuote = '\0';
        try
        {
            for (int index = 0; index < format.Length; index++)
            {
                char current = format[index];

                // P-04（2026-12-04）：段级快路径——引号外的普通字面段整段 Append(ReadOnlySpan)，
                // 替代逐字符 Append(char)。IsFormatSpecial 覆盖下方全部分支的起始字符
                //（注释 - / #、块注释 /、转义 { }、引号 ' "、保留名拦截 @），因此批量跳过
                // 的字符在状态机里恒走"原样落盘"分支，输出逐位不变。
                if (activeQuote == '\0' && !IsFormatSpecial(current, dialect))
                {
                    int runEnd = index + 1;
                    while (runEnd < format.Length && !IsFormatSpecial(format[runEnd], dialect))
                        runEnd++;
                    sb.Append(format.AsSpan(index, runEnd - index));
                    index = runEnd - 1;
                    continue;
                }

                // P2-11：引号外的 SQL 注释原样透传——注释内的 {N}/@pN 不是可执行 token，
                // 既不能参数化也不能触发保留名拦截。-- 与 /* */ 三方言；# 仅 MySQL。
                if (activeQuote == '\0' && current == '-' && index + 1 < format.Length && format[index + 1] == '-')
                {
                    int end = format.IndexOf('\n', index);
                    int commentEnd = end < 0 ? format.Length : end + 1;
                    for (int c = index; c < commentEnd; c++)
                        sb.Append(format[c]);
                    index = commentEnd - 1;
                    continue;
                }
                if (activeQuote == '\0' && current == '/' && index + 1 < format.Length && format[index + 1] == '*')
                {
                    // M12（2026-12-03）：PG 支持嵌套块注释 /* ... /* ... */ ... */
                    int commentEnd;
                    if (dialect == SqlDialect.PostgreSql)
                    {
                        int depth = 1;
                        int scan = index + 2;
                        while (scan < format.Length && depth > 0)
                        {
                            if (scan + 1 < format.Length && format[scan] == '/' && format[scan + 1] == '*')
                            {
                                depth++;
                                scan += 2;
                            }
                            else if (scan + 1 < format.Length && format[scan] == '*' && format[scan + 1] == '/')
                            {
                                depth--;
                                scan += 2;
                            }
                            else
                            {
                                scan++;
                            }
                        }
                        commentEnd = scan;
                    }
                    else
                    {
                        int closeComment = format.IndexOf("*/", index + 2, StringComparison.Ordinal);
                        commentEnd = closeComment < 0 ? format.Length : closeComment + 2;
                    }
                    for (int c = index; c < commentEnd; c++)
                        sb.Append(format[c]);
                    index = commentEnd - 1;
                    continue;
                }
                if (activeQuote == '\0' && dialect == SqlDialect.MySql && current == '#')
                {
                    int end = format.IndexOf('\n', index);
                    int commentEnd = end < 0 ? format.Length : end + 1;
                    for (int c = index; c < commentEnd; c++)
                        sb.Append(format[c]);
                    index = commentEnd - 1;
                    continue;
                }

                // {{ }} 转义全局生效（先于引号状态机——旧行为保持）
                if (current == '{' && index + 1 < format.Length && format[index + 1] == '{')
                {
                    sb.Append('{');
                    index++;
                    continue;
                }
                if (current == '}' && index + 1 < format.Length && format[index + 1] == '}')
                {
                    sb.Append('}');
                    index++;
                    continue;
                }

                if (current == '\'' || current == '"')
                {
                    if (activeQuote == '\0')
                    {
                        activeQuote = current;
                    }
                    else if (current == activeQuote)
                    {
                        if (index + 1 < format.Length && format[index + 1] == activeQuote)
                        {
                            sb.Append(current);   // 引号内成对续写（''/""）
                            sb.Append(current);
                            index++;
                            continue;
                        }
                        activeQuote = '\0';       // 引号闭合
                    }
                    // 活跃引号内的另一种引号是数据，原样落盘
                    sb.Append(current);
                    continue;
                }

                // 引号内其余字符原样透传（含 @pN 与花括号——T9 拦截与占位符替换都不适用）
                if (activeQuote != '\0')
                {
                    // H14（2026-12-06）：引号内的数字花括号是未转义的插值洞——显式失败。
                    // 旧行为把它透传为字面量 {N}，但 FormattableString 的参数仍被绑定，
                    // 洞的值静默丢失（查询按字面量执行，结果与调用方意图不符且无信号）。
                    // 判定只认「数字开头」：JSON 字面量的 {'"' 与非数字花括号继续透传（C17
                    // 核心场景）；字面 {0} 用 {{0}} 转义（转义折叠在 229 行先于本判定）。
                    if (current == '{' && index + 1 < format.Length && char.IsAsciiDigit(format[index + 1]))
                    {
                        throw new FormatException(
                            $"Formattable SQL has an unescaped interpolation hole at position {index} " +
                            "inside a string literal or quoted identifier; its argument value would be " +
                            "silently discarded because placeholders inside quotes are not parameterized. " +
                            "Move the hole outside the quotes, or write literal braces with doubled " +
                            "braces ({{{{ and }}}}).");
                    }
                    // P2-11：MySQL 默认 sql_mode 下反斜杠转义下一字符（\' 不闭合字符串）。
                    // PG/SQLite 走标准引号语义，反斜杠不是转义，保持旧行为。
                    if (dialect == SqlDialect.MySql && current == '\\' && index + 1 < format.Length)
                    {
                        sb.Append(current);
                        sb.Append(format[index + 1]);
                        index++;
                        continue;
                    }
                    sb.Append(current);
                    continue;
                }

                // v4.1：引号外单独的 } 不是合法的转义（}} 才是）
                if (current == '}')
                    throw new FormatException("Formattable SQL has an unescaped '}' that is not part of a '}}' escape.");

                if (current != '{')
                {
                    // T9/P2-44（2026-09-26）：引号外的裸 @pN 是 PalORM 参数保留命名空间
                    // （ParameterNameCache 生成物）——手写字面量占位符在 PG 上得驱动
                    // "there is no parameter $1"响亮失败，在 Microsoft.Data.Sqlite 上却按未绑定
                    // NULL 静默返回空集（实测复现），同一错输入两方言两形态，故在此统一拦掉。
                    if (current == '@' && index + 2 < format.Length
                        && (format[index + 1] is 'p' or 'P') && char.IsAsciiDigit(format[index + 2])
                        && (index == 0 || !(char.IsLetterOrDigit(format[index - 1]) || format[index - 1] == '_')))
                        throw new InvalidOperationException(
                            $"Formattable SQL contains the literal text '@p…' at position {index}, " +
                            "which collides with PalORM's reserved parameter naming (@p0..@pN). " +
                            "Pass values through format items (e.g. {0}) instead of writing " +
                            "placeholder text by hand.");
                    sb.Append(current);
                    continue;
                }

                int close = format.IndexOf('}', index + 1);
                if (close < 0)
                    throw new FormatException("Formattable SQL has an unclosed '{' in its format string.");
                ReadOnlySpan<char> item = format.AsSpan(index + 1, close - index - 1);
                int separator = item.IndexOfAny(',', ':');
                // ':' 后的格式说明符在 item[..separator] 截断处被有意忽略——契约见类 XML doc
                ReadOnlySpan<char> argumentIndex = separator < 0 ? item : item[..separator];
                if (!int.TryParse(argumentIndex, out int parsedIndex)
                    || parsedIndex < 0
                    || parsedIndex >= argumentCount)
                {
                    throw new FormatException(
                        $"Formattable SQL contains an invalid argument index '{argumentIndex}' " +
                        $"(argument count: {argumentCount}).");
                }
                // v4.1：校验 alignment 部分（逗号后）——替代被删除的 CompositeFormat.Parse 的格式验证
                if (separator >= 0 && item[separator] == ',')
                {
                    ReadOnlySpan<char> rest = item[(separator + 1)..];
                    int formatColon = rest.IndexOf(':');
                    ReadOnlySpan<char> alignment = formatColon < 0 ? rest : rest[..formatColon];
                    if (!alignment.IsWhiteSpace() && !int.TryParse(alignment, out _))
                        throw new FormatException(
                            $"Formattable SQL contains an invalid alignment '{alignment}' in format item.");
                }

                // v4.6：用 ParameterNameCache.GetName 替代 @p + int.ToString（零分配索引取用）
                // B（7.9.0）：含包装类型时按预计算的 [start, width) 段连续编号（SqlIn 展开多个占位符）。
                if (widths is null)
                {
                    sb.Append(ParameterNameCache.GetName(baseIndex + parsedIndex));
                }
                else
                {
                    int first = baseIndex + starts![parsedIndex];
                    for (int offset = 0; offset < widths[parsedIndex]; offset++)
                    {
                        if (offset > 0) sb.Append(", ");
                        sb.Append(ParameterNameCache.GetName(first + offset));
                    }
                }
                index = close;
            }

            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }
}
