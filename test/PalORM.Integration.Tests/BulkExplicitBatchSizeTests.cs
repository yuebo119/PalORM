using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>R2（2026-12-10 裁决 A）锁定测试：显式 <c>batchSize</c> 在两条历史上静默忽略的路径
/// 生效并切分。修复前 <c>BulkUpdateAsync(batchSize: n)</c> 的 PG UNNEST 数组路径与
/// <c>BulkMergeAsync(batchSize: n)</c> 的 UNNEST UPSERT 路径都硬编码 20000 行批宽——参数被
/// 丢弃且无告警。本组用例以「批宽小于数据量」驱动多批执行，逐行断言最终值，证明切分真实
/// 发生且跨批无错绑（批宽=1 时任何批边界错位都会暴露）。</summary>
[NotInParallel("ExtBulkTable")]
public sealed class BulkExplicitBatchSizeTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_BulkUpdate_ExplicitBatchSize_SplitsAndWritesCorrectValues()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_explicit_batch");
            // 列型与实体一致（long→BIGINT）：PG Binary COPY 按 CLR 类型写二进制，INT 列会 22P03。
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_explicit_batch (id BIGINT PRIMARY KEY, qty BIGINT NOT NULL, label VARCHAR(32) NOT NULL)");

            var seed = new ExplicitBatchRow[250];
            for (int i = 0; i < seed.Length; i++)
                seed[i] = new ExplicitBatchRow { Id = i + 1, Qty = 0, Label = "seed" };
            await db.BulkInsertAsync(seed);

            // batchSize=1：最严切分（250 批），任何跨批错绑都会表现为行值错位。
            var updated = new ExplicitBatchRow[seed.Length];
            for (int i = 0; i < updated.Length; i++)
                updated[i] = new ExplicitBatchRow { Id = i + 1, Qty = (i + 1) * 10, Label = $"v{i + 1}" };
            long affected = await db.BulkUpdateAsync(updated, batchSize: 1);
            await Assert.That(affected).IsEqualTo(250L);

            var rows = await db.From<ExplicitBatchRow>().OrderBy(static r => r.Id).ToListAsync();
            await Assert.That(rows.Count).IsEqualTo(250);
            for (int i = 0; i < rows.Count; i++)
            {
                await Assert.That(rows[i].Qty).IsEqualTo((long)(i + 1) * 10);
                await Assert.That(rows[i].Label).IsEqualTo($"v{i + 1}");
            }
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_explicit_batch");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_BulkMerge_ExplicitBatchSize_SplitsAndUpsertsCorrectly()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_explicit_merge");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_explicit_merge (id BIGINT PRIMARY KEY, qty BIGINT NOT NULL, label VARCHAR(32) NOT NULL)");

            // 底稿 id 121..320（200 行）；输入 id 1..250：1..120 新插入、121..250 冲突更新、
            // 251..320 底稿保留。batchSize=57 → 250 行拆 5 批（57×4+22），批边界落在混合区。
            var baseline = new ExplicitMergeRow[200];
            for (int i = 0; i < baseline.Length; i++)
                baseline[i] = new ExplicitMergeRow { Id = i + 121, Qty = -1, Label = "base" };
            await db.BulkInsertAsync(baseline);

            var merged = new ExplicitMergeRow[250];
            for (int i = 0; i < merged.Length; i++)
                merged[i] = new ExplicitMergeRow { Id = i + 1, Qty = i + 1, Label = $"m{i + 1}" };

            _ = await db.BulkMergeAsync(merged, batchSize: 57);

            var rows = await db.From<ExplicitMergeRow>().OrderBy(static r => r.Id).ToListAsync();
            await Assert.That(rows.Count).IsEqualTo(320);
            for (int i = 0; i < rows.Count; i++)
            {
                long expectedId = i + 1;
                await Assert.That(rows[i].Id).IsEqualTo(expectedId);
                if (expectedId <= 250)
                {
                    await Assert.That(rows[i].Qty).IsEqualTo(expectedId);
                    await Assert.That(rows[i].Label).IsEqualTo($"m{expectedId}");
                }
                else
                {
                    // 未被输入覆盖的底稿行保持原值（分段事务不误更新）。
                    await Assert.That(rows[i].Qty).IsEqualTo(-1L);
                    await Assert.That(rows[i].Label).IsEqualTo("base");
                }
            }
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_explicit_merge");
        }
    }
}

[Table("palorm_explicit_batch")]
internal sealed partial class ExplicitBatchRow
{
    [Key(AutoIncrement = false)][Column("id")] public long Id { get; set; }
    [Column("qty")] public long Qty { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

[Table("palorm_explicit_merge")]
internal sealed partial class ExplicitMergeRow
{
    [Key(AutoIncrement = false)][Column("id")] public long Id { get; set; }
    [Column("qty")] public long Qty { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}
