using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：批量删除的<b>int 键分支</b>与<b>IN 回退形态</b>。
/// <para><b>缺口来源</b>：typed json_each 的整数序列化在 long 之外还有 int 分支
/// （<c>BuildJsonKeyArrayTextTyped</c> 的 <c>typeof(TKey) == typeof(int)</c>），对象路径的
/// <c>AppendJsonKeyValue</c> 同样有 int case——既有用例全用 long/string 键。另一处是
/// <c>ForceInFormDeleteForTests</c> 强制关闭 json_each 后走的 IN 分批删除
/// （<c>ExecuteInFormDeleteScopeAsync</c>），此前只有 PG 数组桩覆盖其读侧同族。</para></summary>
internal sealed class BulkDeleteFallbackCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=bulkfb_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    /// <summary>typed json_each 的 int 键分支：int 主键实体的两键删除。</summary>
    [Test]
    public async Task Sqlite_TypedBulkDelete_IntKey_DeletesRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bulk_int_key (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO bulk_int_key (id, v) VALUES (1,10),(2,20),(3,30)"));

        long deleted = await session.BulkDeleteAsync<BulkIntKeyRow, int>([1, 3]);

        await Assert.That(deleted).IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bulk_int_key"))).IsEqualTo(1L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT id FROM bulk_int_key"))).IsEqualTo(2L);
    }

    /// <summary>对象路径的 int 键分支（<c>AppendJsonKeyValue</c> 的 int case）：显式
    /// <c>IReadOnlyList&lt;object&gt;</c> 绑定到对象重载。</summary>
    [Test]
    public async Task Sqlite_ObjectPathBulkDelete_IntKey_DeletesRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bulk_obj_int_key (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO bulk_obj_int_key (id, v) VALUES (1,10),(2,20),(3,30)"));

        IReadOnlyList<object> keys = new List<object> { 1, 3 };
        long deleted = await session.BulkDeleteAsync<BulkObjIntKeyRow>(keys);

        await Assert.That(deleted).IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bulk_obj_int_key"))).IsEqualTo(1L);
    }

    /// <summary>强制关闭 json_each 能力位 → 对象路径走 IN 分批删除（含短批与末批拼装）。
    /// 用专用实体：能力位按 (TProvider, T) 分槽且进程内单调，污染会改变同实体其它用例的形态。</summary>
    [Test]
    public async Task Sqlite_BulkDelete_ForcedInForm_DeletesAcrossBatches()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bulk_in_fallback (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        // 1200 键 > SQLite IN 形态单批 999 → 两批（999 + 201）
        const int total = 1200;
        for (int start = 1; start <= total; start += 400)
        {
            int endInclusive = Math.Min(start + 399, total);
            var sb = new System.Text.StringBuilder("INSERT INTO bulk_in_fallback (id, v) VALUES ");
            for (int i = start; i <= endInclusive; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append('(').Append(i).Append(',').Append(i).Append(')');
            }
            await session.ExecuteAsync(Sql(sb.ToString()));
        }

        DataSession<SqliteProvider>.ForceInFormDeleteForTests<BulkInFallbackRow>();
        var keys = new List<object>(total);
        for (long i = 1; i <= total; i++) keys.Add(i);

        long deleted = await session.BulkDeleteAsync<BulkInFallbackRow>(keys);

        await Assert.That(deleted).IsEqualTo((long)total);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bulk_in_fallback"))).IsEqualTo(0L);
    }

    /// <summary>强制关闭 json_each 后，软删实体的 IN 回退走 UPDATE（标识符含 deleted_at 列）。</summary>
    [Test]
    public async Task Sqlite_BulkDelete_ForcedInForm_SoftDelete_UpdatesRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE bulk_in_soft (id INTEGER PRIMARY KEY, v INTEGER NOT NULL, deleted_at TEXT NULL)"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO bulk_in_soft (id, v, deleted_at) VALUES (1,10,NULL),(2,20,NULL),(3,30,NULL)"));

        DataSession<SqliteProvider>.ForceInFormDeleteForTests<BulkInSoftRow>();
        long affected = await session.BulkDeleteAsync<BulkInSoftRow>(new List<object> { 1L, 2L });

        await Assert.That(affected).IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(
            Sql("SELECT COUNT(*) FROM bulk_in_soft WHERE deleted_at IS NOT NULL"))).IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bulk_in_soft"))).IsEqualTo(3L);
    }

    /// <summary>typed 入口的引擎探测失败回退：主连接有效（外部 keeper）+ Options 连接串不可达
    /// → json_each 能力探测失败 → 回退到持租约的 IN 形态（ExecuteInFormDeleteScopeAsync）。
    /// 专用实体：能力位按 (TProvider, T) 分槽且 false 为进程内终态。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "keeper 由本方法释放；会话不拥有外部连接")]
    public async Task Sqlite_TypedBulkDelete_ProbeFailure_FallsBackToScopedInForm()
    {
        await using var keeper = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await keeper.OpenAsync();
        await using (var ddl = keeper.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE bulk_probe_fail (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)";
            await ddl.ExecuteNonQueryAsync();
            ddl.CommandText = "INSERT INTO bulk_probe_fail (id, v) VALUES (1, 10), (2, 20), (3, 30)";
            await ddl.ExecuteNonQueryAsync();
        }
        await using var session = new DataSession<SqliteProvider>(keeper, new DbOptions
        {
            // 探测用此连接串新建连接（目录不存在 → 打开失败 → 能力位落 false 并回退）
            ConnectionString = "Data Source=C:/nonexistent_palorm_probe/x.db;Mode=ReadWrite",
        }, [], null);

        long deleted = await session.BulkDeleteAsync<BulkProbeFailRow, long>(new List<long> { 1, 2 });

        await Assert.That(deleted).IsEqualTo(2L);
        long remaining = await session.ScalarAsync<long>(FormattableStringFactory.Create(
            "SELECT COUNT(*) FROM bulk_probe_fail"));
        await Assert.That(remaining).IsEqualTo(1L);
    }
}

[Table("bulk_probe_fail")]
internal sealed partial class BulkProbeFailRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("bulk_int_key")]
internal sealed partial class BulkIntKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public int Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("bulk_obj_int_key")]
internal sealed partial class BulkObjIntKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public int Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("bulk_in_fallback")]
internal sealed partial class BulkInFallbackRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("bulk_in_soft")]
[SoftDelete]
internal sealed partial class BulkInSoftRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
    [Column("deleted_at")] public string? DeletedAt { get; set; }
}
