using System.Data;
using Microsoft.Data.Sqlite;
using Npgsql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("by_name_rows")]
internal sealed partial class ByNameRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("score")] public int Score { get; set; }
}

[Projection]
internal sealed record PositionalRecordClassRow(long Id, string Name);

[Projection]
internal readonly record struct PositionalRecordStructRow(long id, string name);

[Projection]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
    Justification = "Materialized by generated row factory code; never constructed directly by test source.")]
internal sealed class ReadonlyCtorClassRow
{
    public ReadonlyCtorClassRow(long id, string name)
    {
        Id = id;
        Name = name;
    }

    public long Id { get; }
    public string Name { get; }
}

internal enum ByNameStatus
{
    Active,
    Inactive,
}

[Projection]
internal sealed class AliasEnumProjection
{
    public long Id { get; init; }
    [Column("row_name")] public string Name { get; init; } = "";
    [Column("status", StoreAs = StoreAs.AsString)] public ByNameStatus Status { get; init; }
    [Column("note")] public string? Note { get; init; }
}

/// <summary>A（7.9.0）：原生 SQL 按列名映射（MapQueryColumnsByName）与构造器投影的行为契约。
/// <para>覆盖映射规则（任意列序 / 别名 / 缺失 / 重名 / 多余 / 空结果 / SELECT *）、各入口一致性
/// 与默认路径的逐位保持；投影侧覆盖位置 record class、只读构造类与位置 record struct。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession（与既有 SQLite 测试口径一致）。")]
public sealed class NativeSqlByNameTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync(
        bool byName = true, bool validateOrder = true)
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=by_name_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MapQueryColumnsByName = byName,
                ValidateQueryColumnOrder = validateOrder,
            });
        await session.ExecuteAsync(
            $"CREATE TABLE by_name_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO by_name_rows (id, name, score) VALUES (1, 'alpha', 10), (2, 'beta', 20), (3, 'gamma', 30)");
        return session;
    }

    [Test]
    public async Task QueryAsync_ByNamed_ReorderedColumns_MapsCorrectly()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>(
            $"SELECT name, score, id FROM by_name_rows WHERE id = {1}");

        await Assert.That(rows[0].Id).IsEqualTo(1L);
        await Assert.That(rows[0].Name).IsEqualTo("alpha");
        await Assert.That(rows[0].Score).IsEqualTo(10);
    }

    [Test]
    public async Task QueryAsync_DefaultOff_ReorderedColumns_StillThrowsOrderMismatch()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(byName: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.QueryAsync<ByNameRow>($"SELECT name, score, id FROM by_name_rows WHERE id = {1}"));

        await Assert.That(ex!.Message).Contains("column order mismatch");
    }

    [Test]
    public async Task QueryAsync_ByNamed_SelectStar_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>($"SELECT * FROM by_name_rows ORDER BY id");

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[2].Name).IsEqualTo("gamma");
    }

    [Test]
    public async Task QueryAsync_ByNamed_MissingColumn_ThrowsWithTypeAndColumn()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.QueryAsync<ByNameRow>($"SELECT id, name FROM by_name_rows WHERE id = {1}"));

        await Assert.That(ex!.Message).Contains("ByNameRow");
        await Assert.That(ex.Message).Contains("score");
    }

    [Test]
    public async Task QueryAsync_ByNamed_DuplicateColumn_ThrowsAmbiguity()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.QueryAsync<ByNameRow>(
                $"SELECT id, name, score, name AS name FROM by_name_rows WHERE id = {1}"));

        await Assert.That(ex!.Message).Contains("multiple");
        await Assert.That(ex.Message).Contains("name");
    }

    [Test]
    public async Task QueryAsync_ByNamed_ExtraColumnsIgnored()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>(
            $"SELECT 99 AS ignored, name, 100 AS extra, score, id FROM by_name_rows WHERE id = {2}");

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(2L);
        await Assert.That(rows[0].Name).IsEqualTo("beta");
    }

    [Test]
    public async Task QueryAsync_ByNamed_EmptyResultSet_DoesNotResolveOrThrow()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        // 结果集只有 name 一列（缺 id/score），但空结果集不触发列名解析
        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>(
            $"SELECT name FROM by_name_rows WHERE 1 = 0");

        await Assert.That(rows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task QueryAsync_ByNamed_CaseInsensitiveAlias_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>(
            $"SELECT NAME AS \"nAmE\", SCORE AS \"sCoRe\", ID AS \"iD\" FROM by_name_rows WHERE id = {3}");

        await Assert.That(rows[0].Id).IsEqualTo(3L);
        await Assert.That(rows[0].Name).IsEqualTo("gamma");
    }

    [Test]
    public async Task QueryAsync_ByNamed_PositionalRecordClassProjection_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<PositionalRecordClassRow> rows = await session.QueryAsync<PositionalRecordClassRow>(
            $"SELECT name, id FROM by_name_rows ORDER BY id");

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[0]).IsEqualTo(new PositionalRecordClassRow(1, "alpha"));
        await Assert.That(rows[1]).IsEqualTo(new PositionalRecordClassRow(2, "beta"));
    }

    [Test]
    public async Task QueryAsync_ByNamed_ReadonlyConstructorClassProjection_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ReadonlyCtorClassRow> rows = await session.QueryAsync<ReadonlyCtorClassRow>(
            $"SELECT name, id FROM by_name_rows WHERE id = {2}");

        await Assert.That(rows[0].Id).IsEqualTo(2L);
        await Assert.That(rows[0].Name).IsEqualTo("beta");
    }

    [Test]
    public async Task QueryStructsAsync_ByNamed_PositionalRecordStruct_ReorderedColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<PositionalRecordStructRow> rows = await session.QueryStructsAsync<PositionalRecordStructRow>(
            $"SELECT name, id FROM by_name_rows ORDER BY id");

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[0]).IsEqualTo(new PositionalRecordStructRow(1, "alpha"));
    }

    [Test]
    public async Task QueryAsync_ByNamed_AliasEnumNullableProjection_Works()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<AliasEnumProjection> rows = await session.QueryAsync<AliasEnumProjection>(
            $"SELECT NULL AS note, 'Active' AS status, name AS row_name, id FROM by_name_rows WHERE id = {1}");

        await Assert.That(rows[0].Id).IsEqualTo(1L);
        await Assert.That(rows[0].Name).IsEqualTo("alpha");
        await Assert.That(rows[0].Status).IsEqualTo(ByNameStatus.Active);
        await Assert.That(rows[0].Note).IsNull();
    }

    [Test]
    public async Task QueryAsync_ByNamed_ValidateOrderDisabled_StillChecksMissingColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync(validateOrder: false);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.QueryAsync<ByNameRow>($"SELECT id, name FROM by_name_rows WHERE id = {1}"));
    }

    [Test]
    public async Task QueryAsync_ByNamed_QueryFirstAndSingleAndEnumerable_Consistent()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        ByNameRow first = await session.QueryFirstAsync<ByNameRow>($"SELECT name, score, id FROM by_name_rows ORDER BY id");
        ByNameRow single = await session.QuerySingleAsync<ByNameRow>($"SELECT name, score, id FROM by_name_rows WHERE id = {2}");
        var streamed = new List<ByNameRow>();
        await foreach (ByNameRow row in session.QueryAsyncEnumerable<ByNameRow>(
            $"SELECT name, score, id FROM by_name_rows ORDER BY id"))
        {
            streamed.Add(row);
        }

        await Assert.That(first.Id).IsEqualTo(1L);
        await Assert.That(single.Name).IsEqualTo("beta");
        await Assert.That(streamed.Count).IsEqualTo(3);
    }

    [Test]
    public async Task QueryMultiple_ByNamed_GridReader_MapsReorderedColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await using GridReader grid = await session.QueryMultipleAsync<ByNameRow>(
            $"SELECT name, score, id FROM by_name_rows ORDER BY id; SELECT name, score, id FROM by_name_rows WHERE id = {2}");
        List<ByNameRow> all = await grid.ReadAsync<ByNameRow>();
        ByNameRow? second = await grid.ReadFirstAsync<ByNameRow>();

        await Assert.That(all.Count).IsEqualTo(3);
        await Assert.That(all[0].Id).IsEqualTo(1L);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Id).IsEqualTo(2L);
        await Assert.That(second.Score).IsEqualTo(20);
    }

    [Test]
    public async Task CompiledQuery_ByNamed_MapsReorderedColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        using CompiledQuery<ByNameRow, SqliteProvider> plan = session.Compile<ByNameRow>(
            "SELECT name, score, id FROM by_name_rows WHERE id = @p0", "@p0");

        List<ByNameRow> rows = await plan.ExecuteAsync([2L]);

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(2L);
        await Assert.That(rows[0].Name).IsEqualTo("beta");
    }

    [Test]
    public async Task QueryPipeline_QueryStructs_ByNamed_MapsReorderedColumns()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var pipeline = session.CreatePipeline();
        PipelineStructQuery<PositionalRecordStructRow, SqliteProvider> query =
            pipeline.QueryStructs<PositionalRecordStructRow>(
                $"SELECT name, id FROM by_name_rows ORDER BY id");

        await pipeline.ExecuteAsync();

        await Assert.That(query.Value.Count).IsEqualTo(3);
        await Assert.That(query.Value[1]).IsEqualTo(new PositionalRecordStructRow(2, "beta"));
    }

    [Test]
    public async Task StoredProc_ByNamed_MapsReorderedReaderColumns()
    {
        using NpgsqlConnection connection = new();
        using var table = new DataTable();
        table.Columns.Add("name", typeof(string));
        table.Columns.Add("Id", typeof(long));
        table.Rows.Add("alpha", 1L);
        var builder = new StoredProcBuilder(
            connection, "core_proc", TimeSpan.FromSeconds(5),
            static (name, value) => new NpgsqlParameter(name, value ?? DBNull.Value),
            new SessionOperationState(),
            mapQueryColumnsByName: true,
            readerExecutor: (_, _) => ValueTask.FromResult(
                new CommandReader { Reader = table.CreateDataReader() }));

        List<PositionalRecordClassRow> rows = await builder.QueryAsync<PositionalRecordClassRow>();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0]).IsEqualTo(new PositionalRecordClassRow(1, "alpha"));
    }

    [Test]
    public async Task QueryAsync_ByNamed_ShouldUseIdentityFastPathWhenOrderMatches()
    {
        // 解析结果恰为 0..N-1 时复用 ordinal 工厂——结果与按名解析一致
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<ByNameRow> rows = await session.QueryAsync<ByNameRow>(
            $"SELECT id, name, score FROM by_name_rows WHERE id = {1}");

        await Assert.That(rows[0].Name).IsEqualTo("alpha");
    }
}
