using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>API-19/API-20（2026-12-05）：builder 聚合终结符与 session 聚合的一致性。
/// <para>判据：同一数据、同一过滤条件下两条路径返回逐值相等的结果；守卫子句显式拒绝。</para></summary>
public sealed class AggregateTerminalTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync(
            $"CREATE TABLE agg_probes (id INTEGER PRIMARY KEY, amount REAL NOT NULL, label TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO agg_probes (id, amount, label) VALUES (1, 1.5, 'a'), (2, 2.5, 'b'), (3, 3.5, 'a')");
        return session;
    }

    [Test]
    public async Task Count_MatchesSessionAggregate()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long builderCount = await session.From<AggregateProbeEntity>().CountAsync();
        long sessionCount = await session.CountAsync<AggregateProbeEntity>();
        await Assert.That(builderCount).IsEqualTo(sessionCount);

        long filteredBuilder = await session.From<AggregateProbeEntity>()
            .Where($"label = {"a"}").CountAsync();
        long filteredSession = await session.CountAsync<AggregateProbeEntity>($"label = {"a"}");
        await Assert.That(filteredBuilder).IsEqualTo(filteredSession);
    }

    [Test]
    public async Task Any_MatchesSessionAggregate_AndReflectsFilter()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(await session.From<AggregateProbeEntity>().AnyAsync())
            .IsEqualTo(await session.AnyAsync<AggregateProbeEntity>());
        await Assert.That(await session.From<AggregateProbeEntity>().Where($"label = {"a"}").AnyAsync())
            .IsEqualTo(await session.AnyAsync<AggregateProbeEntity>($"label = {"a"}"));
        bool none = await session.From<AggregateProbeEntity>().Where($"label = {"zzz"}").AnyAsync();
        await Assert.That(none).IsFalse();
    }

    [Test]
    public async Task Sum_Max_Min_Avg_MatchSessionAggregate()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        decimal builderSum = await session.From<AggregateProbeEntity>().SumAsync(x => x.Amount);
        decimal sessionSum = await session.SumAsync<AggregateProbeEntity>($"amount");
        await Assert.That(builderSum).IsEqualTo(sessionSum);

        decimal? builderMax = await session.From<AggregateProbeEntity>().MaxAsync(x => x.Amount);
        decimal? sessionMax = await session.MaxAsync<AggregateProbeEntity, decimal>($"amount");
        await Assert.That(builderMax).IsEqualTo(sessionMax);

        decimal? builderMin = await session.From<AggregateProbeEntity>().MinAsync(x => x.Amount);
        decimal? sessionMin = await session.MinAsync<AggregateProbeEntity, decimal>($"amount");
        await Assert.That(builderMin).IsEqualTo(sessionMin);

        double builderAvg = await session.From<AggregateProbeEntity>().AvgAsync(x => x.Amount);
        double sessionAvg = await session.AvgAsync<AggregateProbeEntity>($"amount");
        await Assert.That(builderAvg).IsEqualTo(sessionAvg);
    }

    [Test]
    public async Task Aggregates_ReflectUserWhere_LikeSession()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        // session 聚合不接受用户条件（FormattableString 是表达式而非 WHERE），条件面由
        // builder 聚合提供；判据：过滤后的结果等于该子集的逐行和。
        decimal builderSum = await session.From<AggregateProbeEntity>()
            .Where($"label = {"a"}").SumAsync(x => x.Amount);
        long filteredCount = await session.From<AggregateProbeEntity>()
            .Where($"label = {"a"}").CountAsync();

        await Assert.That(builderSum).IsEqualTo(5.0m);   // 1.5 + 3.5
        await Assert.That(filteredCount).IsEqualTo(2);
    }

    [Test]
    public async Task AggregateGuard_RejectsIncompatibleClauses()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await Assert.That(async () => await session.From<AggregateProbeEntity>()
                .GroupBy(x => x.Label).CountAsync())
            .Throws<NotSupportedException>();
        await Assert.That(async () => await session.From<AggregateProbeEntity>()
                .OrderBy(x => x.Id).SumAsync(x => x.Amount))
            .Throws<NotSupportedException>();
        await Assert.That(async () => await session.From<AggregateProbeEntity>()
                .Take(2).CountAsync())
            .Throws<NotSupportedException>();
    }
}

[Table("agg_probes")]
internal sealed partial class AggregateProbeEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("amount")]
    public decimal Amount { get; set; }
    [Column("label")]
    public string Label { get; set; } = string.Empty;
}
