using System.Data;
using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Projection]
public sealed record ByNameDialectRow(long Id, string Name);

[Projection]
public sealed class SpProbeOutRow
{
    [Column("p_out")] public long p_out { get; set; }
}

[Projection]
public sealed class SpProbeResultRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

[Projection]
public readonly record struct NativeParamIdRow(long Id);

[Table("palorm_builder_probe")]
public sealed partial class BuilderProbeRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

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

            List<ByNameDialectRow> extra = await db.QueryAsync<ByNameDialectRow>(
                FormattableStringFactory.Create(
                    "SELECT name, 99 AS extra_col, id FROM " + table + " ORDER BY id"));
            await Assert.That(extra.Count).IsEqualTo(2);
            InvalidOperationException? missing = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await db.QueryAsync<ByNameDialectRow>(
                    FormattableStringFactory.Create("SELECT name FROM " + table + " WHERE id = 1")));
            await Assert.That(missing!.Message).Contains("Id");
            InvalidOperationException? duplicate = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await db.QueryAsync<ByNameDialectRow>(
                    FormattableStringFactory.Create("SELECT name, id, id AS id FROM " + table + " WHERE id = 1")));
            await Assert.That(duplicate!.Message).Contains("multiple");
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

        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_builder_probe");
        try
        {
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_builder_probe (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_builder_probe (id, name) VALUES (1, 'x'), (2, 'y')");
            List<BuilderProbeRow> builderRows = await db.From<BuilderProbeRow>()
                .Where($"\"id\" IN ({SqlIn.Values(new long[] { 1, 2 })}) AND \"id\" >= {SqlParam.WithDbType(1L, DbType.Int64)}")
                .OrderBy(static r => r.Id)
                .ToListAsync();
            List<BuilderProbeRow> multipleRows;
            await using (GridReader grid = await db.QueryMultipleAsync<BuilderProbeRow>(
                $"SELECT id, name FROM palorm_builder_probe WHERE id IN ({SqlIn.Values(new long[] { 1, 2 })})"))
            {
                multipleRows = await grid.ReadAsync<BuilderProbeRow>();
            }
            NotSupportedException? hint = await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await db.ExecuteAsync($"SELECT {SqlParam.WithProviderType("x", "jsonb")}"));

            await Assert.That(builderRows.Count).IsEqualTo(2);
            await Assert.That(multipleRows.Count).IsEqualTo(2);
            await Assert.That(hint!.Message).Contains("SQLite");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_builder_probe");
        }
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
            long inCount = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM palorm_nparam_pg WHERE id IN ({SqlIn.Values(new long[] { 1, 2 })})");
            string? json = await db.ScalarAsync<string>(
                $"SELECT payload::text FROM palorm_nparam_pg WHERE id = ANY({SqlAny.Of(new long[] { 1 })})");
            DateTime timestamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            DateTime roundTrip = await db.ScalarAsync<DateTime>($"SELECT {PgSql.Timestamptz(timestamp)}");
            DateTime localTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
            DateTime normalizedLocal = await db.ScalarAsync<DateTime>(
                $"SELECT {SqlParam.WithProviderType(localTime, "timestamptz")}");
            ArgumentException? unknownHint = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await db.ExecuteAsync($"SELECT {SqlParam.WithProviderType("x", "bogus")}"));

            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(inCount).IsEqualTo(2L);
            await Assert.That(json).Contains("\"k\"");
            await Assert.That(roundTrip).IsEqualTo(timestamp);
            await Assert.That(normalizedLocal).IsEqualTo(localTime.ToUniversalTime());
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
            NotSupportedException? sqlAnyRejected = await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await db.ExecuteAsync(
                    $"SELECT COUNT(*) FROM palorm_nparam_mysql WHERE id = ANY({SqlAny.Of(new long[] { 1 })})"));

            await Assert.That(count).IsEqualTo(2L);
            await Assert.That(hinted).IsEqualTo(42);
            await Assert.That(providerHint!.Message).Contains("MySQL");
            await Assert.That(sqlAnyRejected!.Message).Contains("SqlIn.Values");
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
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_SessionBatchAndPipeline_WithWrapperAndTypeHint()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_batch_probe");
        try
        {
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_batch_probe (id BIGINT PRIMARY KEY, payload JSONB NULL)");
            using SessionBatch<PostgreSqlProvider> batch = db.CreateBatch();
            batch.Append(
                $"INSERT INTO palorm_batch_probe (id, payload) VALUES ({1L}, {PgSql.Jsonb("{\"a\":1}")})");
            batch.Append(
                $"INSERT INTO palorm_batch_probe (id, payload) VALUES ({2L}, {PgSql.Jsonb("{\"a\":2}")})");
            int affected = await batch.ExecuteNonQueryAsync();

            using var pipeline = db.CreatePipeline();
            PipelineStructQuery<NativeParamIdRow, PostgreSqlProvider> query = pipeline.QueryStructs<NativeParamIdRow>(
                $"SELECT id FROM palorm_batch_probe WHERE payload = {PgSql.Jsonb("{\"a\":1}")}");
            await pipeline.ExecuteAsync();

            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_builder_probe");
            try
            {
                await db.ExecuteAsync(
                    $"CREATE TABLE palorm_builder_probe (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL)");
                await db.ExecuteAsync(
                    $"INSERT INTO palorm_builder_probe (id, name) VALUES ({1L}, {"x"}), ({2L}, {"y"})");
                List<BuilderProbeRow> builderRows = await db.From<BuilderProbeRow>()
                    .Where($"\"id\" = ANY({SqlAny.Of(new long[] { 1, 2 })})")
                    .OrderBy(static r => r.Id)
                    .ToListAsync();
                await Assert.That(builderRows.Count).IsEqualTo(2);
                await Assert.That(builderRows[1].Name).IsEqualTo("y");
            }
            finally
            {
                await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_builder_probe");
            }

            await Assert.That(affected).IsEqualTo(2);
            await Assert.That(query.Value.Count).IsEqualTo(1);
            await Assert.That(query.Value[0].Id).IsEqualTo(1L);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_batch_probe");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_StoredProc_NullOutputAndQueryResult()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_null_probe");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_query_probe");
        try
        {
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE PROCEDURE palorm_sp_null_probe(OUT p_out BIGINT) LANGUAGE plpgsql AS $$ "
                + "BEGIN p_out := NULL; END $$"));
            int nullCalls = 0;
            long? nullValue = -1;
            StoredProcBuilder nullSp = db.StoredProc("palorm_sp_null_probe")
                .WithOutputParam<long?>("p_out", value =>
                {
                    nullCalls++;
                    nullValue = value;
                });
            await nullSp.ExecuteAsync();

            await Assert.That(nullCalls).IsEqualTo(1);
            await Assert.That(nullValue).IsNull();
            await Assert.That(nullSp.GetOutputValue<long?>("p_out")).IsNull();

            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE PROCEDURE palorm_sp_query_probe(IN p_in BIGINT, OUT p_out BIGINT) LANGUAGE plpgsql AS $$ "
                + "BEGIN p_out := p_in * 10; END $$"));
            long? callbackValue = null;
            StoredProcBuilder querySp = db.StoredProc("palorm_sp_query_probe")
                .WithParam("p_in", 3L)
                .WithOutputParam<long>("p_out", value => callbackValue = value);
            List<SpProbeOutRow> rows = await querySp.QueryAsync<SpProbeOutRow>();

            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].p_out).IsEqualTo(30L);
            await Assert.That(callbackValue).IsEqualTo(30L);
            await Assert.That(querySp.GetOutputValue<long>("p_out")).IsEqualTo(30L);
        }
        finally
        {
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_null_probe");
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_query_probe");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_StoredProc_NullOutputAndQueryResult()
    {
        await using var db = await TestDb.MySqlAsync();
        await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_sp_query_rows");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_null_probe");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_query_probe");
        try
        {
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_sp_query_rows (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL)");
            await db.ExecuteAsync(
                $"INSERT INTO palorm_sp_query_rows (id, name) VALUES ({1L}, {"row-one"})");
            await db.ExecuteAsync(
                $"CREATE PROCEDURE palorm_sp_null_probe(OUT p_out BIGINT) BEGIN SET p_out = NULL; END");
            int nullCalls = 0;
            long? nullValue = -1;
            StoredProcBuilder nullSp = db.StoredProc("palorm_sp_null_probe")
                .WithOutputParam<long?>("p_out", value =>
                {
                    nullCalls++;
                    nullValue = value;
                });
            await nullSp.ExecuteAsync();

            await Assert.That(nullCalls).IsEqualTo(1);
            await Assert.That(nullValue).IsNull();
            await Assert.That(nullSp.GetOutputValue<long?>("p_out")).IsNull();

            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE PROCEDURE palorm_sp_query_probe(IN p_in BIGINT, OUT p_out BIGINT) "
                + "BEGIN SET p_out = p_in * 10; SELECT id, name FROM palorm_sp_query_rows WHERE id = p_in; END"));
            long? callbackValue = null;
            StoredProcBuilder querySp = db.StoredProc("palorm_sp_query_probe")
                .WithParam("p_in", 1L)
                .WithOutputParam<long>("p_out", value => callbackValue = value);
            List<SpProbeResultRow> rows = await querySp.QueryAsync<SpProbeResultRow>();

            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Id).IsEqualTo(1L);
            await Assert.That(rows[0].Name).IsEqualTo("row-one");
            await Assert.That(callbackValue).IsEqualTo(10L);
            await Assert.That(querySp.GetOutputValue<long>("p_out")).IsEqualTo(10L);
        }
        finally
        {
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_null_probe");
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS palorm_sp_query_probe");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_sp_query_rows");
        }
    }

}
