using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Projection]
internal sealed record ParamNameView(long Id, string Name);

[Projection]
internal readonly record struct ParamStructRow(long Id, string Name);

[Table("param_rows")]
internal sealed partial class ParamRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("score")] public int Score { get; set; }
}

[Table("param_tags")]
internal sealed partial class ParamTagRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("row_id")] public long RowId { get; set; }
    [Column("label")] public string Label { get; set; } = "";
}

/// <summary>B（7.9.0）：原生 SQL 参数增强——SqlIn 列表展开、SqlAny 数组形态、SqlParam 类型提示，
/// 以及格式化描述符、复用槽回退、全入口接线与 Provider 钩子。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession（与既有 SQLite 测试口径一致）。")]
public sealed class NativeSqlParameterTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=sqlparam_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MaxRetries = 0,
            });
        await session.ExecuteAsync(
            $"CREATE TABLE param_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO param_rows (id, name, score) VALUES (1, 'a', 10), (2, 'b', 20), (3, 'c', 30), (4, 'd', 40), (5, 'e', 50)");
        return session;
    }

    [Test]
    public async Task SqlIn_ExpandsPlaceholdersAndBindsValues()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [1, 3, 5];

        List<ParamNameView> rows = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) ORDER BY id");

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[0]).IsEqualTo(new ParamNameView(1, "a"));
        await Assert.That(rows[2]).IsEqualTo(new ParamNameView(5, "e"));
    }

    [Test]
    public async Task SqlIn_FollowingArgument_NumberingContinues()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [1, 2, 3];
        string target = "b";

        List<ParamNameView> rows = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) AND name = {target}");

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(2);
    }

    [Test]
    public async Task SqlIn_Formatter_ProducesSameSqlAndPlan()
    {
        var list = new List<long> { 1, 2 };
        var wrapped = SqlIn.Values(list);
        list.Clear(); // 快照语义：清空原列表不影响已包装值
        FormattableString sql = FormattableStringFactory.Create("SELECT {0}, {1}", wrapped, "x");

        FormattableCommandSql formatted = FormattableSqlFormatter.FormatCommandSql(sql, 0, SqlDialect.Sqlite);

        await Assert.That(formatted.Sql).IsEqualTo("SELECT @p0, @p1, @p2");
        await Assert.That(formatted.Plan!.Count).IsEqualTo(3);
        await Assert.That(formatted.Plan.Specs[0].Value).IsEqualTo(1L);
        await Assert.That(formatted.Plan.Specs[1].Value).IsEqualTo(2L);
        await Assert.That(formatted.Plan.Specs[2].Value).IsEqualTo("x");
    }

    [Test]
    public async Task SqlIn_NullInput_ThrowsArgumentNullException()
    {
        await Assert.That(() => SqlIn.Values<long>(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task SqlIn_EmptyCollection_ThrowsArgumentException()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
        {
            _ = SqlIn.Values(Array.Empty<long>());
            return Task.CompletedTask;
        });
        await Assert.That(ex!.Message).Contains("WhereIn");
    }

    [Test]
    public async Task SqlAny_EmptyCollection_ThrowsArgumentException()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
        {
            _ = SqlAny.Of(Array.Empty<long>());
            return Task.CompletedTask;
        });
        await Assert.That(ex!.Message).Contains("empty");
    }

    [Test]
    public async Task SqlIn_NullElement_IsBoundAsNull()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long?[] ids = [1, null];

        List<ParamNameView> rows = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) ORDER BY id");

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(1);
    }

    [Test]
    public async Task SqlIn_OverSqliteLimit_ThrowsBeforeExecution()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = Enumerable.Range(0, 1000).Select(static i => (long)i).ToArray();

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await session.QueryAsync<ParamNameView>(
                $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)})"));

        await Assert.That(ex!.Message).Contains("999");
        await Assert.That(ex.Message).Contains("SqlAny.Of");
    }

    [Test]
    public async Task SqlIn_OverGenericLimit_ThrowsArgumentException()
    {
        FormattableString sql = FormattableStringFactory.Create(
            "SELECT {0}", SqlIn.Values(Enumerable.Range(0, 65536)));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
        {
            _ = FormattableSqlFormatter.FormatCommandSql(sql, 0, SqlDialect.PostgreSql);
            return Task.CompletedTask;
        });

        await Assert.That(ex!.Message).Contains("65535");
    }

    [Test]
    public async Task SqlAny_OnSqlite_ThrowsNotSupportedWithSuggestion()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await session.QueryAsync<ParamNameView>(
                $"SELECT id, name FROM param_rows WHERE id = ANY({SqlAny.Of(new long[] { 1 })})"));

        await Assert.That(ex!.Message).Contains("SqlIn.Values");
    }

    [Test]
    public async Task SqlParam_WithDbType_EndToEndAndParameterDbType()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        int? value = await session.ScalarAsync<int>(
            $"SELECT {SqlParam.WithDbType(42, DbType.Int32)}");

        await Assert.That(value).IsEqualTo(42);

        var spec = new FormattableParameterSpec(0, "42", false, null, DbType.String, null);
        DbParameter parameter = FormattableBinding.CreateParameter(
            spec, new FormattableParameterFactory(
                SqliteProvider.CreateParameter, null,
                SqliteProvider.ApplyParameterTypeHint));
        await Assert.That(parameter.DbType).IsEqualTo(DbType.String);
    }

    [Test]
    public async Task SqlParam_WithProviderType_OnSqlite_ThrowsNotSupported()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await session.ExecuteAsync(
                $"UPDATE param_rows SET name = {SqlParam.WithProviderType("x", "jsonb")} WHERE id = {1}"));

        await Assert.That(ex!.Message).Contains("SQLite");
    }

    [Test]
    public async Task SqlParam_WithProviderType_EmptyName_ThrowsArgumentException()
    {
        await Assert.That(() => SqlParam.WithProviderType("x", " ")).Throws<ArgumentException>();
    }

    [Test]
    public async Task EntryPoints_ScalarExecuteStructsEnumerableCountAny_AllSupportSqlIn()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [2, 4];

        long? count = await session.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM param_rows WHERE id IN ({SqlIn.Values(ids)})");
        List<ParamStructRow> structs = await session.QueryStructsAsync<ParamStructRow>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) ORDER BY id");
        var streamed = new List<ParamNameView>();
        await foreach (ParamNameView row in session.QueryAsyncEnumerable<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) ORDER BY id"))
        {
            streamed.Add(row);
        }
        long registeredCount = await session.CountAsync<ParamRow>(
            where: $"\"id\" IN ({SqlIn.Values(ids)})");
        bool any = await session.AnyAsync<ParamRow>(
            where: $"\"id\" IN ({SqlIn.Values(ids)})");
        int deleted = await session.ExecuteAsync(
            $"DELETE FROM param_rows WHERE id IN ({SqlIn.Values(ids)})");

        await Assert.That(count).IsEqualTo(2L);
        await Assert.That(structs.Count).IsEqualTo(2);
        await Assert.That(structs[1].Name).IsEqualTo("d");
        await Assert.That(streamed.Count).IsEqualTo(2);
        await Assert.That(registeredCount).IsEqualTo(2L);
        await Assert.That(any).IsTrue();
        await Assert.That(deleted).IsEqualTo(2);
    }

    [Test]
    public async Task QueryBuilder_PreviewMatchesExecution_WithSqlIn()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [1, 3];

        QueryBuilder<ParamRow> previewBuilder = session.From<ParamRow>()
            .Where($"\"id\" IN ({SqlIn.Values(ids)})")
            .OrderBy(static r => r.Id);
        DryRunResult dry = previewBuilder.AsDryRun();
        string toSql = previewBuilder.ToSql();
        List<ParamRow> rows = await session.From<ParamRow>()
            .Where($"\"id\" IN ({SqlIn.Values(ids)})")
            .OrderBy(static r => r.Id)
            .ToListAsync();

        await Assert.That(dry.Sql).Contains("IN (@p0, @p1)");
        await Assert.That(toSql).IsEqualTo(dry.Sql);
        await Assert.That(dry.Parameters.Count).IsEqualTo(2);
        await Assert.That(dry.Parameters[0].ParameterName).IsEqualTo("@p0");
        await Assert.That(dry.Parameters[0].Value).IsEqualTo(1L);
        await Assert.That(dry.Parameters[1].Value).IsEqualTo(3L);
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows[1].Id).IsEqualTo(3);
    }

    [Test]
    public async Task QueryBuilder_OrWhere_WithSqlIn_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [4, 5];

        List<ParamRow> rows = await session.From<ParamRow>()
            .Where($"\"id\" = {1}")
            .OrWhere($"\"id\" IN ({SqlIn.Values(ids)})")
            .OrderBy(static r => r.Id)
            .ToListAsync();

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[2].Id).IsEqualTo(5);
    }

    [Test]
    public async Task QueryMultiple_WithSqlIn_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        long[] ids = [2, 3];

        await using GridReader grid = await session.QueryMultipleAsync<ParamRow>(
            $"SELECT id, name, score FROM param_rows WHERE id IN ({SqlIn.Values(ids)}) ORDER BY id");
        List<ParamRow> rows = await grid.ReadAsync<ParamRow>();

        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows[1].Name).IsEqualTo("c");
    }

    [Test]
    public async Task SessionBatch_WithSqlIn_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        using SessionBatch<SqliteProvider> batch = session.CreateBatch();
        batch.Append($"DELETE FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 4, 5 })})");

        int affected = await batch.ExecuteNonQueryAsync();
        long remaining = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM param_rows");

        await Assert.That(affected).IsEqualTo(2);
        await Assert.That(remaining).IsEqualTo(3);
    }

    [Test]
    public async Task QueryPipeline_QueryStructs_WithSqlIn_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var pipeline = session.CreatePipeline();
        PipelineStructQuery<ParamStructRow, SqliteProvider> query = pipeline.QueryStructs<ParamStructRow>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 1, 5 })}) ORDER BY id");

        await pipeline.ExecuteAsync();

        await Assert.That(query.Value.Count).IsEqualTo(2);
        await Assert.That(query.Value[1]).IsEqualTo(new ParamStructRow(5, "e"));
    }

    [Test]
    public async Task ReuseSlot_PlainAndWrappedAlternation_StaysCorrect()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        for (int i = 0; i < 4; i++)
        {
            List<ParamNameView> plain = await session.QueryAsync<ParamNameView>(
                $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 2 })})");
            await Assert.That(plain.Count).IsEqualTo(1);
            await Assert.That(plain[0].Id).IsEqualTo(2);
        }
        List<ParamNameView> three = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 1, 2, 3 })})");
        List<ParamNameView> two = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 4, 5 })})");
        List<ParamNameView> single = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id IN ({SqlIn.Values(new long[] { 1 })})");

        await Assert.That(three.Count).IsEqualTo(3);
        await Assert.That(two.Count).IsEqualTo(2);
        await Assert.That(two[1].Id).IsEqualTo(5);
        await Assert.That(single.Count).IsEqualTo(1);
    }

    [Test]
    public async Task PostgreSqlProvider_TypeHints_SupportedAndUnsupported()
    {
        var jsonb = new NpgsqlParameter();
        PostgreSqlProvider.ApplyParameterTypeHint(jsonb, "JsonB");
        await Assert.That(jsonb.NpgsqlDbType).IsEqualTo(NpgsqlDbType.Jsonb);
        var timestamp = new NpgsqlParameter();
        PostgreSqlProvider.ApplyParameterTypeHint(timestamp, "timestamptz");
        await Assert.That(timestamp.NpgsqlDbType).IsEqualTo(NpgsqlDbType.TimestampTz);
        await Assert.ThrowsAsync<ArgumentException>(() =>
        {
            PostgreSqlProvider.ApplyParameterTypeHint(new NpgsqlParameter(), "unknown_type");
            return Task.CompletedTask;
        });
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3265",
        Justification = "Npgsql 文档要求 NpgsqlDbType.Array 按位或组合（枚举未标 [Flags]）。")]
    public async Task PostgreSqlProvider_SqlAnyAndHint_MaterializeExpectedParameters()
    {
        FormattableString anySql = FormattableStringFactory.Create(
            "SELECT * FROM t WHERE id = ANY({0})", SqlAny.Of(new long[] { 1, 2 }));
        FormattableCommandSql formattedAny = FormattableSqlFormatter.FormatCommandSql(anySql, 0, SqlDialect.PostgreSql);
        DbParameter[] anyParameters = FormattableBinding.Materialize(
            formattedAny.Plan!, new FormattableParameterFactory(
                PostgreSqlProvider.CreateParameter, PostgreSqlProvider.CreateTypedArrayParameter,
                PostgreSqlProvider.ApplyParameterTypeHint));

        await Assert.That(formattedAny.Sql).IsEqualTo("SELECT * FROM t WHERE id = ANY(@p0)");
        await Assert.That(anyParameters.Length).IsEqualTo(1);
        var arrayParameter = (NpgsqlParameter)anyParameters[0];
        await Assert.That(arrayParameter.NpgsqlDbType).IsEqualTo(NpgsqlDbType.Array | NpgsqlDbType.Bigint);
        long[] arrayValue = (long[])arrayParameter.Value!;
        await Assert.That(arrayValue.Length).IsEqualTo(2);
        await Assert.That(arrayValue[0]).IsEqualTo(1L);
        await Assert.That(arrayValue[1]).IsEqualTo(2L);

        FormattableString hintSql = FormattableStringFactory.Create(
            "UPDATE t SET payload = {0}", PgSql.Jsonb("{\"a\":1}"));
        FormattableCommandSql formattedHint = FormattableSqlFormatter.FormatCommandSql(hintSql, 0, SqlDialect.PostgreSql);
        DbParameter[] hintParameters = FormattableBinding.Materialize(
            formattedHint.Plan!, new FormattableParameterFactory(
                PostgreSqlProvider.CreateParameter, PostgreSqlProvider.CreateTypedArrayParameter,
                PostgreSqlProvider.ApplyParameterTypeHint));

        await Assert.That(((NpgsqlParameter)hintParameters[0]).NpgsqlDbType).IsEqualTo(NpgsqlDbType.Jsonb);
    }

    [Test]
    public async Task SqlAny_UnsupportedElementType_ThrowsNotSupported()
    {
        char[] chars = ['a', 'b'];
        FormattableString sql = FormattableStringFactory.Create(
            "SELECT * FROM t WHERE id = ANY({0})", SqlAny.Of(chars));
        FormattableCommandSql formatted = FormattableSqlFormatter.FormatCommandSql(sql, 0, SqlDialect.PostgreSql);
        var factory = new FormattableParameterFactory(
            PostgreSqlProvider.CreateParameter, PostgreSqlProvider.CreateTypedArrayParameter,
            PostgreSqlProvider.ApplyParameterTypeHint);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
        {
            _ = FormattableBinding.Materialize(formatted.Plan!, factory);
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task MySqlAndSqliteProviders_ProviderHintsRejectedWithDialectHint()
    {
        var mysql = await Assert.ThrowsAsync<NotSupportedException>(() =>
        {
            MySqlProvider.ApplyParameterTypeHint(new MySqlParameter(), "json");
            return Task.CompletedTask;
        });
        var sqlite = await Assert.ThrowsAsync<NotSupportedException>(() =>
        {
            SqliteProvider.ApplyParameterTypeHint(new SqliteParameter(), "json");
            return Task.CompletedTask;
        });

        await Assert.That(mysql!.Message).Contains("MySQL");
        await Assert.That(sqlite!.Message).Contains("SQLite");
    }
    private sealed class CapturingCommandInterceptor : ICommandInterceptor
    {
        internal string? Sql { get; private set; }
        internal List<(string Name, object? Value)> Parameters { get; } = [];

        public void OnExecuting(in CommandContext context)
        {
            Sql = context.Sql;
            Parameters.Clear();
            for (int i = 0; i < context.Parameters.Count; i++)
            {
                Parameters.Add((context.Parameters[i].ParameterName, context.Parameters[i].Value));
            }
        }

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
        }

        public void OnFailed(in CommandContext context, Exception exception)
        {
        }
    }

    [Test]
    public async Task EntryPoints_DataSessionFamily_TypeHint_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ParamNameView> rows = await session.QueryAsync<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id = {SqlParam.WithDbType(1L, DbType.Int64)}");
        List<ParamStructRow> structs = await session.QueryStructsAsync<ParamStructRow>(
            $"SELECT id, name FROM param_rows WHERE id = {SqlParam.WithDbType(1L, DbType.Int64)}");
        var streamed = new List<ParamNameView>();
        await foreach (ParamNameView row in session.QueryAsyncEnumerable<ParamNameView>(
            $"SELECT id, name FROM param_rows WHERE id = {SqlParam.WithDbType(1L, DbType.Int64)}"))
        {
            streamed.Add(row);
        }
        long count = await session.CountAsync<ParamRow>(
            where: $"\"id\" = {SqlParam.WithDbType(1L, DbType.Int64)}");
        bool any = await session.AnyAsync<ParamRow>(
            where: $"\"id\" = {SqlParam.WithDbType(3L, DbType.Int64)}");
        int updated = await session.ExecuteAsync(
            $"UPDATE param_rows SET score = {SqlParam.WithDbType(99, DbType.Int32)} WHERE id = {SqlParam.WithDbType(1L, DbType.Int64)}");
        int score = await session.ScalarAsync<int>($"SELECT score FROM param_rows WHERE id = {1L}");

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(structs.Count).IsEqualTo(1);
        await Assert.That(streamed.Count).IsEqualTo(1);
        await Assert.That(count).IsEqualTo(1L);
        await Assert.That(any).IsTrue();
        await Assert.That(updated).IsEqualTo(1);
        await Assert.That(score).IsEqualTo(99);
    }

    [Test]
    public async Task QueryBuilderClauses_AndOtherEntries_WithWrapperAndTypeHint_Work()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync(
            $"CREATE TABLE param_tags (id INTEGER PRIMARY KEY, row_id INTEGER NOT NULL, label TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO param_tags (id, row_id, label) VALUES (1, 1, 't1'), (2, 2, 't2')");

        List<ParamRow> hinted = await session.From<ParamRow>()
            .Where($"\"id\" = {SqlParam.WithDbType(2L, DbType.Int64)}")
            .OrderBy(static r => r.Id)
            .ToListAsync();
        List<ParamRow> having = await session.From<ParamRow>()
            .GroupBy(static r => r.Id)
            .Having($"\"id\" IN ({SqlIn.Values(new long[] { 4, 5 })})")
            .OrderBy(static r => r.Id)
            .ToListAsync();
        List<ParamRow> joined = await session.From<ParamRow>()
            .InnerJoin<ParamTagRow>(
                $"\"param_rows\".\"id\" = \"param_tags\".\"row_id\" AND \"param_rows\".\"id\" IN ({SqlIn.Values(new long[] { 1, 2 })})")
            .OrderBy(static r => r.Id)
            .ToListAsync();

        List<ParamRow> multiple;
        await using (GridReader grid = await session.QueryMultipleAsync<ParamRow>(
            $"SELECT id, name, score FROM param_rows WHERE id = {SqlParam.WithDbType(2L, DbType.Int64)}"))
        {
            multiple = await grid.ReadAsync<ParamRow>();
        }
        var pipeline = session.CreatePipeline();
        PipelineStructQuery<ParamStructRow, SqliteProvider> pipelineQuery =
            pipeline.QueryStructs<ParamStructRow>(
                $"SELECT id, name FROM param_rows WHERE id = {SqlParam.WithDbType(3L, DbType.Int64)}");
        await pipeline.ExecuteAsync();
        using SessionBatch<SqliteProvider> batch = session.CreateBatch();
        batch.Append(
            $"UPDATE param_rows SET score = {SqlParam.WithDbType(88, DbType.Int32)} WHERE id = {SqlParam.WithDbType(4L, DbType.Int64)}");
        int batchAffected = await batch.ExecuteNonQueryAsync();
        int score = await session.ScalarAsync<int>($"SELECT score FROM param_rows WHERE id = {4L}");

        await Assert.That(hinted.Count).IsEqualTo(1);
        await Assert.That(hinted[0].Id).IsEqualTo(2L);
        await Assert.That(having.Count).IsEqualTo(2);
        await Assert.That(having[0].Id).IsEqualTo(4L);
        await Assert.That(joined.Count).IsEqualTo(2);
        await Assert.That(joined[1].Id).IsEqualTo(2L);
        await Assert.That(multiple.Count).IsEqualTo(1);
        await Assert.That(pipelineQuery.Value.Count).IsEqualTo(1);
        await Assert.That(pipelineQuery.Value[0].Id).IsEqualTo(3L);
        await Assert.That(batchAffected).IsEqualTo(1);
        await Assert.That(score).IsEqualTo(88);
    }

    [Test]
    public async Task CommandInterceptor_SeesExpandedParameters()
    {
        var capture = new CapturingCommandInterceptor();
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=sqlparam_hook_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MaxRetries = 0,
                CommandInterceptors = [capture],
            });
        await session.ExecuteAsync(
            $"CREATE TABLE param_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO param_rows (id, name, score) VALUES (1, 'a', 10), (2, 'b', 20)");
        capture.Parameters.Clear();

        await session.ExecuteAsync(
            $"UPDATE param_rows SET score = {99} WHERE id IN ({SqlIn.Values(new long[] { 1, 2 })})");

        await Assert.That(capture.Sql).Contains("IN (@p1, @p2)");
        await Assert.That(capture.Parameters.Count).IsEqualTo(3);
        await Assert.That(capture.Parameters[0].Name).IsEqualTo("@p0");
        await Assert.That(capture.Parameters[0].Value).IsEqualTo(99);
        await Assert.That(capture.Parameters[1].Name).IsEqualTo("@p1");
        await Assert.That(capture.Parameters[1].Value).IsEqualTo(1L);
        await Assert.That(capture.Parameters[2].Name).IsEqualTo("@p2");
        await Assert.That(capture.Parameters[2].Value).IsEqualTo(2L);
    }

    private static DbParameter CreateWithProviderHint<TProvider>()
        where TProvider : IDbProvider
    {
        var spec = new FormattableParameterSpec(0, "x", false, null, null, "jsonb");
        return FormattableBinding.CreateParameter(
            spec, new FormattableParameterFactory(
                TProvider.CreateParameter, TProvider.CreateTypedArrayParameter,
                TProvider.ApplyParameterTypeHint));
    }

    [Test]
    public async Task ThirdPartyProvider_DefaultTypeHint_ThrowsNotSupported()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
        {
            _ = CreateWithProviderHint<PgWhereInArrayProvider>();
            return Task.CompletedTask;
        });

        await Assert.That(error!.Message).Contains("jsonb");
    }

}
