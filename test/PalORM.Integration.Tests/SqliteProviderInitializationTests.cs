using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Integration.Tests;

/// <summary>SQLite 初始化路径回归：同步初始化（连接级 PRAGMA + PRAGMA optimize）、
/// 池化句柄干净快路径、脏句柄完整重跑与作废登记重初始化。</summary>
public sealed class SqliteProviderInitializationTests
{
    [Test]
    public async Task Sqlite_SyncInitialize_PooledFileHandle_CoversFreshWarmAndDirtyPaths()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"palorm_init_{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={dbFile};Pooling=True";
        try
        {
            using DbConnection connection =
                SqliteProvider.CreateConnection(connectionString, new DbOptions { ConnectionString = connectionString });
            await connection.OpenAsync();

            SqliteProvider.InitializeConnection(connection);
            SqliteProvider.InitializeConnection(connection);
            SqliteProvider.MarkConnectionStateUnknown(connection);
            SqliteProvider.InitializeConnection(connection);
            SqliteProvider.InvalidateConnectionInitialization(connection);
            SqliteProvider.InitializeConnection(connection);
            await Assert.That(connection.State).IsEqualTo(System.Data.ConnectionState.Open);
        }
        finally
        {
            using (var pooled = new SqliteConnection(connectionString))
                SqliteConnection.ClearPool(pooled);
            foreach (string file in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (IOException) { /* 临时库文件由系统回收 */ }
            }
        }
    }
}
