using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>Core 运行时对抗：空集合、零/负参数、空 key、分页与投影入口的守卫。
/// 目标不是重复主回归，而是确认"空输入不落库、非法输入在入口失败、合法空操作不生成坏 SQL"。</summary>
public sealed class CoreBoundaryAdversarialTests
{
    [Test]
    public async Task BulkInsert_EmptyList_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(await session.BulkInsertAsync(Array.Empty<AdvRow>(), batchSize: 10)).IsEqualTo(0);
        await Assert.That((await session.GetAllAsync<AdvRow>()).Count).IsEqualTo(0);
    }

    [Test]
    public async Task BulkMerge_EmptyList_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(await session.BulkMergeAsync(Array.Empty<AdvRow>())).IsEqualTo(0);
    }

    [Test]
    public async Task BulkUpdate_EmptyList_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(await session.BulkUpdateAsync(Array.Empty<AdvRow>())).IsEqualTo(0);
    }

    [Test]
    public async Task BulkDelete_EmptyKeys_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(await session.BulkDeleteAsync<AdvRow, long>(Array.Empty<long>())).IsEqualTo(0);
        await Assert.That(await session.BulkDeleteAsync<AdvRow>(Array.Empty<object>())).IsEqualTo(0);
    }

    [Test]
    public async Task BulkInsertReturning_EmptyList_IsNoOp()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(await session.BulkInsertReturningAsync(Array.Empty<AdvRow>())).IsEqualTo(0);
    }

    [Test]
    public async Task GetByKeyMany_EmptyKeys_ReturnsEmptyWithoutQuery()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        List<AdvRow> rows = await session.GetByKeyManyAsync<AdvRow, long>(Array.Empty<long>());
        await Assert.That(rows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task WhereIn_EmptyValues_UsesAlwaysFalsePredicate()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        string sql = session.From<AdvRow>().WhereIn(static row => row.Id, Array.Empty<long>()).ToSql();

        await Assert.That(sql).Contains("1=0");
        await Assert.That(sql).DoesNotContain("IN ()");
        await Assert.That((await session.From<AdvRow>()
            .WhereIn(static row => row.Id, Array.Empty<long>()).ToListAsync()).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Select_EmptyArray_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(() => session.From<AdvRow>().Select(Array.Empty<string>()))
            .Throws<ArgumentException>();
        await Assert.That(() => session.From<AdvRow>().Select(Array.Empty<System.Linq.Expressions.Expression<Func<AdvRow, object?>>>()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task PaginationGuards_AreEnforced()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(() => session.From<AdvRow>().Take(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => session.From<AdvRow>().Skip(-1)).Throws<ArgumentOutOfRangeException>();

        // Skip(0) 是明确 no-op：单独调用不产生 OFFSET 0 子句；与 Take 组合时文本等于纯 Take。
        string skipOnlyZero = session.From<AdvRow>().Skip(0).ToSql();
        await Assert.That(skipOnlyZero).DoesNotContain("OFFSET").Because(skipOnlyZero);
        string takeOnly = session.From<AdvRow>().Take(1).ToSql();
        string skipZeroTake = session.From<AdvRow>().Skip(0).Take(1).ToSql();
        await Assert.That(skipZeroTake).IsEqualTo(takeOnly);

        // Skip(0) 不得清除链上已有的 Skip：插 6 行，Skip(5).Skip(0).Take(1) 必须取第 6 行。
        await session.BulkInsertAsync(
            [.. Enumerable.Range(1, 6).Select(i => new AdvRow { Name = $"r{i}" })]);
        List<AdvRow> rows = await session.From<AdvRow>()
            .OrderBy(static row => row.Id)
            .Skip(5).Skip(0).Take(1)
            .ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(6);
    }

    [Test]
    public async Task NullAndWhitespaceInputs_FailAtEntry()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(() => session.From<AdvRow>().WhereIn(static row => row.Id, (IEnumerable<long>)null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => session.From<AdvRow>().Raw(" ")).Throws<ArgumentException>();
        await Assert.That(() => session.From<AdvRow>().Tag(" ")).Throws<ArgumentException>();
        await Assert.That(() => session.From<AdvRow>().With(" ", $"SELECT 1")).Throws<ArgumentException>();
        await Assert.That(() => session.From<AdvRow>().WithCommandTimeout(0))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => session.From<AdvRow>().WithCache(" "))
            .Throws<ArgumentException>();
    }

    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=core_adv_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            });
        await session.MigrateAsync();
        return session;
    }
}

[Table("core_adv_rows")]
public sealed class AdvRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
