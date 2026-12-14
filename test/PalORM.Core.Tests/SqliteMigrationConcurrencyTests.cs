using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S11（2026-12-12 缺陷 22）：SQLite 没有迁移锁表，多进程/多连接并发迁移同一文件
/// 靠写锁串行化。迁移事务显式要求 <see cref="System.Data.IsolationLevel.Serializable"/>——
/// Microsoft.Data.Sqlite 的 <c>BeginTransaction(level)</c> 缺省 non-deferred，Serializable
/// 映射 <c>BEGIN IMMEDIATE</c>，事务开始即取写锁；<c>busy_timeout=5000</c> 由连接初始化
/// PRAGMA 统一设置，后到者在引擎内等待而不是在首条 DDL 才升级锁。
/// <para>验收（方案 §6.3 S11）：两个连接并发迁移同一文件，第二个等待后成功（或按锁超时
/// 语义报错）；无残留锁。本用例覆盖成功分支并用第三个会话的立即迁移 + 写入验证锁已释放。</para></summary>
public sealed class SqliteMigrationConcurrencyTests
{
    [Test]
    public async Task ConcurrentMigrations_SameFile_BothSucceed_NoResidualLock()
    {
        await WithFileDatabaseAsync(async cs =>
        {
            var options = new DbOptions { ConnectionString = cs };
            await using DataSession<SqliteProvider> first =
                await DataSession<SqliteProvider>.CreateAsync(options);
            await using DataSession<SqliteProvider> second =
                await DataSession<SqliteProvider>.CreateAsync(options);

            // 同一时刻启动两个全量迁移：DDL 阶段由 BEGIN IMMEDIATE 写锁串行化，
            // 后到者在 busy_timeout=5000 内等待第一个提交。
            MigrationResult[] results = await Task.WhenAll(
                first.MigrateWithResultAsync().AsTask(),
                second.MigrateWithResultAsync().AsTask());

            foreach (MigrationResult result in results)
            {
                await Assert.That(result.Transactional).IsTrue();
                await Assert.That(result.RolledBack).IsFalse();
                await Assert.That(result.Tables.Count).IsGreaterThan(0);
                await Assert.That(result.FailedIndexes.Count).IsEqualTo(0);
            }

            // 无残留锁：第三个会话立刻完成一次迁移并执行写操作——任一迁移事务未释放写锁，
            // 这里的 BEGIN IMMEDIATE / INSERT 会撞 SQLITE_BUSY。
            await using DataSession<SqliteProvider> probe =
                await DataSession<SqliteProvider>.CreateAsync(options);
            MigrationResult probeResult = await probe.MigrateWithResultAsync();
            await Assert.That(probeResult.RolledBack).IsFalse();
            await probe.ExecuteAsync(
                $"CREATE TABLE s11_lock_probe (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
            await probe.ExecuteAsync(
                $"INSERT INTO s11_lock_probe (id, name) VALUES (1, 'after-migration')");
            await Assert.That(await probe.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM s11_lock_probe")).IsEqualTo(1L);

            // 库文件完整可读（迁移回滚残留会在这里以表缺失/损坏暴露）
            await Assert.That(await probe.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'")).IsGreaterThan(0L);
        });
    }

    /// <summary>文件库夹具：连接池清理 + 主文件与 WAL/SHM 删除（同 SessionLifecycleCostTests 口径）。</summary>
    private static async Task WithFileDatabaseAsync(Func<string, Task> body)
    {
        string path = Path.Combine(Path.GetTempPath(), $"palorm-s11-migration-{Guid.NewGuid():N}.db");
        string cs = $"Data Source={path}";
        try
        {
            await body(cs);
        }
        finally
        {
            using (var pooled = new SqliteConnection(cs))
            {
                SqliteConnection.ClearPool(pooled);
            }

            foreach (string file in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(file); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _ = exception;
                }
            }
        }
    }
}
