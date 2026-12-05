using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S2c（2026-12-05）：<see cref="AuditCommandInterceptor"/> 的日志口径锁定。
/// <para><b>覆盖</b>：三种事件各写一条日志、kind/rows 字段、默认不记录参数值（脱敏边界）、
/// 与内核集成后一次命令产生 Executing+Executed 两条。复用 <see cref="StubLogger"/>。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession；keeper 由测试释放（与其他测试同口径）。")]
public sealed class AuditCommandInterceptorTests
{
    private static CommandContext Context(string sql, CommandKind kind, DbParameterCollection? parameters = null)
        => new()
        {
            Sql = sql,
            Parameters = parameters!,
            Kind = kind,
            Dialect = SqlDialect.Sqlite,
        };

    private static SqliteParameterCollection Params(params (string Name, object? Value)[] values)
    {
        SqliteParameterCollection collection = new SqliteCommand().Parameters;
        foreach ((string name, object? value) in values)
        {
            SqliteParameter parameter = new(name, value);
            collection.Add(parameter);
        }
        return collection;
    }

    [Test]
    public async Task OnExecuting_WritesKindAndSql_WithoutParameterValuesByDefault()
    {
        var logger = new StubLogger();
        var interceptor = new AuditCommandInterceptor(logger);

        interceptor.OnExecuting(Context("INSERT INTO t (id) VALUES (@p0)", CommandKind.Insert,
            Params(("@p0", 42))));

        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        string message = logger.Entries[0].Message;
        await Assert.That(message).Contains("Insert");
        await Assert.That(message).Contains("INSERT INTO t");
        await Assert.That(message).DoesNotContain("42");
    }

    [Test]
    public async Task OnExecuting_LogsParameterValuesWhenEnabled()
    {
        var logger = new StubLogger();
        var interceptor = new AuditCommandInterceptor(logger, logParameters: true);

        interceptor.OnExecuting(Context("SELECT 1 WHERE id = @p0", CommandKind.Select,
            Params(("@p0", 7L))));

        await Assert.That(logger.Entries[0].Message).Contains("@p0=7");
    }

    [Test]
    public async Task OnExecuted_WritesRowsAndElapsed()
    {
        var logger = new StubLogger();
        var interceptor = new AuditCommandInterceptor(logger);

        interceptor.OnExecuted(
            Context("SELECT * FROM t", CommandKind.Select),
            new CommandResult { Elapsed = TimeSpan.FromMilliseconds(1.25), Rows = 3 });

        string message = logger.Entries[0].Message;
        await Assert.That(message).Contains("rows=3");
        await Assert.That(message).Contains("1.25");
    }

    [Test]
    public async Task OnFailed_WritesExceptionTypeOnlyByDefault()
    {
        var logger = new StubLogger();
        var interceptor = new AuditCommandInterceptor(logger);

        interceptor.OnFailed(
            Context("SELECT * FROM missing", CommandKind.Select),
            new InvalidOperationException("sensitive-detail-42"));

        string message = logger.Entries[0].Message;
        await Assert.That(message).Contains("InvalidOperationException");
        await Assert.That(message).DoesNotContain("sensitive-detail-42");
        await Assert.That(logger.Entries[0].Exception).IsNull();
    }

    [Test]
    public async Task IntegratedWithKernel_OneCommandProducesExecutingAndExecuted()
    {
        string cs = $"Data Source=auditcmd_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using var _keeper = keeper;
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE audit_rows (id INTEGER PRIMARY KEY);";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var logger = new StubLogger();
        var options = new DbOptions
        {
            ConnectionString = cs,
            CommandInterceptors = [new AuditCommandInterceptor(logger)],
        };
        await using var session = new DataSession<SqliteProvider>(conn, options, [], null);

        await session.ExecuteAsync($"INSERT INTO audit_rows (id) VALUES ({1L})");

        List<string> messages = [.. logger.Entries.Select(static e => e.Message)];
        await Assert.That(messages.Exists(static m => m.Contains("[Executing]", StringComparison.Ordinal))).IsTrue();
        await Assert.That(messages.Exists(static m => m.Contains("[Executed]", StringComparison.Ordinal))).IsTrue();
        await Assert.That(messages.Exists(static m => m.Contains("Raw", StringComparison.Ordinal))).IsTrue();
    }
}
