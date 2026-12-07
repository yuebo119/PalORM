using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：多键点读/批量删除的<b>分批边界</b>与<b>数值键族</b>。
/// <para><b>缺口来源</b>：7.2.0 整版 diff 的未覆盖行里，一批是「只有 &gt;20000 键才走的分批循环」
/// （<c>GetByKeyManyAsync</c> 的 typed json_each / 对象路径 json_each / PG 数组三条形态）与
/// 「JSON 键序列化的整数类型族」（<c>AppendOtherTypedJsonKey</c> 与 <c>AppendJsonKeyValue</c>
/// 的 short/byte 分支）——既有用例最大只到 6000 键、键类型只覆盖 long/string，
/// 这些分支从未执行。</para>
/// <para><b>为什么锁行为而非只锁覆盖</b>：分批边界最容易出现的缺陷是「跨批重复/遗漏」
/// （B96 家族），因此断言总数与 ID 集合完整性，而不是只看不抛。20K 键的 JSON 参数约 140KB，
/// 一次执行即可，测试耗时可接受。</para>
/// <para><b>类型族边界</b>：SourceGen 支持的整数主键只有 <c>long/int/short/byte</c>；
/// <c>sbyte/ushort/uint</c> 实体在生成期被 PALORM045 拒绝，故序列化器里的对应分支物理不可达，
/// 本文件不为其编造非法实体。</para></summary>
internal sealed class TypedKeyBatchBoundaryTests
{
    private const int BatchBoundary = 20_000;

    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=batch_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    private static List<T> SeedRows<T>(int count, Func<int, T> factory)
    {
        var rows = new List<T>(count);
        for (int i = 1; i <= count; i++) rows.Add(factory(i));
        return rows;
    }

    /// <summary>typed json_each 分批：键数 = 上限 + 1，跨两批。断言两批并集完整、无重复。</summary>
    [Test]
    public async Task Sqlite_TypedJsonEach_OverBatchBoundary_SplitsAndReturnsAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE batch_typed_json_each (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        int total = BatchBoundary + 1;
        await session.BulkInsertAsync(
            SeedRows(total, static i => new BatchTypedJsonEachRow { Id = i, V = i }));

        long[] keys = [.. Enumerable.Range(1, total).Select(static i => (long)i)];
        List<BatchTypedJsonEachRow> rows = await session.GetByKeyManyAsync<BatchTypedJsonEachRow, long>(keys);

        await Assert.That(rows.Count).IsEqualTo(total);
        await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
    }

    /// <summary>对象路径 json_each 分批：走 <c>GetByKeyManyAsync&lt;T&gt;(IReadOnlyList&lt;object&gt;)</c>，
    /// 键数 = 上限 + 1 触发 <c>combinedJson</c> 循环（typed 分派对 object 列表不适用）。</summary>
    [Test]
    public async Task Sqlite_ObjectPathJsonEach_OverBatchBoundary_SplitsAndReturnsAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql(
            "CREATE TABLE batch_obj_json_each (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        int total = BatchBoundary + 1;
        await session.BulkInsertAsync(
            SeedRows(total, static i => new BatchObjJsonEachRow { Id = i, V = i }));

        var keys = new List<object>(total);
        for (long i = 1; i <= total; i++) keys.Add(i);
        List<BatchObjJsonEachRow> rows = await session.GetByKeyManyAsync<BatchObjJsonEachRow>(keys);

        await Assert.That(rows.Count).IsEqualTo(total);
        await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
    }

    /// <summary>PG 数组对象路径分批：报 PG 方言 + SQLite 底层（<see cref="ArrayFormDialectProvider"/>
    /// 把 <c>= ANY(…)</c> 重写为 json_each），键数 = 上限 + 1 触发 <c>combinedPg</c> 循环。</summary>
    [Test]
    [NotInParallel("ArrayFormFixtures")]
    public async Task PostgreSqlDialect_ArrayForm_OverBatchBoundary_SplitsAndReturnsAllRows()
    {
        await using var session = await DataSession<ArrayFormDialectProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=batch_pg_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            });
        await session.ExecuteAsync(Sql(
            "CREATE TABLE batch_pg_array (id INTEGER PRIMARY KEY, name TEXT NOT NULL)"));
        int total = BatchBoundary + 1;
        // 桩 provider 未实现 BulkInsertAsync（报 NotSupportedException）——用多值 INSERT 播种，
        // 每 500 行一条，20K 行约 41 条语句。
        for (int start = 1; start <= total; start += 500)
        {
            int endInclusive = Math.Min(start + 499, total);
            var sb = new System.Text.StringBuilder("INSERT INTO batch_pg_array (id, name) VALUES ");
            for (int i = start; i <= endInclusive; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append('(').Append(i).Append(",'n").Append(i).Append("')");
            }
            await session.ExecuteAsync(Sql(sb.ToString()));
        }

        var keys = new List<object>(total);
        for (long i = 1; i <= total; i++) keys.Add(i);
        List<BatchPgArrayRow> rows = await session.GetByKeyManyAsync<BatchPgArrayRow>(keys);

        await Assert.That(rows.Count).IsEqualTo(total);
        await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
    }

    /// <summary>typed json_each 的整数类型族：short/byte 主键各删两行。
    /// 这些分支只在<b>键类型</b>恰好是该整数类型时执行（<c>AppendOtherTypedJsonKey</c>），
    /// 既有用例只覆盖 long/int/string。</summary>
    [Test]
    public async Task Sqlite_TypedBulkDelete_IntegerKeyFamily_DeletesAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_short (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("CREATE TABLE batch_byte (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_short (id, v) VALUES (1,1),(2,2),(3,3),(4,4),(5,5)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_byte (id, v) VALUES (1,1),(2,2),(3,3),(4,4),(5,5)"));

        await Assert.That(await session.BulkDeleteAsync<BatchShortRow, short>([(short)1, (short)3]))
            .IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchByteRow, byte>([(byte)2, (byte)4]))
            .IsEqualTo(2L);

        // 每表剩余 3 行（删除生效且只删中目标）
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_short"))).IsEqualTo(3L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_byte"))).IsEqualTo(3L);
    }

    /// <summary>typed json_each 的 sbyte/ushort/uint 键：TKey 与实体主键类型不同但同为整数族，
    /// 走 <c>AppendOtherTypedJsonKey</c> 的三条归一分支（此前只有 short/byte 有实体用例）。</summary>
    [Test]
    public async Task Sqlite_TypedBulkDelete_SByteUShortUIntKeys_DeleteRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_key_wide (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_key_wide (id, v) VALUES (1,1),(2,2),(3,3),(4,4),(5,5),(6,6)"));

        await Assert.That(await session.BulkDeleteAsync<BatchKeyWideRow, sbyte>(new List<sbyte> { 1, 2 }))
            .IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchKeyWideRow, ushort>(new List<ushort> { 3, 4 }))
            .IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchKeyWideRow, uint>(new List<uint> { 5, 6 }))
            .IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_key_wide"))).IsEqualTo(0L);
    }

    /// <summary>对象路径（装箱）的 sbyte/ushort/uint 键：<c>AppendJsonKeyValue</c> 的三个整数 case。</summary>
    [Test]
    public async Task Sqlite_ObjectPathBulkDelete_SByteUShortUIntKeys_DeleteRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_obj_key_wide (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_obj_key_wide (id, v) VALUES (1,1),(2,2),(3,3),(4,4),(5,5),(6,6)"));

        await Assert.That(await session.BulkDeleteAsync<BatchObjKeyWideRow>(
            new List<object> { (sbyte)1, (sbyte)2 })).IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchObjKeyWideRow>(
            new List<object> { (ushort)3, (ushort)4 })).IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchObjKeyWideRow>(
            new List<object> { 5u, 6u })).IsEqualTo(2L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_obj_key_wide"))).IsEqualTo(0L);
    }

    /// <summary>对象路径（装箱）的整数类型族：<c>AppendJsonKeyValue</c> 的 short/byte 分支。
    /// <c>IReadOnlyList&lt;object&gt;</c> 直接以装箱整数为键。</summary>
    [Test]
    public async Task Sqlite_ObjectPathBulkDelete_IntegerKeyFamily_DeletesAllRows()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_obj_short (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("CREATE TABLE batch_obj_byte (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_obj_short (id, v) VALUES (1,1),(2,2),(3,3)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_obj_byte (id, v) VALUES (1,1),(2,2),(3,3)"));

        await Assert.That(await session.BulkDeleteAsync<BatchObjShortRow>(
            new List<object> { (short)1, (short)2 })).IsEqualTo(2L);
        await Assert.That(await session.BulkDeleteAsync<BatchObjByteRow>(
            new List<object> { (byte)1, (byte)2 })).IsEqualTo(2L);
    }

    /// <summary>typed 重载的 null 键守卫：引用类型键集合含 null 时抛 ArgumentNullException，
    /// 且事务未提交（行仍在）。</summary>
    [Test]
    public async Task Sqlite_TypedBulkDelete_NullKey_ThrowsBeforeExecution()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_null_key (id TEXT PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_null_key (id, v) VALUES ('a',1),('b',2)"));

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await session.BulkDeleteAsync<BatchNullKeyRow, string>(new List<string> { "a", null! }));

        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_null_key"))).IsEqualTo(2L);
    }

    /// <summary>对象路径的 null 键守卫：<c>BuildJsonKeyArrayText</c> 在构建 JSON 数组时报告
    /// 具体索引，且行不被删除。</summary>
    [Test]
    public async Task Sqlite_ObjectPathBulkDelete_NullKey_ThrowsBeforeExecution()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_obj_null_key (id TEXT PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_obj_null_key (id, v) VALUES ('a',1),('b',2)"));

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await session.BulkDeleteAsync<BatchObjNullKeyRow>(new List<object> { "a", null! }));

        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_obj_null_key"))).IsEqualTo(2L);
    }

    /// <summary>键转换器与键类型 JSON 不等价（long 主键传 string 键）：json_each 形态拒绝并回退
    /// IN（转换器把 "3" 转成 3L 后照常删除）——锁定「不静默删 0 行」的判据（F03）。</summary>
    [Test]
    public async Task Sqlite_TypedBulkDelete_StringKeyForLongPk_FallsBackToInAndDeletes()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE batch_key_mismatch (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO batch_key_mismatch (id, v) VALUES (3,30),(4,40)"));

        long deleted = await session.BulkDeleteAsync<BatchKeyMismatchRow, string>(new List<string> { "3" });

        await Assert.That(deleted).IsEqualTo(1L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM batch_key_mismatch"))).IsEqualTo(1L);
    }
}

[Table("batch_typed_json_each")]
internal sealed partial class BatchTypedJsonEachRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("v")]
    public int V { get; set; }
}

[Table("batch_obj_json_each")]
internal sealed partial class BatchObjJsonEachRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("v")]
    public int V { get; set; }
}

[Table("batch_pg_array")]
internal sealed partial class BatchPgArrayRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";
}

[Table("batch_short")]
internal sealed partial class BatchShortRow
{
    [Key(AutoIncrement = false)] [Column("id")] public short Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_byte")]
internal sealed partial class BatchByteRow
{
    [Key(AutoIncrement = false)] [Column("id")] public byte Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_obj_short")]
internal sealed partial class BatchObjShortRow
{
    [Key(AutoIncrement = false)] [Column("id")] public short Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_obj_byte")]
internal sealed partial class BatchObjByteRow
{
    [Key(AutoIncrement = false)] [Column("id")] public byte Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_null_key")]
internal sealed partial class BatchNullKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public string Id { get; set; } = "";
    [Column("v")] public int V { get; set; }
}

[Table("batch_obj_null_key")]
internal sealed partial class BatchObjNullKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public string Id { get; set; } = "";
    [Column("v")] public int V { get; set; }
}

[Table("batch_key_wide")]
internal sealed partial class BatchKeyWideRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_obj_key_wide")]
internal sealed partial class BatchObjKeyWideRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("batch_key_mismatch")]
internal sealed partial class BatchKeyMismatchRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}
