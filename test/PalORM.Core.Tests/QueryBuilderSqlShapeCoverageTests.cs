using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：QueryBuilder 的<b>多 CTE 重限定</b>、
/// <b>聚合列形态</b>、<b>LIMIT/OFFSET 方言分支</b>、<b>空子句门禁</b>、<b>Set+聚合冲突</b>、
/// <b>事务归属校验</b>与<b>缓存作用域指纹</b>。
/// <para><b>缺口来源</b>：这七处都在 diff 新增行里，但既有用例的查询形态（单 CTE、COUNT(*)、
/// Take+Skip 同用、无事务绑定、默认方言）绕开了对应分支。</para>
/// <para><b>手法</b>：<c>AsDryRun()</c>/internal 构建方法（不触库）+ 真实 SQLite 事务
/// （事务归属校验需要活事务）；断言 SQL 文本的形状而非「不抛」。</para></summary>
internal sealed class QueryBuilderSqlShapeCoverageTests
{
    private static readonly string[] Columns = ["id", "name", "qty"];

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "测试夹具：未传连接时为预览用占位连接，随 builder 生命周期丢弃（与 WhereJsonSqlGenerationTests 豁免同源）")]
    private static QueryBuilder<QbShapeRow> Builder(SqlDialect dialect = SqlDialect.Sqlite, DbConnection? connection = null)
    {
        var conn = connection ?? new SqliteConnection("Data Source=:memory:");
        var factory = (Func<DbDataReader, QbShapeRow>)PalORM_Runtime.RowFactories[typeof(QbShapeRow)];
        return new QueryBuilder<QbShapeRow>(new QueryBuilderContext<QbShapeRow>(
            conn,
            new QueryBuilderServices<QbShapeRow>(
                dialect,
                factory,
                [],
                static (name, value) => new SqliteParameter(name, value ?? DBNull.Value),
                dialect == SqlDialect.PostgreSql
                    ? static id => "\"" + id + "\""
                    : static id => "`" + id + "`",
                new SessionOperationState(),
                new ResilienceExecutor(new DbOptions
                {
                    ConnectionString = "shape-cov",
                    MaxRetries = 0,
                    CircuitBreakerThreshold = 0,
                }),
                TimeSpan.FromSeconds(30)),
            "qb_shape_rows",
            Columns));
    }

    /// <summary>多 CTE 链式：中间 CTE 别名在子句内固化的前缀重限定为最终 CTE 名（M11）。</summary>
    [Test]
    public async Task With_MultipleCtes_RebindsPreviousAliases()
    {
        // 重限定只作用于生成器产出的限定列（QualifyColumn=true：WhereIn/OrderBy/GroupBy）；
        // 用户手写 Where 的裸文本按契约原样保留。此处用 WhereIn 让第一段 CTE 名固化进子句，
        // 再用第二个 With 触发 previousCteNames 的前缀替换（M11）。
        QueryBuilder<QbShapeRow> builder = Builder()
            .With("first_cte", $"SELECT id, name, qty FROM qb_shape_rows")
            .WhereIn(static r => r.Id, new long[] { 1, 2 })
            .With("second_cte", $"SELECT id, name, qty FROM qb_shape_rows");

        string sql = builder.AsDryRun().Sql;

        await Assert.That(sql).Contains("`second_cte`.`id` IN");
        await Assert.That(sql).DoesNotContain("`first_cte`.`id` IN");
    }

    /// <summary>空子句门禁：空/空白 clause 抛 ArgumentException（不得产出非法 SQL）。</summary>
    [Test]
    public async Task Where_EmptyClause_Throws()
    {
        QueryBuilder<QbShapeRow> builder = Builder();

        await Assert.That(() => builder.Where(FormattableStringFactory.Create("   ")))
            .Throws<ArgumentException>();
    }

    /// <summary>Set + 聚合终结符：抛 InvalidOperationException（Set 会被静默丢弃，禁止）。</summary>
    [Test]
    public async Task Aggregate_WithSetClause_Throws()
    {
        QueryBuilder<QbShapeRow> builder = Builder()
            .Set(static r => r.Qty, 1);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await builder.CountAsync());

        await Assert.That(ex!.Message).Contains("Set()");
    }

    /// <summary>聚合列形态：无列名走 "1"，有列名走「外层裸列名 + 内层限定列名」。</summary>
    [Test]
    public async Task BuildAggregateSql_NoColumnAndColumn_UseExpectedShapes()
    {
        QueryBuilder<QbShapeRow> builder = Builder();

        string countAll = builder.BuildAggregateSql("COUNT", null);
        string sumQty = builder.BuildAggregateSql("SUM", "Qty");

        await Assert.That(countAll).Contains("SELECT COUNT(1) FROM (SELECT 1 FROM");
        await Assert.That(sumQty).Contains("SUM(`qty`)");
        await Assert.That(sumQty).Contains("SELECT `qb_shape_rows`.`qty` FROM");
    }

    /// <summary>LIMIT/OFFSET 方言分支：skip-only 在 MySQL 是 <c>LIMIT @p0, 18446744073709551615</c>、
    /// SQLite 是 <c>LIMIT -1 OFFSET @p0</c>、PG 是 <c>OFFSET @p0</c>；字面量 Take 直接内联。</summary>
    [Test]
    public async Task LimitOffset_DialectBranches_UseExpectedSql()
    {
        string mySql = Builder(SqlDialect.MySql).Skip(5).AsDryRun().Sql;
        string sqlite = Builder(SqlDialect.Sqlite).Skip(5).AsDryRun().Sql;
        string pg = Builder(SqlDialect.PostgreSql).Skip(5).AsDryRun().Sql;
        // 字面量形态只由 First/Single 族设置 _takeLiteral（用户 Take 的值域无界，保持参数化）；
        // 这里直接置该 internal 门以锁 SQL 文本分支。
        QueryBuilder<QbShapeRow> literalBuilder = Builder(SqlDialect.Sqlite).Take(7);
        literalBuilder._takeLiteral = true;
        string literal = literalBuilder.AsDryRun().Sql;

        await Assert.That(mySql).Contains("LIMIT @p0, 18446744073709551615");
        await Assert.That(sqlite).Contains("LIMIT -1 OFFSET @p0");
        await Assert.That(pg).Contains("OFFSET @p0");
        await Assert.That(literal).Contains("LIMIT 7");
    }

    /// <summary>缓存作用域指纹：空连接串退化为仅方言维度（非 0）；同一连接串跨方言不同。</summary>
    [Test]
    public async Task ComputeCacheScopeKey_EmptyAndNonEmpty_BehaveAsDocumented()
    {
        using var empty = new SqliteConnection();
        using var nonEmpty = new SqliteConnection("Data Source=scope.db");

        ulong emptyKey = QueryBuilder<QbShapeRow>.ComputeCacheScopeKey(empty, SqlDialect.Sqlite);
        ulong nonEmptyKey = QueryBuilder<QbShapeRow>.ComputeCacheScopeKey(nonEmpty, SqlDialect.Sqlite);
        ulong nonEmptyPgKey = QueryBuilder<QbShapeRow>.ComputeCacheScopeKey(nonEmpty, SqlDialect.PostgreSql);

        await Assert.That(emptyKey).IsNotEqualTo(0UL);
        await Assert.That(nonEmptyKey).IsNotEqualTo(0UL);
        await Assert.That(emptyKey).IsNotEqualTo(nonEmptyKey);
        await Assert.That(nonEmptyKey).IsNotEqualTo(nonEmptyPgKey);
    }

    /// <summary>事务归属校验：绑定不属于 builder 主连接的事务抛 ArgumentException。</summary>
    [Test]
    public async Task WithTransaction_ForeignConnection_Throws()
    {
        await using var primary = new SqliteConnection("Data Source=:memory:");
        await using var other = new SqliteConnection("Data Source=:memory:");
        await primary.OpenAsync();
        await other.OpenAsync();
        await using DbTransaction foreign = await other.BeginTransactionAsync();
        QueryBuilder<QbShapeRow> builder = Builder(SqlDialect.Sqlite, primary);

        await Assert.That(() => builder.WithTransaction(foreign))
            .Throws<ArgumentException>();
    }
}

[Table("qb_shape_rows")]
internal sealed partial class QbShapeRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("qty")] public int Qty { get; set; }
}
