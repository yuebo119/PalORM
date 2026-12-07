using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>T1-diff 补测（2026-12-07）：typed 快路径（PG <c>= ANY(数组)</c> / MySQL
/// <c>JSON_TABLE</c>）与分批边界的真库锁定。
/// <para><b>缺口来源</b>：既有真库用例全部走对象重载（<c>IReadOnlyList&lt;object&gt;</c>），
/// 泛型 <c>GetByKeyManyAsync&lt;T, TKey&gt;</c> 的 typed Entry/Core 与 &gt;20000 键分批循环
/// 从未在真驱动上执行（Core.Tests 的 SQLite 桩只覆盖 json_each 家族）。</para>
/// <para><b>断言什么</b>：①类型化键路径结果完整（跨批不重不漏）；②MySQL 字符串键走
/// TEXT COLUMNS 形态；③空键/含 null 键的守卫次序（先校验再短路/抛 <see cref="ArgumentNullException"/>）。
/// 语句形态断言由 <c>MySqlJsonTableKeySetTests</c> 的 SQL 捕获器负责，本文件不重复。</para>
/// <para><b>分批规模</b>：单批上限 20000，用 20001 键跨两批；种子用多值 INSERT（逐行播种
/// 会产生 20K 往返，测试耗时不可接受）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class TypedFastPathCoverageTests
{
    private const int BatchBoundary = 20_000;

    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task SeedPostgreSqlAsync<TProvider>(DataSession<TProvider> db, string table, int count)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(Sql($"DROP TABLE IF EXISTS {table} CASCADE"));
        await db.ExecuteAsync(Sql($"CREATE TABLE {table} (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
        // generate_series 单语句播种（PG 专属语法，MySQL 侧用多值 INSERT）
        await db.ExecuteAsync(Sql(
            $"INSERT INTO {table} (id, label) SELECT g, 'row' || g FROM generate_series(1, {count}) g"));
    }

    private static async Task SeedMySqlAsync<TProvider>(DataSession<TProvider> db, string table, int count)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(Sql($"DROP TABLE IF EXISTS {table}"));
        await db.ExecuteAsync(Sql($"CREATE TABLE {table} (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
        for (int start = 1; start <= count; start += 1000)
        {
            int endInclusive = Math.Min(start + 999, count);
            var sb = new System.Text.StringBuilder($"INSERT INTO {table} (id, label) VALUES ");
            for (int i = start; i <= endInclusive; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append('(').Append(i).Append(",'row").Append(i).Append("')");
            }
            await db.ExecuteAsync(Sql(sb.ToString()));
        }
    }

    private static long[] Keys(int from, int to)
        => [.. Enumerable.Range(from, to - from + 1).Select(static i => (long)i)];

    /// <summary>PG typed 数组单批：泛型重载直达 <c>GetByKeyManyTypedPgArrayEntryAsync</c>
    /// → Core（单批 ≤ 20000）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_TypedKeyArray_SingleBatch_ReturnsAllRows()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        try
        {
            await SeedPostgreSqlAsync(db, "palorm_typed_pg_single", 2000);

            List<TypedPgSingleRow> rows = await db.GetByKeyManyAsync<TypedPgSingleRow, long>(Keys(1, 2000));

            await Assert.That(rows.Count).IsEqualTo(2000);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(2000);
            await Assert.That(rows.All(static r => r.Label == "row" + r.Id)).IsTrue();
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_pg_single CASCADE")); }
    }

    /// <summary>PG typed 数组分批：20001 键跨两批（20000 + 1），断言并集完整。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_TypedKeyArray_OverBatchBoundary_ReturnsAllRows()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        try
        {
            int total = BatchBoundary + 1;
            await SeedPostgreSqlAsync(db, "palorm_typed_pg_batch", total);

            List<TypedPgBatchRow> rows = await db.GetByKeyManyAsync<TypedPgBatchRow, long>(Keys(1, total));

            await Assert.That(rows.Count).IsEqualTo(total);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_pg_batch CASCADE")); }
    }

    /// <summary>MySQL typed JSON_TABLE 单批：泛型重载直达 <c>GetByKeyManyTypedJsonTableEntryAsync</c>
    /// → Core（单批 ≤ 20000）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_TypedJsonTable_SingleBatch_ReturnsAllRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await SeedMySqlAsync(db, "palorm_typed_my_single", 2000);

            List<TypedMySingleRow> rows = await db.GetByKeyManyAsync<TypedMySingleRow, long>(Keys(1, 2000));

            await Assert.That(rows.Count).IsEqualTo(2000);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(2000);
            await Assert.That(rows.All(static r => r.Label == "row" + r.Id)).IsTrue();
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_my_single")); }
    }

    /// <summary>MySQL typed JSON_TABLE 分批：20001 键跨两批（20000 + 1），断言并集完整。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_TypedJsonTable_OverBatchBoundary_ReturnsAllRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            int total = BatchBoundary + 1;
            await SeedMySqlAsync(db, "palorm_typed_my_batch", total);

            List<TypedMyBatchRow> rows = await db.GetByKeyManyAsync<TypedMyBatchRow, long>(Keys(1, total));

            await Assert.That(rows.Count).IsEqualTo(total);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_my_batch")); }
    }

    /// <summary>MySQL typed JSON_TABLE 字符串键：走 TEXT COLUMNS 形态（VARCHAR 会截断长键），
    /// 覆盖 typed 键类型解析的字符串分支。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_TypedJsonTable_StringKeys_ReturnsAllRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_my_str"));
            await db.ExecuteAsync(Sql(
                "CREATE TABLE palorm_typed_my_str (id VARCHAR(64) PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
            for (int i = 1; i <= 200; i++)
                await db.ExecuteAsync(Sql($"INSERT INTO palorm_typed_my_str (id, label) VALUES ('k{i}', 'row{i}')"));

            var keys = new List<string>(200);
            for (int i = 1; i <= 200; i++) keys.Add("k" + i);
            List<TypedMyStringRow> rows = await db.GetByKeyManyAsync<TypedMyStringRow, string>(keys);

            await Assert.That(rows.Count).IsEqualTo(200);
            await Assert.That(rows.All(static r => r.Label == "row" + r.Id["k".Length..])).IsTrue();
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_my_str")); }
    }

    /// <summary>MySQL 对象路径的 JSON_TABLE 分批：对象重载 &gt;20000 键（typed 分派对
    /// <c>IReadOnlyList&lt;object&gt;</c> 不适用），断言跨批并集完整。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ObjectPathJsonTable_OverBatchBoundary_ReturnsAllRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            int total = BatchBoundary + 1;
            await SeedMySqlAsync(db, "palorm_obj_my_batch", total);

            var keys = new List<object>(total);
            for (long i = 1; i <= total; i++) keys.Add(i);
            List<TypedMyObjBatchRow> rows = await db.GetByKeyManyAsync<TypedMyObjBatchRow>(keys);

            await Assert.That(rows.Count).IsEqualTo(total);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(total);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_obj_my_batch")); }
    }

    /// <summary>空键集合：两个重载都返回空列表且不发 SQL（真库侧以「不抛、行数 0」达成契约）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_EmptyKeys_BothOverloads_ReturnEmpty()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        try
        {
            await SeedPostgreSqlAsync(db, "palorm_typed_pg_empty", 5);

            List<TypedPgEmptyRow> typed = await db.GetByKeyManyAsync<TypedPgEmptyRow, long>([]);
            List<TypedPgEmptyRow> boxed = await db.GetByKeyManyAsync<TypedPgEmptyRow>(Array.Empty<object>());

            await Assert.That(typed.Count).IsEqualTo(0);
            await Assert.That(boxed.Count).IsEqualTo(0);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_pg_empty CASCADE")); }
    }

    /// <summary>含 null 的键集合：对象重载在入口抛 <see cref="ArgumentNullException"/>；
    /// typed 引用类型键同样被守卫拒绝（错误信息带索引）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_NullKeys_BothOverloads_ThrowArgumentNull()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await SeedMySqlAsync(db, "palorm_typed_my_null", 5);

            await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await db.GetByKeyManyAsync<TypedMyNullRow>(new List<object> { 1L, null! }));
            await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await db.GetByKeyManyAsync<TypedMyStringNullRow, string>(new List<string> { "a", null! }));
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_typed_my_null")); }
    }
}

[Table("palorm_typed_pg_single")]
internal sealed partial class TypedPgSingleRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_pg_batch")]
internal sealed partial class TypedPgBatchRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_pg_empty")]
internal sealed partial class TypedPgEmptyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_my_single")]
internal sealed partial class TypedMySingleRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_my_batch")]
internal sealed partial class TypedMyBatchRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_my_str")]
internal sealed partial class TypedMyStringRow
{
    [Key(AutoIncrement = false)] [Column("id")] public string Id { get; set; } = "";
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_obj_my_batch")]
internal sealed partial class TypedMyObjBatchRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_my_null")]
internal sealed partial class TypedMyNullRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_typed_my_strnull")]
internal sealed partial class TypedMyStringNullRow
{
    // 独立表名（不建表）：入口守卫在发 SQL 前就抛，实体只需要有效映射。
    [Key(AutoIncrement = false)] [Column("id")] public string Id { get; set; } = "";
    [Column("label")] public string Label { get; set; } = "";
}
