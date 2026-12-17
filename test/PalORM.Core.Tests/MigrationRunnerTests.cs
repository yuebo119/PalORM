using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>M1（7.8.0）：<see cref="MigrationRunner{TProvider}"/> 的 SQLite 通道单元覆盖——
/// 版本表自举、up 升序/目标版本、down 倒序/全量、checksum 篡改拒绝、缺 down 预检拒绝、
/// MigrateAsync 互斥与双实例并发（SQLite 无锁原语经 Serializable 事务 BEGIN IMMEDIATE 串行化）。
/// 外部库三方言链路见 Integration 的 MigrationToolchainTests。清单为进程级静态状态，类级串行。</summary>
[NotInParallel("MigrationRegistry")]
public sealed class MigrationRunnerTests
{
    private const string V1 = "0001_init";
    private const string V2 = "0002_add_tag";
    private const string UpV1Sql = "CREATE TABLE mig_core_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
    private const string DownV1Sql = "DROP TABLE mig_core_items";
    private const string UpV2Sql = "ALTER TABLE mig_core_items ADD COLUMN tag TEXT;\nCREATE INDEX idx_mig_core_tag ON mig_core_items (tag)";
    private const string DownV2Sql = "DROP INDEX IF EXISTS idx_mig_core_tag;\nALTER TABLE mig_core_items DROP COLUMN tag";

    private static string Sha256Hex(string sql)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sql));
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
            sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static void RegisterScript(string version, string sql, bool isDown = false, string? provider = null)
    {
        MigrationRegistry.Register(
            version,
            version + (isDown ? ".down.sql" : ".sql"),
            isDown,
            provider,
            Sha256Hex(sql),
            sql);
    }

    private static void RegisterStandardScripts()
    {
        MigrationRegistry.ResetForTesting();
        RegisterScript(V1, UpV1Sql);
        RegisterScript(V1, DownV1Sql, isDown: true);
        RegisterScript(V2, UpV2Sql);
        RegisterScript(V2, DownV2Sql, isDown: true);
    }

    private static async Task<DataSession<SqliteProvider>> CreateAsync(string? name = null)
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source={name ?? "migcore_" + Guid.NewGuid().ToString("N")};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
        });

    private static async Task CleanupAsync(DataSession<SqliteProvider> db)
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS mig_core_items");
        await db.ExecuteAsync($"DROP TABLE IF EXISTS \"__PalORM_Migrations\"");
    }

    [Test]
    public async Task UpAndDown_Chain_TargetVersionAndFullRollback_ValidateSchema()
    {
        RegisterStandardScripts();
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            IReadOnlyList<string> first = await runner.MigrateUpAsync(V1);
            await Assert.That(first).IsEquivalentTo([V1]);
            await Assert.That(await db.ValidateSchemaAsync<MigCoreItem>()).IsNotEmpty();

            IReadOnlyList<string> second = await runner.MigrateUpAsync(V2);
            await Assert.That(second).IsEquivalentTo([V2]);
            await Assert.That(await db.ValidateSchemaAsync<MigCoreItem>()).IsEmpty();
            await Assert.That(await runner.MigrateUpAsync()).IsEmpty();

            IReadOnlyList<string> downOne = await runner.MigrateDownAsync(V1);
            await Assert.That(downOne).IsEquivalentTo([V2]);
            await Assert.That(await db.ValidateSchemaAsync<MigCoreItem>()).IsNotEmpty();

            IReadOnlyList<string> reapply = await runner.MigrateUpAsync();
            await Assert.That(reapply).IsEquivalentTo([V2]);

            IReadOnlyList<string> downAll = await runner.MigrateDownAsync();
            await Assert.That(downAll).IsEquivalentTo([V2, V1]);
            await Assert.That(await db.ScalarAsync<long>($"SELECT COUNT(*) FROM sqlite_master WHERE name = 'mig_core_items'"))
                .IsEqualTo(0L);
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }

    [Test]
    public async Task ChecksumMismatch_RejectsAndReportsVersion()
    {
        RegisterStandardScripts();
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            _ = await runner.MigrateUpAsync(V1);

            // 模拟已执行脚本被改动：同版本注册不同 SQL（checksum 随内容变化）。
            MigrationRegistry.ResetForTesting();
            RegisterScript(V1, "CREATE TABLE mig_core_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, extra TEXT)");
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await runner.MigrateUpAsync());
            await Assert.That(failure!.Message).Contains(V1);
            await Assert.That(failure.Message).Contains("checksum");
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }

    [Test]
    public async Task MissingDownScript_RejectedBeforeAnyRollback_ReportsVersion()
    {
        RegisterStandardScripts();
        RegisterScript("0099_up_only", "CREATE TABLE mig_up_only (id INTEGER PRIMARY KEY)");
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            _ = await runner.MigrateUpAsync();
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await runner.MigrateDownAsync(V1));
            await Assert.That(failure!.Message).Contains("0099_up_only");
            long count = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM \"__PalORM_Migrations\"");
            await Assert.That(count).IsEqualTo(3L);
            await db.ExecuteAsync($"DROP TABLE IF EXISTS mig_up_only");
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }

    [Test]
    public async Task MigrateAsync_WithVersionTable_Throws_EmptyDatabaseStillWorks()
    {
        RegisterStandardScripts();
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            _ = await runner.MigrateUpAsync(V1);
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.MigrateAsync());
            await Assert.That(failure!.Message).Contains("__PalORM_Migrations");
            await Assert.That(failure.Message).Contains("MigrationRunner");

            await CleanupAsync(db);
            await db.MigrateAsync();
            await Assert.That(await db.ValidateSchemaAsync<MigCoreItem>()).IsEmpty();
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }

    [Test]
    public async Task DuplicateConflictingVersion_Throws()
    {
        RegisterStandardScripts();
        RegisterScript(V1, "CREATE TABLE mig_core_items (id INTEGER PRIMARY KEY)");
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await runner.MigrateUpAsync());
            await Assert.That(failure!.Message).Contains("Duplicate migration script version");
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }

    [Test]
    public async Task TwoInstancesConcurrent_VersionRowsUniqueAndSchemaApplied()
    {
        RegisterStandardScripts();
        string name = "migcore_concurrent_" + Guid.NewGuid().ToString("N");
        string connectionString = $"Data Source={name};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(connectionString);
        await keeper.OpenAsync();
        await using DataSession<SqliteProvider> first = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString, MaxRetries = 0 });
        await using DataSession<SqliteProvider> second = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString, MaxRetries = 0 });
        try
        {
            var runnerA = new MigrationRunner<SqliteProvider>(first);
            var runnerB = new MigrationRunner<SqliteProvider>(second);
            await Task.WhenAll(
                runnerA.MigrateUpAsync().AsTask(),
                runnerB.MigrateUpAsync().AsTask());
            long count = await first.ScalarAsync<long>($"SELECT COUNT(*) FROM \"__PalORM_Migrations\"");
            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(await first.ValidateSchemaAsync<MigCoreItem>()).IsEmpty();
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(first);
        }
    }

    [Test]
    public async Task ProviderSpecificScript_PreferredOverGeneric_AndEmptyRegistryIsNoOp()
    {
        MigrationRegistry.ResetForTesting();
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            await Assert.That(await runner.MigrateUpAsync()).IsEmpty();

            RegisterScript(V1, UpV1Sql);
            RegisterScript(V1, "CREATE TABLE mig_core_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL)", provider: "sqlite");
            IReadOnlyList<string> applied = await runner.MigrateUpAsync();
            await Assert.That(applied).IsEquivalentTo([V1]);
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await CleanupAsync(db);
        }
    }
}

[Table("mig_core_items")]
internal sealed partial class MigCoreItem
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("tag")]
    public string? Tag { get; set; }
}
