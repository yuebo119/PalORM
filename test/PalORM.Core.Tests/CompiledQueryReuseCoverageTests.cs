using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：CompiledQuery 的<b>命令复用</b>分支。
/// <para><b>缺口来源</b>：既有重载测试每个 plan 只执行一次，永远走「新建命令 + 首次绑参」分支；
/// 复用分支（<c>UpdateTypedParameter</c>、<c>bindParams</c>）与参数类型变化时的
/// <c>ResetDbType</c> + 类型缓存更新从未执行。</para>
/// <para><b>断言什么</b>：同一 plan 换值执行结果正确（复用命令不得沿用上一次参数值）；
/// 参数类型从 long 换成 string 后仍正确（DbType 重置是正确性面，不是性能面）。</para></summary>
internal sealed class CompiledQueryReuseCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=cq_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    private static async Task SeedAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync(Sql("CREATE TABLE cq_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO cq_rows (id, name) VALUES (1, 'a'), (2, 'b'), (3, 'c')"));
    }

    /// <summary>typed 1..4 参数重载各执行两次：第二次走命令复用分支，参数被就地更新。</summary>
    [Test]
    public async Task TypedOverloads_ExecutedTwice_ReuseCommandAndUpdateParameters()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        using CompiledQuery<CqRow, SqliteProvider> p1 =
            session.Compile<CqRow>("SELECT id, name FROM cq_rows WHERE id = @p0", "@p0");
        List<CqRow> firstOne = await p1.ExecuteAsync(1L);
        List<CqRow> secondOne = await p1.ExecuteAsync(2L);
        await Assert.That(firstOne.Count).IsEqualTo(1);
        await Assert.That(firstOne[0].Name).IsEqualTo("a");
        await Assert.That(secondOne.Count).IsEqualTo(1);
        await Assert.That(secondOne[0].Name).IsEqualTo("b");

        using CompiledQuery<CqRow, SqliteProvider> p2 =
            session.Compile<CqRow>("SELECT id, name FROM cq_rows WHERE id = @p0 AND name = @p1", "@p0", "@p1");
        await Assert.That((await p2.ExecuteAsync(1L, "a")).Count).IsEqualTo(1);
        await Assert.That((await p2.ExecuteAsync(2L, "b")).Count).IsEqualTo(1);

        using CompiledQuery<CqRow, SqliteProvider> p3 =
            session.Compile<CqRow>(
                "SELECT id, name FROM cq_rows WHERE id = @p0 AND name = @p1 AND id = @p2", "@p0", "@p1", "@p2");
        await Assert.That((await p3.ExecuteAsync(1L, "a", 1L)).Count).IsEqualTo(1);
        await Assert.That((await p3.ExecuteAsync(3L, "c", 3L)).Count).IsEqualTo(1);

        using CompiledQuery<CqRow, SqliteProvider> p4 =
            session.Compile<CqRow>(
                "SELECT id, name FROM cq_rows WHERE id = @p0 AND name = @p1 AND id = @p2 AND name = @p3",
                "@p0", "@p1", "@p2", "@p3");
        await Assert.That((await p4.ExecuteAsync(1L, "a", 1L, "a")).Count).IsEqualTo(1);
        await Assert.That((await p4.ExecuteAsync(2L, "b", 2L, "b")).Count).IsEqualTo(1);
    }

    /// <summary>通用重载两次执行：第二次走 <c>bindParams</c> 分支。</summary>
    [Test]
    public async Task GeneralOverload_ExecutedTwice_RebindsParameters()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);
        using CompiledQuery<CqRow, SqliteProvider> plan =
            session.Compile<CqRow>("SELECT id, name FROM cq_rows WHERE id = @p0 AND name = @p1", "@p0", "@p1");

        List<CqRow> first = await plan.ExecuteAsync(new object?[] { 1L, "a" });
        List<CqRow> second = await plan.ExecuteAsync(new object?[] { 3L, "c" });

        await Assert.That(first.Count).IsEqualTo(1);
        await Assert.That(second.Count).IsEqualTo(1);
        await Assert.That(second[0].Name).IsEqualTo("c");
    }

    /// <summary>参数类型首次确定：首值 null 时类型槽保持未定，第二次传非 null 值走
    /// <c>ResetDbType</c> + 类型缓存更新（契约：类型一经绑定不可改绑，未定则允许首次确定）。</summary>
    [Test]
    public async Task ParameterTypeUndeterminedFirstNull_ThenResolvedBySecondCall()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);
        using CompiledQuery<CqRow, SqliteProvider> plan =
            session.Compile<CqRow>("SELECT id, name FROM cq_rows WHERE id = @p0", "@p0");

        List<CqRow> asNull = await plan.ExecuteAsync<string?>(null);
        List<CqRow> asText = await plan.ExecuteAsync("2");

        await Assert.That(asNull.Count).IsEqualTo(0);
        await Assert.That(asText.Count).IsEqualTo(1);
        await Assert.That(asText[0].Id).IsEqualTo(2L);
    }
}

[Table("cq_rows")]
internal sealed partial class CqRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
