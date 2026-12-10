using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>迁移锁的 Core 侧契约（2026-12-11）：Options 默认值、异常结构化字段与消息格式、
/// Provider 不支持与开关关闭两条短路路径。Provider 原语（PG/MySQL）由 Integration 覆盖。</summary>
public sealed class MigrationLockTests
{
    [Test]
    public async Task DbOptions_MigrationLockDefaults_AreEnabledWith30SecondTimeout()
    {
        var options = new DbOptions { ConnectionString = "Data Source=:memory:" };
        await Assert.That(options.EnableMigrationLock).IsTrue();
        await Assert.That(options.MigrationLockTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task MigrationLockTimeoutException_ExposesStructuredFields()
    {
        var ex = new MigrationLockTimeoutException(
            "palorm:migrate:palorm", TimeSpan.FromSeconds(5), "MySql", TimeSpan.FromSeconds(1.5));
        await Assert.That(ex.LockKey).IsEqualTo("palorm:migrate:palorm");
        await Assert.That(ex.Timeout).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(ex.Dialect).IsEqualTo("MySql");
        await Assert.That(ex.Waited).IsEqualTo(TimeSpan.FromSeconds(1.5));
        await Assert.That(ex.Message.Contains("palorm:migrate:palorm", StringComparison.Ordinal)).IsTrue();
        await Assert.That(ex.Message.Contains("timeout 5s", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task MigrationLockTimeoutException_InfiniteTimeoutFormatsAsInfinite()
    {
        var ex = new MigrationLockTimeoutException(
            "palorm:migrate:palorm", Timeout.InfiniteTimeSpan, "PostgreSql", TimeSpan.Zero);
        await Assert.That(ex.Message.Contains("infinite", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task SqliteMigration_WithLockEnabled_ShortCircuitsUnsupportedProvider()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=palorm_lock_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            EnableMigrationLock = true,
        });
        MigrationResult result = await db.MigrateWithResultAsync();
        await Assert.That(result.Tables.Count).IsGreaterThan(0);
        await Assert.That(result.RolledBack).IsFalse();
    }

    [Test]
    public async Task SqliteMigration_WhenDdlFails_AttachesResultToException()
    {
        // query_only 让迁移 DDL 必然失败：覆盖 MigrateWithResultAsync 的 catch 分支
        //（写 LastMigrationResult 与 Exception.Data["PalORM.MigrationResult"] 后重抛）。
        await using var db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=palorm_migfail_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            SessionSetupSql = "PRAGMA query_only = ON;",
        });
        var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            async () => await db.MigrateWithResultAsync());
        await Assert.That(error!.Data.Contains("PalORM.MigrationResult")).IsTrue();
        await Assert.That(db.LastMigrationResult).IsNotNull();
    }

    [Test]
    public async Task SqliteMigration_WithLockDisabled_ShortCircuitsOption()
    {
        await using var db = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=palorm_lock_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            EnableMigrationLock = false,
        });
        MigrationResult result = await db.MigrateWithResultAsync();
        await Assert.That(result.Tables.Count).IsGreaterThan(0);
        await Assert.That(result.RolledBack).IsFalse();
    }
}
