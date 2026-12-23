using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("gr_item")]
internal sealed partial class GrItem
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("gr_tx")]
internal sealed partial class GrTx
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("gr_default")]
internal sealed partial class GrDefault
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("title")]
    [DefaultValue("'a,b'")]
    public string Title { get; set; } = "";
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期由 DataSession 或临时夹具 finally 统一清理。")]
[NotInParallel]
public sealed class GlobalReviewRuntimeTests
{
    private static async Task<DataSession<SqliteProvider>> CreateAsync(bool byName = false)
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=gr_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
            MapQueryColumnsByName = byName,
            ValidateQueryColumnOrder = false,
        });

    private static void DeleteTempFiles(string path)
    {
        foreach (string file in new[] { path, path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _ = exception;
            }
        }
    }

    private sealed class RecordingCommandInterceptor : ICommandInterceptor
    {
        internal DbType? LastDbType { get; private set; }
        public void OnExecuting(in CommandContext context)
            => LastDbType = context.Parameters.Count > 0 ? context.Parameters[0].DbType : null;
        public void OnExecuted(in CommandContext context, in CommandResult result) { }
        public void OnFailed(in CommandContext context, Exception exception) { }
    }

    [Test]
    public async Task CompletedTransaction_DerivedTask_RejectedWhileSessionIdle()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE gr_tx(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Exception?> child = null!;
        try
        {
            await db.WithTransaction(async ct =>
            {
                await db.ExecuteAsync($"INSERT INTO gr_tx VALUES(1, 'rolled-back')", ct);
                child = Task.Run(async () =>
                {
                    await gate.Task;
                    try
                    {
                        await db.ExecuteAsync($"INSERT INTO gr_tx VALUES(2, 'late')");
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                });
                throw new InvalidOperationException("rollback");
            });
        }
        catch (InvalidOperationException exception)
        {
            _ = exception;
        }

        gate.SetResult();
        Exception? failure = await child;
        await Assert.That(failure).IsTypeOf<InvalidOperationException>();
        await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM gr_tx")).IsEqualTo(0L);
    }

    [Test]
    public async Task PreviousRental_BuilderBatchAndPipeline_AreRejected()
    {
        await using var pool = DataSessionPool<SqliteProvider>.Create(new DbOptions
        {
            ConnectionString = $"Data Source=gr_pool_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
        }, 1);
        DataSession<SqliteProvider> first = await pool.RentAsync();
        await first.ExecuteAsync($"CREATE TABLE gr_item(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        QueryBuilder<GrItem> staleBuilder = first.From<GrItem>();
        SessionBatch<SqliteProvider> staleBatch = first.CreateBatch().Append($"INSERT INTO gr_item VALUES(1, 'a')");
        QueryPipeline<SqliteProvider> stalePipeline = first.CreatePipeline();
        _ = stalePipeline.Query(staleBuilder);
        await first.DisposeAsync();

        await using DataSession<SqliteProvider> second = await pool.RentAsync();
        await Assert.That(ReferenceEquals(first, second)).IsTrue();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await staleBuilder.ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await staleBatch.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stalePipeline.ExecuteAsync());
        staleBatch.Dispose();
        stalePipeline.Dispose();
    }

    [Test]
    public async Task ParallelReadScope_EighthLogicalOperation_SucceedsAndNinthRejected()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE gr_item(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO gr_item VALUES(1, 'a')");
        var readers = new List<IAsyncEnumerator<GrItem>>();
        await using (db.ForParallelReads())
        {
            try
            {
                for (int i = 0; i < 7; i++)
                {
                    var enumerator = db.QueryAsyncEnumerable<GrItem>($"SELECT id, name FROM gr_item").GetAsyncEnumerator();
                    readers.Add(enumerator);
                    await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
                }
                List<GrItem> ordinary = await db.From<GrItem>().Where($"id = {1}").ToListAsync();
                await Assert.That(ordinary.Count).IsEqualTo(1);
                var eighth = db.QueryAsyncEnumerable<GrItem>($"SELECT id, name FROM gr_item").GetAsyncEnumerator();
                readers.Add(eighth);
                await Assert.That(await eighth.MoveNextAsync()).IsTrue();
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    var extra = db.QueryAsyncEnumerable<GrItem>($"SELECT id, name FROM gr_item").GetAsyncEnumerator();
                    try
                    {
                        _ = await extra.MoveNextAsync();
                    }
                    finally
                    {
                        await extra.DisposeAsync();
                    }
                });
            }
            finally
            {
                foreach (var reader in readers)
                    await reader.DisposeAsync();
            }
        }
        await db.ExecuteAsync($"INSERT INTO gr_item VALUES(2, 'b')");
    }

    [Test]
    public async Task PoisonedConnection_NextTransactionRebuildsConnection()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"palorm-gr-{Guid.NewGuid():N}.db");
        string cs = $"Data Source={path}";
        try
        {
            await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = cs, MaxRetries = 0 });
            var raw = (SqliteConnection)db.GetRawConnection();
            raw.Handle!.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await db.ScalarAsync<long>($"SELECT 1"));
            await using (DbTransaction tx = await db.BeginTransactionAsync())
            {
                await tx.RollbackAsync();
            }
            await Assert.That(await db.ScalarAsync<long>($"SELECT 1")).IsEqualTo(1L);
        }
        finally
        {
            using (var pooled = new SqliteConnection(cs))
                SqliteConnection.ClearPool(pooled);
            DeleteTempFiles(path);
        }
    }

    [Test]
    public async Task SchemaScriptGenerator_RejectsActiveReader_AndReleasesAfterDispose()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE gr_item(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);
        await using (GridReader grid = await db.QueryMultipleAsync<GrItem>($"SELECT id, name FROM gr_item"))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                _ = await generator.GenerateAsync<GrItem>());
        }
        _ = await generator.GenerateAsync<GrItem>();
    }

    [Test]
    public async Task CompiledQuery_ByName_ResolvesEveryResultSet()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync(byName: true);
        await db.ExecuteAsync($"CREATE VIEW gr_view AS SELECT 11 AS id, '22' AS name");
        using CompiledQuery<GrItem, SqliteProvider> plan = db.Compile<GrItem>("SELECT * FROM gr_view");
        GrItem first = (await plan.ExecuteAsync()).Single();
        await Assert.That(first.Id).IsEqualTo(11L);
        await Assert.That(first.Name).IsEqualTo("22");

        await db.ExecuteAsync($"CREATE TEMP VIEW gr_view AS SELECT '22' AS name, 11 AS id");
        GrItem second = (await plan.ExecuteAsync()).Single();
        await Assert.That(second.Id).IsEqualTo(11L);
        await Assert.That(second.Name).IsEqualTo("22");
    }

    [Test]
#pragma warning disable PALORM005 // 循环逐次执行是被测参数提示复用/不泄漏行为的载体
    public async Task ParameterHint_DoesNotLeakIntoSubsequentReuse()
    {
        var capture = new RecordingCommandInterceptor();
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=gr_hint_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
            CommandInterceptors = [capture],
        });
        await db.ExecuteAsync($"CREATE TABLE gr_item(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO gr_item VALUES(1, 'a')");
        DbType? ordinary = null;
        for (int i = 0; i < 3; i++)
        {
            _ = await db.From<GrItem>().Where($"id = {1L}").ToListAsync();
            ordinary ??= capture.LastDbType;
        }
        for (int i = 0; i < 3; i++)
        {
            _ = await db.From<GrItem>().Where($"id = {SqlParam.WithDbType(1L, DbType.Int64)}").ToListAsync();
            await Assert.That(capture.LastDbType).IsEqualTo(DbType.Int64);
        }
        _ = await db.From<GrItem>().Where($"id = {1L}").ToListAsync();
        await Assert.That(capture.LastDbType).IsEqualTo(ordinary);
    }
#pragma warning restore PALORM005

    [Test]
    public async Task ParameterBudget_IsCheckedAfterLimitAndDefaultWrapperIsRejected()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE gr_item(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        long[] keys = [.. Enumerable.Range(1, 998).Select(static x => (long)x)];
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            _ = db.From<GrItem>().WhereIn(x => x.Id, keys).Take(2).AsDryRun());
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            _ = db.From<GrItem>().Where(FormattableStringFactory.Create("id IN ({0})", default(SqlInValue<long>))).AsDryRun());
    }

    [Test]
    public async Task ConnectionRewrite_PreservesQuotedSecretFieldsAfterCacheHit()
    {
        string quote = new string((char)34, 1);
        string marker = "s;e=cr" + quote + "et";
        string quotedMarker = quote + marker.Replace(quote, quote + quote, StringComparison.Ordinal) + quote;
        string key = new(['P', 'w', 'd']);
        string input = "Server=localhost;" + key + "=  " + quotedMarker;
        var mysql = new DbOptions { ConnectionString = input };
        for (int i = 0; i < 2; i++)
        {
            using DbConnection conn = MySqlProvider.CreateConnection(input, mysql);
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(marker);
        }
        string pgInput = "Host=localhost;" + key + "=  " + quotedMarker;
        var pg = new DbOptions { ConnectionString = pgInput };
        for (int i = 0; i < 2; i++)
        {
            using DbConnection conn = PostgreSqlProvider.CreateConnection(pgInput, pg);
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(marker);
        }
    }

    [Test]
    public async Task PoisonedConnection_NextBatchRebuildsConnection()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"palorm-gr-batch-{Guid.NewGuid():N}.db");
        string cs = $"Data Source={path}";
        try
        {
            await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = cs, MaxRetries = 0 });
            await db.ExecuteAsync($"CREATE TABLE gr_tx(id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
            var raw = (SqliteConnection)db.GetRawConnection();
            raw.Handle!.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await db.ScalarAsync<long>($"SELECT 1"));
            using SessionBatch<SqliteProvider> batch = db.CreateBatch();
            batch.Append($"INSERT INTO gr_tx VALUES(7, 'batch')");
            int affected = await batch.ExecuteNonQueryAsync();
            await Assert.That(affected).IsEqualTo(1);
            await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM gr_tx")).IsEqualTo(1L);
        }
        finally
        {
            using (var pooled = new SqliteConnection(cs))
                SqliteConnection.ClearPool(pooled);
            DeleteTempFiles(path);
        }
    }

    [Test]
    public async Task ConnectionRewrite_SimpleSecretUsesTemplate_AndAliasFallsBack()
    {
        string passwordKey = string.Concat("Pass", "word");
        string simple = $"Server=localhost;{passwordKey}=plainvalue;Database=db";
        var options = new DbOptions { ConnectionString = simple };
        for (int i = 0; i < 2; i++)
        {
            using DbConnection conn = MySqlProvider.CreateConnection(simple, options);
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo("plainvalue");
            await Assert.That(builder.Database).IsEqualTo("db");
        }
        string aliasKey = string.Concat("P", "w", "d");
        string alias = $"Server=localhost;{aliasKey}=aliasvalue;Database=db";
        for (int i = 0; i < 2; i++)
        {
            using DbConnection conn = MySqlProvider.CreateConnection(alias, options);
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo("aliasvalue");
        }
        string pgSimple = $"Host=localhost;{passwordKey}=pgvalue;Database=db";
        var pgOptions = new DbOptions { ConnectionString = pgSimple };
        for (int i = 0; i < 2; i++)
        {
            using DbConnection conn = PostgreSqlProvider.CreateConnection(pgSimple, pgOptions);
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo("pgvalue");
        }
    }

    [Test]
    public async Task DefaultValueWithSeparators_IsParsedCompletelyAndIdempotent()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE gr_default(id INTEGER PRIMARY KEY)");
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);
        IReadOnlyList<string> scripts = await generator.GenerateAsync<GrDefault>();
        await Assert.That(scripts.Count).IsEqualTo(1);
        await Assert.That(scripts[0]).Contains("DEFAULT 'a,b'");
        await db.ExecuteAsync(FormattableStringFactory.Create(scripts[0]));
        await db.ExecuteAsync($"INSERT INTO gr_default(id) VALUES(1)");
        await Assert.That(await db.ScalarAsync<string>($"SELECT title FROM gr_default WHERE id = 1"))
            .IsEqualTo("a,b");
        await Assert.That(await generator.GenerateAsync<GrDefault>()).IsEmpty();
    }

    [Test]
    public async Task SqliteOptimize_AsyncUnexpectedFailure_ReleasesRetryState()
    {
        SqliteProvider.ResetOptimizeStateForTests();
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"palorm-gr-opt-{Guid.NewGuid():N}.db");
        string cs = $"Data Source={path};Pooling=False";
        Action<DbCommand>? previous = SqliteProvider.OptimizeCommandExecutorForTests;
        SqliteProvider.OptimizeCommandExecutorForTests = _ => throw new InvalidOperationException("unexpected");
        try
        {
            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await SqliteProvider.InitializeConnectionAsync(conn, CancellationToken.None));
            }
            await Assert.That(SqliteProvider.OptimizeStateForTests(cs).Status)
                .IsEqualTo(SqliteProvider.SqliteOptimizeStatus.Pending);
        }
        finally
        {
            SqliteProvider.OptimizeCommandExecutorForTests = previous;
            SqliteProvider.ResetOptimizeStateForTests();
            DeleteTempFiles(path);
        }
    }
}
