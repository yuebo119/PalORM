using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目审计 A10：<c>UseTransaction</c> 的<b>归属与并发守卫</b>。
/// <para><b>为什么必须覆盖</b>：外部事务设入是数据完整性入口。错误连接的事务被接受会让写
/// 脱离预期事务（静默自动提交）；活动操作期间切换事务会与在飞命令竞态。两处拒绝是唯一防线。</para></summary>
internal sealed class UseTransactionGuardTests
{
    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Primary, SqliteConnection Other)> CreateAsync()
    {
        var primary = new SqliteConnection("Data Source=memory_primary;Mode=Memory;Cache=Shared");
        await primary.OpenAsync();
        var other = new SqliteConnection("Data Source=:memory:");
        await other.OpenAsync();
        var session = new DataSession<SqliteProvider>(primary, new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
        }, [], null);
        return (session, primary, other);
    }

    /// <summary>事务不属于会话主连接：拒绝并说明归属。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "连接在用例内显式释放；事务随连接释放")]
    public async Task UseTransaction_ForeignConnection_Throws()
    {
        (DataSession<SqliteProvider> session, SqliteConnection primary, SqliteConnection other) = await CreateAsync();
        await using (session)
        await using (primary)
        await using (other)
        {
            DbTransaction foreign = await other.BeginTransactionAsync();

            Exception? ex = await Assert.ThrowsAsync<ArgumentException>(
                () => Task.FromResult(session.UseTransaction(foreign)));

            await Assert.That(ex!.Message).Contains("primary connection");
        }
    }

    /// <summary>事务流进行中切换事务：拒绝（与在飞操作同一门禁）。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "连接在用例内显式释放")]
    public async Task UseTransaction_DuringTransactionFlow_Throws()
    {
        (DataSession<SqliteProvider> session, SqliteConnection primary, SqliteConnection other) = await CreateAsync();
        await using (session)
        await using (primary)
        await using (other)
        {
            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await session.WithTransaction(async ct =>
                {
                    session.UseTransaction(null);
                    await Task.CompletedTask;
                    return true;
                }, ct: CancellationToken.None));

            await Assert.That(ex!.Message).Contains("active database operation or transaction flow");
        }
    }

    /// <summary>活动读租约进行中切换事务：拒绝（读连接可能仍在事务外执行）。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "连接在用例内显式释放")]
    public async Task UseTransaction_DuringActiveReadLease_Throws()
    {
        (DataSession<SqliteProvider> session, SqliteConnection primary, SqliteConnection other) = await CreateAsync();
        await using (session)
        await using (primary)
        await using (other)
        {
            using SessionOperationState.SessionOperationLease lease = session.EnterReadOnly();

            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Task.FromResult(session.UseTransaction(null)));

            await Assert.That(ex!.Message).Contains("active database operation");
        }
    }
}
