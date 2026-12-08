using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[NotInParallel("CacheStore")]
public sealed class QueryCacheInjectionTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync(IQueryCache? cache = null)
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            QueryCache = cache
        });
        await session.ExecuteAsync(
            $"CREATE TABLE qcache_items (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        return session;
    }

    [Test]
    public async Task InjectedCache_IsUsedInsteadOfProcessDefault()
    {
        // r19/T-P3-18：原断言依赖进程级默认 CacheStore 状态（跨测试耦合）——
        // 改为计数缓存：注入实例收到 TryGet+Set 即证明未落到默认实例
        var cache = new CountingCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "A" });

        await session.From<QueryCacheEntity>()
            .WithCache("inject-key", TimeSpan.FromMinutes(1)).ToListAsync();

        await Assert.That(cache.TryGetCalls).IsEqualTo(1);
        await Assert.That(cache.SetCalls).IsEqualTo(1);
    }

    [Test]
    public async Task SelectProjection_WithCachedKey_StillThrows()
    {
        // E8-01（2026-11-24）：缓存命中在投影守卫之前 return，同 key 先被全实体查询填充后，
        // 带 Select 的查询会绕过守卫、静默返回全列实体。这里锁定守卫必须先于缓存命中。
        var cache = new CountingCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "A" });

        // 第一次：全实体查询填充缓存 key
        _ = await session.From<QueryCacheEntity>()
            .WithCache("projection-key", TimeSpan.FromMinutes(1)).ToListAsync();

        // 第二次：同 key + Select 投影——缓存已命中，修复前直接返回全列，不抛
        await Assert.That(async () => await session.From<QueryCacheEntity>()
                .WithCache("projection-key", TimeSpan.FromMinutes(1))
                .Select(x => x.Name)
                .ToListAsync())
            .Throws<NotSupportedException>()
            .WithMessage(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.",
                StringComparison.Ordinal);
    }

    [Test]
    public async Task SelectProjection_ToPageAsync_StillThrows()
    {
        // DIG-B2（2026-11-24）：ToPageAsync 是第五个执行入口，批分页内核不经过
        // ExecuteListAsync 的投影守卫。这里锁定守卫在 ToPageEntry 入口即触发——修复前
        // 该调用静默返回全列实体（SQLite 走经典路径虽间接触发，PG 批路径则绕过）。
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.From<QueryCacheEntity>()
                .Select(x => x.Name)
                .ToPageAsync(10, x => x.Id))
            .Throws<NotSupportedException>()
            .WithMessage(
                "Partial Select projection is not supported for entity queries; use the full entity query or an explicit QueryAsync projection type.",
                StringComparison.Ordinal);
    }

    [Test]
    public async Task TwoSessions_WithSeparateCaches_AreIsolated()
    {
        var cacheA = new BoundedQueryCache();
        var cacheB = new BoundedQueryCache();
        await using DataSession<SqliteProvider> sessionA = await CreateSessionAsync(cacheA);
        await using DataSession<SqliteProvider> sessionB = await CreateSessionAsync(cacheB);
        await sessionA.InsertAsync(new QueryCacheEntity { Name = "A" });

        var fromA = await sessionA.From<QueryCacheEntity>()
            .WithCache("same-key", TimeSpan.FromMinutes(1)).ToListAsync();
        var fromB = await sessionB.From<QueryCacheEntity>()
            .WithCache("same-key", TimeSpan.FromMinutes(1)).ToListAsync();

        // B 库为空表：同 key 不同缓存实例互不串数据
        await Assert.That(fromA.Count).IsEqualTo(1);
        await Assert.That(fromB.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SameUserKey_DifferentQueryShape_DoesNotServeWrongResult()
    {
        // F01 锁定（2026-12-04，P0-01）：原缓存 key 只有租户作用域 + 用户 key——
        // 同一 key 先被全量查询填充后，带 Where 的查询直接命中全量结果（静默串数据）。
        // 形状哈希并入 key 后，同 key 不同形状必 miss。
        var cache = new BoundedQueryCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "a" });
        await session.InsertAsync(new QueryCacheEntity { Name = "b" });

        var all = await session.From<QueryCacheEntity>()
            .WithCache("shape-collision-key", TimeSpan.FromMinutes(1)).ToListAsync();
        var filtered = await session.From<QueryCacheEntity>()
            .Where($"name = {"a"}")
            .WithCache("shape-collision-key", TimeSpan.FromMinutes(1)).ToListAsync();

        await Assert.That(all.Count).IsEqualTo(2);
        await Assert.That(filtered.Count).IsEqualTo(1);
        await Assert.That(filtered[0].Name).IsEqualTo("a");
    }

    [Test]
    public async Task SameUserKey_DifferentDatabase_DoesNotServeWrongResult()
    {
        // F02 锁定（2026-12-04，P0-02）：单一缓存实例 + 两个连接串（多库部署）——
        // 原默认/注入缓存按键直接命中，B 库查询拿到 A 库结果集（静默串库）。
        // 连接作用域键（连接串指纹异或方言）并入 key 后，跨库结构性不命中。
        string pathA = Path.Combine(Path.GetTempPath(), $"palorm-cache-a-{Guid.NewGuid():N}.db");
        string pathB = Path.Combine(Path.GetTempPath(), $"palorm-cache-b-{Guid.NewGuid():N}.db");
        string csA = $"Data Source={pathA}";
        string csB = $"Data Source={pathB}";
        var cache = new BoundedQueryCache();
        try
        {
            await using var sessionA = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = csA, QueryCache = cache });
            await using var sessionB = await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = csB, QueryCache = cache });
            await sessionA.ExecuteAsync(
                $"CREATE TABLE qcache_items (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
            await sessionB.ExecuteAsync(
                $"CREATE TABLE qcache_items (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
            await sessionA.InsertAsync(new QueryCacheEntity { Name = "only-a" });

            var fromA = await sessionA.From<QueryCacheEntity>()
                .WithCache("cross-db-key", TimeSpan.FromMinutes(1)).ToListAsync();
            var fromB = await sessionB.From<QueryCacheEntity>()
                .WithCache("cross-db-key", TimeSpan.FromMinutes(1)).ToListAsync();

            await Assert.That(fromA.Count).IsEqualTo(1);
            await Assert.That(fromB.Count).IsEqualTo(0);
        }
        finally
        {
            // 只清本用例连接串的池（同 SqliteConnectionStateTests 惯例）。
            using (var pooledA = new SqliteConnection(csA))
                SqliteConnection.ClearPool(pooledA);
            using (var pooledB = new SqliteConnection(csB))
                SqliteConnection.ClearPool(pooledB);
            foreach (string path in new[] { pathA, pathA + "-wal", pathA + "-shm",
                pathB, pathB + "-wal", pathB + "-shm" }.Where(File.Exists))
            {
                File.Delete(path);
            }
        }
    }

    // 注：BoundedQueryCache 的容量契约（满员拒新键、满员允许更新既有键）由
    // CacheStoreTests.Set_BeyondCapacity_StopsAtLimit 用 50 键打满 maxEntries:8 覆盖，
    // 断言更强（hits == 8 精确计数 + 满员更新值校验）。原
    // BoundedCache_AtCapacity_RejectsNewEntriesInsteadOfGrowing 与
    // BoundedCache_ExistingKeyUpdate_BypassesCapacityCheck 是其弱化子集，已删除。
    // 本文件保留注入/租户/驱逐三面（那些是会话级行为，CacheStoreTests 不覆盖）。

    [Test]
    public async Task BoundedCache_AtCapacity_EvictsExpiredThenAccepts()
    {
        var cache = new BoundedQueryCache(maxEntries: 2);
        cache.Set("expired", new List<string> { "x" }, TimeSpan.FromMilliseconds(1));
        cache.Set("live", new List<string> { "y" }, TimeSpan.FromMinutes(5));
        await Task.Delay(30);

        cache.Set("fresh", new List<string> { "z" }, TimeSpan.FromMinutes(5));

        await Assert.That(cache.TryGet("fresh", out List<string>? _)).IsTrue();
        await Assert.That(cache.TryGet("live", out List<string>? _)).IsTrue();
    }

    [Test]
    public async Task ToPageAsync_DoesNotWriteUserCacheKey()
    {
        // r9-SA/r10-N3（r11.5 片 B 揭穿后真交付——"声称未交付"第三例）：
        // 页截断结果不得写入用户缓存键——同键 ToListAsync 将静默命中单页子集（ITM-406 族）
        var cache = new BoundedQueryCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "A" });
        await session.InsertAsync(new QueryCacheEntity { Name = "B" });

        _ = await session.From<QueryCacheEntity>()
            .WithCache("page-key", TimeSpan.FromMinutes(1))
            .ToPageAsync(1, x => x.Id);

        await Assert.That(cache.TryGet("page-key", out List<QueryCacheEntity>? _)).IsFalse();
    }

    // ─── ADR-L：多租户缓存结构性隔离 ─────────────────────────────

    private static async Task<DataSession<SqliteProvider>> CreateTenantSessionAsync(IQueryCache cache, string tenant)
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            QueryCache = cache
        });
        await session.ExecuteAsync(
            $"CREATE TABLE tenant_cache_probe (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, tenant_id TEXT NOT NULL)");
        session.WithTenant(tenant);
        return session;
    }

    [Test]
    public async Task TenantScope_SharedCache_SameUserKey_NoCrossTenantLeak()
    {
        // ADR-L 核心防线：两个租户会话共享同一缓存实例、同一 userKey——修复前 B 命中
        // A 的条目拿到 A 的数据（静默串租），结构性前缀后 B 必 miss、只见到自己库的数据。
        // SQLite :memory: 每会话独立库：B 库为空，命中 A 缓存即铁证。
        var shared = new BoundedQueryCache();
        await using DataSession<SqliteProvider> sessionA = await CreateTenantSessionAsync(shared, "a");
        await using DataSession<SqliteProvider> sessionB = await CreateTenantSessionAsync(shared, "b");
        await sessionA.InsertAsync(new TenantCacheEntity { Name = "alpha", TenantId = "a" });

        var fromA = await sessionA.From<TenantCacheEntity>()
            .WithCache("shared-key", TimeSpan.FromMinutes(1)).ToListAsync();
        var fromB = await sessionB.From<TenantCacheEntity>()
            .WithCache("shared-key", TimeSpan.FromMinutes(1)).ToListAsync();

        await Assert.That(fromA.Count).IsEqualTo(1);
        await Assert.That(fromA[0].Name).IsEqualTo("alpha");
        await Assert.That(fromB.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TenantScope_IgnoreFilters_UsesAllNamespace()
    {
        // ADR-L：多租户会话 IgnoreFilters 的全量查询走 __all__ 命名空间——与租户命名空间
        // 互不可见（修复前同 userKey 直接命中租户条目，全量调用方拿到过滤子集）。
        var shared = new BoundedQueryCache();
        await using DataSession<SqliteProvider> sessionA = await CreateTenantSessionAsync(shared, "a");
        await using DataSession<SqliteProvider> sessionAll = await CreateTenantSessionAsync(shared, "c");
        await sessionA.InsertAsync(new TenantCacheEntity { Name = "alpha", TenantId = "a" });
        sessionAll.IgnoreFilters();
        await sessionAll.InsertAsync(new TenantCacheEntity { Name = "gamma", TenantId = "c" });

        var fromA = await sessionA.From<TenantCacheEntity>()
            .WithCache("shared-key", TimeSpan.FromMinutes(1)).ToListAsync();
        var fromAll = await sessionAll.From<TenantCacheEntity>()
            .WithCache("shared-key", TimeSpan.FromMinutes(1)).ToListAsync();

        await Assert.That(fromA.Count).IsEqualTo(1);
        await Assert.That(fromA[0].Name).IsEqualTo("alpha");
        await Assert.That(fromAll.Count).IsEqualTo(1);
        await Assert.That(fromAll[0].Name).IsEqualTo("gamma");
    }

    [Test]
    public async Task TenantScope_SingleTenant_KeyHasNoTenantNamespace()
    {
        // ADR-L：单租户会话（未 WithTenant）不加租户命名空间段。
        // F01/F02（2026-12-04）：框架内部前缀（连接作用域 + 形状哈希，定长 hex）恒在——
        // P0-01/P0-02 修复后 key 不再原样，故断言改为"无租户段 + 以用户 key 结尾"。
        var cache = new RecordingCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "solo" });

        await session.From<QueryCacheEntity>()
            .WithCache("plain-key", TimeSpan.FromMinutes(1)).ToListAsync();

        await Assert.That(cache.SetKeys.Count).IsEqualTo(1);
        string key = cache.SetKeys[0];
        await Assert.That(key.EndsWith(":plain-key", StringComparison.Ordinal)).IsTrue();
        await Assert.That(key.Contains("__t:", StringComparison.Ordinal)).IsFalse();
        await Assert.That(key.Contains("__all__", StringComparison.Ordinal)).IsFalse();
        await Assert.That(key.StartsWith("#c", StringComparison.Ordinal)).IsTrue();
    }

    // ─── ADR-O C3：EvictQueryCache 写后显式失效 ─────────────────────

    [Test]
    public async Task EvictQueryCache_InjectedInstance_IsCleared()
    {
        // F01/F02（2026-12-04）：缓存键含框架内部前缀（连接作用域 + 形状哈希），
        // 用户 key 不再是实例内原样键——断言改用行为口径（Evict 后重查读到新行）。
        var cache = new CountingCache();
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(cache);
        await session.InsertAsync(new QueryCacheEntity { Name = "A" });

        await session.From<QueryCacheEntity>()
            .WithCache("evict-injected", TimeSpan.FromMinutes(1)).ToListAsync();
        await Assert.That(cache.SetCalls).IsEqualTo(1);

        await session.InsertAsync(new QueryCacheEntity { Name = "B" });
        session.EvictQueryCache();

        // 条目清空，下一次同键查询重新物化（写后读一致的行为前提）
        var reread = await session.From<QueryCacheEntity>()
            .WithCache("evict-injected", TimeSpan.FromMinutes(1)).ToListAsync();
        await Assert.That(reread.Count).IsEqualTo(2);
        await Assert.That(cache.SetCalls).IsEqualTo(2);
    }

    [Test]
    public async Task EvictQueryCache_WriteRecipe_SecondQuerySeesNewRow()
    {
        // ADR-O recipe 端到端锁定：写后 Evict，同键再查读到新行（不 Evict 则 TTL 窗口内是旧行）
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.InsertAsync(new QueryCacheEntity { Name = "first" });

        var firstRead = await session.From<QueryCacheEntity>()
            .WithCache("evict-recipe", TimeSpan.FromMinutes(1)).ToListAsync();
        await Assert.That(firstRead.Count).IsEqualTo(1);

        await session.InsertAsync(new QueryCacheEntity { Name = "second" });
        session.EvictQueryCache();

        var secondRead = await session.From<QueryCacheEntity>()
            .WithCache("evict-recipe", TimeSpan.FromMinutes(1)).ToListAsync();
        await Assert.That(secondRead.Count).IsEqualTo(2);
    }

    [Test]
    public async Task EvictQueryCache_NoInjection_ClearsProcessDefault()
    {
        // 口径锁定：未注入 QueryCache 的会话，Evict 清空 CacheStore.Default（分桶缓存）。
        // F02（2026-12-04）：默认实例改为按连接指纹分桶后，QueryBuilder 写入的是连接桶
        // （CacheStore.TryGet 静态入口读共享桶，两者不再是同一存储），故断言改为
        // "Evict 后会话重查反映新数据"的行为口径。唯一 key 防与其他测试的默认实例状态串扰。
        var key = $"evict-default-{Guid.NewGuid():N}";
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.InsertAsync(new QueryCacheEntity { Name = "A" });

        await session.From<QueryCacheEntity>()
            .WithCache(key, TimeSpan.FromMinutes(1)).ToListAsync();

        await session.InsertAsync(new QueryCacheEntity { Name = "B" });
        session.EvictQueryCache();

        var reread = await session.From<QueryCacheEntity>()
            .WithCache(key, TimeSpan.FromMinutes(1)).ToListAsync();
        await Assert.That(reread.Count).IsEqualTo(2);
    }

    /// <summary>记录实际收到的 key（ADR-L 行为断言用——前缀是否编入、是否原样）。</summary>
    private sealed class RecordingCache : IQueryCache
    {
        internal List<string> SetKeys { get; } = [];
        private readonly Dictionary<string, object> _store = [];

        public bool TryGet<T>(string key, out T? value) where T : class
        {
            if (_store.TryGetValue(key, out object? cached) && cached is T typed)
            {
                value = typed;
                return true;
            }
            value = null;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class
        {
            SetKeys.Add(key);
            _store[key] = value;
        }

        public void Clear() => _store.Clear();
    }

    /// <summary>r19/T-P3-18 计数缓存——记录 TryGet/Set 调用次数，锁定注入实例被真实使用。</summary>
    private sealed class CountingCache : IQueryCache
    {
        internal int TryGetCalls;
        internal int SetCalls;
        private readonly Dictionary<string, object> _store = [];

        public bool TryGet<T>(string key, out T? value) where T : class
        {
            TryGetCalls++;
            if (_store.TryGetValue(key, out object? cached) && cached is T typed)
            {
                value = typed;
                return true;
            }
            value = null;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan? ttl = null) where T : class
        {
            SetCalls++;
            _store[key] = value;
        }

        public void Clear() => _store.Clear();
    }
}

#region Test Entities
[Table("qcache_items")]
internal sealed partial class QueryCacheEntity
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}

[TenantAware]
[Table("tenant_cache_probe")]
internal sealed partial class TenantCacheEntity
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
    [Column("tenant_id")]
    public string TenantId { get; set; } = "";
}
#endregion
