namespace PalORM.Core.Tests;

/// <summary>S05（2026-12-10）：批宽单一真源的守卫锁定测试。
/// 修复面：单行参数数超过方言参数上限时原实现 <c>Math.Max(1, …)</c> 强推 1 行，仍生成超协议
/// 上限的语句（Release 无检查，失败点落到协议层）。本测试锁定「显式拒绝 + 正常切分 + 租户扣减」
/// 三条判据；修复前超宽用例以 NullReference/协议异常结束而非 InvalidOperationException。</summary>
public sealed class BatchPlanGuardTests
{
    [Test]
    public async Task RowsPerStatement_NormalShapes_SplitByParameterLimit()
    {
        // SQLite 999 参数：每行 2 参数无租户 → 499 行；带 1 个租户参数 → 499（998/2）。
        await Assert.That(BatchPlan.RowsPerStatement(SqlDialect.Sqlite, tenantParams: 0, parametersPerRow: 2, rowCap: 5000))
            .IsEqualTo(499);
        await Assert.That(BatchPlan.RowsPerStatement(SqlDialect.Sqlite, tenantParams: 1, parametersPerRow: 2, rowCap: 5000))
            .IsEqualTo(499);
        // 行数上限更紧时取行数（PG 参数上限 65535，每行 10 参数 → 6000+ 行，但 rowCap=5000）。
        await Assert.That(BatchPlan.RowsPerStatement(SqlDialect.PostgreSql, tenantParams: 1, parametersPerRow: 10, rowCap: 5000))
            .IsEqualTo(5000);
    }

    [Test]
    public async Task RowsPerStatement_ExactFit_YieldsOneRow()
    {
        // 每行参数恰好等于上限 → 1 行合法（守卫判据是严格大于）。
        await Assert.That(BatchPlan.RowsPerStatement(SqlDialect.Sqlite, tenantParams: 0, parametersPerRow: 999, rowCap: 5000))
            .IsEqualTo(1);
    }

    [Test]
    public async Task RowsPerStatement_RowWiderThanDialectLimit_Throws()
    {
        // 每行 1000 参数 > SQLite 999：任何切分都超协议上限，必须显式拒绝。
        await Assert.That(() => BatchPlan.RowsPerStatement(SqlDialect.Sqlite, tenantParams: 0, parametersPerRow: 1000, rowCap: 5000))
            .Throws<InvalidOperationException>()
            .Because("超宽实体在协议层才失败无法归因，须在计划层拒绝");
        // 租户参数挤占后同样应触发。
        await Assert.That(() => BatchPlan.RowsPerStatement(SqlDialect.Sqlite, tenantParams: 1, parametersPerRow: 999, rowCap: 5000))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RowsPerStatement_NonPositiveInputs_ThrowArgumentOutOfRange()
    {
        await Assert.That(() => BatchPlan.RowsPerStatement(SqlDialect.Sqlite, 0, parametersPerRow: 0, rowCap: 5000))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => BatchPlan.RowsPerStatement(SqlDialect.Sqlite, 0, parametersPerRow: 1, rowCap: 0))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Clamp_ExplicitValueOnlyTightens()
    {
        await Assert.That(BatchPlan.Clamp(computed: 499, requested: 0)).IsEqualTo(499);
        await Assert.That(BatchPlan.Clamp(computed: 499, requested: 100)).IsEqualTo(100);
        await Assert.That(BatchPlan.Clamp(computed: 499, requested: 1000)).IsEqualTo(499);
    }
}
