using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Integration.Tests.Conformance;

/// <summary>API-19/API-20（2026-12-05）：builder 聚合终结符的三方言一致性。
/// <para>判据：同一数据、同一会话下 builder 聚合与 session 聚合逐值相等；
/// 派生表形态在 PostgreSQL / MySQL / SQLite 上生成合法 SQL。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class TriDialectAggregateTerminalTests
{
    private static async Task SeedAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        // 表名是常量（不得作为插值参数——表名不可参数化）；清空后插入固定行。
        await db.ExecuteAsync($"DELETE FROM cf_bulk_plain");
        await db.BulkInsertAsync(
        [
            new CfBulkPlainEntity { Id = 1, Name = "a", Amount = 1 },
            new CfBulkPlainEntity { Id = 2, Name = "b", Amount = 2 },
            new CfBulkPlainEntity { Id = 3, Name = "c", Amount = 3 },
        ]);
    }

    private static async Task AssertAggregatesMatchAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        long builderCount = await db.From<CfBulkPlainEntity>().CountAsync();
        long sessionCount = await db.CountAsync<CfBulkPlainEntity>();
        await Assert.That(builderCount).IsEqualTo(sessionCount);

        bool builderAny = await db.From<CfBulkPlainEntity>().Where($"amount = {3L}").AnyAsync();
        bool sessionAny = await db.AnyAsync<CfBulkPlainEntity>($"amount = {3L}");
        await Assert.That(builderAny).IsEqualTo(sessionAny);

        decimal builderSum = await db.From<CfBulkPlainEntity>().SumAsync(x => x.Amount);
        decimal sessionSum = await db.SumAsync<CfBulkPlainEntity>($"amount");
        await Assert.That(builderSum).IsEqualTo(sessionSum);

        long? builderMax = await db.From<CfBulkPlainEntity>().MaxAsync(x => x.Amount);
        long? sessionMax = await db.MaxAsync<CfBulkPlainEntity, long>($"amount");
        await Assert.That(builderMax).IsEqualTo(sessionMax);

        long? builderMin = await db.From<CfBulkPlainEntity>().MinAsync(x => x.Amount);
        long? sessionMin = await db.MinAsync<CfBulkPlainEntity, long>($"amount");
        await Assert.That(builderMin).IsEqualTo(sessionMin);

        double builderAvg = await db.From<CfBulkPlainEntity>().AvgAsync(x => x.Amount);
        double sessionAvg = await db.AvgAsync<CfBulkPlainEntity>($"amount");
        await Assert.That(builderAvg).IsEqualTo(sessionAvg);
    }

    [Test]
    public async Task BuilderAggregates_MatchSession_OnSqlite()
    {
        await using SharedSqliteDb shared = await SharedSqliteDb.CreateAsync("tri_agg");
        await using DataSession<SqliteProvider> db = await shared.OpenSessionAsync();
        await MirrorTable.EnsureAsync(db, SqlDialect.Sqlite);
        await SeedAsync(db);
        await AssertAggregatesMatchAsync(db);
    }

    [Test]
    public async Task BuilderAggregates_MatchSession_OnPostgreSql()
    {
        await using RemoteConformanceFixture<PostgreSqlProvider> fixture =
            await ConformanceDialects.PostgreSqlAsync();
        await SeedAsync(fixture.Session);
        await AssertAggregatesMatchAsync(fixture.Session);
    }

    [Test]
    public async Task BuilderAggregates_MatchSession_OnMySql()
    {
        await using RemoteConformanceFixture<MySqlProvider> fixture =
            await ConformanceDialects.MySqlAsync();
        await SeedAsync(fixture.Session);
        await AssertAggregatesMatchAsync(fixture.Session);
    }
}
