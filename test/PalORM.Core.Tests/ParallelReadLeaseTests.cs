using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>ARCH-001（2026-09-23）：并行读租约与作用域。
/// <para><b>语义</b>：作用域内只读操作允许并发（各自持独立连接，从作用域局部池取、用完归还）；
/// 写/事务/Bulk 仍走单活动门禁——遇在飞只读租约即拒绝（"只读并行、写与事务串行"的非对称语义）。
/// 作用域外与既有门禁逐位一致。</para>
/// <para>状态级断言全部确定性（无时序依赖）：并发租约获准、独占被拒、上限生效、作用域外回退既有语义。</para></summary>
internal sealed class ParallelReadLeaseTests
{
    [Test]
    public async Task ParallelReadScope_AdmitsConcurrentReadLeases_AndRejectsExclusive()
    {
        var state = new SessionOperationState();
        state.EnterParallelReadScope();

        using SessionOperationState.SessionOperationLease first = state.EnterReadOnly();
        using SessionOperationState.SessionOperationLease second = state.EnterReadOnly();

        // 两个只读租约同时持有 ✓；此时独占操作（写/事务/Bulk）必须被拒绝
        Exception? thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            _ = state.Enter();
            return Task.CompletedTask;
        });
        await Assert.That(thrown!.Message).Contains("active database operation");

        // 只读租约释放后，独占操作恢复可用
        await first.DisposeAsync();
        await second.DisposeAsync();
        using SessionOperationState.SessionOperationLease exclusive = state.Enter();
        state.ExitParallelReadScope();
    }

    [Test]
    public async Task ParallelReadScope_EnforcesLeaseLimit()
    {
        var state = new SessionOperationState();
        state.EnterParallelReadScope();

        var leases = new List<SessionOperationState.SessionOperationLease>();
        for (int i = 0; i < SessionOperationState.MaxParallelReads; i++)
            leases.Add(state.EnterReadOnly());

        Exception? thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            _ = state.EnterReadOnly();
            return Task.CompletedTask;
        });
        await Assert.That(thrown!.Message).Contains("Parallel read lease limit");

        foreach (SessionOperationState.SessionOperationLease lease in leases)
            await lease.DisposeAsync();
        state.ExitParallelReadScope();
    }

    [Test]
    public async Task TransactionFlowEntry_RejectedWhileReadLeaseInFlight()
    {
        // ITM-798（r23 实修锁定）："只读并行、写与事务串行"——事务流开启遇在飞读租约必须拒绝
        var state = new SessionOperationState();
        state.EnterParallelReadScope();
        using SessionOperationState.SessionOperationLease lease = state.EnterReadOnly();

        Exception? thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            _ = state.EnterTransactionFlow();
            return Task.CompletedTask;
        });
        await Assert.That(thrown!.Message).Contains("in-flight parallel read leases");

        // 租约释放后事务流恢复可用
        await lease.DisposeAsync();
        _ = state.EnterTransactionFlow();
        state.ExitParallelReadScope();
    }

    [Test]
    public async Task ParallelReadScope_Handle_DoubleDispose_IsIdempotent()
    {
        // ITM-797④（r23 实修锁定）：作用域句柄重复 Dispose 不多扣深度——原形态双 Dispose
        // 使深度提前归零（外层池被整体提前释放）；幂等后再进作用域仍能正常查询。
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=par_idem_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync($"CREATE TABLE parallel_rows (Id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO parallel_rows (Id, v) VALUES (1, 'a')");

        DataSession<SqliteProvider>.ParallelReadScope scope = session.ForParallelReads();
        await scope.DisposeAsync();
        await scope.DisposeAsync();   // 幂等：第二次为空操作

        await using (session.ForParallelReads())
        {
            List<ParallelRow> rows = await session.From<ParallelRow>().ToListAsync();
            await Assert.That(rows.Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task OutsideScope_ReadOnlyLeaseFallsBackToExclusiveSemantics()
    {
        // 无作用域时 EnterReadOnly 与既有单活动门禁逐位一致（第二次进入被拒绝）
        var state = new SessionOperationState();
        using SessionOperationState.SessionOperationLease first = state.EnterReadOnly();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            _ = state.EnterReadOnly();
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task ParallelReadScope_RejectedWhileTransactionActive()
    {
        // F05 锁定（2026-12-04，P1-01）：并行读作用域与活动事务互斥——先开始事务流再
        // EnterParallelReadScope 必须在入口立即失败（原实现静默建作用域，首个读操作才发现
        // 冲突，且错误信息是泛化的"已有活动操作"）。
        var state = new SessionOperationState();
        _ = state.EnterTransactionFlow();

        Exception? thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            state.EnterParallelReadScope();
            return Task.CompletedTask;
        });
        await Assert.That(thrown!.Message).Contains("parallel read scope while a transaction is active");
    }

    [Test]
    public async Task ReadLease_CountsAsCurrentOperationScope()
    {
        // F06 锁定（2026-12-04，P2-17）：读租约不写 owner——原 IsCurrentOperationScope 只看
        // 单活动操作位，读租约内 DisposeAsync 不走"作用域内释放"拒绝分支，转而进入 slow
        // dispose 等待自己持有的租约排空（必然超时）。纳入读租约后判定为真，Dispose 立即抛。
        var state = new SessionOperationState();
        state.EnterParallelReadScope();

        using SessionOperationState.SessionOperationLease lease = state.EnterReadOnly();
        await Assert.That(state.IsCurrentOperationScope).IsTrue();

        await lease.DisposeAsync();
        await Assert.That(state.IsCurrentOperationScope).IsFalse();
        state.ExitParallelReadScope();
    }

    [Test]
    public async Task ForParallelReads_ConcurrentQueriesOnOneSession_Succeed()
    {
        // 端到端烟测：作用域内并发只读查询各自取得独立连接（未配置读路由时回落主连接串）
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=par_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync($"CREATE TABLE parallel_rows (Id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO parallel_rows (Id, v) VALUES (1, 'a')");

        List<ParallelRow>[] results;
        await using (session.ForParallelReads())
        {
            Task<List<ParallelRow>> first = session.From<ParallelRow>().ToListAsync().AsTask();
            Task<List<ParallelRow>> second = session.From<ParallelRow>().ToListAsync().AsTask();
            Task<List<ParallelRow>> third = session.From<ParallelRow>().ToListAsync().AsTask();
            results = await Task.WhenAll(first, second, third);
        }

        foreach (List<ParallelRow> rows in results)
        {
            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].V).IsEqualTo("a");
        }
        // 作用域退出后的门禁回退由 OutsideScope_ReadOnlyLeaseFallsBackToExclusiveSemantics 确定性覆盖
        // （此处不做重叠断言：SQLite 本地查询太快，无法稳定制造在飞操作）。
    }
    [Test]
    public async Task GetByKeyManyAsync_InParallelReads_ReturnsConnectionToPoolForReuse()
    {
        // F06（2026-12-25）：ReadCommandLease 按值传入子方法时子方法内 MarkHealthy 只作用于栈副本，
        // 调用方 lease 保持 _healthy=false → 归还时把健康连接丢弃。修复后每次调用都把连接还池并复用。
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=par_many_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync(
            $"CREATE TABLE parallel_many_rows (Id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO parallel_many_rows (Id, v) VALUES (1, 'a'), (2, 'b')");

        await using (session.ForParallelReads())
        {
            List<ParallelManyRow> first = await session.GetByKeyManyAsync<ParallelManyRow>(
                new object[] { 1L, 2L });
            int idleAfterFirst = IdleParallelReadCount(session);

            List<ParallelManyRow> second = await session.GetByKeyManyAsync<ParallelManyRow>(
                new object[] { 1L, 2L });
            int idleAfterSecond = IdleParallelReadCount(session);
            int registered = ParallelReadConnectionCount(session);

            await Assert.That(first.Count).IsEqualTo(2);
            await Assert.That(second.Count).IsEqualTo(2);
            await Assert.That(idleAfterFirst).IsEqualTo(1)
                .Because("F06：多键读成功后的连接必须归还并行读池，而非因 lease 副本未标健康被丢弃");
            await Assert.That(idleAfterSecond).IsEqualTo(1)
                .Because("F06：第二次多键读复用同一条池连接，池内空闲数保持 1");
            await Assert.That(registered).IsEqualTo(1)
                .Because("F06：两次多键读不得各自新建物理连接并销毁（池登记总数恒为 1）");
        }
    }

    /// <summary>并行读池内空闲连接数（internal 字段；读取只作断言，不改状态）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011",
        Justification = "只读反射读取并行读池计数做断言，不修改会话状态。")]
    private static int IdleParallelReadCount(DataSession<SqliteProvider> session)
    {
        object? stack = typeof(DataSession<SqliteProvider>)
            .GetField("_idleParallelReadConnections",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(session);
        return stack is System.Collections.ICollection collection ? collection.Count : 0;
    }

    /// <summary>并行读池登记连接总数（internal 字段；只读断言）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011",
        Justification = "只读反射读取并行读池登记做断言，不修改会话状态。")]
    private static int ParallelReadConnectionCount(DataSession<SqliteProvider> session)
    {
        object? connections = typeof(DataSession<SqliteProvider>)
            .GetField("_parallelReadConnections",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(session);
        return connections is System.Collections.ICollection collection ? collection.Count : 0;
    }
}

[Table("parallel_rows")]
internal sealed partial class ParallelRow
{
    [Key] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}

[Table("parallel_many_rows")]
internal sealed partial class ParallelManyRow
{
    [Key] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
