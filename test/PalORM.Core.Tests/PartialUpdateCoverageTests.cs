using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：部分列更新的<b>参数裁剪</b>与<b>租户 + 软删后缀</b>。
/// <para><b>缺口来源</b>：既有 UpdateColumns 用例选中的列数与实体列数接近，参数移除循环
/// （<c>RemoveAt</c>）与「选中列 &lt; 计划列」的重命名路径未执行；租户与软删同时存在的
/// 实体（两个后缀同句）也没有用例。</para>
/// <para><b>断言什么</b>：只更新选中列（其他列保持原值）、软删行不被更新、跨租户行不受影响。</para></summary>
internal sealed class PartialUpdateCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=pu_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    /// <summary>三列实体只选一列：计划参数被裁剪到 1 个 + 重命名；未选列值不变。</summary>
    [Test]
    public async Task UpdateColumns_SubsetOfColumns_TrimsParametersAndKeepsOtherColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE pu_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, qty INTEGER NOT NULL, note TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO pu_rows (id, name, qty, note) VALUES (1, 'a', 10, 'keep')"));

        var row = new PuRow { Id = 1, Name = "changed", Qty = 99, Note = "changed-too" };
        int affected = await session.UpdateColumnsAsync(row, [static r => r.Qty]);

        await Assert.That(affected).IsEqualTo(1);
        long qty = await session.ScalarAsync<long>(Sql("SELECT qty FROM pu_rows WHERE id = 1"));
        string? name = await session.ScalarAsync<string>(Sql("SELECT name FROM pu_rows WHERE id = 1"));
        string? note = await session.ScalarAsync<string>(Sql("SELECT note FROM pu_rows WHERE id = 1"));
        await Assert.That(qty).IsEqualTo(99L);
        await Assert.That(name).IsEqualTo("a");
        await Assert.That(note).IsEqualTo("keep");
    }

    /// <summary>租户 + 软删双后缀：跨租户行与已软删行都不被部分更新命中。</summary>
    [Test]
    public async Task UpdateColumns_TenantAndSoftDelete_OnlyUpdatesOwnVisibleRow()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE pu_dual_rows (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, "
            + "deleted_at TEXT NULL, name TEXT NOT NULL, qty INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO pu_dual_rows (id, tenant_id, deleted_at, name, qty) VALUES "
            + "(1, 7, NULL, 'mine', 10), (2, 7, '2026-01-01', 'deleted', 20), (3, 8, NULL, 'other', 30)"));
        session.WithTenant(7L);

        int affected = await session.UpdateColumnsAsync(
            new PuDualRow { Id = 1, TenantId = 7, Qty = 77 }, [static r => r.Qty]);
        int deletedHit = await session.UpdateColumnsAsync(
            new PuDualRow { Id = 2, TenantId = 7, Qty = 88 }, [static r => r.Qty]);
        int otherTenantHit = await session.UpdateColumnsAsync(
            new PuDualRow { Id = 3, TenantId = 7, Qty = 99 }, [static r => r.Qty]);

        await Assert.That(affected).IsEqualTo(1);
        await Assert.That(deletedHit).IsEqualTo(0);
        await Assert.That(otherTenantHit).IsEqualTo(0);
        long qty = await session.ScalarAsync<long>(Sql("SELECT qty FROM pu_dual_rows WHERE id = 1"));
        await Assert.That(qty).IsEqualTo(77L);
    }

    /// <summary>按列名 span 选两列：与表达式重载同一内核，仅选中列被更新。</summary>
    [Test]
    public async Task UpdateColumns_ByColumnNameSpan_TwoColumns_UpdatesExactlyThose()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE pu_span_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, qty INTEGER NOT NULL, note TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO pu_span_rows (id, name, qty, note) VALUES (1, 'a', 10, 'keep')"));

        int affected = await session.UpdateColumnsAsync(
            new PuSpanRow { Id = 1, Name = "n", Qty = 55, Note = "should-not-apply" },
            ["Name", "Qty"]);

        await Assert.That(affected).IsEqualTo(1);
        string? name = await session.ScalarAsync<string>(Sql("SELECT name FROM pu_span_rows WHERE id = 1"));
        long qty = await session.ScalarAsync<long>(Sql("SELECT qty FROM pu_span_rows WHERE id = 1"));
        string? note = await session.ScalarAsync<string>(Sql("SELECT note FROM pu_span_rows WHERE id = 1"));
        await Assert.That(name).IsEqualTo("n");
        await Assert.That(qty).IsEqualTo(55L);
        await Assert.That(note).IsEqualTo("keep");
    }
}

[Table("pu_rows")]
internal sealed partial class PuRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("qty")] public int Qty { get; set; }
    [Column("note")] public string Note { get; set; } = "";
}

[Table("pu_dual_rows")]
[TenantAware]
[SoftDelete]
internal sealed partial class PuDualRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("tenant_id")] public long TenantId { get; set; }
    [Column("deleted_at")] public string? DeletedAt { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("qty")] public int Qty { get; set; }
}

[Table("pu_span_rows")]
internal sealed partial class PuSpanRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("qty")] public int Qty { get; set; }
    [Column("note")] public string Note { get; set; } = "";
}
