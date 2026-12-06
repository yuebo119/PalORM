using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("h16_probe")]
public sealed class H16ProbeRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Projection]
public readonly record struct M6ScalarProjection
{
    public long Id { get; init; }
}

/// <summary>2026-12-03 补全收口回归锁定测试：覆盖 H16 拦截器配对、M4 事务重试上界、
/// M5 环境变量非法整数抛错、M6 QueryPipeline 失败态与零装箱标量、
/// M11 MigrationOrderSorter 转义引号与无空格括号、M12 嵌套块注释与保留参数大小写、
/// M13 PG SqlState==null 断线识别。</summary>
public sealed class ReviewClosureRegressionTests
{
    [Test]
    public async Task M4_WithTransactionRetry_ExceedsMaxRetriesLimit_Throws()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await db.WithTransactionRetry(_ => Task.CompletedTask, maxRetries: 11));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await db.WithTransactionRetry(_ => Task.FromResult(1), maxRetries: 11));
    }

    [Test]
    public async Task M5_DbOptions_FromEnvironment_InvalidIntThrowsFormatException()
    {
        const string connKey = "PALORM_TEST_M5_CONN";
        const string timeoutKey = "PALORM_COMMAND_TIMEOUT";
        string? prevConn = Environment.GetEnvironmentVariable(connKey);
        string? prevTimeout = Environment.GetEnvironmentVariable(timeoutKey);
        try
        {
            Environment.SetEnvironmentVariable(connKey, "Data Source=:memory:");
            Environment.SetEnvironmentVariable(timeoutKey, "not-an-int");
            await Assert.ThrowsAsync<FormatException>(async () =>
                await Task.Run(() => DbOptions.FromEnvironment(connKey)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(connKey, prevConn);
            Environment.SetEnvironmentVariable(timeoutKey, prevTimeout);
        }
    }

    [Test]
    public async Task M6_OPT15_QueryPipeline_FailedExecutionRejectsValueAccess_AndScalarWorksZeroBox()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await db.ExecuteAsync($"CREATE TABLE h16_probe (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO h16_probe (id, name) VALUES (1, 'a'), (2, 'b')");

        using var okPipe = db.CreatePipeline();
        var countHandle = okPipe.Count(db.From<H16ProbeRow>());
        var structHandle = okPipe.QueryStructs<M6ScalarProjection>($"SELECT id FROM h16_probe ORDER BY id");
        await okPipe.ExecuteAsync();
        await Assert.That(countHandle.Value).IsEqualTo(2L);
        await Assert.That(structHandle.Value[0].Id).IsEqualTo(1L);

        using var badPipe = db.CreatePipeline();
        var badHandle = badPipe.QueryStructs<M6ScalarProjection>($"SELECT id FROM non_existent_table_m6");
        await Assert.ThrowsAsync<Exception>(async () => await badPipe.ExecuteAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Task.Run(() => _ = badHandle.Value));
    }

    [Test]
    public async Task M11_MigrationOrderSorter_HandlesNoSpaceParens()
    {
        var entries = new List<(Type Type, string Ddl, IReadOnlyList<string> IndexDdls)>
        {
            (typeof(string), "CREATE TABLE \"child\" (id INT, pid INT REFERENCES parent_no_space(id))", []),
            (typeof(int), "CREATE TABLE \"parent_no_space\" (id INT PRIMARY KEY)", []),
        };
        var tableNames = new Dictionary<Type, string>
        {
            [typeof(string)] = "child",
            [typeof(int)] = "parent_no_space",
        };
        var sorted = MigrationOrderSorter.SortByReferences(entries, tableNames);
        await Assert.That(sorted[0].Type).IsEqualTo(typeof(int));
        await Assert.That(sorted[1].Type).IsEqualTo(typeof(string));
    }

    [Test]
    public async Task M12_FormattableSqlFormatter_PgNestedBlockComment_AndCaseInsensitiveReservedParam()
    {
        string pg = FormattableSqlFormatter.Format(
            "SELECT /* outer /* {0} */ still comment {1} */ id FROM t WHERE x = {2}",
            0, 3, SqlDialect.PostgreSql);
        await Assert.That(pg).Contains("/* outer /* {0} */ still comment {1} */");
        await Assert.That(pg).EndsWith("x = @p2");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Task.Run(() => FormattableSqlFormatter.Format("SELECT * FROM t WHERE id = @P0", 0, 0)));
    }

    [Test]
    public async Task M13_PostgreSql_IsConnectionFailure_CoversNullSqlStateIoException()
    {
        var pgIo = new Npgsql.NpgsqlException("Exception while reading from stream", new IOException("reset"));
        await Assert.That(PostgreSqlProvider.IsConnectionFailure(pgIo)).IsTrue();
    }

    [Test]
    public async Task H16_OnAfterThrowing_DoesNotTriggerOnError()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await db.ExecuteAsync($"CREATE TABLE h16_probe (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO h16_probe (id, name) VALUES (1, 'a')");

        var interceptor = new ThrowingAfterInterceptor();
        db.AddInterceptor(interceptor);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.From<H16ProbeRow>().ToListAsync());

        await Assert.That(interceptor.BeforeCount).IsEqualTo(1);
        await Assert.That(interceptor.AfterCount).IsEqualTo(1);
        await Assert.That(interceptor.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task OPT8_OPT12_OPT4_PoolSyncFastPath_AndMergedClauseCache_WorkCorrectly()
    {
        await using var pool = DataSessionPool<SqliteProvider>.Create(
            new DbOptions { ConnectionString = "Data Source=:memory:" }, maxIdleSize: 2);
        await using (var s1 = await pool.RentAsync())
        {
            await s1.ExecuteAsync($"CREATE TABLE h16_probe (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
            await s1.ExecuteAsync($"INSERT INTO h16_probe (id, name) VALUES (1, 'alpha'), (2, 'beta')");
        }
        // 第二次租出应命中干净暖会话同步快路径，且 OPT-4 单参内联 + OPT-12 单表缓存工作正常
        ValueTask<DataSession<SqliteProvider>> rentTask = pool.RentAsync();
        await Assert.That(rentTask.IsCompletedSuccessfully).IsTrue();
        await using var s2 = await rentTask;
        List<H16ProbeRow> rows = await s2.From<H16ProbeRow>()
            .Where($"id = {1L}")
            .OrWhere($"name = {"beta"}")
            .ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(2);
    }

    private sealed class ThrowingAfterInterceptor : IQueryInterceptor
    {
        public int BeforeCount;
        public int AfterCount;
        public int ErrorCount;
        public void OnBefore(QueryContext context) => BeforeCount++;
        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount)
        {
            AfterCount++;
            throw new InvalidOperationException("after-boom");
        }
        public void OnError(QueryContext context, Exception exception) => ErrorCount++;
    }
}
