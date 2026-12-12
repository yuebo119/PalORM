using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("q11_probe")]
internal sealed partial class Q11Probe
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

/// <summary>Q11（2026-12-12 全量重读审计缺陷 Q12）：连接串指纹缓存到会话。
/// <para><b>防什么</b>：原每次 <c>From&lt;T&gt;()</c> 都对连接串做一遍 FNV-1a 计算缓存作用域键——
/// 会话内 N 次查询 = N 次 O(len) 哈希。现会话建立/重建连接时算一次，builder 构造读现值。</para>
/// <para><b>串行纪律</b>：指纹计数器是进程级静态，并行测试的会话创建会污染读数——无参
/// <c>[NotInParallel]</c> 全局独占（带 key 的形态只与同 key 串行）。</para></summary>
[NotInParallel]
public sealed class ConnectionScopeKeyCacheTests
{
    [Test]
    public async Task SessionScopedBuilders_DoNotRecomputeFingerprintPerQuery()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=q11_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();

        long before = ConnectionStringFingerprint.ComputationsForTests;
#pragma warning disable PALORM005 // 只构造 builder、不执行数据库调用（验证构造期无指纹计算）
        for (int i = 0; i < 100; i++)
        {
            _ = session.From<Q11Probe>().Where($"id > {0L}");
        }
#pragma warning restore PALORM005
        long delta = ConnectionStringFingerprint.ComputationsForTests - before;

        await Assert.That(delta).IsEqualTo(0L)
            .Because("会话建立时已缓存指纹，From<T>() 不再逐次计算（Q11）");
    }

    [Test]
    public async Task SessionScopeKey_MatchesDirectComputation()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=q11b_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

        ulong cached = ((IQuerySessionResilience)session).ConnectionScopeKey;
        ulong computed = QueryBuilderShared.ComputeCacheScopeKey(
            session.BatchConnection, SqlDialect.Sqlite);

        await Assert.That(cached).IsEqualTo(computed);
    }

    [Test]
    public async Task ConnectionRebuild_RefreshesScopeKey()
    {
        // 判死重建后连接串不变时键值相等；本用例锁定重建路径确实走过刷新（与直接计算一致），
        // 而不是留下旧连接的指纹。
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=q11c_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();
        ulong before = ((IQuerySessionResilience)session).ConnectionScopeKey;

        // 判死（SQLite 的判死异常形态）→ 下一次操作触发重建
        session.MarkConnectionPoisoned(
            new InvalidOperationException("Read can only be called when the connection is open."));
        _ = await session.GetAsync<Q11Probe>(1L);

        ulong after = ((IQuerySessionResilience)session).ConnectionScopeKey;
        await Assert.That(after).IsEqualTo(before)
            .Because("重建后连接串未变，作用域键应保持一致");
        await Assert.That(after).IsEqualTo(
            QueryBuilderShared.ComputeCacheScopeKey(session.BatchConnection, SqlDialect.Sqlite));
    }
}
