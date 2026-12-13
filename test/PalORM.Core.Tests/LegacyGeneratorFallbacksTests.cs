using Microsoft.Extensions.Logging.Abstractions;

namespace PalORM.Core.Tests;

/// <summary>B06（2026-12-12）过渡期告警通道的语义锁定：命中计数累计、成员去重、
/// 带日志通道记录不抛异常。进程级静态态，用例串行。</summary>
[NotInParallel]
public sealed class LegacyGeneratorFallbacksTests
{
    [Test]
    public async Task Record_AccumulatesCountAndCountsDistinctMembers()
    {
        LegacyGeneratorFallbacks.ResetForTests();
        LegacyGeneratorFallbacks.Record("BindInsertValues");
        LegacyGeneratorFallbacks.Record("BindInsertValues");
        LegacyGeneratorFallbacks.Record("ConvertDeleteKey");

        await Assert.That(LegacyGeneratorFallbacks.TotalCount).IsEqualTo(3)
            .Because("每次命中都累计");
        await Assert.That(LegacyGeneratorFallbacks.DistinctMemberCount).IsEqualTo(2)
            .Because("同一成员只记一次去重");
    }

    [Test]
    public async Task Record_WithLogger_RecordsWithoutThrowing()
    {
        LegacyGeneratorFallbacks.ResetForTests();
        LegacyGeneratorFallbacks.Record("InitInsertParameters", NullLogger.Instance);

        await Assert.That(LegacyGeneratorFallbacks.TotalCount).IsEqualTo(1);
    }
}
