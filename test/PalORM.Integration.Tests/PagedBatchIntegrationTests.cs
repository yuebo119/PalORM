// PALORM005（N+1 检测）：键集翻页的逐页循环与建行循环是被测行为本身（分页语义），
// 非反模式
#pragma warning disable PALORM005

using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>ToPageAsync 的单往返批路径（COUNT + 页 SELECT 一个 DbBatch）真库行为锁定。
/// <para>PG：无外部事务且默认隔离时 <b>不建事务</b>直接批执行；MySQL：沿用经典事务骨架
/// （RR 快照一致性不变），事务内把两次往返压成一次。</para>
/// <para>覆盖面：① 键集翻页全程（lastValue 续页）与经典路径结果逐位一致（PG 用强隔离强制、
/// MySQL 用拦截器强制）；② 空表零总数；③ 软删默认过滤同时作用于 COUNT 与页行；
/// ④ 外部事务内分页走批量形态且遵守回滚。</para>
/// <para><b>串行槽</b>：ExternalDatabase 用例统一挂 ExtBulkTable 守卫键（并发 CREATE TABLE
/// 会撞 pg_type 系统表唯一索引，B63 家族——ExternalDbIsolationInvariantTests 门禁锁定）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class PagedBatchIntegrationTests
{
    /// <summary>D1 用例的 WhereIn 键集（static readonly 避免 CA1861 的常量数组参数告警）。</summary>
    private static readonly long[] WhereInSeqs = [20L, 40L, 60L];

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_BatchedPath_KeysetWalkMatchesClassicPath()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await CreateRowsAsync(db, 25);

            // 默认形态（批路径）：25 行 pageSize 10 翻到底，lastValue 续页
            (List<List<long>> batchedPages, long total) = await WalkAllPagesAsync(db, 10);
            await Assert.That(total).IsEqualTo(25);
            await Assert.That(batchedPages.Count).IsEqualTo(3);
            await Assert.That(batchedPages[0].Count).IsEqualTo(10);
            await Assert.That(batchedPages[2].Count).IsEqualTo(5);
            // 降序续页：每页首行严格小于上一页末行
            await Assert.That(batchedPages[1][0]).IsLessThan(batchedPages[0][^1]);

            // 经典路径（强隔离门禁强制）：同一会话同一数据，结果逐位一致
            db.WithIsolationLevel(System.Data.IsolationLevel.RepeatableRead);
            (List<List<long>> classicPages, long classicTotal) = await WalkAllPagesAsync(db, 10);
            await Assert.That(classicTotal).IsEqualTo(total);
            for (int i = 0; i < 3; i++)
                await Assert.That(string.Join(",", classicPages[i])).IsEqualTo(string.Join(",", batchedPages[i]));
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_BatchedPath_EmptyTable_ReturnsZeroAndNoRows()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_page_batch (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL)");
            (List<PageBatchEntity> rows, long total) = await db.From<PageBatchEntity>()
                .ToPageAsync(10, o => o.Seq, descending: true);
            await Assert.That(total).IsEqualTo(0);
            await Assert.That(rows.Count).IsEqualTo(0);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    /// <summary>D1（2026-12-03）：批分页的 COUNT 参数经 Provider 拷贝（AddBatchParameterCopies）——
    /// 原手写 Name/DbType/Value 三件套把 PG 数组参数的 <c>NpgsqlDbType.Array|Bigint</c> 退化为
    /// <c>Unknown</c>（探针实证），COUNT 语句无法按正确线类型绑定数组参数，与页查询过滤结果
    /// 不一致或直接抛异常。本用例让 WhereIn 的数组参数同时进入 COUNT 与页 SELECT。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_BatchedPath_WhereInArrayParameter_BindsCountAndPageAlike()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await CreateRowsAsync(db, 10);

            // 默认形态（PG + 默认隔离 + 无拦截器）走批路径；WhereIn 的 PG 数组形态是 Eager 参数
            (List<PageBatchEntity> rows, long total) = await db.From<PageBatchEntity>()
                .WhereIn(o => o.Seq, WhereInSeqs)
                .ToPageAsync(10, o => o.Seq, descending: true);

            await Assert.That(total).IsEqualTo(3);
            await Assert.That(rows.Count).IsEqualTo(3);
            await Assert.That(string.Join(",", rows.Select(static r => r.Seq))).IsEqualTo("60,40,20");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    /// <summary>DIG-B2（2026-11-24）：批分页是第五个执行入口，直接用 _factory 物化全列实体，
    /// 不经过 ExecuteListAsync 的投影守卫。修复前 Select(...).ToPageAsync() 在 PG 默认批路径
    /// 静默返回全列，与「Select 投影必抛 NotSupportedException」契约分叉。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_BatchedPath_SelectProjection_Throws()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
        await db.ExecuteAsync($"CREATE TABLE palorm_page_batch (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL)");
        try
        {
            await Assert.That(async () => await db.From<PageBatchEntity>()
                    .Select(x => x.Seq)
                    .ToPageAsync(10, o => o.Seq, descending: true))
                .Throws<NotSupportedException>();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
        }
    }

    /// <summary>DIG-B1（2026-11-24）：批分页是 ToPageAsync 的默认路径，此前无判死置位——
    /// 外部终止连接后该入口不自愈，与 CHANGELOG 6.9.0「判死覆盖 ToPageAsync」承诺冲突。
    /// <para>F-05（2026-12-04 适配）：会话改为直通配置（零重试 + 熔断禁用）——默认弹性配置下
    /// 首次失败会在同一次调用内被重试吞掉（该形态由 TransientRetry 用例覆盖），
    /// 本用例只锁定"判死置位 → 下一次调用重建连接"的会话契约。</para></summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [Property("Category", "FaultInjection")]
    public async Task PG_ToPage_BatchedPath_ConnectionFault_SessionSelfHeals()
    {
        await using DataSession<PostgreSqlProvider> db = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
                MaxRetries = 0,
                CircuitBreakerThreshold = 0,
            });
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
        await db.ExecuteAsync($"CREATE TABLE palorm_page_batch (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL)");
        try
        {
            await db.InsertAsync(new PageBatchEntity { Id = 1, Seq = 1 });

            long backendPid = await db.ScalarAsync<long>($"SELECT pg_backend_pid()");
            await using (var killer = await TestDb.PostgreSqlAsync())
                await killer.ExecuteAsync($"SELECT pg_terminate_backend(({backendPid})::int)");

            Exception? first = null;
            try
            {
                _ = await db.From<PageBatchEntity>().ToPageAsync(10, o => o.Seq, descending: true);
            }
            catch (Exception ex) { first = ex; }
            await Assert.That(first).IsNotNull();

            // 判死置位后下一次调用自动重连成功（修复前持续使用坏连接，此处抛异常）
            (List<PageBatchEntity> rows, long total) = await db.From<PageBatchEntity>()
                .ToPageAsync(10, o => o.Seq, descending: true);
            await Assert.That(total).IsEqualTo(1);
            await Assert.That(rows.Count).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
        }
    }

    /// <summary>F-05（2026-12-04）：批分页的弹性重试在<b>同一次</b> ToPageAsync 调用内完成——
    /// 首尝试的物理连接被外部终止（DbException.IsTransient=true），重试必须按会话现值重建
    /// 连接、并为新批命令重新拷贝页/COUNT 参数。修复前内核捕获连接快照或复用已挂载的
    /// 参数实例，重试会在旧连接/参数归属上再次失败。本用例不预先手动触发失败：调用直接
    /// 成功即证明"失败→重试→新连接"链路完整。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [Property("Category", "FaultInjection")]
    public async Task PG_ToPage_BatchedPath_TransientRetry_RebuildsAndRebindsParameters()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await CreateRowsAsync(db, 25);
            long backendPid = await db.ScalarAsync<long>($"SELECT pg_backend_pid()");
            await using (var killer = await TestDb.PostgreSqlAsync())
                await killer.ExecuteAsync($"SELECT pg_terminate_backend(({backendPid})::int)");

            // WhereIn 的数组参数同时进入 COUNT 与页 SELECT（参数拷贝面），
            // 重试后两条语句都必须重新绑定成功（D1 拷贝 + F-05 每次尝试拷贝）
            (List<PageBatchEntity> rows, long total) = await db
                .From<PageBatchEntity>()
                .WhereIn(o => o.Seq, WhereInSeqs)
                .ToPageAsync(10, o => o.Seq, descending: true);

            await Assert.That(total).IsEqualTo(3);
            await Assert.That(rows.Count).IsEqualTo(3);
            await Assert.That(rows[0].Seq).IsEqualTo(60);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    /// <summary>D2（2026-12-03）：批量插入的连接判死自愈——原 DataSession.BulkInsertAsync 直传
    /// 会话字段 <c>_conn</c>，判死后没有重建入口（单行路径经 CreateCommand 有、批删/批更新经
    /// CreateCommand 同样有）。修复后经 BatchConnection 取会话现值：单次失败标脏后，下一次
    /// 批量插入自动重建连接。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [Property("Category", "FaultInjection")]
    public async Task PG_BulkInsert_ConnectionFault_NextBulkInsertSelfHeals()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await CreateRowsAsync(db, 3);

            long backendPid = await db.ScalarAsync<long>($"SELECT pg_backend_pid()");
            await using (var killer = await TestDb.PostgreSqlAsync())
                await killer.ExecuteAsync($"SELECT pg_terminate_backend(({backendPid})::int)");

            Exception? first = null;
            try
            {
                _ = await db.BulkInsertAsync([new PageBatchEntity { Id = 100, Seq = 100 }]);
            }
            catch (Exception ex) { first = ex; }
            await Assert.That(first).IsNotNull();

            // 判死标记置位后，下一次批量插入经 BatchConnection 重建并成功（修复前持续失败）
            long inserted = await db.BulkInsertAsync([new PageBatchEntity { Id = 101, Seq = 101 }]);
            await Assert.That(inserted).IsEqualTo(1);
            await Assert.That(await db.CountAsync<PageBatchEntity>()).IsEqualTo(4);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_BatchedPath_SoftDeleteFilterAppliesToCountAndRows()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch_sd");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_page_batch_sd (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL, deleted_at TIMESTAMP)");
            for (int i = 1; i <= 6; i++)
                await db.InsertAsync(new PageBatchSoftDeleteEntity { Id = i, Seq = i * 10 });
            await db.DeleteAsync<PageBatchSoftDeleteEntity>(2);   // 软删一行 → 过滤后 5 行

            (List<PageBatchSoftDeleteEntity> rows, long total) = await db.From<PageBatchSoftDeleteEntity>()
                .ToPageAsync(3, o => o.Seq, descending: true);
            await Assert.That(total).IsEqualTo(5);
            await Assert.That(rows.Count).IsEqualTo(3);
            await Assert.That(rows.Any(static r => r.Id == 2)).IsFalse();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch_sd");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_ToPage_InterceptorPresent_FallsBackToClassicPathCorrectly()
    {
        // 门禁反向验证：拦截器在场走经典事务路径（拦截器三段式与事务编排留在经典路径）
        CountingTestInterceptor interceptor = new();
        DbOptions options = new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
            Interceptors = [interceptor],
        };
        await using DataSession<PostgreSqlProvider> db = await DataSession<PostgreSqlProvider>.CreateAsync(options);
        try
        {
            await CreateRowsAsync(db, 7);
            (List<PageBatchEntity> rows, long total) = await db.From<PageBatchEntity>()
                .ToPageAsync(3, o => o.Seq, descending: true);
            await Assert.That(total).IsEqualTo(7);
            await Assert.That(rows.Count).IsEqualTo(3);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ToPage_BatchedInTransaction_MatchesClassicPath()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        try
        {
            await CreateRowsAsync(db, 8);
            (List<List<long>> batchedPages, long total) = await WalkAllPagesAsync(db, 3);
            await Assert.That(total).IsEqualTo(8);
            await Assert.That(batchedPages.Count).IsEqualTo(3);

            // 拦截器在场 → 门禁回退经典事务路径；结果必须与批形态逐位一致
            CountingTestInterceptor interceptor = new();
            DbOptions options = new()
            {
                ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
                Interceptors = [interceptor],
            };
            await using DataSession<MySqlProvider> classic =
                await DataSession<MySqlProvider>.CreateAsync(options);
            (List<List<long>> classicPages, long classicTotal) = await WalkAllPagesAsync(classic, 3);
            await Assert.That(classicTotal).IsEqualTo(total);
            for (int i = 0; i < batchedPages.Count; i++)
                await Assert.That(string.Join(",", classicPages[i])).IsEqualTo(string.Join(",", batchedPages[i]));
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ToPage_WithinExternalTransaction_HonorsRollback()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_page_batch (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL)");
            await using (var transaction = await db.BeginTransactionAsync())
            {
                List<PageBatchEntity> seed = [];
                for (int i = 1; i <= 8; i++)
                    seed.Add(new PageBatchEntity { Id = i, Seq = i * 10L });
                await db.BulkInsertAsync(seed);
                // 外部事务在场地：两次往返打进该事务（DbBatch.Transaction = 外部事务）
                (List<PageBatchEntity> rows, long total) = await db.From<PageBatchEntity>()
                    .ToPageAsync(3, o => o.Seq, descending: true);
                await Assert.That(total).IsEqualTo(8);
                await Assert.That(rows.Count).IsEqualTo(3);
                await transaction.RollbackAsync();
            }
            await Assert.That(await db.CountAsync<PageBatchEntity>()).IsEqualTo(0);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
            await db.DisposeAsync();
        }
    }

    private static async Task CreateRowsAsync<TProvider>(DataSession<TProvider> db, int count)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_page_batch");
        await db.ExecuteAsync(
            $"CREATE TABLE palorm_page_batch (id BIGINT PRIMARY KEY, seq BIGINT NOT NULL)");
        List<PageBatchEntity> seed = [];
        for (int i = 1; i <= count; i++)
            seed.Add(new PageBatchEntity { Id = i, Seq = i * 10L });
        await db.BulkInsertAsync(seed);
    }

    /// <summary>键集翻页到底：返回每页的 seq 键集与首页带回的 Total。</summary>
    private static async Task<(List<List<long>> Pages, long Total)> WalkAllPagesAsync<TProvider>(
        DataSession<TProvider> db, int pageSize)
        where TProvider : IDbProvider
    {
        var pages = new List<List<long>>();
        long? lastValue = null;
        long total = 0;
        bool first = true;
        while (true)
        {
            (List<PageBatchEntity> rows, long pageTotal) = await db.From<PageBatchEntity>()
                .ToPageAsync(pageSize, o => o.Seq, lastValue, descending: true);
            if (first)
            {
                total = pageTotal;
                first = false;
            }
            if (rows.Count == 0)
                break;
            pages.Add([.. rows.Select(static r => r.Seq)]);
            lastValue = rows[^1].Seq;
        }
        return (pages, total);
    }
}

[Table("palorm_page_batch")]
internal sealed partial class PageBatchEntity
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("seq")]
    public long Seq { get; set; }
}

[Table("palorm_page_batch_sd")]
[SoftDelete]
internal sealed partial class PageBatchSoftDeleteEntity
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("seq")]
    public long Seq { get; set; }

    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }
}
