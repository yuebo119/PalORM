using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F09（2026-12-25）：迁移版本自然序比较器（未补零数字前缀按数值排序/target 过滤）
/// 与大小写碰撞前置拒绝（V1_a 与 v1_a 在 MySQL 版本表主键必然冲突——执行任何脚本前统一拒绝）。</summary>
[NotInParallel("MigrationRegistry")]
public sealed class MigrationVersionOrderTests
{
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

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=migver_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
        });

    [Test]
    public async Task MigrationVersionComparer_UnpaddedNumericPrefixes_SortNumerically()
    {
        var versions = new List<string>
        {
            "10_idx", "2_add", "1_init", "2026.12.10", "2026.12.9", "v2_a", "v1_a",
        };
        versions.Sort(MigrationVersionComparer.Instance);

        await Assert.That(string.Join(",", versions))
            .IsEqualTo("1_init,2_add,10_idx,2026.12.9,2026.12.10,v1_a,v2_a");
        await Assert.That(MigrationVersionComparer.Instance.Compare("0001_init", "0002_add")).IsLessThan(0);
        await Assert.That(MigrationVersionComparer.Instance.Compare("0002_add", "0002_add")).IsEqualTo(0);
    }

    [Test]
    public async Task MigrateUp_UnpaddedNumericPrefixes_ExecutesInNumericOrderAndTargetVersionMatches()
    {
        MigrationRegistry.ResetForTesting();
        RegisterScript("1_init", "CREATE TABLE mig_nat_1 (id INTEGER PRIMARY KEY)");
        RegisterScript("1_init", "DROP TABLE mig_nat_1", isDown: true);
        RegisterScript("2_add", "CREATE TABLE mig_nat_2 (id INTEGER PRIMARY KEY)");
        RegisterScript("2_add", "DROP TABLE mig_nat_2", isDown: true);
        RegisterScript("10_idx", "CREATE TABLE mig_nat_10 (id INTEGER PRIMARY KEY)");
        RegisterScript("10_idx", "DROP TABLE mig_nat_10", isDown: true);
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            IReadOnlyList<string> first = await runner.MigrateUpAsync("2_add");
            await Assert.That(string.Join(",", first)).IsEqualTo("1_init,2_add")
                .Because("F09：targetVersion=2_add 时只应用数值 <= 2 的版本，不把 10_idx 误判为 <= 2");
            long has10 = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM sqlite_master WHERE name = 'mig_nat_10'");
            await Assert.That(has10).IsEqualTo(0L);

            IReadOnlyList<string> second = await runner.MigrateUpAsync();
            await Assert.That(string.Join(",", second)).IsEqualTo("10_idx");

            IReadOnlyList<string> down = await runner.MigrateDownAsync("2_add");
            await Assert.That(string.Join(",", down)).IsEqualTo("10_idx")
                .Because("F09：down 的 target 过滤与倒序同样用自然序");
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
            await db.ExecuteAsync($"DROP TABLE IF EXISTS mig_nat_1");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS mig_nat_2");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS mig_nat_10");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS \"__PalORM_Migrations\"");
        }
    }

    [Test]
    public async Task MigrateUp_VersionsDifferOnlyByCase_ThrowsBeforeExecutingAnyScript()
    {
        MigrationRegistry.ResetForTesting();
        RegisterScript("V1_a", "CREATE TABLE mig_case_upper (id INTEGER PRIMARY KEY)");
        RegisterScript("v1_a", "CREATE TABLE mig_case_lower (id INTEGER PRIMARY KEY)");
        await using DataSession<SqliteProvider> db = await CreateAsync();
        try
        {
            var runner = new MigrationRunner<SqliteProvider>(db);
            Exception? failure = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await runner.MigrateUpAsync());

            await Assert.That(failure!.Message).Contains("V1_a");
            await Assert.That(failure.Message).Contains("v1_a");
            long executed = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM sqlite_master WHERE name IN ('mig_case_upper', 'mig_case_lower', '__PalORM_Migrations')");
            await Assert.That(executed).IsEqualTo(0L)
                .Because("F09：大小写碰撞必须在执行任何脚本前拒绝（零后端副作用）");
        }
        finally
        {
            MigrationRegistry.ResetForTesting();
        }
    }
}
