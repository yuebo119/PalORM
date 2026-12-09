using System.Diagnostics;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F04（2026-12-09，P1-02）：命令级拦截器与观测的完成契约——
/// OnExecuting/OnExecuted 抛异常时观测不得悬挂、已成功命令不得收到 OnFailed。</summary>
public sealed class InterceptorFailureTests
{
    /// <summary>OnExecuted 必抛，OnFailed 计数（验证已成功命令不误报）。</summary>
    private sealed class ExecutedThrowsInterceptor : ICommandInterceptor
    {
        public int ExecutedCalls;
        public int FailedCalls;
        /// <summary>验证查询本身也不应被拦截器阻断——断言数据写入前先关闭抛出。</summary>
        public bool ThrowOnExecuted = true;

        public void OnExecuting(in CommandContext context) { }

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
            ExecutedCalls++;
            if (ThrowOnExecuted)
                throw new InvalidOperationException("interceptor-on-executed-boom");
        }

        public void OnFailed(in CommandContext context, Exception exception) => FailedCalls++;
    }

    /// <summary>OnExecuting 必抛（验证命令未执行、观测收尾为 error、OnFailed 配对）。</summary>
    private sealed class ExecutingThrowsInterceptor : ICommandInterceptor
    {
        public int ExecutedCalls;
        public int FailedCalls;
        /// <summary>验证查询本身也不应被拦截器阻断——断言数据未写入前先关闭抛出。</summary>
        public bool ThrowOnExecuting = true;

        public void OnExecuting(in CommandContext context)
        {
            if (ThrowOnExecuting)
                throw new InvalidOperationException("interceptor-on-executing-boom");
        }

        public void OnExecuted(in CommandContext context, in CommandResult result) => ExecutedCalls++;

        public void OnFailed(in CommandContext context, Exception exception) => FailedCalls++;
    }

    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync(
        ICommandInterceptor interceptor)
    {
        var options = new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            CommandInterceptors = [interceptor],
        };
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(options);
        await session.MigrateAsync();
        return session;
    }

    [Test]
    public async Task OnExecutedThrows_SuccessfulCommand_DoesNotReceiveOnFailed()
    {
        var probe = new ExecutedThrowsInterceptor();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(probe);

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            session.ExecuteAsync($"INSERT INTO interceptor_failure_probe (id, v) VALUES ({1L}, {"a"})")
                .AsTask().GetAwaiter().GetResult());

        await Assert.That(thrown.Message).IsEqualTo("interceptor-on-executed-boom");
        await Assert.That(probe.ExecutedCalls).IsEqualTo(1);
        // 命令已成功：不得误报 OnFailed（修复前会落进执行异常 catch）
        await Assert.That(probe.FailedCalls).IsEqualTo(0);
        // 数据确实写入（先关闭抛出，验证查询本身不被拦截器阻断）
        probe.ThrowOnExecuted = false;
        long rows = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM interceptor_failure_probe");
        await Assert.That(rows).IsEqualTo(1L);
    }

    [Test]
    public async Task OnExecutingThrows_CommandNotExecuted_ObservationCompleted()
    {
        var probe = new ExecutingThrowsInterceptor();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(probe);

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            session.ExecuteAsync($"INSERT INTO interceptor_failure_probe (id, v) VALUES ({2L}, {"b"})")
                .AsTask().GetAwaiter().GetResult());

        await Assert.That(thrown.Message).IsEqualTo("interceptor-on-executing-boom");
        await Assert.That(probe.ExecutedCalls).IsEqualTo(0);
        // OnExecuting 抛异常使命令失败（契约）——OnFailed 配对触发
        await Assert.That(probe.FailedCalls).IsGreaterThanOrEqualTo(1);
        // 验证表内 0 行（先关闭抛出）
        probe.ThrowOnExecuting = false;
        long rows = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM interceptor_failure_probe");
        await Assert.That(rows).IsEqualTo(0L);
    }

    [Test]
    public async Task OnExecutedThrows_ReadPath_ActivityIsDisposed()
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == PalORMMetrics.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var probe = new ExecutedThrowsInterceptor();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(probe);

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            session.From<InterceptorFailureProbe>().WithTracing().ToListAsync()
                .AsTask().GetAwaiter().GetResult());
        await Assert.That(thrown.Message).IsEqualTo("interceptor-on-executed-boom");

        // 观测先收尾（success）再通知 OnExecuted——Activity 不得悬挂（Stopped 必须发生）
        await Assert.That(stopped.Count).IsGreaterThanOrEqualTo(1);
    }
}

[Table("interceptor_failure_probe")]
public sealed class InterceptorFailureProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
