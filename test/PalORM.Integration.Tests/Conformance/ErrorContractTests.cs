using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests.Conformance;

/// <summary>B 层错误契约（方案 §5.3，E1 到 E9）。
/// <para>E1/E2/E3/E5/E6/E8 在 SQLite 上验证；E4（超时）、E7（列长度截断）、E9（PG 非 Utc）
/// 需要真库方言的强制行为，单独成因分组的测试。</para>
/// <para>E3 的熔断器是 <c>internal</c>，只能经公开行为观察：制造一次最终失败后，
/// 下一次调用必须直接抛 <c>CircuitBreakerOpenException</c>。</para></summary>
public sealed class ErrorContractTests
{
    private static async ValueTask<(SharedSqliteDb Shared, DataSession<SqliteProvider> Db)> OpenAsync(
        string libraryName, CancellationToken ct = default)
    {
        SharedSqliteDb shared = await SharedSqliteDb.CreateAsync(libraryName, ct);
        DataSession<SqliteProvider> db = await shared.OpenSessionAsync(ct);
        return (shared, db);
    }

    internal static IReadOnlyList<ContractEntry> Errors { get; } =
    [
        new("E1",
            "带 [ConcurrencyCheck] 的实体，用陈旧 Version 更新",
            "抛 ConcurrencyConflictException，行内容不被改写",
            "API参考.md 基础注解（[ConcurrencyCheck]）+ Exceptions.cs",
            async name =>
            {
                (SharedSqliteDb shared, DataSession<SqliteProvider> db) = await OpenAsync(name);
                await using SharedSqliteDb scope = shared;
                await using DataSession<SqliteProvider> session = db;
                CfVersionedEntity inserted = await session.InsertAsync(new CfVersionedEntity { Name = "v1", Version = 0 });
                CfVersionedEntity first = (await session.GetAsync<CfVersionedEntity>(inserted.Id))!;
                CfVersionedEntity stale = (await session.GetAsync<CfVersionedEntity>(inserted.Id))!;
                first.Name = "first";
                await session.UpdateAsync(first);
                stale.Name = "stale";
                await Assert.That(async () => await session.UpdateAsync(stale))
                    .Throws<ConcurrencyConflictException>();
                await Assert.That((await session.GetAsync<CfVersionedEntity>(inserted.Id))!.Name)
                    .IsEqualTo("first");
            }),

        new("E2",
            "带 [Unique] 的列插入重复值",
            "抛 UniqueConstraintViolationException，第二行未写入",
            "API参考.md 基础注解（[Unique]）+ Exceptions.cs",
            async name =>
            {
                (SharedSqliteDb shared, DataSession<SqliteProvider> db) = await OpenAsync(name);
                await using SharedSqliteDb scope = shared;
                await using DataSession<SqliteProvider> session = db;
                await session.InsertAsync(new CfCompositeIndexEntity { Category = "a", Price = 1m, Sku = "dup" });
                await Assert.That(async () => await session.InsertAsync(
                        new CfCompositeIndexEntity { Category = "b", Price = 2m, Sku = "dup" }))
                    .Throws<UniqueConstraintViolationException>();
                await Assert.That(await session.CountAsync<CfCompositeIndexEntity>()).IsEqualTo(1L);
            }),

        new("E5",
            "已取消的 CancellationToken",
            "抛 OperationCanceledException，且不产生写入",
            "API参考.md 执行方法（取消传播）",
            async name =>
            {
                (SharedSqliteDb shared, DataSession<SqliteProvider> db) = await OpenAsync(name);
                await using SharedSqliteDb scope = shared;
                await using DataSession<SqliteProvider> session = db;
                using var cts = new CancellationTokenSource();
                await cts.CancelAsync();
                await Assert.That(async () => await session.InsertAsync(
                        new CfBulkPlainEntity { Id = 1, Name = "cancelled" }, cts.Token))
                    .Throws<OperationCanceledException>();
                await Assert.That(await session.CountAsync<CfBulkPlainEntity>()).IsEqualTo(0L);
            }),

        new("E6",
            "实体参数为 null",
            "InsertAsync / SaveAsync / DeleteAsync 的 null 实参抛 ArgumentNullException",
            "API参考.md 直查 / CRUD（参数校验）",
            async name =>
            {
                (SharedSqliteDb shared, DataSession<SqliteProvider> db) = await OpenAsync(name);
                await using SharedSqliteDb scope = shared;
                await using DataSession<SqliteProvider> session = db;
                await Assert.That(async () => await session.InsertAsync<CfBulkPlainEntity>(null!))
                    .Throws<ArgumentNullException>();
                await Assert.That(async () => await session.SaveAsync<CfBulkPlainEntity>(null!))
                    .Throws<ArgumentNullException>();
                await Assert.That(async () => await session.DeleteAsync<CfBulkPlainEntity>(null!))
                    .Throws<ArgumentNullException>();
            }),

        new("E8",
            "任意派生异常",
            "具体异常类型是 PalORMException 的派生，断言派生类型而非基类",
            "API参考.md 设计决策记录 + Exceptions.cs（PalORMException 为基类）",
            async name =>
            {
                (SharedSqliteDb shared, DataSession<SqliteProvider> db) = await OpenAsync(name);
                await using SharedSqliteDb scope = shared;
                await using DataSession<SqliteProvider> session = db;
                await session.InsertAsync(new CfCompositeIndexEntity { Category = "a", Price = 1m, Sku = "dup" });
                UniqueConstraintViolationException? thrown = await Assert.ThrowsAsync<UniqueConstraintViolationException>(
                    async () => await session.InsertAsync(
                        new CfCompositeIndexEntity { Category = "b", Price = 2m, Sku = "dup" }));
                await Assert.That(thrown).IsNotNull();
                await Assert.That(thrown!).IsAssignableTo<PalORMException>();
                await Assert.That(thrown!.GetType()).IsNotEqualTo(typeof(PalORMException));
            }),
    ];

    [Test]
    public async Task AllSqliteErrorContracts_Hold()
    {
        List<string> failures = [];
        int index = 0;
        foreach (ContractEntry contract in Errors)
        {
            index++;
            try
            {
                await contract.Verify($"error_{index:D2}");
            }
            catch (Exception ex)
            {
                failures.Add($"{contract.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        await Assert.That(string.Join("\n", failures)).IsEmpty();
    }

    [Test]
    public async Task ErrorCatalog_MetadataIsWellFormed()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        List<string> problems = [];
        foreach (ContractEntry contract in Errors)
        {
            if (!ids.Add(contract.Id)) problems.Add($"{contract.Id}: ID 重复");
            if (string.IsNullOrWhiteSpace(contract.Postcondition)) problems.Add($"{contract.Id}: 后置为空");
            if (string.IsNullOrWhiteSpace(contract.Source)) problems.Add($"{contract.Id}: 来源为空");
        }
        List<string> noRationale = ContractRationale.Validate(Errors);
        if (noRationale.Count > 0)
            problems.Add($"缺合理性依据 {noRationale.Count} 条：{string.Join(" | ", noRationale)}");
        await Assert.That(string.Join(" | ", problems)).IsEmpty();
    }

    // ── 需要真库方言强制行为的错误契约（E4 / E7 / E9）──────

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task E4_PostgreSql_CommandTimeout_ThrowsTimeoutException()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        db.WithTimeout(TimeSpan.FromMilliseconds(100));
        // pg_sleep(2) 远超 100ms 超时窗口
        // 命令超时统一以 TimeoutException 呈现：弹性执行器出口与直调分支都做了解包（D4 完整修复）。
        await Assert.That(async () => await db.ScalarAsync<long>($"SELECT 1 FROM pg_sleep(2)"))
            .Throws<TimeoutException>();
        // 超时后连接仍可用
        await Assert.That(await db.ScalarAsync<long>($"SELECT 1")).IsEqualTo(1L);
    }

    /// <summary>D7：MySQL 驱动到点中断查询但不抛异常，PalORM 按耗时判定后归一为 TimeoutException。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task E4_MySql_CommandTimeout_ThrowsTimeoutException()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        db.WithTimeout(TimeSpan.FromSeconds(1));
        await Assert.That(async () => await db.ScalarAsync<long>($"SELECT SLEEP(5)"))
            .Throws<TimeoutException>();
        // 超时后连接仍可用
        await Assert.That(await db.ScalarAsync<long>($"SELECT 1")).IsEqualTo(1L);
    }

    /// <summary>D7：查询管线（QueryBuilder）与标量入口同一判定——驱动返回部分结果而非抛异常时，
    /// 按耗时归一为 <see cref="TimeoutException"/>。裸 <c>ToListAsync</c> 若不接判定，这里会拿到
    /// 空列表（查询被中断的"部分结果"）而静默成功。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel(new[] { "CfTimeoutProbe", "ExtBulkTable" })]
    public async Task E4_MySql_QueryPipelineTimeout_ThrowsTimeoutException()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        // 不调 MigrateAsync：MySQL 上它会按 registry 建全量探针表（含 itm883/itm892），
        // 与 BulkCapacityDialectTests 的 DROP→CREATE 窗口并发冲突（CI 已实测撞上）。
        // 这里只建本用例需要的表，DDL 与生成物同构。
#pragma warning disable S2077, CA2100
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS cf_timeout_probe (Id BIGINT PRIMARY KEY NOT NULL, name TEXT NOT NULL)");
#pragma warning restore S2077, CA2100
        await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        await db.InsertAsync(new CfTimeoutProbeEntity { Id = 1, Name = "probe" });
        try
        {
            // 表内恰一行，SLEEP(5) 谓词每行求值一次 → 整条查询约 5 秒；
            // 命令超时 1 秒，驱动到点中断并返回部分结果（0 行）。
            await Assert.That(async () => await db.From<CfTimeoutProbeEntity>()
                    .Where($"SLEEP(5) = 0")
                    .WithCommandTimeout(1)
                    .ToListAsync())
                .Throws<TimeoutException>();
            // 超时后会话仍可用：未被判定拦下的原始行为是返回空列表
            await Assert.That(await db.From<CfTimeoutProbeEntity>().ToListAsync()).Count().IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        }
    }

    /// <summary>D7：MySQL ExecuteNonQuery 超时归一为 TimeoutException（驱动抛 MySqlException，经 NormalizeOnce 归一）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("CfTimeoutProbe")]
    public async Task E4_MySql_ExecuteNonQuery_Timeout_ThrowsTimeoutException()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS cf_timeout_probe (Id BIGINT PRIMARY KEY NOT NULL, name TEXT NOT NULL)");
        await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        await db.InsertAsync(new CfTimeoutProbeEntity { Id = 1, Name = "probe" });
        try
        {
            db.WithTimeout(TimeSpan.FromSeconds(1));
            await Assert.That(async () => await db.From<CfTimeoutProbeEntity>()
                    .Where($"SLEEP(5) = 0")
                    .Set(x => x.Name, "x")
                    .ExecuteUpdateAsync())
                .Throws<TimeoutException>();
        }
        finally
        {
            await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        }
    }

    /// <summary>D7：分页（<c>ToPageAsync</c>）在 MySQL 上走事务内 <c>DbBatch</c>（COUNT 与页查询
    /// 单次往返），超时判定与单语句查询同口径；超时后事务回滚且会话仍可用。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("CfTimeoutProbe")]
    public async Task E4_MySql_PagedQueryTimeout_ThrowsTimeoutException()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        // 不调 MigrateAsync：MySQL 上它会按 registry 建全量探针表（含 itm883/itm892），
        // 与 BulkCapacityDialectTests 的 DROP→CREATE 窗口并发冲突（CI 已实测撞上）。
        // 这里只建本用例需要的表，DDL 与生成物同构。
#pragma warning disable S2077, CA2100
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS cf_timeout_probe (Id BIGINT PRIMARY KEY NOT NULL, name TEXT NOT NULL)");
#pragma warning restore S2077, CA2100
        await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        await db.InsertAsync(new CfTimeoutProbeEntity { Id = 1, Name = "probe" });
        try
        {
            await Assert.That(async () => await db.From<CfTimeoutProbeEntity>()
                    .Where($"SLEEP(5) = 0")
                    .WithCommandTimeout(1)
                    .ToPageAsync(10, o => o.Id))
                .Throws<TimeoutException>();
            // 事务内超时后回滚完成，会话可继续使用
            await Assert.That(await db.From<CfTimeoutProbeEntity>().ToListAsync()).Count().IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DELETE FROM cf_timeout_probe");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task E7_PostgreSql_OverLengthValue_IsRejected()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await db.MigrateAsync();
        await db.ExecuteAsync($"DELETE FROM cf_short_column");

        // 列声明 VARCHAR(5)，写入 10 字符必须被数据库拒绝，不允许静默截断
        await Assert.That(async () => await db.InsertAsync(
                new CfShortColumnEntity { Id = 1, Code = "0123456789" }))
            .Throws<Exception>();

        await db.ExecuteAsync($"DELETE FROM cf_short_column");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task E9_PostgreSql_NonUtcDateTime_IsNormalizedToUtc()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await db.MigrateAsync();
        await db.ExecuteAsync($"DELETE FROM cf_time_matrix");

        // 6.9.0 承诺：Kind=Local / Unspecified 的 DateTime 在 PG 上对所有写入路径统一归一为
        // UTC 时刻。R1（2026-11-24）补齐 INSERT RETURNING 的静态标量叶子后，该路径不再抛
        // InvalidCastException（旧用例锁定的是归一缺失期的失败契约，与公开承诺冲突）。
        var input = new DateTime(2026, 7, 18, 10, 30, 0, DateTimeKind.Unspecified);
        var entity = new CfTimeMatrixEntity
        {
            Dt = input,
            Dto = new DateTimeOffset(2026, 7, 18, 10, 30, 0, TimeSpan.Zero),
            DateOnly = new DateOnly(2026, 7, 18),
            TimeOnly = new TimeOnly(10, 30, 0)
        };
        await db.InsertAsync(entity);

        CfTimeMatrixEntity read = (await db.GetAsync<CfTimeMatrixEntity>(entity.Id))!;
        await Assert.That(read.Dt.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(read.Dt.Ticks).IsEqualTo(input.Ticks)
            .Because("默认 UTC 会话下 Unspecified 归一为同一墙钟的 UTC 时刻");

        await db.ExecuteAsync($"DELETE FROM cf_time_matrix");
    }
}