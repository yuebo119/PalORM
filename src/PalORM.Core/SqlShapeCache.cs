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
        bool[] QualifySequence)
    {
        // Q05（2026-12-12 全量重读审计缺陷 Q6）：近似 LRU 的访问时间戳——命中时由
        // FindMatch 更新。Volatile 读写（命中路径无锁）；record 的相等性只看主构造参数，
        // 本字段不参与。
        private long _lastAccessTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        internal long LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

        internal void Touch()
        {
            // 单调递增：Stopwatch 分辨率内同一 tick 的两次访问（或 Touch 与插入同 tick）必须
            // 严格区分先后，否则 LRU 淘汰在并列值上退化为"按遍历顺序"（测试实测：填满后
            // Touch 0 号仍被淘汰）。
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long previous = Volatile.Read(ref _lastAccessTicks);
            Volatile.Write(ref _lastAccessTicks, now > previous ? now : previous + 1);
        }
    }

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
            {
                entry.Touch();   // Q05：记录访问时间（LRU 淘汰依据）
                return entry.FullSql;
            }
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
            {
                entry.Touch();   // Q05：记录访问时间（LRU 淘汰依据）
                return entry.FullSql;
            }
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
        // C1（2026-12-15 全量代码复核）：桶的合法状态只有「缺失」或「非空快照」——空桶在
        // RemoveEntry 中按键+旧数组引用条件删除（不再保留空数组），桶数不超过活条目数，
        // 淘汰扫描成本不再随历史不同哈希数增长。查找命中即键已存在（非空），走 TryUpdate；
        // 未命中走 TryAdd。并发冲突时重读；给可选缓存写入有限重试预算，耗尽直接放弃本次
        // 缓存写入（调用方仍持有本次已构建的 SQL），避免无进展自旋。
        for (int attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            bool exists = Buckets.TryGetValue(shapeHash, out SqlShapeEntry[]? existingBucket);
            SqlShapeEntry[] current = exists ? existingBucket! : System.Array.Empty<SqlShapeEntry>();
            if (current.Length == 0 && exists)
            {
                // 兼容旧状态/异常残留：空桶不应存在，条件移除后重试，恢复不变量。
                Buckets.TryRemove(
                    new System.Collections.Generic.KeyValuePair<int, SqlShapeEntry[]>(
                        shapeHash, existingBucket!));
                continue;
            }
            if (IsDuplicate(current, clauses, fields)) return;

            // Q05（2026-12-12 全量重读审计缺陷 Q6）：满员不再永久拒写——先按近似 LRU 淘汰
            // 最久未访问的条目腾位。原实现一旦满员，此后所有新形状（Tag/Raw 动态值等）逐次
            // 重建且拒写计数单调增长，缓存退化为「只服务最早插入的一批形状」。
            // A5 语义保留：淘汰失败（理论上仅并发清空）才拒写，且拒写路径不新建桶。
            if (!EnsureCapacity())
            {
                System.Threading.Interlocked.Increment(ref _rejections);
                _rejectionCounter.Add(1);
                return;
            }

            var replaced = new SqlShapeEntry[current.Length + 1];
            System.Array.Copy(current, replaced, current.Length);
            replaced[current.Length] = entry;
            bool inserted = exists
                ? Buckets.TryUpdate(shapeHash, replaced, current)
                : Buckets.TryAdd(shapeHash, replaced);
            if (inserted)
            {
                Interlocked.Increment(ref _totalEntries);
                return;
            }
        }
    }

    /// <summary>C1：写入侧并发冲突重试预算——耗尽时本次形状不入缓存（返回给调用方本次构建的
    /// SQL 仍可用）。正常竞争下 1~2 次即可提交，8 次覆盖同桶高并发写入。</summary>
    private const int MaxWriteAttempts = 8;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "查重在查询热路径上（每次未命中写入）：LINQ 形式分配委托+迭代器；手写循环零分配。")]
    private static bool IsDuplicate(
        SqlShapeEntry[] bucket, IReadOnlyList<QueryClause> clauses, ShapeFields fields)
    {
        foreach (SqlShapeEntry existing in bucket)
        {
            if (existing.Matches(clauses, fields)) return true;
        }
        return false;
    }

    /// <summary>Q05/C1：容量保障——未满直接放行；满员时有限次尝试淘汰一条，返回 false 表示须拒写。
    /// <para>并发窗口下选中的 victim 可能同时被其他线程移除（<see cref="RemoveEntry"/> 的
    /// 引用查找失配）——C1（2026-12-15）按有限重试预算重扫，避免把「并发淘汰同一目标」误判成
    /// 「无法淘汰」；耗尽后直接使用本次已构建 SQL。</para></summary>
    private static bool EnsureCapacity()
    {
        if (Volatile.Read(ref _totalEntries) < MaxEntries)
            return true;
        for (int attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            if (Volatile.Read(ref _totalEntries) < MaxEntries)
                return true;
            if (TryEvictOne())
                return true;
        }
        return false;
    }

    /// <summary>Q05：近似 LRU 淘汰——扫描全部桶找 <see cref="SqlShapeEntry.LastAccessTicks"/>
    /// 最小的条目并按引用 CAS 移除。只在「满员且未命中的写入」路径调用（每满员一次扫描
    /// ≤ MaxEntries 条），命中路径只有一次 Volatile 写（<see cref="SqlShapeEntry.Touch"/>）。
    /// <para><b>为什么不是双向链表 LRU</b>：命中路径要维护链表指针就需要锁或 CAS 环，
    /// 与「命中路径零分配、零锁」的既有纪律冲突；扫描淘汰在写入侧承担 O(n)，语义上等价于
    /// LRU（按访问时间淘汰），只是淘汰精度受并发窗口影响。</para></summary>
    private static bool TryEvictOne()
    {
        if (!FindOldestEntry(out int bucketKey, out SqlShapeEntry? victim))
            return false;
        return RemoveEntry(bucketKey, victim!);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3267:LoopsShouldBeSimplifiedWithLinq",
        Justification = "淘汰扫描在写入侧低频路径但要求零分配（LINQ 形式分配委托+迭代器）；手写循环更直观。")]
    private static bool FindOldestEntry(out int bucketKey, out SqlShapeEntry? victim)
    {
        bucketKey = 0;
        victim = null;
        long oldestTicks = long.MaxValue;
        foreach (System.Collections.Generic.KeyValuePair<int, SqlShapeEntry[]> pair in Buckets)
        {
            SqlShapeEntry[] bucket = pair.Value;
            for (int i = 0; i < bucket.Length; i++)
            {
                long ticks = bucket[i].LastAccessTicks;
                if (ticks >= oldestTicks) continue;
                oldestTicks = ticks;
                victim = bucket[i];
                bucketKey = pair.Key;
            }
        }
        return victim is not null;
    }

    private static bool RemoveEntry(int bucketKey, SqlShapeEntry victim)
    {
        while (true)
        {
            if (!Buckets.TryGetValue(bucketKey, out SqlShapeEntry[]? current))
                return false;
            int index = IndexOfReference(current, victim);
            if (index < 0) return false;   // 已被并发淘汰
            if (current.Length == 1)
            {
                // C1：最后一个元素移除时按键与旧数组引用条件删除整个桶——不保留空桶。
                // 条件删除失败（桶已被并发替换/删除）则重读重试。
                if (Buckets.TryRemove(
                        new System.Collections.Generic.KeyValuePair<int, SqlShapeEntry[]>(bucketKey, current)))
                {
                    Interlocked.Decrement(ref _totalEntries);
                    return true;
                }
            }
            else
            {
                SqlShapeEntry[] replaced = RemoveAt(current, index);
                if (Buckets.TryUpdate(bucketKey, replaced, current))
                {
                    Interlocked.Decrement(ref _totalEntries);
                    return true;
                }
            }
        }
    }

    private static int IndexOfReference(SqlShapeEntry[] entries, SqlShapeEntry target)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (ReferenceEquals(entries[i], target)) return i;
        }
        return -1;
    }

    private static SqlShapeEntry[] RemoveAt(SqlShapeEntry[] entries, int index)
    {
        var replaced = new SqlShapeEntry[entries.Length - 1];
        if (index > 0)
            System.Array.Copy(entries, 0, replaced, 0, index);
        if (index < entries.Length - 1)
            System.Array.Copy(entries, index + 1, replaced, index, entries.Length - index - 1);
        return replaced;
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
