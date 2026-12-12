using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;

namespace PalORM;

/// <summary>BuildSql 输出的形状缓存（T5c）——同一形状的查询复用同一 SQL 文本实例。
/// <para><b>形状定义</b>：子句 Sql 文本序列（值相等）+ <see cref="SqlShapeCache.ShapeFields"/>
/// （SplitQuery 改变 JOIN 拼接；LIMIT/OFFSET 的值经参数化绑定 @pN 占位——
/// <b>值不进形状键</b>，仅"有无 Take/Skip"的形态进键；First/Single 族的 SQLite 字面量形态例外，
/// 其 take 值写进文本故值进键，见 <see cref="ShapeFields.TakeLiteral"/>；表名/CTE 名决定 FROM）。
/// 参数不在键内——同形状 ⇒ 同 SQL 文本，参数值由调用方逐次绑定。</para>
/// <para><b>正确性</b>：哈希只用于选桶；命中后逐条核对子句序列（值相等）与字段包
/// （记录结构体值相等），碰撞只会落到"未命中重建"，不会产出错误 SQL。
/// 跨会话共享（形状与具体会话无关）。</para>
/// <para><b>容量纪律（审计 2026-09-19 A1 整改）</b>：总量上限 <see cref="MaxEntries"/>
/// 条（对齐 BoundedQueryCache 的 1024 纪律），满则拒写——新形状逐次重建（回到缓存前
/// 的行为），既有条目继续命中。LIMIT/OFFSET 参数化（SHAPE-010 根解）落地后，
/// 动态分页的 OFFSET 值回归有限形态集（HasTake/HasSkip 布尔），残余无界源
/// （动态 Tag/Raw 值）由上限兜底。</para></summary>
internal static class SqlShapeCache
{
    /// <summary>总量上限——满则拒写（与 BoundedQueryCache 同纪律）。竞态窗口下可略超（并发
    /// 同时通过上限检查），偏差量为并发 Add 数，无害。</summary>
    internal const int MaxEntries = 1024;

    /// <summary>桶改不可变数组快照（R3 三轮审读，2026-10-12）：原 ConcurrentQueue 的
    /// <c>foreach</c> 经接口分配枚举器（每查询命中路径 32-48B，是命中路径唯一结构性分配）。
    /// 数组快照的 foreach 走 span 枚举零分配；Add 稀疏（每形状一次），整体换新可接受，
    /// 经 <see cref="ConcurrentDictionary{TKey,TValue}.TryUpdate"/> 原子替换（CAS 失败重读重试）。</summary>
    private static readonly ConcurrentDictionary<int, SqlShapeEntry[]> Buckets = new();

    private static int _totalEntries;

    /// <summary>S04（2026-12-10）：满员拒写计数——拒写本身是正确性中性的（新形状逐次重建），
    /// 但"长期进程里一直拒写"意味着形状集已超上限（无界形状源回归的早期信号）。可经
    /// Meter 指标 <c>palorm.cache.shape.rejections</c> 或测试读数观测。</summary>
    private static long _rejections;

    private static readonly System.Diagnostics.Metrics.Counter<long> _rejectionCounter =
        PalORMMetrics.Meter.CreateCounter<long>(
            "palorm.cache.shape.rejections",
            description: "SQL shape cache writes rejected because the entry limit was reached");

    /// <summary>S04：进程内累计拒绝次数（测试观测点）。</summary>
    internal static long RejectionsForTests => Volatile.Read(ref _rejections);

    /// <summary>形状中"子句序列之外"的字段——全部参与键与核对。
    /// <para><b>Dialect 必须在内</b>：SELECT 列清单的引用符随方言不同（PG 双引号 / MySQL 反引号），
    /// 而用户手写的 WHERE 子句文本跨方言可能完全相同（无引用符差异）——缺方言会让
    /// PG 会话的缓存 SQL 发给 MySQL（本缺陷由 PessimisticLockTests 跨方言同形状用例实测暴露）。</para>
    /// <para><b>HasTake/HasSkip 是形态而非值</b>（SHAPE-010 参数化根解）：LIMIT/OFFSET 值经
    /// @pN 占位绑定，值不影响 SQL 文本；但 take-only / skip-only / take+skip 产出**不同文本形态**
    /// （如 SQLite skip-only 是 <c>LIMIT -1 OFFSET @pN</c>），缺形态标记会让不同形态互相复用条目。</para>
    /// <para><b>HasSkip 只在 take 缺席时参与</b>：take 在场时 LIMIT/OFFSET 恒为两个占位符
    /// （skip 缺省绑 0），take-only 与 take+skip 的文本相同，把 skip 是否设置放进键会为同一
    /// 文本产出两条缓存条目（2026-12-08 Core 对抗轮：Skip(0) 归一为 no-op 后暴露）。</para>
    /// <para><b>TakeLiteral 是值</b>：First/Single 族的 SQLite 字面量形态把 take 写进 SQL 文本
    /// （<c>LIMIT 1</c>），值不同文本就不同，故必须进键。取值有界（该族的 take 恒为 1 或 2），
    /// 0 表示不是字面量形态。</para></summary>
    // ITM-807①（r23 实修）：EntityType 参与键——SELECT 列清单由注册表的 (Type, Dialect)
    // 唯一决定而不在子句序列内，缺此维度时同 [Table] 名两实体的零子句查询互相复用条目，
    // 按 ordinal 物化静默串列（Type 引用相等即可判别；同表名多实体是合法形态）。
    // S08a（2026-12-10）：末两参为语句种类维度——
    // BuildKind：0=SELECT、1=COUNT、2=聚合、3=Any（四种语句共享桶哈希，靠本字段区分，
    //            同 WHERE 的 SELECT 与 COUNT 不得互串）；
    // AggregateSpec：聚合函数与列的复合键（如 "SUM:Amount"），COUNT/Any/Select 为 null。
    // J01（2026-12-12）：DefaultFilterFlags 为主实体默认过滤位（bit0 软删、bit1 租户）。
    // 软删/租户条件已从子句链移到构建态字段，子句序列不再区分有无过滤——必须由该字段进
    // 哈希与全量核对，否则 IgnoreFilters 与过滤查询会互命中错误的 SQL 文本。
    internal readonly record struct ShapeFields(
        SqlDialect Dialect,
        bool SplitQuery,
        bool HasTake,
        bool HasSkip,
        string TableName,
        string? CteName,
        int TakeLiteral,
        System.Type EntityType,
        int ParameterCount = 0,
        byte BuildKind = 0,
        string? AggregateSpec = null,
        byte DefaultFilterFlags = 0);

    internal sealed record SqlShapeEntry(
        string[] SqlSequence,
        QueryClauseKind[] KindSequence,
        ShapeFields Fields,
        string FullSql,
        bool[] QualifySequence);

    /// <summary>OPT-4（2026-12-03）：直接沿 <see cref="ClauseNode"/> 链表倒序比对，
    /// 缓存命中路径零 <c>MaterializeClauses()</c> 数组分配。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "查找本身在查询热路径上：LINQ 形式每次分配委托+迭代器，抵消缓存收益。手写循环零分配。")]
    public static string? FindMatch(
        int shapeHash,
        ClauseNode? clauseChain,
        ShapeFields fields)
    {
        if (!Buckets.TryGetValue(shapeHash, out SqlShapeEntry[]? bucket))
            return null;
        foreach (SqlShapeEntry entry in bucket)
        {
            if (entry.Matches(clauseChain, fields))
                return entry.FullSql;
        }
        return null;
    }

    /// <summary>查找与当前形状匹配的 SQL 文本——命中返回缓存的 string 实例（调用方直接复用）。
    /// R3：数组 foreach 走 span 枚举零分配（原 ConcurrentQueue 经接口每次分配枚举器）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "查找本身在查询热路径上：LINQ 形式每次分配委托+迭代器，抵消缓存收益。手写循环零分配。")]
    public static string? FindMatch(
        int shapeHash,
        IReadOnlyList<QueryClause> clauses,
        ShapeFields fields)
    {
        if (!Buckets.TryGetValue(shapeHash, out SqlShapeEntry[]? bucket))
            return null;
        foreach (SqlShapeEntry entry in bucket)
        {
            if (entry.Matches(clauses, fields))
                return entry.FullSql;
        }
        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "查重与查找同在查询热路径上：LINQ 形式每次分配委托+迭代器，抵消缓存收益。"
            + "手写循环零分配（与 FindMatch 同口径）。")]
    public static void Add(
        int shapeHash,
        IReadOnlyList<QueryClause> clauses,
        ShapeFields fields, string fullSql)
    {
        // 容量纪律（审计 A1）：满则拒写。被拒的形状此后逐次重建——行为等同于缓存不存在，
        // 正确性不受影响；动态 Tag/Raw 值等残余无界源由此兜底。
        // A5：先判容量再建桶——满员后不得为被拒的新形状留下空桶（桶表本身无上限）。
        // S04（2026-12-10）：拒写计数（指标 + 测试读数）——满员后持续拒写是无界形状源的信号。
        if (Volatile.Read(ref _totalEntries) >= MaxEntries)
        {
            System.Threading.Interlocked.Increment(ref _rejections);
            _rejectionCounter.Add(1);
            return;
        }

        var sequence = new string[clauses.Count];
        var kindSequence = new QueryClauseKind[clauses.Count];
        var qualifySequence = new bool[clauses.Count];
        for (int i = 0; i < clauses.Count; i++)
        {
            sequence[i] = clauses[i].Sql;
            kindSequence[i] = clauses[i].Kind;
            qualifySequence[i] = clauses[i].QualifyColumn;
        }
        var entry = new SqlShapeEntry(sequence, kindSequence, fields, fullSql, qualifySequence);

        // R3（2026-10-12）：不可变数组快照 + CAS 换新——败者（并发同桶写入）重读快照重试，
        // 查重吸收并发等价条目（CACHE-001 语义保持：计数只在换新成功后递增）。
        while (true)
        {
            SqlShapeEntry[] current =
                Buckets.GetOrAdd(shapeHash, static _ => System.Array.Empty<SqlShapeEntry>());
            foreach (SqlShapeEntry existing in current)
            {
                if (existing.Matches(clauses, fields)) return;
            }

            var replaced = new SqlShapeEntry[current.Length + 1];
            System.Array.Copy(current, replaced, current.Length);
            replaced[current.Length] = entry;
            if (Buckets.TryUpdate(shapeHash, replaced, current))
            {
                Interlocked.Increment(ref _totalEntries);
                return;
            }
        }
    }

    /// <summary>全缓存条目总数——诊断与测试观测点（O(1) 读计数器）。
    /// 审计 2026-09-19 A1 防线：进程级缓存必须有界，本计数让上界可断言。</summary>
    internal static int TotalEntryCount => Volatile.Read(ref _totalEntries);

    /// <summary>桶数——测试观测点（A5）：容量满后的拒写路径不得为新形状新建桶。</summary>
    internal static int BucketCount => Buckets.Count;

    /// <summary>枚举全部条目——测试/诊断观测（分配枚举，不进热路径）。
    /// 行为断言用（如"同 SQL 文本仅一条目""无 OFFSET 形状入缓存"），对并行测试噪声免疫。</summary>
    internal static IEnumerable<SqlShapeEntry> Entries
    {
        get
        {
            foreach (SqlShapeEntry[] bucket in Buckets.Values)
                foreach (SqlShapeEntry entry in bucket)
                    yield return entry;
        }
    }

    /// <summary>清空全部条目——测试隔离专用（非线程安全，仅测试单线程调用；与 CacheStore.Clear 同纪律）。
    /// S04：拒绝计数一并清零，保证测试读数不受前序用例污染。</summary>
    internal static void Clear()
    {
        Buckets.Clear();
        Volatile.Write(ref _totalEntries, 0);
        Volatile.Write(ref _rejections, 0);
    }
}

internal static class SqlShapeCacheExtensions
{
    /// <summary>OPT-4（2026-12-03）：直接沿 ClauseNode 链表从尾到头比对，零数组物化。</summary>
    public static bool Matches(
        this SqlShapeCache.SqlShapeEntry entry,
        ClauseNode? clauseChain,
        SqlShapeCache.ShapeFields fields)
    {
        if (entry.Fields != fields)
            return false;
        int count = clauseChain?.Count ?? 0;
        if (entry.SqlSequence.Length != count)
            return false;
        ClauseNode? node = clauseChain;
        for (int i = count - 1; i >= 0; i--)
        {
            QueryClause clause = node!.Clause;
            if (!string.Equals(entry.SqlSequence[i], clause.Sql, System.StringComparison.Ordinal))
                return false;
            if (entry.KindSequence[i] != clause.Kind)
                return false;
            if (entry.QualifySequence[i] != clause.QualifyColumn)
                return false;
            node = node.Previous;
        }
        return true;
    }

    /// <summary>核对：子句数一致 + 每条子句 Sql 文本值相等 + 字段包值相等。
    /// 全走值相等（短字符串比较/记录结构体），零分配；碰撞候选最多浪费这一次核对。</summary>
    public static bool Matches(
        this SqlShapeCache.SqlShapeEntry entry,
        IReadOnlyList<QueryClause> clauses,
        SqlShapeCache.ShapeFields fields)
    {
        if (entry.Fields != fields)
            return false;
        if (entry.SqlSequence.Length != clauses.Count)
            return false;
        for (int i = 0; i < clauses.Count; i++)
        {
            if (!string.Equals(entry.SqlSequence[i], clauses[i].Sql, System.StringComparison.Ordinal))
                return false;
            // P3-7：类别参与等价判定——不同 QueryClauseKind 的同文本子句在拼接顺序/去重
            // 规则上未必等价，仅凭文本共享 FullSql 可能命中错误产物。
            if (entry.KindSequence[i] != clauses[i].Kind)
                return false;
            // P1-3：同一 SQL 文本的生成列子句与用户手写子句在 With(CTE) 下产物不同，
            // 形状比较必须含 QualifyColumn 位，避免共享 FullSql。
            if (entry.QualifySequence[i] != clauses[i].QualifyColumn)
                return false;
        }
        return true;
    }
}
