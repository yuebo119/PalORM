using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>CompiledQuery 类型化重载与守卫补测（2026-12-06，T1-diff 缺口轮）：
/// ① 0/1/2/3/4 参强类型重载的成功路径；② Dispose 后调用抛 ObjectDisposedException；
/// ③ object[] 为 null 抛 ArgumentNullException；④ 并行读作用域内执行抛 InvalidOperationException。</summary>
internal sealed class CompiledQueryTypedOverloadsTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=compiled_typed_{Guid.NewGuid():N};Mode=Memory",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

    private static async Task SeedAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync($"CREATE TABLE compiled_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO compiled_rows (id, name) VALUES ({1L}, {"n1"})");
    }

    [Test]
    public async Task ZeroParam_TypedOverload_Executes()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);
        using CompiledQuery<CompiledRow, SqliteProvider> plan =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows");

        List<CompiledRow> rows = await plan.ExecuteAsync();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("n1");
    }

    [Test]
    public async Task TypedOverloads_OneToFourParameters_Execute()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);

        using CompiledQuery<CompiledRow, SqliteProvider> p1 =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE id = @p0", "@p0");
        await Assert.That((await p1.ExecuteAsync(1L)).Count).IsEqualTo(1);

        using CompiledQuery<CompiledRow, SqliteProvider> p2 =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE id = @p0 AND name = @p1", "@p0", "@p1");
        await Assert.That((await p2.ExecuteAsync(1L, "n1")).Count).IsEqualTo(1);

        using CompiledQuery<CompiledRow, SqliteProvider> p3 =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE id = @p0 AND name = @p1 AND id = @p2", "@p0", "@p1", "@p2");
        await Assert.That((await p3.ExecuteAsync(1L, "n1", 1L)).Count).IsEqualTo(1);

        using CompiledQuery<CompiledRow, SqliteProvider> p4 =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE @p0 = @p1 AND @p2 = @p3", "@p0", "@p1", "@p2", "@p3");
        await Assert.That((await p4.ExecuteAsync(1L, 1L, 2L, 2L)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Disposed_Execute_ThrowsObjectDisposed()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        CompiledQuery<CompiledRow, SqliteProvider> plan =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows");
        plan.Dispose();

        await Assert.That(async () => await plan.ExecuteAsync()).Throws<ObjectDisposedException>();
        await Assert.That(async () => await plan.ExecuteAsync(1L)).Throws<ObjectDisposedException>();
        await Assert.That(async () => await plan.ExecuteAsync((object?[])[])).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task NullValuesArray_ThrowsArgumentNull()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        using CompiledQuery<CompiledRow, SqliteProvider> plan =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE id = @p0", "@p0");

        await Assert.That(async () => await plan.ExecuteAsync((object?[])null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task InsideParallelReads_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await SeedAsync(session);
        using CompiledQuery<CompiledRow, SqliteProvider> plan =
            session.Compile<CompiledRow>("SELECT id, name FROM compiled_rows WHERE id = @p0", "@p0");

        await using (session.ForParallelReads())
        {
            await Assert.That(async () => await plan.ExecuteAsync(1L))
                .Throws<InvalidOperationException>();
        }
    }
}
