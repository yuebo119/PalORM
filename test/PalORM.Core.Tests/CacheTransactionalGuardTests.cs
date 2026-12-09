using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F10/F11/F17（2026-12-09）：结果缓存的正确性守卫——
/// ① 事务内与读路由查询不写共享缓存、命中路径同守卫（F10）；
/// ② EvictQueryCache 只清本会话连接桶（F11）；
/// ③ 结果缓存键并入 Take/Skip 实际值（F17）。</summary>
public sealed class CacheTransactionalGuardTests
{
    /// <summary>观测 Set/TryGet 调用的缓存替身（永不命中——逐步驱动每一路径）。</summary>
    private sealed class RecordingCache : IQueryCache
    {
        public int SetCalls;
        public int TryGetCalls;

        public bool TryGet<T>(string key, out T? value) where T : class
        {
            TryGetCalls++;
            value = null;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class => SetCalls++;

        public void Clear() { }
    }

    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync(
        string? connectionString = null, IQueryCache? cache = null)
    {
        var options = new DbOptions
        {
            ConnectionString = connectionString ?? $"Data Source=cache_guard_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            QueryCache = cache,
        };
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(options);
        await session.MigrateAsync();
        await session.ExecuteAsync($"INSERT INTO cache_guard_probe (id, v) VALUES ({1L}, {"a"})");
        return session;
    }

    [Test]
    public async Task TransactionalQuery_DoesNotWriteSharedCache()
    {
        var cache = new RecordingCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache: cache);

        await using (DbTransaction transaction = await session.BeginTransactionAsync())
        {
            _ = await session.From<CacheGuardProbe>().WithCache("tx-key").ToListAsync();
            await transaction.RollbackAsync();
        }
        await Assert.That(cache.SetCalls).IsEqualTo(0)
            .Because("事务内查询结果不得写入共享缓存（键不含事务身份/隔离级别，回滚后仍会命中）");
        await Assert.That(cache.TryGetCalls).IsEqualTo(0)
            .Because("事务内命中路径同样被守卫短路——不得读共享缓存里事务外的旧条目");

        // 事务外同 key：正常写缓存
        _ = await session.From<CacheGuardProbe>().WithCache("tx-key").ToListAsync();
        await Assert.That(cache.SetCalls).IsEqualTo(1);
        await Assert.That(cache.TryGetCalls).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task EvictQueryCache_ClearsOnlyCurrentConnectionBucket()
    {
        string csA = $"Data Source=evict_a_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        string csB = $"Data Source=evict_b_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using DataSession<SqliteProvider> sessionA = await CreateSessionAsync(csA);
        await using DataSession<SqliteProvider> sessionB = await CreateSessionAsync(csB);

        // 两库同 key 同形状各写一份缓存（连接桶不同）
        int aCached = (await sessionA.From<CacheGuardProbe>().WithCache("evict").ToListAsync()).Count;
        int bCached = (await sessionB.From<CacheGuardProbe>().WithCache("evict").ToListAsync()).Count;
        await Assert.That(aCached).IsEqualTo(1);
        await Assert.That(bCached).IsEqualTo(1);

        // 改两库数据（绕过缓存）后只清 A 的缓存
        await sessionA.ExecuteAsync($"INSERT INTO cache_guard_probe (id, v) VALUES ({2L}, {"b"})");
        await sessionB.ExecuteAsync($"INSERT INTO cache_guard_probe (id, v) VALUES ({2L}, {"b"})");
        sessionA.EvictQueryCache();

        int aAfter = (await sessionA.From<CacheGuardProbe>().WithCache("evict").ToListAsync()).Count;
        int bAfter = (await sessionB.From<CacheGuardProbe>().WithCache("evict").ToListAsync()).Count;

        await Assert.That(aAfter).IsEqualTo(2).Because("A 的缓存已清，重查看到新行");
        await Assert.That(bAfter).IsEqualTo(1)
            .Because("B 的连接桶不得被 A 的 Evict 清除（F11 收窄前是进程级全清 → B 会看到 2 行）");
    }

    [Test]
    public async Task CacheKey_IncludesTakeAndSkipValues()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync($"INSERT INTO cache_guard_probe (id, v) VALUES ({2L}, {"b"})");

        int firstPage = (await session.From<CacheGuardProbe>()
            .WithCache("paging").Take(1).ToListAsync()).Count;
        int secondPage = (await session.From<CacheGuardProbe>()
            .WithCache("paging").Take(2).ToListAsync()).Count;

        await Assert.That(firstPage).IsEqualTo(1);
        await Assert.That(secondPage).IsEqualTo(2)
            .Because("同 key 不同 Take 不得互相命中（F17 前 Take 值不进缓存键 → 返回 1 行）");
    }
}

[Table("cache_guard_probe")]
public sealed class CacheGuardProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
