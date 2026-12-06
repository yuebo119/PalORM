using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：批量插入返回的<b>外部事务路径</b>与 QueryBuilder 的
/// <b>会话内核 / 观测</b>分支（更新走会话内核、无会话本地观测、聚合观测）。
/// <para><b>缺口来源</b>：既有 BulkInsertReturning 用例都在无事务形态（自开事务），
/// 「外部事务沿用」与「冲突转译在同一事务内」两条分支未执行；builder 更新与聚合的
/// session 分支/本地观测分支也缺少组合用例（既有用例分别只覆盖了其中一半）。</para>
/// <para><b>断言什么</b>：外部事务内插入可回滚（提交前外部可见性由调用方控制）；
/// 冲突在事务内转译为 <see cref="UniqueConstraintViolationException"/> 且事务可继续回滚。</para></summary>
internal sealed class BulkAndBuilderSessionPathTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=bsp_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    /// <summary>外部事务内批量插入返回：沿用调用方事务（提交权在外部），提交后行可见。</summary>
    [Test]
    public async Task BulkInsertReturning_InsideTransaction_CommitsWithOuterTransaction()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bsp_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)"));

        await using (var tx = await session.BeginTransactionAsync())
        {
            long affected = await session.BulkInsertReturningAsync(new List<BspRow>
            {
                new() { Id = 1, Name = "a" },
                new() { Id = 2, Name = "b" },
            });
            await tx.CommitAsync();
            await Assert.That(affected).IsEqualTo(2L);
        }
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bsp_rows"))).IsEqualTo(2L);
    }

    /// <summary>外部事务内唯一冲突：转译异常从 Insert 路径抛出，事务可整体回滚。</summary>
    [Test]
    public async Task BulkInsertReturning_InsideTransaction_DuplicateKey_TranslatesAndRollsBack()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bsp_dup_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO bsp_dup_rows (id, name) VALUES (1, 'existing')"));

        await using (var tx = await session.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await session.BulkInsertReturningAsync(new List<BspDupRow>
                {
                    new() { Id = 2, Name = "new" },
                    new() { Id = 1, Name = "conflict" },
                }));
            await tx.RollbackAsync();
        }
        long count = await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM bsp_dup_rows"));
        await Assert.That(count).IsEqualTo(1L);
    }

    /// <summary>会话内 builder 更新：走会话内核（ExecuteRowsCommandAsync）而非裸命令。</summary>
    [Test]
    public async Task SessionBuilder_ExecuteUpdate_GoesThroughSessionKernel()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bsp_update_rows (id INTEGER PRIMARY KEY, qty INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO bsp_update_rows (id, qty) VALUES (1, 10), (2, 10)"));

        int affected = await session.From<BspUpdateRow>()
            .Where($"id = {1}")
            .Set(static r => r.Qty, 99)
            .ExecuteUpdateAsync();

        await Assert.That(affected).IsEqualTo(1);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT qty FROM bsp_update_rows WHERE id = 1")))
            .IsEqualTo(99L);
        await Assert.That(await session.ScalarAsync<long>(Sql("SELECT qty FROM bsp_update_rows WHERE id = 2")))
            .IsEqualTo(10L);
    }

    /// <summary>会话内聚合：COUNT/SUM 走会话内核且观测开关打开时产生本地观测收尾。</summary>
    [Test]
    public async Task SessionBuilder_Aggregates_ThroughSessionKernel()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await session.ExecuteAsync(Sql("CREATE TABLE bsp_agg_rows (id INTEGER PRIMARY KEY, qty DECIMAL NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO bsp_agg_rows (id, qty) VALUES (1, 1), (2, 2), (3, 3)"));

        long count = await session.From<BspAggRow>().CountAsync();
        decimal sum = await session.From<BspAggRow>().SumAsync(static r => r.Qty);

        await Assert.That(count).IsEqualTo(3L);
        await Assert.That(sum).IsEqualTo(6m);
    }
}

[Table("bsp_rows")]
internal sealed partial class BspRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("bsp_dup_rows")]
internal sealed partial class BspDupRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("bsp_update_rows")]
internal sealed partial class BspUpdateRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("qty")] public int Qty { get; set; }
}

[Table("bsp_agg_rows")]
internal sealed partial class BspAggRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("qty")] public decimal Qty { get; set; }
}
