using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目覆盖补测（2026-12-07）：直查族的<b>命令复用晋升</b>分支。
/// <para><b>为什么必须覆盖</b>：直查（<c>QueryAsync</c>/<c>QueryStructsAsync</c>）同形状第 3 次起
/// 复用命令与 reader（A9/P1-1 路径），这是生产读热路径；复用分支若在参数就地写或 reader
/// 复用时出错会静默读错行。</para>
/// <para><b>断言什么</b>：连读三次同形状查询结果一致（参数就地写正确、reader 重用不串行）。</para></summary>
internal sealed class DirectQueryReuseCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=qreuse_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    private static async Task SeedAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync(Sql("CREATE TABLE qreuse_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO qreuse_rows (id, name) VALUES (1, 'a'), (2, 'b')"));
    }

    /// <summary>QueryAsync 同形状连读三次：第三次起走复用命令分支（参数就地写），结果一致。</summary>
    [Test]
    public async Task QueryAsync_SameShapeThreeTimes_ReusesCommandAndReturnsSameRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        int previous = 0;
        for (int i = 0; i < 3; i++)
        {
            List<QReuseRow> rows = await session.QueryAsync<QReuseRow>(
                $"SELECT id, name FROM qreuse_rows WHERE id = {2}");
            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Name).IsEqualTo("b");
            previous = rows.Count;
        }
        await Assert.That(previous).IsEqualTo(1);
        // 第三次起直查槽已晋升（复用分支的行为证明）
        await Assert.That(session.QuerySlotPromotedForTests).IsTrue();
    }

    /// <summary>QueryStructsAsync 同形状连读三次：结构体物化的复用 reader 分支。</summary>
    [Test]
    public async Task QueryStructsAsync_SameShapeThreeTimes_ReusesReaderAndReturnsSameRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        // 复用既有已注册投影（[Projection] struct）——本用例只验证复用分支，不重复投影契约
        await session.ExecuteAsync(Sql("CREATE TABLE plain_probe (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO plain_probe (Id, Name) VALUES (1, 'a')"));
        for (int i = 0; i < 3; i++)
        {
            List<PlainSummary> rows = await session.QueryStructsAsync<PlainSummary>(
                $"SELECT Id, Name FROM plain_probe WHERE Id = {1}");
            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Name).IsEqualTo("a");
        }
    }
}

[Table("qreuse_rows")]
internal sealed partial class QReuseRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

