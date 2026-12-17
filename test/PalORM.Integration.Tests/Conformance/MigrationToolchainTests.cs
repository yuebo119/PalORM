using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests.Conformance;

/// <summary>M1-08（7.8.0）：迁移工具链三方言真库验收——链路、checksum 篡改、缺 down、互斥、
/// 并发两实例。外部库用例标 <c>ExternalDatabase</c>；注册表是进程级静态状态，类级
/// <c>NotInParallel("M1MigrationRegistry")</c> 串行化（缺 down 用例需临时增删清单条目）。</summary>
[NotInParallel("M1MigrationRegistry")]
public sealed class MigrationToolchainTests
{
    private const string V1 = "0001_init";
    private const string V2 = "0002_add_column_and_index";

    private static string VersionTableDropSql(SqlDialect dialect)
        => dialect == SqlDialect.MySql
            ? "DROP TABLE IF EXISTS `__PalORM_Migrations`"
            : "DROP TABLE IF EXISTS \"__PalORM_Migrations\"";

    private static async Task CleanupAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await TestDb.ExecuteDdlAsync(db, "DROP TABLE IF EXISTS mig_items").ConfigureAwait(false);
        await TestDb.ExecuteDdlAsync(db, VersionTableDropSql(TProvider.Dialect)).ConfigureAwait(false);
    }

    private static async Task RunChainAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await CleanupAsync(db).ConfigureAwait(false);
        try
        {
            var runner = new MigrationRunner<TProvider>(db);
            IReadOnlyList<string> first = await runner.MigrateUpAsync(V1);
            await Assert.That(first).IsEquivalentTo([V1]);
            await Assert.That(await db.ValidateSchemaAsync<MigItemV1>()).IsEmpty();
            // v1 阶段 tag 列尚不存在：V2 校验应报缺列（证明 v2 的加列确实由第二段完成）。
            await Assert.That(await db.ValidateSchemaAsync<MigItemV2>()).IsNotEmpty();
            // M1-06：三方言差异脚本生成器只产出文本（这里缺 tag 列），不执行。
            IReadOnlyList<string> generated =
                await new SchemaScriptGenerator<TProvider>(db).GenerateAsync<MigItemV2>();
            string generatedText = string.Join("\n", generated);
            await Assert.That(generatedText).Contains("ALTER TABLE");
            await Assert.That(generatedText).Contains("ADD COLUMN");
            await Assert.That(generatedText).Contains("\"tag\"");

            IReadOnlyList<string> second = await runner.MigrateUpAsync(V2);
            await Assert.That(second).IsEquivalentTo([V2]);
            await Assert.That(await db.ValidateSchemaAsync<MigItemV2>()).IsEmpty();
            await Assert.That(
                await new SchemaScriptGenerator<TProvider>(db).GenerateAsync<MigItemV2>()).IsEmpty();

            // 重复执行无副作用。
            IReadOnlyList<string> noop = await runner.MigrateUpAsync();
            await Assert.That(noop).IsEmpty();

            IReadOnlyList<string> reverted = await runner.MigrateDownAsync(V1);
            await Assert.That(reverted).IsEquivalentTo([V2]);
            await Assert.That(await db.ValidateSchemaAsync<MigItemV1>()).IsEmpty();
            await Assert.That(await db.ValidateSchemaAsync<MigItemV2>()).IsNotEmpty();

            IReadOnlyList<string> reapplied = await runner.MigrateUpAsync(V2);
            await Assert.That(reapplied).IsEquivalentTo([V2]);
            await Assert.That(await db.ValidateSchemaAsync<MigItemV2>()).IsEmpty();
        }
        finally
        {
            await CleanupAsync(db).ConfigureAwait(false);
        }
    }

    private static async Task RunChecksumTamperAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await CleanupAsync(db).ConfigureAwait(false);
        try
        {
            var runner = new MigrationRunner<TProvider>(db);
            _ = await runner.MigrateUpAsync().ConfigureAwait(false);
            string update = TProvider.Dialect == SqlDialect.MySql
                ? "UPDATE `__PalORM_Migrations` SET `checksum` = '0000000000000000000000000000000000000000000000000000000000000000' WHERE `version` = '0001_init'"
                : "UPDATE \"__PalORM_Migrations\" SET \"checksum\" = '0000000000000000000000000000000000000000000000000000000000000000' WHERE \"version\" = '0001_init'";
            await TestDb.ExecuteDdlAsync(db, update).ConfigureAwait(false);

            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await runner.MigrateUpAsync().ConfigureAwait(false));
            await Assert.That(failure!.Message).Contains(V1);
            await Assert.That(failure.Message).Contains("checksum");
        }
        finally
        {
            await CleanupAsync(db).ConfigureAwait(false);
        }
    }

    private static async Task RunMutualExclusionAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await CleanupAsync(db).ConfigureAwait(false);
        try
        {
            var runner = new MigrationRunner<TProvider>(db);
            _ = await runner.MigrateUpAsync(V1).ConfigureAwait(false);
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await db.MigrateAsync().ConfigureAwait(false));
            await Assert.That(failure!.Message).Contains("__PalORM_Migrations");
            await Assert.That(failure.Message).Contains("MigrationRunner");

            // 空库上 MigrateAsync 正常（版本表已清）。
            await CleanupAsync(db).ConfigureAwait(false);
            await db.MigrateAsync().ConfigureAwait(false);
            await Assert.That(await db.ValidateSchemaAsync<MigItemV1>()).IsEmpty();
        }
        finally
        {
            await CleanupAsync(db).ConfigureAwait(false);
        }
    }

    private static async Task RunMissingDownAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await CleanupAsync(db).ConfigureAwait(false);
        IReadOnlyList<MigrationRegistry.MigrationScript> snapshot = MigrationRegistry.GetScripts();
        try
        {
            const string upOnlyVersion = "0099_no_down";
            MigrationRegistry.Register(
                upOnlyVersion,
                upOnlyVersion + ".sql",
                isDown: false,
                provider: null,
                new string('0', 64),
                "CREATE TABLE mig_no_down (id INTEGER PRIMARY KEY)");
            var runner = new MigrationRunner<TProvider>(db);
            _ = await runner.MigrateUpAsync().ConfigureAwait(false);

            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await runner.MigrateDownAsync(V1).ConfigureAwait(false));
            await Assert.That(failure!.Message).Contains(upOnlyVersion);

            // 预检拒绝：版本行未被回滚（v1/v2/0099 三条仍在）。
            string countSql = TProvider.Dialect == SqlDialect.MySql
                ? "SELECT COUNT(*) FROM `__PalORM_Migrations`"
                : "SELECT COUNT(*) FROM \"__PalORM_Migrations\"";
            long count = await db.ScalarAsync<long>(
                FormattableStringFactory.Create(countSql)).ConfigureAwait(false);
            await Assert.That(count).IsEqualTo(3L);
            await TestDb.ExecuteDdlAsync(db, "DROP TABLE IF EXISTS mig_no_down").ConfigureAwait(false);
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            foreach (MigrationRegistry.MigrationScript script in snapshot)
            {
                MigrationRegistry.Register(
                    script.Version, script.Name, script.IsDown, script.Provider, script.Checksum, script.Sql);
            }
            await CleanupAsync(db).ConfigureAwait(false);
        }
    }

    private static async Task RunConcurrentAsync<TProvider>(
        Func<Task<DataSession<TProvider>>> open, SqlDialect dialect)
        where TProvider : IDbProvider
    {
        await using (DataSession<TProvider> cleanup = await open().ConfigureAwait(false))
        {
            await CleanupAsync(cleanup).ConfigureAwait(false);
        }
        await using DataSession<TProvider> first = await open().ConfigureAwait(false);
        await using DataSession<TProvider> second = await open().ConfigureAwait(false);
        try
        {
            var runnerA = new MigrationRunner<TProvider>(first);
            var runnerB = new MigrationRunner<TProvider>(second);
            await Task.WhenAll(
                runnerA.MigrateUpAsync().AsTask(),
                runnerB.MigrateUpAsync().AsTask()).ConfigureAwait(false);

            string countSql = dialect == SqlDialect.MySql
                ? "SELECT COUNT(*) FROM `__PalORM_Migrations`"
                : "SELECT COUNT(*) FROM \"__PalORM_Migrations\"";
            long count = await first.ScalarAsync<long>(
                FormattableStringFactory.Create(countSql)).ConfigureAwait(false);
            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(await first.ValidateSchemaAsync<MigItemV2>()).IsEmpty();
        }
        finally
        {
            await CleanupAsync(first).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Sqlite_Chain_UpDownAndReapply_ValidateSchemaEmptyAtEachStep()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=mig_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await RunChainAsync(db);
    }

    [Test]
    public async Task Sqlite_ChecksumTamper_RejectedWithVersion()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=mig_tamper_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await RunChecksumTamperAsync(db);
    }

    [Test]
    public async Task Sqlite_MissingDownScript_RejectedAndReportsVersion()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=mig_missing_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await RunMissingDownAsync(db);
    }

    [Test]
    public async Task Sqlite_MigrateAsync_WithVersionTable_Throws()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=mig_mutex_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await RunMutualExclusionAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_Chain_UpDownAndReapply()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await RunChainAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_ChecksumTamper_RejectedWithVersion()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await RunChecksumTamperAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MissingDownScript_Rejected()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await RunMissingDownAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_MigrateAsync_WithVersionTable_Throws()
    {
        await using DataSession<PostgreSqlProvider> db = await TestDb.PostgreSqlAsync();
        await RunMutualExclusionAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_TwoInstancesConcurrent_OneWaitsAndVersionRowsUnique()
    {
        await RunConcurrentAsync<PostgreSqlProvider>(() => TestDb.PostgreSqlAsync(), SqlDialect.PostgreSql);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_Chain_UpDownAndReapply()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await RunChainAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ChecksumTamper_RejectedWithVersion()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await RunChecksumTamperAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MissingDownScript_Rejected()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await RunMissingDownAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_MigrateAsync_WithVersionTable_Throws()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await RunMutualExclusionAsync(db);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_TwoInstancesConcurrent_OneWaitsAndVersionRowsUnique()
    {
        await RunConcurrentAsync<MySqlProvider>(() => TestDb.MySqlAsync(), SqlDialect.MySql);
    }
}

[Table("mig_items")]
internal sealed partial class MigItemV1
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;
}

[Table("mig_items")]
internal sealed partial class MigItemV2
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("tag")]
    public string? Tag { get; set; }
}
