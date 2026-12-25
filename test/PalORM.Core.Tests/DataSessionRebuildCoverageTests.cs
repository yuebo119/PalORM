using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：连接判死重建的<b>并发等待</b>分支。
/// <para><b>缺口来源</b>：重建的单飞语义（Interlocked 抢占 + 等待者挂在 <c>_rebuildCompletion</c>）
/// 没有并发用例——正常单流调用永远走首建路径；等待者醒来后的「重建未完成 → 抛」与
/// 「重建完成 → 返回」两条出口也从未执行。</para>
/// <para><b>手法</b>：自定义 provider 的第二次打开（重建）可阻塞或抛错，测试用闸门
/// 精确控制重建在飞窗口，第二个调用必然进入等待分支。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "S5034",
    Justification = "测试显式持有重建任务的 Task 快照以断言并发等待；ValueTask 只经 AsTask 消费一次")]
[NotInParallel("RebuildFixtures")]   // 共享静态闸门/计数，用例必须串行
internal sealed class DataSessionRebuildCoverageTests
{
    private const string PoisonBoom = "ExecuteReader can only be called when the connection is open.";

    [Test]
    public async Task Rebuild_ConcurrentCallerWaits_ThenReturnsAfterSuccess()
    {
        RebuildTestProvider.Reset();
        RebuildTestProvider.BlockOpens();
        string cs = $"Data Source=rb_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using var session = new DataSession<RebuildTestProvider>(keeper, new DbOptions
        {
            ConnectionString = cs,
            ConnectionTimeout = TimeSpan.FromSeconds(10),
        }, [], null);

        session.MarkConnectionPoisoned(new InvalidOperationException(PoisonBoom));

        Task first = session.RebuildConnectionIfNeededAsync().AsTask();
        await RebuildTestProvider.WaitForSecondOpenAttemptAsync();
        Task second = session.RebuildConnectionIfNeededAsync().AsTask();
        await Task.Delay(20);
        await Assert.That(second.IsCompleted).IsFalse();

        RebuildTestProvider.ReleaseSecondOpen();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(RebuildTestProvider.SecondOpenAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task Rebuild_ConcurrentWaiters_WhenRebuildFails_BothObserveFailure()
    {
        RebuildTestProvider.Reset();
        RebuildTestProvider.BlockOpens();
        RebuildTestProvider.FailSecondOpen(new InvalidOperationException("rebuild open failed (test)"));
        string cs = $"Data Source=rbf_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using var session = new DataSession<RebuildTestProvider>(keeper, new DbOptions
        {
            ConnectionString = cs,
            ConnectionTimeout = TimeSpan.FromSeconds(10),
        }, [], null);
        session.MarkConnectionPoisoned(new InvalidOperationException(PoisonBoom));

        Task first = session.RebuildConnectionIfNeededAsync().AsTask();
        await RebuildTestProvider.WaitForSecondOpenAttemptAsync();
        Task second = session.RebuildConnectionIfNeededAsync().AsTask();
        await Task.Delay(20);
        await Assert.That(second.IsCompleted).IsFalse();
        RebuildTestProvider.ReleaseSecondOpen();

        Exception? firstEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.That(firstEx!.Message).Contains("rebuild open failed");

        // 等待者被同一失败信号唤醒后，仍判死 → 抛可定位错误
        Exception? waitEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => second.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.That(waitEx!.Message).Contains("did not complete");
    }
}

/// <summary>重建测试 provider：Sqlite 方言；第二次打开的形态由静态计划控制（阻塞 / 抛错 / 直通）。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2223",
    Justification = "测试桩：静态计划字段按用例 Reset 重置，不能 readonly")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
    Justification = "IDbProvider 是静态接口，仅作 DataSession<TProvider> 的类型参数使用，从不实例化")]
internal sealed class RebuildTestProvider : IDbProvider
{
    internal static TaskCompletionSource SecondOpenGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource _secondOpenStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static int _secondOpenAttempts;
    internal static Exception? _secondOpenFailure;
    internal static int _initializeCalls;
    internal static int _failInitializeSyncOrdinal;
    internal static int _failInitializeAsyncOrdinal;
    internal static bool _blockOpens;

    public static string Name => "RebuildTest";

    public static SqlDialect Dialect => SqlDialect.Sqlite;

    public static int SecondOpenAttempts => Volatile.Read(ref _secondOpenAttempts);

    internal static void Reset()
    {
        _secondOpenAttempts = 0;
        _secondOpenFailure = null;
        _initializeCalls = 0;
        _failInitializeSyncOrdinal = 0;
        _failInitializeAsyncOrdinal = 0;
        _blockOpens = false;
        RebuildTestConnection.DisposeFailure = null;
        _secondOpenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SecondOpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static void FailSecondOpen(Exception failure) => _secondOpenFailure = failure;

    /// <summary>开启重建打开的阻塞/失败形态（仅重建并发用例使用；池用例须保持关闭）。</summary>
    internal static void BlockOpens() => _blockOpens = true;

    internal static Task WaitForSecondOpenAttemptAsync()
        => _secondOpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

    internal static void ReleaseSecondOpen()
    {
        if (!SecondOpenGate.Task.IsCompleted)
            SecondOpenGate.SetResult();
    }

    public static DbConnection CreateConnection(string connectionString, DbOptions options)
        => new RebuildTestConnection(connectionString);

    public static string QuoteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QuoteQualifiedIdentifier(string? schema, string identifier)
        => string.IsNullOrWhiteSpace(schema) ? QuoteIdentifier(identifier) : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(identifier)}";

    public static bool SupportsReturningClause => true;

    public static string CurrentTimestampExpression => "CURRENT_TIMESTAMP";

    public static DbParameter CreateParameter(string name, object? value)
        => new SqliteParameter(name, value ?? DBNull.Value);

    /// <summary>池租出准备失败注入：第 N 次 InitializeConnectionAsync 同步抛（L-6）或返回 faulted Task。</summary>
    internal static void FailInitialize(int? syncOrdinal = null, int? asyncOrdinal = null)
    {
        _failInitializeSyncOrdinal = syncOrdinal ?? 0;
        _failInitializeAsyncOrdinal = asyncOrdinal ?? 0;
    }

    /// <summary>F10：池清理（连接 DisposeAsync）失败注入。</summary>
    internal static void FailCleanup(Exception? failure) => RebuildTestConnection.DisposeFailure = failure;

    public static Task InitializeConnectionAsync(DbConnection connection, CancellationToken ct)
    {
        _ = ct;
        int call = Interlocked.Increment(ref _initializeCalls);
        if (call == Volatile.Read(ref _failInitializeSyncOrdinal))
            throw new InvalidOperationException("pool init boom (sync, test)");
        if (call == Volatile.Read(ref _failInitializeAsyncOrdinal))
            return Task.FromException(new InvalidOperationException("pool init boom (async, test)"));
        return Task.CompletedTask;
    }

    public static bool IsConnectionFailure(Exception exception)
        => exception is InvalidOperationException
            && exception.Message.Contains("when the connection is open", StringComparison.Ordinal);

    public static int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null)
    {
#pragma warning disable S2077, CA2100 // 测试桩：表名经 QuoteIdentifier 转义，无外部输入
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)})";
#pragma warning restore S2077, CA2100
        return 1;
    }

    public static NotImplementedException Unsupported(string member)
        => new($"RebuildTestProvider.{member} is not used by this fixture.");
}

internal sealed class RebuildTestConnection : DbConnection
{
    /// <summary>F10（2026-12-25）：池清理失败路径测试注入——非 null 时 DisposeAsync 抛出该异常。</summary>
    internal static Exception? DisposeFailure { get; set; }

    private readonly SqliteConnection _inner;

    internal RebuildTestConnection(string connectionString)
    {
        _inner = new SqliteConnection(connectionString);
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => _inner.ConnectionString;
        set => _inner.ConnectionString = value;
    }

    public override string Database => _inner.Database;

    public override string DataSource => _inner.DataSource;

    public override string ServerVersion => _inner.ServerVersion;

    public override ConnectionState State => _inner.State;

    public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);

    public override void Close() => _inner.Close();

    public override void Open() => _inner.Open();

    public override Task OpenAsync(CancellationToken cancellationToken) => OpenCoreAsync(cancellationToken);

    private async Task OpenCoreAsync(CancellationToken cancellationToken)
    {
        // 会话初始连接是外部 keeper（不经本 provider）；这里每次 Open 都是重建打开
        int attempt = Interlocked.Increment(ref RebuildTestProvider._secondOpenAttempts);
        if (attempt >= 1 && Volatile.Read(ref RebuildTestProvider._blockOpens))
        {
            RebuildTestProvider._secondOpenStarted.TrySetResult();
            await RebuildTestProvider.SecondOpenGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (RebuildTestProvider._secondOpenFailure is { } failure)
                throw failure;
        }
        await _inner.OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        => _inner.BeginTransaction(isolationLevel);

    protected override DbCommand CreateDbCommand() => _inner.CreateCommand();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (DisposeFailure is { } failure)
            throw failure;
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
