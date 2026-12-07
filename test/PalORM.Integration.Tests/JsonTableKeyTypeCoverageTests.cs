using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>T1-diff 补测（2026-12-07）：MySQL <c>JSON_TABLE</c> 的<b>类型化删除入口</b>与
/// <b>键类型负向门控</b>。
/// <para><b>缺口来源</b>：typed 删除入口（<c>BulkDeleteTypedJsonTableAsync</c>）要求
/// <c>IsIdentityPrimaryKey</c>（应用赋值主键），既有删除用例用自增 long 主键实体，
/// 入口整体未被触发；键类型负向分支（Guid / 转换器抛异常 / 转换产出与键不等价）
/// 在对象路径的 <c>TryResolveJsonTableColumnType</c> 里各占一行 return，从未执行。</para>
/// <para><b>等价性断言</b>：负向门控的「回退」不能只看不抛——Guid 键用 IN 形态读回两行，
/// 与直接 SQL 的结果对齐；转换器抛异常的用例断言异常来自转换器本身（而非错误地静默回退）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class JsonTableKeyTypeCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task SeedLongAsync<TProvider>(DataSession<TProvider> db, string table, int count)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(Sql($"DROP TABLE IF EXISTS {table}"));
        await db.ExecuteAsync(Sql($"CREATE TABLE {table} (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
        for (int start = 1; start <= count; start += 500)
        {
            int endInclusive = Math.Min(start + 499, count);
            var sb = new System.Text.StringBuilder($"INSERT INTO {table} (id, label) VALUES ");
            for (int i = start; i <= endInclusive; i++)
            {
                if (i > start) sb.Append(',');
                sb.Append('(').Append(i).Append(",'row").Append(i).Append("')");
            }
            await db.ExecuteAsync(Sql(sb.ToString()));
        }
    }

    /// <summary>typed JSON_TABLE 删除：应用赋值主键实体走 <c>BulkDeleteTypedJsonTableAsync</c>
    /// 的完整内核（键形态解析 → 引擎探测 → 标识符构造 → 单参数删除）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_TypedJsonTableDelete_DeletesAllRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await SeedLongAsync(db, "palorm_jt_typed_del", 500);

            long[] keys = [.. Enumerable.Range(1, 500).Select(static i => (long)i)];
            long affected = await db.BulkDeleteAsync<JsonTypedDeleteRow, long>(keys);

            await Assert.That(affected).IsEqualTo(500L);
            await Assert.That(await db.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM palorm_jt_typed_del")))
                .IsEqualTo(0L);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_typed_del")); }
    }

    /// <summary>Guid 键：JSON_TABLE 的 JSON 值语义不承载 Guid → 回退 IN，两行完整读回。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ObjectPath_GuidKeys_FallBackToInAndReadRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_guid"));
            await db.ExecuteAsync(Sql("CREATE TABLE palorm_jt_guid (id CHAR(36) PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
            Guid g1 = Guid.NewGuid();
            Guid g2 = Guid.NewGuid();
            await db.ExecuteAsync(Sql($"INSERT INTO palorm_jt_guid (id, label) VALUES ('{g1}', 'a')"));
            await db.ExecuteAsync(Sql($"INSERT INTO palorm_jt_guid (id, label) VALUES ('{g2}', 'b')"));

            List<JsonGuidKeyRow> rows = await db.GetByKeyManyAsync<JsonGuidKeyRow>(
                new List<object> { g1, g2 });

            await Assert.That(rows.Count).IsEqualTo(2);
            string[] labels = [.. rows.Select(static r => r.Label).Order()];
            await Assert.That(labels.Length).IsEqualTo(2);
            await Assert.That(labels[0]).IsEqualTo("a");
            await Assert.That(labels[1]).IsEqualTo("b");
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_guid")); }
    }

    /// <summary>long 主键传 string 键：转换器把它转成 long 后与键的 JSON 类型不等价
    /// （<c>"3"</c> vs <c>3</c>）→ 拒绝 JSON_TABLE、回退 IN（转换器在 IN 侧照常生效）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ObjectPath_StringKeyForLongPk_FallsBackToInAndReads()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await SeedLongAsync(db, "palorm_jt_mismatch", 5);

            List<JsonMismatchKeyRow> rows = await db.GetByKeyManyAsync<JsonMismatchKeyRow>(
                new List<object> { "3" });

            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Id).IsEqualTo(3L);
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_mismatch")); }
    }

    /// <summary>转换器抛异常：键形态探测捕获后回退 IN——IN 绑定再次经过转换器时抛出，
    /// 异常类型是转换器自己的 <see cref="InvalidOperationException"/>（不是被吞成空结果）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ObjectPath_ConverterThrows_PropagatesFromBind()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await SeedLongAsync(db, "palorm_jt_conv_throw", 5);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await db.GetByKeyManyAsync<JsonConvThrowRow>(new List<object> { 1L }));
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_conv_throw")); }
    }

    /// <summary>转换器产出 null：键形态探测返回 false（回退 IN）；IN 路径按原始键绑定
    /// （不经过删除键转换器），读取结果与直接比较一致——命中 1 行，不抛。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ObjectPath_ConverterReturnsNull_FallsBackToInAndReadsByRawKey()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_conv_null"));
            await db.ExecuteAsync(Sql("CREATE TABLE palorm_jt_conv_null (id VARCHAR(64) PRIMARY KEY, label VARCHAR(32) NOT NULL)"));
            await db.ExecuteAsync(Sql("INSERT INTO palorm_jt_conv_null (id, label) VALUES ('k1', 'a')"));

            List<JsonConvNullRow> rows = await db.GetByKeyManyAsync<JsonConvNullRow>(
                new List<object> { "k1" });

            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Label).IsEqualTo("a");
        }
        finally { await db.ExecuteAsync(Sql("DROP TABLE IF EXISTS palorm_jt_conv_null")); }
    }
}

[Table("palorm_jt_typed_del")]
internal sealed partial class JsonTypedDeleteRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_jt_guid")]
internal sealed partial class JsonGuidKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public Guid Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_jt_mismatch")]
internal sealed partial class JsonMismatchKeyRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

internal sealed class ThrowingKeyConverter : IValueConverter<long, long>
{
    public long ToProvider(long value) => throw new InvalidOperationException("converter boom (test)");
    public long FromProvider(long value) => value;
}

[Table("palorm_jt_conv_throw")]
internal sealed partial class JsonConvThrowRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    [Converter(typeof(ThrowingKeyConverter))]
    public long Id { get; set; }

    [Column("label")] public string Label { get; set; } = "";
}

internal sealed class NullingKeyConverter : IValueConverter<string, string>
{
    public string ToProvider(string value) => null!;
    public string FromProvider(string value) => value;
}

[Table("palorm_jt_conv_null")]
internal sealed partial class JsonConvNullRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    [Converter(typeof(NullingKeyConverter))]
    public string Id { get; set; } = "";

    [Column("label")] public string Label { get; set; } = "";
}
