using PalORM.Sqlite;

namespace PalORM.Integration.Tests;

[Table("sq_rent_probe")]
internal sealed partial class SqRentProbe
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }
}

/// <summary>QueryBuilder 租期边界：池化会话归还后由新租期执行旧 builder 必须拒绝。</summary>
public sealed class QueryBuilderRentalIntegrationTests
{
    [Test]
    public async Task QueryBuilder_CrossRental_IsRejected()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"palorm_rent_{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={dbFile};Pooling=False";
        try
        {
            await using var pool = DataSessionPool<SqliteProvider>.Create(
                new DbOptions { ConnectionString = connectionString, MaxRetries = 0 }, 1);
            DataSession<SqliteProvider> first = await pool.RentAsync();
            QueryBuilder<SqRentProbe> stale = first.From<SqRentProbe>();
            await first.DisposeAsync();

            await using DataSession<SqliteProvider> second = await pool.RentAsync();
            await Assert.That(ReferenceEquals(first, second)).IsTrue();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                _ = await stale.ToListAsync());
        }
        finally
        {
            foreach (string file in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (IOException) { /* 临时库文件由系统回收 */ }
            }
        }
    }
}
