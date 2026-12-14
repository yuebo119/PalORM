using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>F13/F15（2026-12-09）：类型化数组删除的键边界——null 键明确拒绝（F13）、
/// 等同性判据用元素类型精确比较（F15，数组协变下 `probe is TKey[]` 对 TKey=object 恒真）。</summary>
[NotInParallel("ExtBulkTable")]
public sealed class BulkTypedKeyGuardTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_TypedStringKeys_WithNullElement_ThrowsArgumentNull()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            // 注意：DDL 表名必须是字面量——FormattableString 的洞会被参数化（DROP TABLE $1 语法错）
            await db.ExecuteAsync($"DROP TABLE IF EXISTS typed_string_key_probe CASCADE");
            await TestDb.ExecuteDdlAsync(db,
                "CREATE TABLE typed_string_key_probe (id TEXT PRIMARY KEY, v TEXT NOT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO typed_string_key_probe (id, v) VALUES ({"a"}, {"1"}), ({"b"}, {"2"})");

            var thrown = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await db.BulkDeleteAsync<StringKeyProbe, string>(["a", null!]));

            await Assert.That(thrown!.ParamName).IsEqualTo("keys");
            // 明确拒绝而非静默少删：两行都还在
            long remaining = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM typed_string_key_probe");
            await Assert.That(remaining).IsEqualTo(2L);
        }
        finally { await db.ExecuteAsync($"DROP TABLE IF EXISTS typed_string_key_probe CASCADE"); }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_ObjectTypedKeys_FallBackToObjectPath()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS typed_object_key_probe CASCADE");
            await TestDb.ExecuteDdlAsync(db,
                "CREATE TABLE typed_object_key_probe (id BIGINT PRIMARY KEY, v TEXT NOT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO typed_object_key_probe (id, v) VALUES ({1L}, {"1"}), ({2L}, {"2"}), ({3L}, {"3"})");

            // TKey=object：数组协变下 typed 探针旧判据误放行（long[] is object[]）→ 修复后
            // 回退对象路径，删除仍正确
            long deleted = await db.BulkDeleteAsync<LongKeyProbe, object>([1L, 2L]);

            await Assert.That(deleted).IsEqualTo(2L);
            long remaining = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM typed_object_key_probe");
            await Assert.That(remaining).IsEqualTo(1L);
        }
        finally { await db.ExecuteAsync($"DROP TABLE IF EXISTS typed_object_key_probe CASCADE"); }
    }
}

[Table("typed_string_key_probe")]
public sealed class StringKeyProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public string Id { get; set; } = "";
    [Column("v")] public string V { get; set; } = "";
}

[Table("typed_object_key_probe")]
public sealed class LongKeyProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
