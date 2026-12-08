using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目覆盖补测（2026-12-07）：<b>&gt;64 列宽实体</b>的部分列更新（Sparse 路径）。
/// <para><b>为什么必须覆盖</b>：&lt;=64 列实体走 OPT-11 的 ulong 位掩码快路径
/// （<c>UpdateColumnsMaskEntryAsync</c>），宽表走 SortedSet 回退（<c>UpdateColumnsEntryAsync</c>）。
/// 两条路径生成不同 SQL 与参数裁剪逻辑，宽表是合法公共输入；既有夹具全是窄表，
/// Sparse 路径从未被执行（该文件 50% 行覆盖的根因）。</para>
/// <para><b>断言什么</b>：只更新选中列（其余列保持原值）、按名重载同语义、租户+软删双过滤
/// 在 Sparse 路径同样生效。</para></summary>
internal sealed class WideEntityPartialUpdateTests
{
    private const int WideColumnCount = 65;

    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=wide_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    private static string CreateTableSql(string table)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE TABLE ").Append(table).Append(" (id INTEGER PRIMARY KEY, ");
        for (int i = 1; i <= WideColumnCount; i++)
        {
            if (i > 1) sb.Append(", ");
            sb.Append('v').Append(i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)).Append(" INTEGER NOT NULL");
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string SeedSql(string table)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("INSERT INTO ").Append(table).Append(" (id, ");
        for (int i = 1; i <= WideColumnCount; i++)
        {
            if (i > 1) sb.Append(", ");
            sb.Append('v').Append(i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
        }
        sb.Append(") VALUES (1, ");
        for (int i = 1; i <= WideColumnCount; i++)
        {
            if (i > 1) sb.Append(", ");
            sb.Append('0');
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static WideRow NewWideRow()
    {
        var row = new WideRow { Id = 1 };
        for (int i = 1; i <= WideColumnCount; i++)
        {
            typeof(WideRow).GetProperty($"V{i:D2}")!.SetValue(row, i);
        }
        return row;
    }

    /// <summary>表达式重载：选 V03/V05 两列，断言只有这两列被写。</summary>
    [Test]
    public async Task WideEntity_UpdateColumns_ExpressionOverload_UpdatesOnlySelected()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(CreateTableSql("pu_wide_rows")));
        await session.ExecuteAsync(Sql(SeedSql("pu_wide_rows")));

        int affected = await session.UpdateColumnsAsync(NewWideRow(), [static r => r.V03, static r => r.V05]);

        await Assert.That(affected).IsEqualTo(1);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v03 FROM pu_wide_rows"))).IsEqualTo(3L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v05 FROM pu_wide_rows"))).IsEqualTo(5L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v04 FROM pu_wide_rows"))).IsEqualTo(0L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v65 FROM pu_wide_rows"))).IsEqualTo(0L);
    }

    /// <summary>属性名重载：选 V07/V09，断言同语义。</summary>
    [Test]
    public async Task WideEntity_UpdateColumns_NameOverload_UpdatesOnlySelected()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(CreateTableSql("pu_wide_rows")));
        await session.ExecuteAsync(Sql(SeedSql("pu_wide_rows")));

        int affected = await session.UpdateColumnsAsync(NewWideRow(), ["V07", "v09"]);

        await Assert.That(affected).IsEqualTo(1);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v07 FROM pu_wide_rows"))).IsEqualTo(7L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v09 FROM pu_wide_rows"))).IsEqualTo(9L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v08 FROM pu_wide_rows"))).IsEqualTo(0L);
    }

    /// <summary>租户 + 软删：Sparse 路径的 WHERE 后缀同时含两条件，跨租户与软删行不被命中。</summary>
    [Test]
    public async Task WideEntity_UpdateColumns_TenantAndSoftDelete_OnlyUpdatesVisibleRow()
    {
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=wide_dual_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
        });
        await session.ExecuteAsync(Sql(
            "CREATE TABLE pu_wide_dual (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, "
            + "deleted_at TEXT NULL, " + WideColumnList(ddl: true) + ")"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO pu_wide_dual (id, tenant_id, deleted_at, " + WideColumnList(ddl: false) + ") VALUES "
            + "(1, 7, NULL, " + WideZeroValues() + "), "
            + "(2, 7, '2026-01-01', " + WideZeroValues() + "), "
            + "(3, 8, NULL, " + WideZeroValues() + ")"));
        session.WithTenant(7L);

        int own = await session.UpdateColumnsAsync(NewWideDualRow(), [static r => r.V02]);
        int deleted = await session.UpdateColumnsAsync(
            new WideDualRow { Id = 2, TenantId = 7, V02 = 99 }, [static r => r.V02]);
        int other = await session.UpdateColumnsAsync(
            new WideDualRow { Id = 3, TenantId = 7, V02 = 99 }, [static r => r.V02]);

        await Assert.That(own).IsEqualTo(1);
        await Assert.That(deleted).IsEqualTo(0);
        await Assert.That(other).IsEqualTo(0);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT v02 FROM pu_wide_dual WHERE id = 1")))
            .IsEqualTo(2L);
    }

    private static string WideColumnList(bool ddl)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 1; i <= WideColumnCount; i++)
        {
            if (i > 1) sb.Append(", ");
            string name = "v" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            sb.Append(ddl ? name + " INTEGER NOT NULL" : name);
        }
        return sb.ToString();
    }

    private static string WideZeroValues()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 1; i <= WideColumnCount; i++)
        {
            if (i > 1) sb.Append(", ");
            sb.Append('0');
        }
        return sb.ToString();
    }

    private static WideDualRow NewWideDualRow()
    {
        var row = new WideDualRow { Id = 1, TenantId = 7 };
        typeof(WideDualRow).GetProperty("V02")!.SetValue(row, 2);
        return row;
    }
}

/// <summary>66 列宽实体（&gt;64 触发 Sparse 路径）。</summary>
[Table("pu_wide_rows")]
internal sealed partial class WideRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v01")] public int V01 { get; set; }
    [Column("v02")] public int V02 { get; set; }
    [Column("v03")] public int V03 { get; set; }
    [Column("v04")] public int V04 { get; set; }
    [Column("v05")] public int V05 { get; set; }
    [Column("v06")] public int V06 { get; set; }
    [Column("v07")] public int V07 { get; set; }
    [Column("v08")] public int V08 { get; set; }
    [Column("v09")] public int V09 { get; set; }
    [Column("v10")] public int V10 { get; set; }
    [Column("v11")] public int V11 { get; set; }
    [Column("v12")] public int V12 { get; set; }
    [Column("v13")] public int V13 { get; set; }
    [Column("v14")] public int V14 { get; set; }
    [Column("v15")] public int V15 { get; set; }
    [Column("v16")] public int V16 { get; set; }
    [Column("v17")] public int V17 { get; set; }
    [Column("v18")] public int V18 { get; set; }
    [Column("v19")] public int V19 { get; set; }
    [Column("v20")] public int V20 { get; set; }
    [Column("v21")] public int V21 { get; set; }
    [Column("v22")] public int V22 { get; set; }
    [Column("v23")] public int V23 { get; set; }
    [Column("v24")] public int V24 { get; set; }
    [Column("v25")] public int V25 { get; set; }
    [Column("v26")] public int V26 { get; set; }
    [Column("v27")] public int V27 { get; set; }
    [Column("v28")] public int V28 { get; set; }
    [Column("v29")] public int V29 { get; set; }
    [Column("v30")] public int V30 { get; set; }
    [Column("v31")] public int V31 { get; set; }
    [Column("v32")] public int V32 { get; set; }
    [Column("v33")] public int V33 { get; set; }
    [Column("v34")] public int V34 { get; set; }
    [Column("v35")] public int V35 { get; set; }
    [Column("v36")] public int V36 { get; set; }
    [Column("v37")] public int V37 { get; set; }
    [Column("v38")] public int V38 { get; set; }
    [Column("v39")] public int V39 { get; set; }
    [Column("v40")] public int V40 { get; set; }
    [Column("v41")] public int V41 { get; set; }
    [Column("v42")] public int V42 { get; set; }
    [Column("v43")] public int V43 { get; set; }
    [Column("v44")] public int V44 { get; set; }
    [Column("v45")] public int V45 { get; set; }
    [Column("v46")] public int V46 { get; set; }
    [Column("v47")] public int V47 { get; set; }
    [Column("v48")] public int V48 { get; set; }
    [Column("v49")] public int V49 { get; set; }
    [Column("v50")] public int V50 { get; set; }
    [Column("v51")] public int V51 { get; set; }
    [Column("v52")] public int V52 { get; set; }
    [Column("v53")] public int V53 { get; set; }
    [Column("v54")] public int V54 { get; set; }
    [Column("v55")] public int V55 { get; set; }
    [Column("v56")] public int V56 { get; set; }
    [Column("v57")] public int V57 { get; set; }
    [Column("v58")] public int V58 { get; set; }
    [Column("v59")] public int V59 { get; set; }
    [Column("v60")] public int V60 { get; set; }
    [Column("v61")] public int V61 { get; set; }
    [Column("v62")] public int V62 { get; set; }
    [Column("v63")] public int V63 { get; set; }
    [Column("v64")] public int V64 { get; set; }
    [Column("v65")] public int V65 { get; set; }
}

/// <summary>68 列宽实体 + 租户/软删（Sparse 路径双过滤）。</summary>
[Table("pu_wide_dual")]
[TenantAware]
[SoftDelete]
internal sealed partial class WideDualRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("tenant_id")] public long TenantId { get; set; }
    [Column("deleted_at")] public string? DeletedAt { get; set; }
    [Column("v01")] public int V01 { get; set; }
    [Column("v02")] public int V02 { get; set; }
    [Column("v03")] public int V03 { get; set; }
    [Column("v04")] public int V04 { get; set; }
    [Column("v05")] public int V05 { get; set; }
    [Column("v06")] public int V06 { get; set; }
    [Column("v07")] public int V07 { get; set; }
    [Column("v08")] public int V08 { get; set; }
    [Column("v09")] public int V09 { get; set; }
    [Column("v10")] public int V10 { get; set; }
    [Column("v11")] public int V11 { get; set; }
    [Column("v12")] public int V12 { get; set; }
    [Column("v13")] public int V13 { get; set; }
    [Column("v14")] public int V14 { get; set; }
    [Column("v15")] public int V15 { get; set; }
    [Column("v16")] public int V16 { get; set; }
    [Column("v17")] public int V17 { get; set; }
    [Column("v18")] public int V18 { get; set; }
    [Column("v19")] public int V19 { get; set; }
    [Column("v20")] public int V20 { get; set; }
    [Column("v21")] public int V21 { get; set; }
    [Column("v22")] public int V22 { get; set; }
    [Column("v23")] public int V23 { get; set; }
    [Column("v24")] public int V24 { get; set; }
    [Column("v25")] public int V25 { get; set; }
    [Column("v26")] public int V26 { get; set; }
    [Column("v27")] public int V27 { get; set; }
    [Column("v28")] public int V28 { get; set; }
    [Column("v29")] public int V29 { get; set; }
    [Column("v30")] public int V30 { get; set; }
    [Column("v31")] public int V31 { get; set; }
    [Column("v32")] public int V32 { get; set; }
    [Column("v33")] public int V33 { get; set; }
    [Column("v34")] public int V34 { get; set; }
    [Column("v35")] public int V35 { get; set; }
    [Column("v36")] public int V36 { get; set; }
    [Column("v37")] public int V37 { get; set; }
    [Column("v38")] public int V38 { get; set; }
    [Column("v39")] public int V39 { get; set; }
    [Column("v40")] public int V40 { get; set; }
    [Column("v41")] public int V41 { get; set; }
    [Column("v42")] public int V42 { get; set; }
    [Column("v43")] public int V43 { get; set; }
    [Column("v44")] public int V44 { get; set; }
    [Column("v45")] public int V45 { get; set; }
    [Column("v46")] public int V46 { get; set; }
    [Column("v47")] public int V47 { get; set; }
    [Column("v48")] public int V48 { get; set; }
    [Column("v49")] public int V49 { get; set; }
    [Column("v50")] public int V50 { get; set; }
    [Column("v51")] public int V51 { get; set; }
    [Column("v52")] public int V52 { get; set; }
    [Column("v53")] public int V53 { get; set; }
    [Column("v54")] public int V54 { get; set; }
    [Column("v55")] public int V55 { get; set; }
    [Column("v56")] public int V56 { get; set; }
    [Column("v57")] public int V57 { get; set; }
    [Column("v58")] public int V58 { get; set; }
    [Column("v59")] public int V59 { get; set; }
    [Column("v60")] public int V60 { get; set; }
    [Column("v61")] public int V61 { get; set; }
    [Column("v62")] public int V62 { get; set; }
    [Column("v63")] public int V63 { get; set; }
    [Column("v64")] public int V64 { get; set; }
    [Column("v65")] public int V65 { get; set; }
}
