using System.Data.Common;
using System.Runtime.CompilerServices;
using MySqlConnector;
using PalORM.MySql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T04（2026-12-20 全量审计）：连接配置档案生命周期——池持有不可变配置副本与独立的
/// 改写计划缓存；原 options 不被登记；<c>with</c> 产生的新配置不复用旧档案；池释放后档案可回收；
/// 池化会话的配置与租期绑定。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接/池/会话在 using 声明内释放；测试不打开外部数据库。")]
public sealed class ConnectionProfileLifecycleTests
{
    [Test]
    public async Task PoolCreate_AttachesPoolOwnedProfile_WithoutMutatingOriginalOptions()
    {
        var original = new DbOptions { ConnectionString = "Data Source=:memory:" };
        await using DataSessionPool<SqliteProvider> pool = DataSessionPool<SqliteProvider>.Create(original, maxIdleSize: 1);

        await Assert.That(ReferenceEquals(pool.PoolOptionsForTests, original)).IsFalse()
            .Because("池使用配置副本建立档案，不把档案绑到调用方持有的 options 实例");
        await Assert.That(DbOptionsRewritePlanCache.TryGet(original) is null).IsTrue()
            .Because("调用方原始 options 不被登记到弱表");
        await Assert.That(pool.RewritePlanCacheForTests is not null).IsTrue()
            .Because("池档案必须绑定独立改写计划缓存");
    }

    [Test]
    public async Task PoolCreate_SameOptionsTwice_GetSeparateProfiles()
    {
        var options = new DbOptions { ConnectionString = "Data Source=:memory:" };
        await using DataSessionPool<SqliteProvider> first = DataSessionPool<SqliteProvider>.Create(options, maxIdleSize: 1);
        await using DataSessionPool<SqliteProvider> second = DataSessionPool<SqliteProvider>.Create(options, maxIdleSize: 1);

        await Assert.That(ReferenceEquals(first.RewritePlanCacheForTests, second.RewritePlanCacheForTests)).IsFalse()
            .Because("两个池即使由同一 options 创建也必须持有各自档案");
    }

    [Test]
    public async Task WithExpression_DoesNotReusePoolProfile()
    {
        await using DataSessionPool<SqliteProvider> pool = DataSessionPool<SqliteProvider>.Create(
            new DbOptions { ConnectionString = "Data Source=:memory:" }, maxIdleSize: 1);
        DbOptions derived = pool.PoolOptionsForTests with { MaxPoolSize = 33 };
        derived.Validate();

        await Assert.That(DbOptionsRewritePlanCache.TryGet(derived) is null).IsTrue()
            .Because("with 产生新配置实例时不复用旧档案（档案由池创建时重新建立）");
        await Assert.That(derived.MaxPoolSize).IsEqualTo(33);
    }

    [Test]
    public async Task PooledSession_UsesPoolProfile_AndWithTimeoutKeepsConnectionProfile()
    {
        await using DataSessionPool<SqliteProvider> pool = DataSessionPool<SqliteProvider>.Create(
            new DbOptions { ConnectionString = "Data Source=:memory:" }, maxIdleSize: 1);
        ConnectionRewritePlanCache poolCache = pool.RewritePlanCacheForTests!;

        DataSession<SqliteProvider> session = await pool.RentAsync();
        try
        {
            await Assert.That(ReferenceEquals(
                DbOptionsRewritePlanCache.TryGet(session.OptionsSnapshotForTests), poolCache)).IsTrue()
                .Because("池化会话使用池配置快照（同一档案）");

            session.WithTimeout(TimeSpan.FromSeconds(5));
            await Assert.That(ReferenceEquals(
                DbOptionsRewritePlanCache.TryGet(session.OptionsSnapshotForTests), poolCache)).IsTrue()
                .Because("WithTimeout 只改超时，不改连接配置——档案延续给新配置快照");
            await Assert.That(session.OptionsSnapshotForTests.CommandTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await session.DisposeAsync();
        }

        // 归还后再次租用：瞬态覆写已复位回池基准配置，档案保持
        DataSession<SqliteProvider> second = await pool.RentAsync();
        try
        {
            await Assert.That(ReferenceEquals(second.OptionsSnapshotForTests, pool.PoolOptionsForTests)).IsTrue()
                .Because("归还后租期配置复位回池基准配置");
            await Assert.That(ReferenceEquals(
                DbOptionsRewritePlanCache.TryGet(second.OptionsSnapshotForTests), poolCache)).IsTrue();
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    [Test]
    public async Task PooledConnectionCreation_UsesPoolProfileCache_NotProviderStaticCache()
    {
        // MySQL Provider 的改写计划命中池档案缓存，不落入进程级静态缓存。
        string dbName = $"pool_profile_{Guid.NewGuid():N}";
        string cs = $"Server=localhost;Database={dbName}";
        var options = new DbOptions
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 13 },
        };
        await using DataSessionPool<MySqlProvider> pool = DataSessionPool<MySqlProvider>.Create(options);
        DbOptions poolOptions = pool.PoolOptionsForTests;
        ConnectionRewriteKey key = ConnectionRewriteKey.Create(
            ConnectionRewriteProvider.MySql, cs, poolOptions);

        using (DbConnection conn = MySqlProvider.CreateConnection(cs, poolOptions))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(13u);
            await Assert.That(builder.Database).IsEqualTo(dbName);
        }

        await Assert.That(pool.RewritePlanCacheForTests!.TryGet(key, out _)).IsTrue()
            .Because("池配置档案缓存应命中本次改写计划");
        bool inStaticCache = MySqlProvider.RewritePlanCacheForTests.SnapshotForTests()
            .Any(plan => plan.PlainConnectionString?.Contains(dbName, StringComparison.Ordinal) == true
                || (plan.Settings is not null && plan.Settings.Any(setting =>
                    setting.Value?.ToString()?.Contains(dbName, StringComparison.Ordinal) == true)));
        await Assert.That(inStaticCache).IsFalse()
            .Because("池档案配置不得落入 Provider 进程级静态缓存（多租户生命周期隔离）");
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "S1215",
        Justification = "验证池释放后配置档案可被回收必须触发一次 GC；弱引用断言只在本用例内使用。")]
    public async Task PoolDispose_ReleasesProfile()
    {
        (WeakReference PoolOptions, WeakReference Cache) refs = await CreatePoolAndCaptureWeakReferencesAsync();
        for (int attempt = 0; attempt < 3 && (refs.PoolOptions.IsAlive || refs.Cache.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        await Assert.That(refs.Cache.IsAlive).IsFalse()
            .Because("释放池且无引用后，配置档案（改写计划缓存）应可被回收");
        await Assert.That(refs.PoolOptions.IsAlive).IsFalse()
            .Because("释放池且无引用后，池配置副本应可被回收");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference PoolOptions, WeakReference Cache)> CreatePoolAndCaptureWeakReferencesAsync()
    {
        DataSessionPool<SqliteProvider> pool = DataSessionPool<SqliteProvider>.Create(
            new DbOptions { ConnectionString = "Data Source=:memory:" }, maxIdleSize: 1);
        DbOptions poolOptions = pool.PoolOptionsForTests;
        ConnectionRewritePlanCache cache = pool.RewritePlanCacheForTests!;
        await pool.DisposeAsync();
        return (new WeakReference(poolOptions), new WeakReference(cache));
    }
}
