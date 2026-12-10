using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F08（2026-12-09，P1-06）：编译计划的释放边界——
/// ① 会话真实释放兜底清理调用方遗忘 Dispose 的计划；
/// ② Dispose 走配置门禁，与活动操作互斥（不得释放飞行中的命令）。</summary>
public sealed class CompiledQueryConcurrencyTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.MigrateAsync();
        return session;
    }

    [Test]
    public async Task SessionDispose_ReleasesLeakedPlan()
    {
        DataSession<SqliteProvider> session = await CreateSessionAsync();
        CompiledQuery<CompiledProbe, SqliteProvider> plan =
            session.Compile<CompiledProbe>($"SELECT id, v FROM compiled_probe");
        try
        {
            // 不显式 Dispose——会话真实释放必须兜底清理（原实现静默泄漏命令）
            await session.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => { _ = await plan.ExecuteAsync(); });
        }
        finally
        {
            plan.Dispose();
        }
    }

    [Test]
    public async Task PlanDispose_DuringActiveOperation_IsRejectedByGate()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        CompiledQuery<CompiledProbe, SqliteProvider> plan =
            session.Compile<CompiledProbe>($"SELECT id, v FROM compiled_probe");

        // 手动持有读租约（模拟飞行中的执行）——配置门禁必须拒绝释放
        SessionOperationState.SessionOperationLease lease =
            session.OperationStateForTests.EnterReadOnly();
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => plan.Dispose());
            await Assert.That(thrown.Message).Contains("active database operation");
        }
        finally
        {
            await lease.DisposeAsync();
        }

        // 租约释放后计划仍可正常释放（拒绝不等于污染）
        plan.Dispose();
    }
}

[Table("compiled_probe")]
public sealed class CompiledProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
