using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F09（2026-12-09，P1-07）：GridReader 的失败归类——调用方取消与越界读
/// 不损坏连接（池化读连接归还空闲栈），只有连接故障才丢弃。</summary>
public sealed class GridReaderCancellationTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=palorm_par_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();
        await session.ExecuteAsync(
            $"INSERT INTO grid_cancel_probe (id, v) VALUES ({1L}, {"a"}), ({2L}, {"b"})");
        return session;
    }

    [Test]
    public async Task CancelledRead_KeepsConnectionHealthy()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        int idleInsideScope;
        await using (session.ForParallelReads())
        {
            await using (GridReader grid = await session.QueryMultipleAsync<GridCancelProbe>(
                $"SELECT id, v FROM grid_cancel_probe ORDER BY id"))
            {
                using var cts = new CancellationTokenSource();
                await cts.CancelAsync();
                try
                {
                    _ = await grid.ReadAsync<GridCancelProbe>(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // 预期：用户取消
                }
            }   // GridReader.DisposeAsync → 连接按健康状态归还并行池（作用域内可见）
            idleInsideScope = IdleParallelReadCount(session);
        }

        // 修复前：取消被当作连接不健康 → 连接被丢弃（池内 0 条）
        await Assert.That(idleInsideScope).IsEqualTo(1);
    }

    [Test]
    public async Task OutOfRangeRead_KeepsConnectionHealthy()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        int idleInsideScope;
        await using (session.ForParallelReads())
        {
            await using (GridReader grid = await session.QueryMultipleAsync<GridCancelProbe>(
                $"SELECT id, v FROM grid_cancel_probe ORDER BY id"))
            {
                _ = await grid.ReadAsync<GridCancelProbe>();
                // 第二次读：没有更多结果集 —— 调用方错误，不损坏连接
                try { _ = await grid.ReadAsync<GridCancelProbe>(); }
                catch (InvalidOperationException) { /* 预期：越界读 */ }
            }
            idleInsideScope = IdleParallelReadCount(session);
        }

        await Assert.That(idleInsideScope).IsEqualTo(1);
    }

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
}

[Table("grid_cancel_probe")]
public sealed class GridCancelProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
