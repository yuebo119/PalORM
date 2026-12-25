using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Core.Tests.TestSupport.FaultInjection;
using PalORM.MySql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F08（2026-12-25）：超时归一下沉执行内核后的新覆盖面。
/// <para>缺口形态：Insert/Save/QueryAsync/ExecuteAsync 此前不做 D4 解包——驱动把超时包在
/// DbException 内层时原样上抛；MySQL 成功路径越过截止线时未在成功收尾前按失败处理。</para></summary>
[Property("Category", "FaultInjection")]
public sealed class KernelTimeoutNormalizationTests
{
    /// <summary>驱动把超时包在自身异常内层的替身（DbException 不可直接实例化）。</summary>
    private sealed class WrappedDriverTimeoutException : DbException
    {
        public WrappedDriverTimeoutException() { }

        public WrappedDriverTimeoutException(string message) : base(message) { }

        public WrappedDriverTimeoutException(string message, Exception? inner) : base(message, inner) { }
    }

    private static async Task AssertNormalizedAsync(TimeoutException? ex, Exception original)
    {
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
        await Assert.That(ex.InnerException).IsSameReferenceAs(original);
    }

    [Test]
    public async Task InsertAsync_WhenPgDriverTimeoutWrapped_NormalizesToInfrastructureTimeout()
    {
        var boom = new WrappedDriverTimeoutException("driver timeout", new TimeoutException("inner"));
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailOnCommand(1, boom));
        await using DataSession<SqliteProvider> session = created.Session;

        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.InsertAsync(FaultInjectionFixtures.Row("a", 1)));

        await AssertNormalizedAsync(ex, boom);
    }

    [Test]
    public async Task SaveAsync_WhenPgDriverTimeoutWrapped_NormalizesToInfrastructureTimeout()
    {
        var boom = new WrappedDriverTimeoutException("driver timeout", new TimeoutException("inner"));
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailOnCommand(1, boom));
        await using DataSession<SqliteProvider> session = created.Session;

        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.SaveAsync(new FaultRow { Id = 1, Name = "a", Qty = 1 }));

        await AssertNormalizedAsync(ex, boom);
    }

    [Test]
    public async Task QueryAsync_WhenPgDriverTimeoutWrapped_NormalizesToInfrastructureTimeout()
    {
        var boom = new WrappedDriverTimeoutException("driver timeout", new TimeoutException("inner"));
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailOnCommand(1, boom));
        await using DataSession<SqliteProvider> session = created.Session;

        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.QueryAsync<FaultRow>($"SELECT Id, Name, Qty FROM fault_row"));

        await AssertNormalizedAsync(ex, boom);
    }

    [Test]
    public async Task ExecuteAsync_WhenPgDriverTimeoutWrapped_NormalizesToInfrastructureTimeout()
    {
        var boom = new WrappedDriverTimeoutException("driver timeout", new TimeoutException("inner"));
        var created = await FaultInjectionFixtures.CreateAsync(
            keeper => new FaultyConnection(keeper).FailOnCommand(1, boom));
        await using DataSession<SqliteProvider> session = created.Session;

        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.ExecuteAsync($"INSERT INTO fault_row (Name, Qty) VALUES ({"a"}, {1})"));

        await AssertNormalizedAsync(ex, boom);
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "faulty 与 keeper 的所有权随构造移交 session，由 session.DisposeAsync 释放。")]
    public async Task KernelSuccessPastDeadline_MySQL_ReportsOnFailedAndThrowsTimeout()
    {
        // MySQL 方言决定 RequiresElapsedCheck=true；注入 1.2s 延迟越过 1s 命令超时门槛，
        // 驱动正常返回成功后内核 Complete 检查越线 → 按失败走 OnFailed 并抛带标记的 TimeoutException。
        var keeper = new SqliteConnection("Data Source=f08_deadline;Mode=Memory;Cache=Shared");
        await keeper.OpenAsync();
        await using (DbCommand setup = keeper.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE f08_deadline_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
            await setup.ExecuteNonQueryAsync();
        }
        var interceptor = new CountingCommandInterceptor();
        var faulty = new FaultyConnection(keeper).DelayOnCommand(1, TimeSpan.FromMilliseconds(1200));
        await using var session = new DataSession<MySqlProvider>(
            faulty,
            new DbOptions
            {
                ConnectionString = "Data Source=f08_deadline;Mode=Memory;Cache=Shared",
                CommandTimeout = TimeSpan.FromSeconds(1),
                CommandInterceptors = [interceptor],
                MaxRetries = 0,
            },
            [], null);

        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.ExecuteAsync($"INSERT INTO f08_deadline_rows (id, name) VALUES (1, 'a')"));

        await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
        await Assert.That(interceptor.Failed).IsEqualTo(1)
            .Because("越线成功必须按失败收尾：OnFailed 收到归一后的超时异常");
        await Assert.That(interceptor.Executed).IsEqualTo(0)
            .Because("越线成功不得触发 OnExecuted 成功通知");
        await Assert.That(interceptor.LastFailure).IsSameReferenceAs(ex);
    }
}
