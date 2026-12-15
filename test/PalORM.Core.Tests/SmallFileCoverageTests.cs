using System.Linq.Expressions;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：核心小工具的<b>失败/边界分支</b>——
/// MemberResolver 的 Convert 解包与嵌套拒绝、ClauseNode 的单参数索引器、子句模式格式化
/// 五分支、SqlShapeCache 形状比对四个不匹配出口、迁移排序的引号转义解析。
/// <para><b>缺口来源</b>：这些分支都是「输入不合常规」的出口（嵌套成员、越界索引、
/// 形状碰撞候选），正常查询路径永不走到；它们坏掉的后果是静默错误而非崩溃，故需要锁定。</para></summary>
internal sealed class SmallFileCoverageTests
{
    /// <summary>MemberResolver：Convert 包装的成员表达式可解包；嵌套成员明确拒绝。</summary>
    [Test]
    public async Task MemberResolver_ConvertUnwrap_AndNestedReject()
    {
        _ = new SmallNestedRow { Inner = new SmallInner { Qty = 1 } };   // 满足 CA1812（类型用于表达式树）
        string name = MemberResolver.GetMemberName<SmallRow, object>(static r => (object)r.Qty);
        await Assert.That(name).IsEqualTo("Qty");

        await Assert.That(() => MemberResolver.GetMemberName<SmallNestedRow, object>(
                static r => (object)r.Inner.Qty))
            .Throws<InvalidOperationException>();
    }

    /// <summary>ClauseNode 单参数索引器：0 命中、越界抛；非泛型枚举走显式接口实现。
    /// 多参数节点（无内联槽）索引任何位置都抛。</summary>
    [Test]
    public async Task ClauseNode_SingleParameterIndexer_AndNonGenericEnumeration()
    {
        var node = new ClauseNode(null, QueryClauseKind.Where, "qty = @p0", new ParameterBinding("p0", 7));
        IReadOnlyList<ParameterBinding> list = node;
        await Assert.That(list.Count).IsEqualTo(1);
        await Assert.That(list[0].Name).IsEqualTo("p0");
        await Assert.That(() => list[1]).Throws<ArgumentOutOfRangeException>();

        int seen = 0;
        foreach (ParameterBinding _ in (System.Collections.IEnumerable)node) seen++;
        await Assert.That(seen).IsEqualTo(1);

        var multi = new ClauseNode(null, new QueryClause(
            QueryClauseKind.Where, "a = @p0 AND b = @p1",
            new[] { new ParameterBinding("p0", 1), new ParameterBinding("p1", 2) }));
        // 多参数节点的内联槽为空：节点自身 Count=0 且索引抛；参数走 Clause.Parameters
        IReadOnlyList<ParameterBinding> multiList = multi;
        await Assert.That(multiList.Count).IsEqualTo(0);
        await Assert.That(multi.Clause.Parameters.Count).IsEqualTo(2);
        await Assert.That(() => multiList[0]).Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>子句模式格式化：五种前缀/括号模式产出规定形态；空空白输入在非 None 模式返回空串。</summary>
    [Test]
    public async Task FormatClauseCached_AllClauseModes_UseExpectedPrefixes()
    {
        string paren = FormattableSqlFormatter.FormatClauseCached(
            "a = {0}", 0, 1, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeParen);
        string andParen = FormattableSqlFormatter.FormatClauseCached(
            "a = {0}", 0, 1, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeAndParen);
        string orParen = FormattableSqlFormatter.FormatClauseCached(
            "a = {0}", 0, 1, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeOrParen);
        string having = FormattableSqlFormatter.FormatClauseCached(
            "a = {0}", 0, 1, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeHaving);
        string havingAnd = FormattableSqlFormatter.FormatClauseCached(
            "a = {0}", 0, 1, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeHavingAnd);
        string blank = FormattableSqlFormatter.FormatClauseCached(
            "   ", 0, 0, SqlDialect.Sqlite, FormattableSqlFormatter.ClauseModeParen);

        await Assert.That(paren).StartsWith("(a = @p0)");
        await Assert.That(andParen).StartsWith("AND (a = @p0)");
        await Assert.That(orParen).StartsWith("OR (a = @p0)");
        await Assert.That(having).StartsWith("HAVING (a = @p0)");
        await Assert.That(havingAnd).StartsWith("AND (a = @p0)");
        await Assert.That(blank).IsEqualTo(string.Empty);
    }

    /// <summary>块注释结尾解析：格式化器把 <c>/* ... */</c> 作为注释跳过且不吞后续占位符。</summary>
    [Test]
    public async Task Format_BlockComment_DoesNotSwallowPlaceholders()
    {
        string formatted = FormattableSqlFormatter.FormatCached(
            "x /* note */ = {0}", 0, 1, SqlDialect.Sqlite);

        await Assert.That(formatted).Contains("@p0");
        await Assert.That(formatted).Contains("/* note */");
    }

    /// <summary>SqlShapeCache 形状比对：四个不匹配出口各返回 false（碰撞候选不得误命中）。</summary>
    [Test]
    public async Task SqlShapeCache_Matches_RejectsAllMismatchKinds()
    {
        var fields = new SqlShapeCache.ShapeFields(
            SqlDialect.Sqlite, SplitQuery: false, HasTake: false, HasSkip: false,
            TableName: "small_rows", CteName: null, TakeLiteral: 0, EntityType: typeof(SmallRow));
        var entry = new SqlShapeCache.SqlShapeEntry(
            ["a = @p0"],
            [QueryClauseKind.Where],
            fields,
            "SELECT 1 FROM small_rows WHERE a = @p0",
            [false]);
        var matching = new ClauseNode(null, QueryClauseKind.Where, "a = @p0", new ParameterBinding("p0", 1));

        // 字段不等
        var otherFields = new SqlShapeCache.ShapeFields(
            SqlDialect.Sqlite, SplitQuery: true, HasTake: false, HasSkip: false,
            TableName: "small_rows", CteName: null, TakeLiteral: 0, EntityType: typeof(SmallRow));
        await Assert.That(entry.Matches(matching, otherFields)).IsFalse();

        // 子句数不等
        var longer = new ClauseNode(matching, QueryClauseKind.Where, "b = @p1", new ParameterBinding("p1", 2));
        await Assert.That(entry.Matches(longer, fields)).IsFalse();

        // SQL 文本不等
        var differentSql = new ClauseNode(null, QueryClauseKind.Where, "a = @p9", new ParameterBinding("p9", 1));
        await Assert.That(entry.Matches(differentSql, fields)).IsFalse();

        // Kind 不等
        var differentKind = new ClauseNode(null, QueryClauseKind.Having, "a = @p0", new ParameterBinding("p0", 1));
        await Assert.That(entry.Matches(differentKind, fields)).IsFalse();

        // 全等 → true（对照，证明前面不是恒 false）
        await Assert.That(entry.Matches(matching, fields)).IsTrue();
    }

    /// <summary>迁移排序的引用解析：双引号内 <c>""</c> 转义与未闭合引号都按文档处理
    /// （完整引用名参与排序；未闭合即放弃该条引用，不抛）。</summary>
    [Test]
    public async Task MigrationOrderSorter_QuotedReferences_ParseEscapesAndUnclosed()
    {
        Type a = typeof(SmallRow);
        Type b = typeof(SmallNestedRow);
        var entries = new List<(Type Type, string Ddl, IReadOnlyList<string> IndexDdls)>
        {
            (a, "CREATE TABLE \"small\"\"quoted\" (id INTEGER PRIMARY KEY)", []),
            (b, "CREATE TABLE child (id INTEGER PRIMARY KEY, fk INTEGER REFERENCES \"small\"\"quoted\"(id))", []),
            (typeof(SmallInner), "CREATE TABLE broken (id INTEGER PRIMARY KEY, fk INTEGER REFERENCES \"unclosed", []),
        };
        var tableNames = new Dictionary<Type, string>
        {
            [a] = "small\"quoted",
            [b] = "child",
            [typeof(SmallInner)] = "broken",
        };

        var ordered = MigrationOrderSorter.SortByReferences(entries, tableNames);

        await Assert.That(ordered.Count).IsEqualTo(3);
        // 被引用的表排在引用方之前（稳定拓扑序）
        int parent = ordered.FindIndex(e => e.Type == a);
        int child = ordered.FindIndex(e => e.Type == b);
        await Assert.That(parent).IsLessThan(child);
    }
}

[Table("small_rows")]
internal sealed partial class SmallRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("qty")] public int Qty { get; set; }
}

internal sealed class SmallInner
{
    public int Qty { get; set; }
}

internal sealed class SmallNestedRow
{
    public SmallInner Inner { get; set; } = new();
}
