using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>API-24/API-25（2026-12-05）：入口守卫。
/// <para>API-24：SQLite 无存储过程，<c>StoredProc</c> 入口即抛。</para>
/// <para>API-25：<c>default(QueryBuilder&lt;T&gt;)</c> 的终结符给出明确异常而非深处 NRE。</para></summary>
public sealed class EntryGuardTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    [Test]
    public async Task StoredProc_OnSqlite_ThrowsAtEntry()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(() => session.StoredProc("p"))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task DefaultBuilder_ReadTerminals_ThrowUninitialized()
    {
        QueryBuilder<EntryGuardProbeEntity> builder = default;

        await AssertUninitializedAsync(async () => await builder.ToListAsync());
        await AssertUninitializedAsync(async () => await builder.FirstAsync());
        await AssertUninitializedAsync(async () => await builder.SingleAsync());
        await AssertUninitializedAsync(async () =>
            await builder.ForEachAsync(static (_, _) => ValueTask.CompletedTask));
        await AssertUninitializedAsync(async () =>
            await builder.ToPageAsync(10, static e => e.Id));
    }

    [Test]
    public async Task DefaultBuilder_Aggregates_ThrowUninitialized()
    {
        QueryBuilder<EntryGuardProbeEntity> builder = default;

        await AssertUninitializedAsync(async () => await builder.CountAsync());
        await AssertUninitializedAsync(async () => await builder.SumAsync(x => x.Amount));
    }

    private static async Task AssertUninitializedAsync(Func<Task> action)
    {
        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(action);
        await Assert.That(exception!.Message.Contains("uninitialized", StringComparison.Ordinal)).IsTrue();
    }
}

[Table("entry_guard_probes")]
internal sealed partial class EntryGuardProbeEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("amount")]
    public decimal Amount { get; set; }
}
