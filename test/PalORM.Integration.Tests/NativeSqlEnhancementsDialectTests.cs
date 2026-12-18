using System.Data;
using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Projection]
public sealed record ByNameDialectRow(long Id, string Name);

/// <summary>A/B/D（7.9.0）真库矩阵：原生 SQL 按列名映射与构造器投影（三方言）、参数增强（PG/MySQL）、
/// 存储过程输出回调与 InputOutput（PG/MySQL）。</summary>
[NotInParallel("ExtBulkTable")]
public sealed class NativeSqlEnhancementsDialectTests
{
    private static async Task AssertByNameAsync<TProvider>(
        DataSession<TProvider> db, string table)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(FormattableStringFactory.Create("DROP TABLE IF EXISTS " + table));
        try
        {
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE TABLE " + table + " (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL)"));
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "INSERT INTO " + table + " (id, name) VALUES (1, 'alpha'), (2, 'beta')"));
            List<ByNameDialectRow> rows = await db.QueryAsync<ByNameDialectRow>(
                FormattableStringFactory.Create("SELECT name, id FROM " + table + " ORDER BY id"));

            await Assert.That(rows.Count).IsEqualTo(2);
            await Assert.That(rows[0].Id).IsEqualTo(1L);
            await Assert.That(rows[0].Name).IsEqualTo("alpha");
            await Assert.That(rows[1].Id).IsEqualTo(2L);
            await Assert.That(rows[1].Name).IsEqualTo("beta");
        }
        finally
        {
            await db.ExecuteAsync(FormattableStringFactory.Create("DROP TABLE IF EXISTS " + table));
        }
    }

    [Test]
    public async Task Sqlite_ByNameAndConstructorProjection_ReorderedColumns()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=byname_dialect_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MapQueryColumnsByName = true,
            });

        await AssertByNameAsync(db, "palorm_byname_sqlite");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_ByNameAndConstructorProjection_ReorderedColumns()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
            MapQueryColumnsByName = true,
        });

        await AssertByNameAsync(db, "palorm_byname_pg");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ByNameAndConstructorProjection_ReorderedColumns()
    {
        await using var db = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
            MapQueryColumnsByName = true,
        });

        await AssertByNameAsync(db, "palorm_byname_mysql");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_SqlAnyAndTypeHints_RoundTrip()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_nparam_pg");
        try
        {
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_nparam_pg (id BIGINT PRIMARY KEY, payload JSONB NULL, note TEXT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_nparam_pg (id, payload, note) VALUES ({1L}, {PgSql.Jsonb("{\"k\":1}")}, {SqlParam.WithDbType("a", DbType.String)})");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_nparam_pg (id, payload, note) VALUES ({2L}, {PgSql.Jsonb("{\"k\":2}")}, {"b"})");

            long count = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM palorm_nparam_pg WHERE id = ANY({SqlAny.Of(new long[] { 1, 2 })})");
            string? json = await db.ScalarAsync<string>(
                $"SELECT payload::text FROM palorm_nparam_pg WHERE id = ANY({SqlAny.Of(new long[] { 1 })})");
            DateTime timestamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            DateTime roundTrip = await db.ScalarAsync<DateTime>($"SELECT {PgSql.Timestamptz(timestamp)}");
            ArgumentException? unknownHint = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await db.ExecuteAsync($"SELECT {SqlParam.WithProviderType("x", "bogus")}"));

            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(json).Contains("\"k\"");
            await Assert.That(roundTrip).IsEqualTo(timestamp);
            await Assert.That(unknownHint!.Message).Contains("jsonb");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_nparam_pg");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_SqlInAndTypeHints_WorkAndProviderHintRejected()
    {
        await using var db = await TestDb.MySqlAsync();
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_nparam_mysql");
        try
        {
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_nparam_mysql (id BIGINT PRIMARY KEY, note VARCHAR(64) NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_nparam_mysql (id, note) VALUES ({1L}, {"a"}), ({2L}, {"b"}), ({3L}, {"c"})");

            long count = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM palorm_nparam_mysql WHERE id IN ({SqlIn.Values(new long[] { 1, 3 })})");
            int hinted = await db.ScalarAsync<int>($"SELECT {SqlParam.WithDbType(42, DbType.Int32)}");
            NotSupportedException? providerHint = await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await db.ExecuteAsync($"SELECT {SqlParam.WithProviderType("x", "json")}"));

            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(hinted).IsEqualTo(42);
            await Assert.That(providerHint!.Message).Contains("MySQL");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_nparam_mysql");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_StoredProc_OutputCallbackAndInputOutput()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_cb_probe");
        try
        {
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE PROCEDURE palorm_sp_cb_probe(IN p_in INT, OUT p_out INT, INOUT p_io INT) "
                + "LANGUAGE plpgsql AS $$ BEGIN p_out := p_in * 2; p_io := p_io + 1; END $$"));
            int callbackCalls = 0;
            int? callbackValue = null;
            StoredProcBuilder sp = db.StoredProc("palorm_sp_cb_probe")
                .WithParam("p_in", 21)
                .WithOutputParam<int>("p_out", value =>
                {
                    callbackCalls++;
                    callbackValue = value;
                })
                .WithInputOutputParam("p_io", 7);

            await sp.ExecuteAsync();

            await Assert.That(callbackCalls).IsEqualTo(1);
            await Assert.That(callbackValue).IsEqualTo(42);
            await Assert.That(sp.GetOutputValue<int>("p_out")).IsEqualTo(42);
            await Assert.That(sp.GetOutputValue<int>("p_io")).IsEqualTo(8);
        }
        finally
        {
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_cb_probe");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_StoredProc_OutputCallbackAndInputOutput()
    {
        await using var db = await TestDb.MySqlAsync();
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_cb_probe");
        try
        {
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE PROCEDURE palorm_sp_cb_probe(IN p_in INT, OUT p_out INT, INOUT p_io INT) "
                + "BEGIN SET p_out = p_in * 2; SET p_io = p_io + 1; END"));
            int callbackCalls = 0;
            int? callbackValue = null;
            StoredProcBuilder sp = db.StoredProc("palorm_sp_cb_probe")
                .WithParam("p_in", 21)
                .WithOutputParam<int>("p_out", value =>
                {
                    callbackCalls++;
                    callbackValue = value;
                })
                .WithInputOutputParam("p_io", 7);

            await sp.ExecuteAsync();

            await Assert.That(callbackCalls).IsEqualTo(1);
            await Assert.That(callbackValue).IsEqualTo(42);
            await Assert.That(sp.GetOutputValue<int>("p_out")).IsEqualTo(42);
            await Assert.That(sp.GetOutputValue<int>("p_io")).IsEqualTo(8);
        }
        finally
        {
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_cb_probe");
        }
    }
}
