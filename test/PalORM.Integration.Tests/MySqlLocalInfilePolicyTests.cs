using MySqlConnector;
using PalORM.MySql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Table("q_s03_bulk_probe")]
internal sealed partial class S03BulkRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("name")] public string name { get; set; } = "";
}

/// <summary>S03（2026-12-12 全量重读审计缺陷 1）：LOAD DATA 本地文件权限的默认策略。
/// <para><b>探针结论</b>：MySqlConnector 的 <c>AllowLocalInfile</c> 只在建连接时生效，
/// <c>MySqlBulkCopy</c> 无 per-operation 开关——"按操作启用"只能换临时连接（事务绑定与建连
/// 开销不划算），因此默认连接串恒走多值 INSERT，需要 LOAD DATA 加速时显式开启。</para>
/// <para><b>验收</b>：默认连接串改写结果不含 <c>Allow Load Local Infile=True</c>；
/// <c>BulkInsertAsync</c> 经多值回退仍正确写入全部行。</para></summary>
[NotInParallel("ExtBulkTable")]
internal sealed class MySqlLocalInfilePolicyTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task DefaultConnectionString_FallsBackToMultiValueInsert_AndWritesAllRows()
    {
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using var db = await DataSession<MySqlProvider>.CreateAsync(new DbOptions { ConnectionString = cs });

        var clientBuilder = new MySqlConnectionStringBuilder(db.BatchConnection.ConnectionString);
        await Assert.That(clientBuilder.AllowLoadLocalInfile).IsFalse()
            .Because("S02/S03：默认连接串不提升本地文件权限（安全语义），BulkCopy 不可用");

        await db.ExecuteAsync($"DROP TABLE IF EXISTS q_s03_bulk_probe");
        await db.ExecuteAsync($"CREATE TABLE q_s03_bulk_probe (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL)");
        try
        {
            List<S03BulkRow> rows = [];
            for (int i = 1; i <= 20; i++)
                rows.Add(new S03BulkRow { id = i, name = $"row-{i}" });

            long affected = await db.BulkInsertAsync(rows);

            await Assert.That(affected).IsEqualTo(20L)
                .Because("多值回退路径必须完整写入（S03 的行为验收）");
            long stored = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM q_s03_bulk_probe");
            await Assert.That(stored).IsEqualTo(20L);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS q_s03_bulk_probe");
        }
    }
}
