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

    /// <summary>C01（2026-12-12 全量重读审计缺陷 5）：回退路径必须转发参数归一回调。
    /// <para><b>修复前红</b>：<c>MultiValueBulkInsert.ExecuteAsync</c> 未把
    /// <c>ctx.NormalizeParameters</c> 传给 <c>ExecuteBatchesAsync</c>，PG 的 DateTime 归一
    /// （Kind=Unspecified → 按 UTC 标记）在 Binary COPY → 多值 INSERT 回退路径上失效：
    /// Npgsql 拒绝把 Kind=Unspecified 的 DateTime 写入 timestamptz（或按本地时区静默偏移，
    /// 取决于驱动版本），本用例两形态都失败。</para>
    /// <para><b>修复后绿</b>：归一在每批执行前生效，读回值与写入的 UTC 时刻逐位一致；
    /// 同批 [Converter] 列（BinaryId→text）照常往返。</para></summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkInsert_FallbackPath_ForwardsParameterNormalization()
    {
        DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS copy_unknown_normalize");
            await db.ExecuteAsync(
                $"CREATE TABLE copy_unknown_normalize (\"Id\" bigint PRIMARY KEY, \"N\" text, \"At\" timestamptz NOT NULL, \"Code\" text NOT NULL)");

            DateTime unspecified = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
            var code1 = new BinaryId(Guid.Parse("11111111-2222-3333-4444-555555555555"));
            var code2 = new BinaryId(Guid.Parse("66666666-7777-8888-9999-000000000000"));
            var rows = new List<CopyUnknownNormalizationEntity>
            {
                // 首行 N = null 触发 Unknown 采样 → 整批回退多值 INSERT
                new() { Id = 1, N = null, At = unspecified, Code = code1 },
                new() { Id = 2, N = 'x', At = unspecified.AddMinutes(1), Code = code2 },
            };
            long affected = await db.BulkInsertAsync(rows);
            await Assert.That(affected).IsEqualTo(2L);

            List<CopyUnknownNormalizationEntity> back = await db
                .From<CopyUnknownNormalizationEntity>().OrderBy(x => x.Id).ToListAsync();
            await Assert.That(back.Count).IsEqualTo(2);
            // 归一语义：Unspecified 按 UTC 标记（DEC-4），读回 Kind=Utc 且时刻不变
            await Assert.That(back[0].At.Kind).IsEqualTo(DateTimeKind.Utc);
            await Assert.That(back[0].At).IsEqualTo(DateTime.SpecifyKind(unspecified, DateTimeKind.Utc));
            await Assert.That(back[1].At).IsEqualTo(DateTime.SpecifyKind(unspecified.AddMinutes(1), DateTimeKind.Utc));
            await Assert.That(back[0].Code).IsEqualTo(code1);
            await Assert.That(back[1].Code).IsEqualTo(code2);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS copy_unknown_normalize");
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

[Table("copy_unknown_normalize")]
internal sealed partial class CopyUnknownNormalizationEntity
{
    [Key(AutoIncrement = false)] [Column("Id")] public long Id { get; set; }
    [Column("N")] public char? N { get; set; }
    [Column("At")] public DateTime At { get; set; }
    [Column("Code")]
    [Converter(typeof(BinaryIdConverter))]
    public BinaryId Code { get; set; }
}
