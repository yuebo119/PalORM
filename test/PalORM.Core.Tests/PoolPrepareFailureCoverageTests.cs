using Microsoft.Extensions.Logging;
using PalORM.Core.Tests.TestSupport.FaultInjection;

namespace PalORM.Core.Tests;

/// <summary>全项目审计 A8：池租出的<b>准备失败</b>路径（L-6）。
/// <para><b>为什么必须覆盖</b>：租出准备（连接复位/Provider 初始化）失败时，会话已从空闲队列
/// 弹出——不销毁并换新会让它脱离池管理，或把坏连接交给下一个调用方。</para>
/// <para><b>手法</b>：RebuildTestProvider 的第 N 次 InitializeConnectionAsync 注入同步抛
/// 与 faulted Task 两种形态（前者即 L-6 实修的同步路径）。</para></summary>
[NotInParallel("RebuildFixtures")]   // 共享静态注入计数
internal sealed class PoolPrepareFailureCoverageTests
{
    private static DbOptions Options() => new()
    {
        ConnectionString = $"Data Source=poolprep_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
    };

    /// <summary>同步抛（L-6 形态）：销毁该会话并换新，RentAsync 成功返回可用会话。</summary>
    [Test]
    public async Task Rent_PrepareThrowsSynchronously_DestroysAndReplaces()
    {
        RebuildTestProvider.Reset();
        await using var pool = DataSessionPool<RebuildTestProvider>.Create(Options(), maxIdleSize: 4);

        DataSession<RebuildTestProvider> first = await pool.RentAsync();   // init #1 成功
        await first.DisposeAsync();                                        // 归还入池
        RebuildTestProvider.FailInitialize(syncOrdinal: RebuildTestProvider._initializeCalls + 1);

        DataSession<RebuildTestProvider> second = await pool.RentAsync();  // init #2 同步抛 → 换新（init #3）

        long value = await second.ScalarAsync<long>($"SELECT 42");
        await second.DisposeAsync();
        await Assert.That(value).IsEqualTo(42L);
    }

    /// <summary>faulted Task（异步失败形态）：同一销毁重建路径。</summary>
    [Test]
    public async Task Rent_PrepareFaultsAsynchronously_DestroysAndReplaces()
    {
        RebuildTestProvider.Reset();
        await using var pool = DataSessionPool<RebuildTestProvider>.Create(Options(), maxIdleSize: 4);

        DataSession<RebuildTestProvider> first = await pool.RentAsync();
        await first.DisposeAsync();
        RebuildTestProvider.FailInitialize(asyncOrdinal: RebuildTestProvider._initializeCalls + 1);

        DataSession<RebuildTestProvider> second = await pool.RentAsync();

        long value = await second.ScalarAsync<long>($"SELECT 7");
        await second.DisposeAsync();
        await Assert.That(value).IsEqualTo(7L);
    }

    /// <summary>F10（2026-12-25）：准备失败后的清理失败（TearDownFromPoolAsync 抛）必须经
    /// LogCleanupFailed 记录——原 RentAfterPrepareFailureAsync 的 catch 静默吞掉，与
    /// FinishRentedPrepareAsync 的 C12 裁决不对称。</summary>
    [Test]
    public async Task Rent_PrepareFailure_CleanupFailure_LogsWarning()
    {
        RebuildTestProvider.Reset();
        var loggerFactory = new PoolCapturingLoggerFactory();
        DbOptions options = Options() with { LoggerFactory = loggerFactory };
        await using var pool = DataSessionPool<RebuildTestProvider>.Create(options, maxIdleSize: 4);

        DataSession<RebuildTestProvider> first = await pool.RentAsync();
        await first.DisposeAsync();
        RebuildTestProvider.FailInitialize(syncOrdinal: RebuildTestProvider._initializeCalls + 1);
        RebuildTestProvider.FailCleanup(new InvalidOperationException("pool cleanup boom (test)"));

        DataSession<RebuildTestProvider> second = await pool.RentAsync();
        RebuildTestProvider.FailCleanup(null);

        long value = await second.ScalarAsync<long>($"SELECT 42");
        await second.DisposeAsync();
        await Assert.That(value).IsEqualTo(42L);
        await Assert.That(loggerFactory.Messages.Any(
            static message => message.Contains("DataSessionPool cleanup failed", StringComparison.Ordinal))).IsTrue()
            .Because("F10：池清理失败不得静默（LogCleanupFailed 记录 Warning）");
    }

    private sealed class PoolCapturingLoggerFactory : ILoggerFactory
    {
        public List<string> Messages { get; } = [];

        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => new PoolCapturingLogger(Messages);

        public void Dispose() { }
    }

    private sealed class PoolCapturingLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => messages.Add(formatter(state, exception));
    }
}
