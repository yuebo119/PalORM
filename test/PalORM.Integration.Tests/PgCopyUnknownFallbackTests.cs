using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>S-02（2026-12-04）：PG Binary COPY 的列类型采样出现 <c>NpgsqlDbType.Unknown</c> 时
/// 整次 BulkInsert 回退参数化多值 INSERT，而不是把 Unknown 交给 <c>PgCopyRowSink</c>
/// （COPY 二进制协议要求每列显式类型，真库会报"无法写入未知类型"）。
/// <para>触发形态：可空 <c>char?</c> 列在首行值为 null——生成器的 <c>DbTypeFor</c> 不覆盖
/// char（无 ADO DbType 对应），binder 对 DBNull 不写显式类型，采样得到 Unknown。
/// 旧实现只跳过缓存、仍用该数组写 COPY；修复后该批走多值 INSERT 并成功落库。
/// SQLite 无法覆盖（COPY 是 PG 专属协议、Unknown 是 Npgsql 类型系统概念）。</para>
/// <para>串行槽：与全库真库测试共享 "ExtBulkTable"（建表竞态）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class PgCopyUnknownFallbackTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkInsert_NullableCharFirstRowNull_FallsBackToMultiValueInsert()
    {
        DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS copy_unknown_fallback");
            await db.ExecuteAsync(
                $"CREATE TABLE copy_unknown_fallback (\"Id\" bigint PRIMARY KEY, \"N\" text)");

            // 首行 N = null（触发 Unknown 采样），次行非 null（证明回退后两行都写入）
            var rows = new List<CopyUnknownFallbackEntity>
            {
                new() { Id = 1, N = null },
                new() { Id = 2, N = '文' },
            };
            long affected = await db.BulkInsertAsync(rows);
            await Assert.That(affected).IsEqualTo(2L);

            List<CopyUnknownFallbackEntity> back = await db
                .From<CopyUnknownFallbackEntity>().OrderBy(x => x.Id).ToListAsync();
            await Assert.That(back.Count).IsEqualTo(2);
            await Assert.That(back[0].N).IsNull();
            await Assert.That(back[1].N).IsEqualTo('文');
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS copy_unknown_fallback");
            await db.DisposeAsync();
        }
    }
}

[Table("copy_unknown_fallback")]
internal sealed partial class CopyUnknownFallbackEntity
{
    [Key(AutoIncrement = false)] [Column("Id")] public long Id { get; set; }
    [Column("N")] public char? N { get; set; }
}
