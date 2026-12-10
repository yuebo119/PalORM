namespace PalORM.Core.Tests;

/// <summary>M3（2026-12-10）：键集分批常量的语义独立性锁定。
/// <see cref="SqlLimits.KeySetBatchMaxRows"/>（20_000，IN 形态键集分批）与
/// <see cref="SqlLimits.MaxRowsPerBatch"/>（5000，多语句批量写入）及 UNNEST 数组形态的
/// 批宽是三个不同概念——曾有计划让键集分批直接引用 Unnest 常量，被否（语义不同，
/// 未来调一个会误伤另一个）。反向验证：把 KeySetBatchMaxRows 改为 10000，
/// 本文件与 BulkBatchCapacityTests 必须变红。</summary>
public sealed class KeySetBatchConstantTests
{
    [Test]
    public async Task KeySetBatchMaxRows_KeepsEstablishedValue()
    {
        int actual = SqlLimits.KeySetBatchMaxRows;
        await Assert.That(actual).IsEqualTo(20_000);
    }

    [Test]
    public async Task KeySetBatchMaxRows_IsDistinctFromWriteBatchLimit()
    {
        // 若两者相等，说明有人把它们合并了——语义独立性丢失，此断言会红
        int keySetLimit = SqlLimits.KeySetBatchMaxRows;
        int writeLimit = SqlLimits.MaxRowsPerBatch;
        await Assert.That(keySetLimit).IsNotEqualTo(writeLimit);
    }
}
