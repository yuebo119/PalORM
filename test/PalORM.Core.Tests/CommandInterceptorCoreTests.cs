using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S2a（2026-12-05）：统一执行内核对命令拦截器的触发语义。
/// <para><b>覆盖</b>：写内核 OnExecuting/OnExecuted（Rows=受影响行数）、失败路径 OnFailed、
/// 内部命令（Ddl）在 <see cref="DbOptions.InterceptInternalCommands"/> 关闭时不触发、
/// 读内核的物化后回填、标量内核完成通知。</para>
/// <para><b>说明</b>：本组直接调用 internal 内核（S2a 阶段内核尚未被公共入口切换），
/// 公共入口的端到端覆盖由 S2b 的覆盖矩阵测试承担。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession；keeper 由测试释放（与其他测试同口径）。")]
public sealed class CommandInterceptorCoreTests
{
    private sealed class RecordingInterceptor : ICommandInterceptor
    {
        public List<(CommandKind Kind, string Sql)> Executing { get; } = [];
        public List<int?> ExecutedRows { get; } = [];
        public List<Exception> Failures { get; } = [];

        public void OnExecuting(in CommandContext context)
            => Executing.Add((context.Kind, context.Sql));

        public void OnExecuted(in CommandContext context, in CommandResult result)
            => ExecutedRows.Add(result.Rows);

        public void OnFailed(in CommandContext context, Exception exception)
            => Failures.Add(exception);
    }

    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Keeper)> OpenAsync(
        ICommandInterceptor? interceptor = null, bool interceptInternal = false)
    {
        string cs = $"Data Source=cmdcore_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE cmd_sink (id INTEGER PRIMARY KEY, name TEXT NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var options = new DbOptions
        {
            ConnectionString = cs,
            CommandInterceptors = interceptor is null ? null : [interceptor],
            InterceptInternalCommands = interceptInternal,
        };
        return (new DataSession<SqliteProvider>(conn, options, [], null), keeper);
    }

    private static CommandContext ContextFor(DbCommand command, CommandKind kind, bool isInternal = false)
        => new()
        {
            Sql = command.CommandText,
            Parameters = command.Parameters,
            Kind = kind,
            Dialect = SqlDialect.Sqlite,
            IsInternal = isInternal,
        };

    [Test]
    public async Task RowsCore_Success_NotifiesExecutingAndExecutedWithRows()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "INSERT INTO cmd_sink (id, name) VALUES (1, 'a')";

        int rows = await session.ExecuteRowsCoreAsync(command, ContextFor(command, CommandKind.Insert), default);

        await Assert.That(rows).IsEqualTo(1);
        await Assert.That(interceptor.Executing.Count).IsEqualTo(1);
        await Assert.That(interceptor.Executing[0].Kind).IsEqualTo(CommandKind.Insert);
        await Assert.That(interceptor.Executing[0].Sql).Contains("INSERT INTO cmd_sink");
        await Assert.That(interceptor.ExecutedRows.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows[0]).IsEqualTo(1);
    }

    [Test]
    public async Task RowsCore_Failure_NotifiesFailedAndRethrows()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "INSERT INTO missing_table (id) VALUES (1)";

        await Assert.That(async () =>
                await session.ExecuteRowsCoreAsync(command, ContextFor(command, CommandKind.Insert), default))
            .Throws<SqliteException>();

        await Assert.That(interceptor.Failures.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RowsCore_InternalCommand_SkippedByDefault()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "CREATE TABLE cmd_internal (id INTEGER PRIMARY KEY)";

        _ = await session.ExecuteRowsCoreAsync(
            command, ContextFor(command, CommandKind.Ddl, isInternal: true), default);

        await Assert.That(interceptor.Executing.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RowsCore_InternalCommand_InterceptedWhenEnabled()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) =
            await OpenAsync(interceptor, interceptInternal: true);
        await using var _keeper = keeper;
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "CREATE TABLE cmd_internal_enabled (id INTEGER PRIMARY KEY)";

        _ = await session.ExecuteRowsCoreAsync(
            command, ContextFor(command, CommandKind.Ddl, isInternal: true), default);

        await Assert.That(interceptor.Executing.Count).IsEqualTo(1);
        await Assert.That(interceptor.Executing[0].Kind).IsEqualTo(CommandKind.Ddl);
    }

    [Test]
    public async Task ReaderCore_CompletionBackfillsMaterializedRows()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using (SqliteCommand seed = keeper.CreateCommand())
        {
            seed.CommandText = "INSERT INTO cmd_sink (id, name) VALUES (1, 'a'), (2, 'b');";
            await seed.ExecuteNonQueryAsync();
        }
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "SELECT id, name FROM cmd_sink ORDER BY id";

        DataSession<SqliteProvider>.CommandReader result = await session.ExecuteReaderCoreAsync(
            command, ContextFor(command, CommandKind.Select), default);
        await using DbDataReader reader = result.Reader;
        int count = 0;
        while (await reader.ReadAsync())
            count++;
        result.Completion.Complete(count);

        await Assert.That(count).IsEqualTo(2);
        await Assert.That(interceptor.Executing.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows[0]).IsEqualTo(2);
    }

    [Test]
    public async Task ScalarCore_NotifiesExecutedWithNullRows()
    {
        var interceptor = new RecordingInterceptor();
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync(interceptor);
        await using var _keeper = keeper;
        await using SqliteCommand command = keeper.CreateCommand();
        command.CommandText = "SELECT 42";

        object? value = await session.ExecuteScalarCoreAsync(
            command, ContextFor(command, CommandKind.Aggregate), default);

        await Assert.That(value).IsEqualTo(42L);
        await Assert.That(interceptor.Executing.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows.Count).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedRows[0]).IsNull();
    }
}
