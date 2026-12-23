using System.Data.Common;

namespace PalORM;

internal enum QueryClauseKind
{
    Comment,
    CommonTableExpression,
    Window,
    Join,
    /// <summary>软删/租户默认过滤——与用户 Where 组恒以 AND 组合，用户 OR 无法绕过（ITM-401）。</summary>
    DefaultFilter,
    Where,
    GroupBy,
    Having,
    OrderBy,
    Set,
    Raw,
    Lock
}

/// <summary>子句参数的轻量载体——标量参数只存（名, 值），执行期才物化 <see cref="DbParameter"/>；
/// 数组/租户等构建期已确定的参数保留原对象（<see cref="Eager"/>）。</summary>
internal readonly struct ParameterBinding
{
    internal readonly string Name;
    internal readonly object? Value;
    internal readonly DbParameter? Eager;
    /// <summary>Q02：该绑定显式携带 DbType 或 Provider 类型提示。提示绑定不进入
    /// 普通参数复用槽，避免上一形状的驱动类型元数据污染下一次执行。</summary>
    internal readonly bool HasExplicitHint;

    internal ParameterBinding(string name, object? value)
    {
        Name = name;
        Value = value;
        Eager = null;
        HasExplicitHint = false;
    }

    internal ParameterBinding(DbParameter eager, bool hasExplicitHint = false)
    {
        Name = eager.ParameterName;
        Value = eager.Value;
        Eager = eager;
        HasExplicitHint = hasExplicitHint;
    }
}

/// <summary>2026-10-22 终审 P1-3：<paramref name="QualifyColumn"/> 标记该子句的列引用由
/// 表达式生成（OrderBy/GroupBy/WhereIn/Keyset/Include），构建时若已 With(CTE) 则把实体表
/// 前缀重限定为 CTE 名；用户手写 Where/Raw/Join 恒为 false，原样保留。</summary>
internal readonly record struct QueryClause(
    QueryClauseKind Kind,
    string Sql,
    IReadOnlyList<ParameterBinding> Parameters,
    bool QualifyColumn = false);

/// <summary>子句持久化链表节点（cons list）——AddClause 每次只分配一个节点、零复制。
/// <para><b>OPT-4（2026-12-03）</b>：节点内联单个 <see cref="ParameterBinding"/> 槽并实现
/// <see cref="IReadOnlyList{ParameterBinding}"/>，0 参与 1 参子句彻底消除 <c>new ParameterBinding[1]</c>
/// 堆数组分配；单贡献者查询的参数提取直接返回该节点引用，零额外分配。</para></summary>
internal sealed class ClauseNode : IReadOnlyList<ParameterBinding>
{
    public readonly ClauseNode? Previous;
    public readonly QueryClause Clause;
    public readonly int Count;
    /// <summary>追加序的子句文本累积哈希——<c>HashCode.Combine(previous?.ClausesHash ?? 0, clause.Sql)</c>。</summary>
    public readonly int ClausesHash;

    private readonly ParameterBinding _singleParameter;
    private readonly bool _hasSingleParameter;

    public ClauseNode(ClauseNode? previous, in QueryClause clause)
    {
        Previous = previous;
        Clause = clause;
        Count = previous?.Count + 1 ?? 1;
        ClausesHash = System.HashCode.Combine(previous?.ClausesHash ?? 0, clause.Sql);
    }

    public ClauseNode(ClauseNode? previous, QueryClauseKind kind, string sql, in ParameterBinding singleParameter, bool qualifyColumn = false)
    {
        Previous = previous;
        _singleParameter = singleParameter;
        _hasSingleParameter = true;
        Clause = new QueryClause(kind, sql, this, qualifyColumn);
        Count = previous?.Count + 1 ?? 1;
        ClausesHash = System.HashCode.Combine(previous?.ClausesHash ?? 0, sql);
    }

    int IReadOnlyCollection<ParameterBinding>.Count => _hasSingleParameter ? 1 : 0;

    ParameterBinding IReadOnlyList<ParameterBinding>.this[int index]
        => _hasSingleParameter && index == 0
            ? _singleParameter
            : throw new ArgumentOutOfRangeException(nameof(index));

    IEnumerator<ParameterBinding> IEnumerable<ParameterBinding>.GetEnumerator()
    {
        if (_hasSingleParameter)
            yield return _singleParameter;
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        => ((IEnumerable<ParameterBinding>)this).GetEnumerator();
}
