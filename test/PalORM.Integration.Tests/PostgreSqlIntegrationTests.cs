using System.Data.Common;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[NotInParallel("ExtBulkTable")]
public sealed class PostgreSqlIntegrationTests
{
    // r21/ITM-770：WhereJson 的 DryRun 测试已迁 Core.Tests（WhereJsonSqlGenerationTests）——
    // 方言守卫使"SQLite 会话验证 PG SQL"的旧模式失效，新测试构造 PG 方言 builder（不触库）。

    private static DbOptions Opts => new()
    {
        ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString()
    };

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_HealthCheck_Succeeds()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await Assert.That((await db.HealthCheckAsync()).IsHealthy).IsTrue();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    // ExtBulkTable：PG 系统目录（pg_type）并发写竞态——与 ExtBulkTable 组的其他 DDL 串行
    //（L4 批量化迁移后时序窗口变化，此前靠时序运气掩盖，实测复现 23505）
    [NotInParallel("ExtBulkTable")]
    public async Task PG_DDL_Insert_Query_RoundTripsData()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_test CASCADE");
            await db.ExecuteAsync($"CREATE TABLE pg_test (id BIGSERIAL PRIMARY KEY, name VARCHAR(100) NOT NULL, value INT NOT NULL)");
            await db.ExecuteAsync($"INSERT INTO pg_test (name, value) VALUES ({"PG"}, {42})");
            var c = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM pg_test WHERE name = {"PG"}");
            await Assert.That(c).IsEqualTo(1);
        }
        finally
        {
            // T6：断言失败也清理表
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_test CASCADE");
        }
    }

    // v5.0 阶段 5.5b：AdvisoryXactLock 集成测试。
    // 验证 pg_advisory_xact_lock 在事务内的获取与自动释放语义。
    // 用 WithTransaction 让 PalORM 框架管理事务生命周期（自动 commit/rollback），
    // 而非手动 BeginTransactionAsync/Commit/Dispose（会与 SessionOperationState 冲突）。
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_AdvisoryXactLock_AcquiredAndAutoReleasedByTransaction()
    {
        // 事务 1：获取锁（提交后自动释放）
        await using var db1 = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await db1.WithTransaction(async ct =>
        {
            await db1.AcquireXactLockAsync(987654321L, ct);

            // 锁已被 db1 持有，db2 的 TryAcquire 应返回 false
            await using var db2 = await DataSession<PostgreSqlProvider>.CreateAsync(Opts, CancellationToken.None);
            await db2.WithTransaction(async ct2 =>
            {
                bool acquired = await db2.TryAcquireXactLockAsync(987654321L, ct2);
                await Assert.That(acquired).IsFalse();
            }, ct: CancellationToken.None);  // 测试不取消（db2 是辅助连接）
        });

        // db1 事务结束后锁释放，db3 可重新获取
        await using var db3 = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        bool reacquired = false;
        await db3.WithTransaction(async ct =>
        {
            reacquired = await db3.TryAcquireXactLockAsync(987654321L, ct);
        });
        await Assert.That(reacquired).IsTrue();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_AdvisoryXactLock_DualKey_IndependentFromSingleKey()
    {
        // 单 bigint key 和双 int key 是独立锁空间——同 key 不冲突
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        bool singleKeyAcquired = false;
        await db.WithTransaction(async ct =>
        {
            // 用双 int key (1,2) 对应的值作为单 bigint key，验证两者不冲突
            await db.AcquireXactLockAsync(1, 2, ct);
            // 单 bigint key 同值也能获取（独立锁空间）
            long mappedKey = ((long)1 << 32) | 2u;
            singleKeyAcquired = await db.TryAcquireXactLockAsync(mappedKey, ct);
        });
        await Assert.That(singleKeyAcquired).IsTrue();
    }
    /// <summary>A9：PG BulkInsert 的连接类型守卫——SQLite 连接被拒绝（契约校验先于空列表短路）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PgBulkInsert_NonNpgsqlConnection_Throws()
    {
        await using var sqlite = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();

        Exception? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await PostgreSqlProvider.BulkInsertAsync(
                sqlite, null, new List<MySqlEntity> { new() { Name = "a", Value = 1 } },
                batchSize: 100, commandTimeoutSeconds: 0, CancellationToken.None));

        await Assert.That(ex!.Message).Contains("NpgsqlConnection");
    }

    /// <summary>A9：PG BulkInsert 的事务归属守卫——另一连接的事务被拒绝
    /// （否则 COPY 在环境事务里自动提交，调用方误以为在外部事务中）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PgBulkInsert_ForeignTransaction_Throws()
    {
        await using var owner = new Npgsql.NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString());
        await owner.OpenAsync();
        await using var other = new Npgsql.NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString());
        await other.OpenAsync();
        await using Npgsql.NpgsqlTransaction foreign = await other.BeginTransactionAsync();

        Exception? ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await PostgreSqlProvider.BulkInsertAsync(
                owner, foreign, new List<MySqlEntity> { new() { Name = "a", Value = 1 } },
                batchSize: 100, commandTimeoutSeconds: 0, CancellationToken.None));

        await Assert.That(ex!.Message).Contains("belong to the supplied connection");
    }

    /// <summary>A5：池化复位后的会话参数重放（F16）——RESET ALL 把 GUC 回到启动默认，
    /// 连接串显式给出的 Search Path / Timezone / Application Name 必须经 set_config 重放，
    /// 否则第二次租出起查询落到错误 schema/时区。用非默认值制造可判别差异。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_ResetConnectionState_ReplaysSessionParametersFromConnectionString()
    {
        await using (var setup = new Npgsql.NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString()))
        {
            await setup.OpenAsync();
            await using var cmd = setup.CreateCommand();
            cmd.CommandText = "CREATE SCHEMA IF NOT EXISTS palorm_replay_probe";
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = new Npgsql.NpgsqlConnectionStringBuilder(TestEnvironment.ResolvePostgreSqlConnectionString())
        {
            SearchPath = "palorm_replay_probe",
            Timezone = "Asia/Shanghai",
            ApplicationName = "palorm_replay_probe",
        };
        await using var conn = new Npgsql.NpgsqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        try
        {
            await PostgreSqlProvider.ResetConnectionStateAsync(conn, 30, CancellationToken.None);

            await using var probe = conn.CreateCommand();
            probe.CommandText =
                "SELECT current_schema(), current_setting('TimeZone'), current_setting('application_name')";
            await using var reader = await probe.ExecuteReaderAsync();
            await Assert.That(await reader.ReadAsync()).IsTrue();
            await Assert.That(reader.GetString(0)).IsEqualTo("palorm_replay_probe");
            await Assert.That(reader.GetString(1)).IsEqualTo("Asia/Shanghai");
            await Assert.That(reader.GetString(2)).IsEqualTo("palorm_replay_probe");
        }
        finally
        {
            await conn.CloseAsync();
            await using var cleanup = new Npgsql.NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString());
            await cleanup.OpenAsync();
            await using var drop = cleanup.CreateCommand();
            drop.CommandText = "DROP SCHEMA IF EXISTS palorm_replay_probe CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>A7：BulkMerge RETURNING 回填的 int 主键分支——非 long 主键经
    /// <c>NormalizeGeneratedId(GetValue(0))</c> 归一后按升序对回实体；守卫失效即主键错配。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkMerge_IntPrimaryKey_BackfillsAscendingIds()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_int");
        await db.ExecuteAsync(
            $"CREATE TABLE pg_bulkmerge_int (id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, name TEXT NOT NULL)");
        try
        {
            var rows = new List<BulkMergeIntRow>
            {
                new() { Name = "m1" },
                new() { Name = "m2" },
                new() { Name = "m3" },
            };

            _ = await db.BulkMergeAsync(rows);

            int[] ids = [.. rows.Select(static r => r.Id)];
            await Assert.That(ids.All(static id => id > 0)).IsTrue();
            await Assert.That(ids.Distinct().Count()).IsEqualTo(3);
            await Assert.That(ids.SequenceEqual(ids.Order())).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_int");
        }
    }

    /// <summary>A7：BulkMerge RETURNING 的<b>无效主键</b>守卫——负值序列被 ID 归一判为无效，
    /// 必须拒绝回填而不是把无效 ID 写回实体。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkMerge_NegativeSequence_RefusesBackfill()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_desc");
        await db.ExecuteAsync($"DROP SEQUENCE IF EXISTS pg_bm_desc_seq");
        await db.ExecuteAsync($"CREATE SEQUENCE pg_bm_desc_seq INCREMENT BY -1 START WITH -1");
        await db.ExecuteAsync(
            $"CREATE TABLE pg_bulkmerge_desc (id BIGINT PRIMARY KEY DEFAULT nextval('pg_bm_desc_seq'), name TEXT NOT NULL)");
        try
        {
            var rows = new List<BulkMergeDescRow>
            {
                new() { Name = "d1" },
                new() { Name = "d2" },
            };

            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await db.BulkMergeAsync(rows));

            // F13（eb515871）：RETURNING 回填对非正主键的定向错误文案为 "non-positive primary key"
            await Assert.That(ex!.Message).Contains("non-positive primary key");
            await Assert.That(rows.All(static r => r.Id == 0L)).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_desc");
            await db.ExecuteAsync($"DROP SEQUENCE IF EXISTS pg_bm_desc_seq");
        }
    }

    /// <summary>A7：BulkMerge RETURNING 的<b>严格递减</b>守卫——正数但递减的 ID 是「反向分配」
    /// 的确证；排序后回填会把主键给错行，必须显式拒绝。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_BulkMerge_DescendingPositiveSequence_RefusesBackfill()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_desc_pos");
        await db.ExecuteAsync($"DROP SEQUENCE IF EXISTS pg_bm_desc_pos_seq");
        await db.ExecuteAsync($"CREATE SEQUENCE pg_bm_desc_pos_seq INCREMENT BY -1 START WITH 100 MAXVALUE 1000 MINVALUE 1");
        await db.ExecuteAsync(
            $"CREATE TABLE pg_bulkmerge_desc_pos (id BIGINT PRIMARY KEY DEFAULT nextval('pg_bm_desc_pos_seq'), name TEXT NOT NULL)");
        try
        {
            var rows = new List<BulkMergeDescPosRow>
            {
                new() { Name = "p1" },
                new() { Name = "p2" },
                new() { Name = "p3" },
            };

            Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await db.BulkMergeAsync(rows));

            await Assert.That(ex!.Message).Contains("strictly descending");
            await Assert.That(rows.All(static r => r.Id == 0L)).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_bulkmerge_desc_pos");
            await db.ExecuteAsync($"DROP SEQUENCE IF EXISTS pg_bm_desc_pos_seq");
        }
    }

    /// <summary>双 int key 的非阻塞 try 版本：事务内获取成功、另一事务同键失败，
    /// 事务结束自动释放。既有用例只覆盖单键 try 与双键阻塞版。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_TryAdvisoryXactLock_DualKey_AcquiresAndReleases()
    {
        await using var owner = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        await using var contender = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);

        bool ownerAcquired = false;
        bool contenderAcquired = true;
        await owner.WithTransaction(async ct =>
        {
            ownerAcquired = await owner.TryAcquireXactLockAsync(4242, 2424, ct);
            await contender.WithTransaction(async ct2 =>
            {
                contenderAcquired = await contender.TryAcquireXactLockAsync(4242, 2424, ct2);
            }, ct: CancellationToken.None);   // 辅助连接不随外层取消
        });

        await Assert.That(ownerAcquired).IsTrue();
        await Assert.That(contenderAcquired).IsFalse();

        bool afterRelease = false;
        await contender.WithTransaction(async ct =>
        {
            afterRelease = await contender.TryAcquireXactLockAsync(4242, 2424, ct);
        });
        await Assert.That(afterRelease).IsTrue();
    }

    /// <summary>事务外调用：事务级锁在隐式事务边界立即释放（静默 no-op），库内显式拒绝。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_AdvisoryXactLock_OutsideTransaction_Throws()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await db.TryAcquireXactLockAsync(4242, 2424));

        await Assert.That(ex!.Message).Contains("requires an active transaction");
    }

    /// <summary>F02（2026-12-25）：编译查询缓存的泛型参数复用——首次传非 null 建出
    /// NpgsqlParameter&lt;string&gt; 后，第二次传 null 必须正常落 SQL NULL（修复前写
    /// DBNull.Value 抛 InvalidCastException），第三次再传非 null 仍命中。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PG_Compile_NullableParam_NonNullThenNullThenNonNull_RoundTripsCorrectly()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(Opts);
        try
        {
            await db.MigrateAsync();
            await db.ExecuteAsync($"DELETE FROM pg_compiled_nullable_probe");
            await db.InsertAsync(new PgCompiledNullableProbe { Note = "seed" });

            using var plan = db.Compile<PgCompiledNullableProbe>(
                "SELECT * FROM pg_compiled_nullable_probe WHERE note = @p0", "@p0");

            List<PgCompiledNullableProbe> first = await plan.ExecuteAsync<string?>("seed");
            await Assert.That(first.Count).IsEqualTo(1);
            await Assert.That(first[0].Note).IsEqualTo("seed");

            List<PgCompiledNullableProbe> none = await plan.ExecuteAsync<string?>(null);
            await Assert.That(none.Count).IsEqualTo(0);

            List<PgCompiledNullableProbe> again = await plan.ExecuteAsync<string?>("seed");
            await Assert.That(again.Count).IsEqualTo(1);
            await Assert.That(again[0].Note).IsEqualTo("seed");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_compiled_nullable_probe");
        }
    }

}

[Table("pg_bulkmerge_int")]
internal sealed partial class BulkMergeIntRow
{
    [Key] [Column("id")] public int Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("pg_bulkmerge_desc")]
internal sealed partial class BulkMergeDescRow
{
    [Key] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("pg_bulkmerge_desc_pos")]
internal sealed partial class BulkMergeDescPosRow
{
    [Key] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("pg_compiled_nullable_probe")]
internal sealed partial class PgCompiledNullableProbe
{
    [Key] [Column("id")] public long Id { get; set; }
    [Column("note")] public string? Note { get; set; }
}
