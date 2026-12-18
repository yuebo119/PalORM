using System.Data;
using System.Text.Json.Serialization;
using PalORM.MySql;

namespace PalORM.AotTest.MySql;

[Table("aot_mysql_test")]
internal sealed partial class AotMySqlEntity
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("value")] public int Value { get; set; }
    [Column("version")][ConcurrencyCheck] public long Version { get; set; }
}

[SoftDelete]
[Table("aot_mysql_bulk_test")]
internal sealed partial class AotMySqlBulkEntity
{
    [Key(AutoIncrement = false)] public string Id { get; set; } = "";
    [Column("name")] public string Name { get; set; } = "";
    [Column("created_by")][IgnoreOnInsert] public string CreatedBy { get; set; } = "client";
    [Column("deleted_at")] public DateTimeOffset? DeletedAt { get; set; }
}

[Table("aot_mysql_json_test")]
internal sealed partial class AotMySqlJsonEntity
{
    [Key] public long Id { get; set; }
    [Column("details")][OwnedJson(typeof(AotMySqlJsonContext))] public AotMySqlDetails Details { get; set; } = new();
}

internal sealed class AotMySqlDetails
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

[JsonSerializable(typeof(AotMySqlDetails), TypeInfoPropertyName = "AotMySqlDetailsInfo")]
internal sealed partial class AotMySqlJsonContext : JsonSerializerContext;

// R1（v6.0）：[Projection] DTO 物化的 AOT 全链验证载体（顶层声明——嵌套类与实体同规被拒）
[Projection]
internal sealed class AotMySqlSummary
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

// 7.9.0：构造器投影 + 按列名映射 + SqlIn/SqlParam 的 AOT 载体
[Projection]
internal sealed record AotMySqlCtorRow(long Id, string Name);

// ITM-419：经 MigrateAsync（源生成 CreateTableSqlByDialect MySQL 产物）建表的实体——
// 此前 MySQL 宿主全部手写 DDL，源生成 MySQL DDL 在 AOT 原生路径零真库验证（E1 残留敞口）
[Table("aot_mysql_migrated")]
[Index("ix_aot_mysql_migrated_label", "label")]
internal sealed partial class AotMySqlMigratedEntity
{
    [Key] public long Id { get; set; }
    [Column("label")] public string Label { get; set; } = "";
    [Column("amount")] public decimal Amount { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
}

internal static class Program
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776",
        Justification = "AOT MySQL smoke 单一主流程——建表/CRUD/并发控制/JSON/批量/迁移/探针顺序验证，" +
        "拆分方法会拆散一条直读的验收链（r19/T-P3-10 增内容断言后 +2）。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1303",
        Justification = "固定英文文本是 Native AOT smoke test 的机器可读成功标记。")]
    internal static async Task Main()
    {
        string connectionString = Environment.GetEnvironmentVariable("PALORM_MYSQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "PALORM_MYSQL_CONNECTION is required. "
                + "Run 'source scripts/set-test-env.sh' after creating .env.test, "
                + "or set PALORM_MYSQL_* variables for appsettings.test.json template expansion.");
        var options = new DbOptions { ConnectionString = connectionString };
        DataSession<MySqlProvider> db = await DataSession<MySqlProvider>.CreateAsync(options).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_bulk_test").ConfigureAwait(false);
            await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_json_test").ConfigureAwait(false);
            await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_test").ConfigureAwait(false);
            await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_migrated").ConfigureAwait(false);
            await db.ExecuteAsync($"CREATE TABLE aot_mysql_test (id BIGINT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(100) NOT NULL, value INT NOT NULL, version BIGINT NOT NULL)").ConfigureAwait(false);
            await db.ExecuteAsync($"CREATE TABLE aot_mysql_json_test (id BIGINT AUTO_INCREMENT PRIMARY KEY, details TEXT NOT NULL)").ConfigureAwait(false);
            await db.ExecuteAsync($"CREATE TABLE aot_mysql_bulk_test (Id VARCHAR(255) PRIMARY KEY, name TEXT NOT NULL, created_by VARCHAR(64) NOT NULL DEFAULT 'database', deleted_at DATETIME(6))").ConfigureAwait(false);
            // r19/T-P3-10：建表后逻辑包 try/finally——断言失败也清理（T6），避免真库残留
            try
            {

            AotMySqlEntity inserted = await db.InsertAsync(new AotMySqlEntity
            {
                Name = "AOT MySQL works!",
                Value = 42,
                Version = 0
            }).ConfigureAwait(false);
            if (inserted.Id <= 0)
                throw new InvalidOperationException("MySQL INSERT failed");
            if (await db.ScalarAsync<long>(
                    $"SELECT COUNT(*) FROM aot_mysql_test WHERE id = {inserted.Id:N0}")
                    .ConfigureAwait(false) != 1)
                throw new InvalidOperationException("MySQL composite format parameterization failed");

            AotMySqlEntity first = await db.GetAsync<AotMySqlEntity>(inserted.Id).ConfigureAwait(false)
                ?? throw new InvalidOperationException("MySQL GET failed");
            AotMySqlEntity stale = await db.GetAsync<AotMySqlEntity>(inserted.Id).ConfigureAwait(false)
                ?? throw new InvalidOperationException("MySQL stale GET failed");

            // R1（v6.0）：[Projection] DTO 物化（AOT 全链）
            await VerifyProjectionAsync(db, inserted.Id).ConfigureAwait(false);
            await VerifyNativeSqlEnhancementsAsync(options, inserted.Id).ConfigureAwait(false);

            first.Name = "AOT MySQL updated";
            if (await db.UpdateAsync(first).ConfigureAwait(false) != 1 || first.Version != 1)
                throw new InvalidOperationException("MySQL UPDATE failed");

            stale.Name = "stale";
            try
            {
                await db.UpdateAsync(stale).ConfigureAwait(false);
                throw new InvalidOperationException("MySQL concurrency conflict was not detected");
            }
            catch (ConcurrencyConflictException)
            {
                // S108: 测试期望此异常——stale row 必须被并发控制拒绝。
            }

            AotMySqlJsonEntity json = await db.InsertAsync(new AotMySqlJsonEntity
            {
                Details = new AotMySqlDetails { Name = "source-generated", Count = 7 }
            }).ConfigureAwait(false);
            AotMySqlJsonEntity roundTrip = await db.GetAsync<AotMySqlJsonEntity>(json.Id).ConfigureAwait(false)
                ?? throw new InvalidOperationException("MySQL OwnedJson GET failed");
            if (roundTrip.Details.Name != "source-generated" || roundTrip.Details.Count != 7)
                throw new InvalidOperationException("MySQL OwnedJson round trip failed");

            var bulkEntities = new[]
            {
                new AotMySqlBulkEntity { Id = "first", Name = "first" },
                new AotMySqlBulkEntity { Id = "second", Name = "second" }
            };
            if (await db.BulkInsertAsync(bulkEntities).ConfigureAwait(false) != 2)
                throw new InvalidOperationException("MySQL bulk INSERT failed");
            AotMySqlBulkEntity? bulk = await db.GetAsync<AotMySqlBulkEntity>("first").ConfigureAwait(false);
            if (bulk?.CreatedBy != "database")
                throw new InvalidOperationException("MySQL bulk INSERT metadata failed");
            if (await db.BulkDeleteAsync<AotMySqlBulkEntity>(["first", "second"]).ConfigureAwait(false) != 2)
                throw new InvalidOperationException("MySQL bulk soft DELETE failed");
            AotMySqlBulkEntity? softDeleted = await db.IgnoreFilters()
                .GetAsync<AotMySqlBulkEntity>("first").ConfigureAwait(false);
            if (softDeleted?.DeletedAt is null)
                throw new InvalidOperationException("MySQL bulk soft DELETE metadata failed");

            if (await db.DeleteAsync<AotMySqlEntity>(inserted.Id).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("MySQL DELETE failed");
            await db.DeleteAsync<AotMySqlJsonEntity>(json.Id).ConfigureAwait(false);

            // ITM-419：源生成 MySQL DDL（表 + 索引）经 MigrateAsync 真库执行 + CRUD 往返
            await db.MigrateAsync().ConfigureAwait(false);
            await db.MigrateAsync().ConfigureAwait(false); // 幂等：重名索引 1061 由 IsDuplicateSchemaObject 兜底
            AotMySqlMigratedEntity migrated = await db.InsertAsync(new AotMySqlMigratedEntity
            {
                Label = "migrated",
                Amount = 12.5m,
                CreatedAt = DateTimeOffset.UtcNow
            }).ConfigureAwait(false);
            AotMySqlMigratedEntity migratedBack = await db.GetAsync<AotMySqlMigratedEntity>(migrated.Id).ConfigureAwait(false)
                ?? throw new InvalidOperationException("MySQL migrated-table GET failed");
            if (migratedBack.Label != "migrated" || migratedBack.Amount != 12.5m)
                throw new InvalidOperationException("MySQL migrated-table round trip failed");

            // PoC Auto Tagging Interceptor 拦截目标——真库路径覆盖 ToListAsync 与
            // FirstOrDefaultAsync（ITM-909 修正原「6 个终态全部覆盖」的双重失真）。
            // r19/T-P3-10：内容断言（此前"不抛即过"零行为验证）——插入探针行后验证物化结果。
            // 2026-11-03 缺口对账（不虚报覆盖）：九终态在本臂只覆盖 2 个，其余分布如下——
            //   SQLite 臂另覆盖 ExecuteNonQueryAsync / ToPageAsync / QueryMultipleAsync / ForEachAsync
            //   （后者是唯一"委托跨 AOT 边界"形态，已在 SQLite 臂的真 AOT 二进制里跑通）；
            //   FirstAsync / SingleAsync / SingleOrDefaultAsync 与 FirstOrDefaultAsync 同族
            //   （单值物化，AOT 面相同），不另设锚点。
            //   九终态的**生成面**（emitter 是否为每个终态生成拦截方法）由
            //   SourceGen.Tests/AutoTaggingTests 的 9/9 哨兵锁定，与本臂的执行面互补。
            var probe = await db.InsertAsync(new AotMySqlEntity
            {
                Name = "tag probe",
                Value = 1,
                Version = 0
            }).ConfigureAwait(false);
            var tagged = await db.From<AotMySqlEntity>().Take(1).ToListAsync().ConfigureAwait(false);
            if (tagged.Count != 1 || tagged[0].Id != probe.Id)
                throw new InvalidOperationException("AutoTagged ToListAsync materialization failed");
            var taggedFirst = await db.From<AotMySqlEntity>().Take(1).FirstOrDefaultAsync().ConfigureAwait(false);
            if (taggedFirst is null || taggedFirst.Id != probe.Id)
                throw new InvalidOperationException("AutoTagged FirstOrDefaultAsync materialization failed");
            await db.DeleteAsync<AotMySqlEntity>(probe.Id).ConfigureAwait(false);

            await VerifySaveGetByKeyManyPipelineRetryAsync(db).ConfigureAwait(false);
            await VerifyPessimisticLocksAsync(db).ConfigureAwait(false);
            }
            finally
            {
                await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_bulk_test").ConfigureAwait(false);
                await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_json_test").ConfigureAwait(false);
                await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_test").ConfigureAwait(false);
                await db.ExecuteAsync($"DROP TABLE IF EXISTS aot_mysql_migrated").ConfigureAwait(false);
            }
        }

        Console.WriteLine("PalORM AOT MySQL verification PASSED");
    }

    /// <summary>T05（2026-12-12 测试盲区 5）：四个此前零调用的 AOT 入口
    /// （SaveAsync / GetByKeyManyAsync / CreatePipeline / WithTransactionRetry）在原生 MySQL
    /// 二进制里各执行一次。</summary>
    private static async Task VerifySaveGetByKeyManyPipelineRetryAsync(
        DataSession<MySqlProvider> db)
    {
        AotMySqlBulkEntity saved = await db.SaveAsync(new AotMySqlBulkEntity
        {
            Id = "aot-save", Name = "aot-save"
        }).ConfigureAwait(false);
        if (saved.Id != "aot-save")
            throw new InvalidOperationException("MySQL AOT SaveAsync failed");

        List<AotMySqlBulkEntity> many = await db.GetByKeyManyAsync<AotMySqlBulkEntity>(["aot-save"])
            .ConfigureAwait(false);
        if (many.Count != 1)
            throw new InvalidOperationException("MySQL AOT GetByKeyManyAsync failed");

        using QueryPipeline<MySqlProvider> pipeline = db.CreatePipeline();
        _ = pipeline.Query(db.From<AotMySqlBulkEntity>());
        await pipeline.ExecuteAsync().ConfigureAwait(false);

        await db.WithTransactionRetry(async token =>
        {
            _ = await db.InsertAsync(new AotMySqlBulkEntity
            {
                Id = "aot-retry", Name = "aot-retry"
            }, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>悲观锁子句的**原生执行**验证（FOR SHARE 需 MySQL 8.0+，目标 8.4）——
    /// SQLite 执行不了锁语句（ITM-639），JIT 侧由 PessimisticLockTests 覆盖；
    /// 这里是 MySQL 上的原生二进制等价验证。</summary>
    private static async Task VerifyPessimisticLocksAsync(DataSession<MySqlProvider> db)
    {
        // 专用探针行：前面的 "tag probe" 行在锁验证前已被删除，不能依赖
        AotMySqlEntity probe = await db.InsertAsync(new AotMySqlEntity
        {
            Name = "lock probe",
            Value = 1,
            Version = 0
        }).ConfigureAwait(false);

        await db.WithTransaction(async ct =>
        {
            List<AotMySqlEntity> forUpdate = await db.From<AotMySqlEntity>()
                .Where($"id = {probe.Id}").ForUpdate().ToListAsync(ct).ConfigureAwait(false);
            List<AotMySqlEntity> forShare = await db.From<AotMySqlEntity>()
                .Where($"id = {probe.Id}").ForShare().ToListAsync(ct).ConfigureAwait(false);
            List<AotMySqlEntity> skipLocked = await db.From<AotMySqlEntity>()
                .Where($"id = {probe.Id}").ForUpdate(skipLocked: true).ToListAsync(ct).ConfigureAwait(false);
            if (forUpdate.Count != 1 || forShare.Count != 1 || skipLocked.Count != 1)
                throw new InvalidOperationException("MySQL pessimistic lock execution failed");
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>R1（v6.0）：[Projection] DTO 物化的 AOT 全链验证——只读类型经源生成注册，
    /// QueryAsync 直接物化（ordinal 契约），不参与写命令与迁移 DDL。</summary>
    private static async Task VerifyProjectionAsync(
        DataSession<MySqlProvider> db, long id)
    {
        System.Collections.Generic.List<AotMySqlSummary> summaries = await db.QueryAsync<AotMySqlSummary>(
                $"SELECT id AS \"Id\", name AS \"Name\" FROM aot_mysql_test WHERE id = {id:N0}")
            .ConfigureAwait(false);
        if (summaries.Count != 1 || summaries[0].Id != id || summaries[0].Name != "AOT MySQL works!")
            throw new InvalidOperationException("MySQL [Projection] materialization failed");
    }

    /// <summary>7.9.0：按列名映射 + 构造器投影 + SqlIn/SqlParam 的 AOT 全链冒烟。</summary>
    private static async Task VerifyNativeSqlEnhancementsAsync(DbOptions options, long id)
    {
        DataSession<MySqlProvider> session = await DataSession<MySqlProvider>.CreateAsync(
            options with { MapQueryColumnsByName = true }).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            System.Collections.Generic.List<AotMySqlCtorRow> rows = await session.QueryAsync<AotMySqlCtorRow>(
                    $"SELECT name AS \"Name\", id AS \"Id\" FROM aot_mysql_test WHERE id IN ({SqlIn.Values(new long[] { id })})")
                .ConfigureAwait(false);
            if (rows.Count != 1 || rows[0].Id != id || rows[0].Name != "AOT MySQL works!")
                throw new InvalidOperationException("MySQL by-name/constructor projection failed");
            int hinted = await session.ScalarAsync<int>(
                    $"SELECT {SqlParam.WithDbType(42, DbType.Int32)}")
                .ConfigureAwait(false);
            if (hinted != 42)
                throw new InvalidOperationException("MySQL SqlParam.WithDbType failed");
        }
    }
}
