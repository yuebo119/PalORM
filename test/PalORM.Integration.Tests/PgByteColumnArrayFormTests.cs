using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>G02（2026-12-14，缺陷 18）：PG 的 <c>byte</c> 列在数组形态下必须按 SMALLINT 线类型
/// 承载，而不是 CLR <c>byte[]</c>——Npgsql 对 <c>byte[]</c> 有 bytea 专用句柄，会覆盖显式设置的
/// <c>NpgsqlDbType.Array | Smallint</c>，真库实测报 <c>unnest(bytea) does not exist</c>（42883）。
/// <para><b>锁定点</b>：批量更新的 UNNEST 数组形态（能力探测通过 → 执行路径），含可空
/// <c>byte?</c> 与二进制 <c>byte[]</c> 两列同表——若 <c>byte</c> 元素数组未拓宽为 <c>short</c>，
/// 本用例在第一条 UPDATE 处抛 42883。</para>
/// <para>串行槽：与全库真库测试共享 "ExtBulkTable"（建表竞态）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class PgByteColumnArrayFormTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkUpdate_ByteColumns_UsesSmallintLineType()
    {
        DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS byte_array_form");
            await db.ExecuteAsync(
                $"CREATE TABLE byte_array_form (\"Id\" bigint PRIMARY KEY, \"SmallValue\" smallint NOT NULL, \"NullableSmall\" smallint, \"BlobValue\" bytea)");

            var rows = new List<ByteArrayFormEntity>
            {
                new() { Id = 1, SmallValue = 7, NullableSmall = 8, BlobValue = [0x01, 0x02] },
                new() { Id = 2, SmallValue = 200, NullableSmall = null, BlobValue = [0x03] },
            };
            await Assert.That(await db.BulkInsertAsync(rows)).IsEqualTo(2L);

            rows[0].SmallValue = 11;
            rows[0].NullableSmall = null;
            rows[1].SmallValue = 255;
            rows[1].NullableSmall = 42;
            await Assert.That(await db.BulkUpdateAsync(rows)).IsEqualTo(2L);

            List<ByteArrayFormEntity> back = await db.From<ByteArrayFormEntity>().OrderBy(x => x.Id).ToListAsync();
            await Assert.That(back.Count).IsEqualTo(2);
            await Assert.That(back[0].SmallValue).IsEqualTo((byte)11);
            await Assert.That(back[0].NullableSmall).IsNull();
            await Assert.That(back[0].BlobValue!.Length).IsEqualTo(2);
            await Assert.That(back[0].BlobValue![1]).IsEqualTo((byte)0x02);
            await Assert.That(back[1].SmallValue).IsEqualTo((byte)255);
            await Assert.That(back[1].NullableSmall).IsEqualTo((byte?)42);
            await Assert.That(back[1].BlobValue!.Length).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS byte_array_form");
            await db.DisposeAsync();
        }
    }
}

[Table("byte_array_form")]
internal sealed partial class ByteArrayFormEntity
{
    [Key(AutoIncrement = false)] [Column("Id")] public long Id { get; set; }
    [Column("SmallValue")] public byte SmallValue { get; set; }
    [Column("NullableSmall")] public byte? NullableSmall { get; set; }
    [Column("BlobValue")] public byte[]? BlobValue { get; set; }
}
