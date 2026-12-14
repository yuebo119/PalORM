using System.Data.Common;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>全项目覆盖补测（2026-12-07）：公共 API 的<b>精确单行契约</b>、
/// <b>子句丢弃守卫</b>与 <b>PG 参数类型映射</b>（审计清单 A2/A6/A11）。
/// <para><b>为什么必须覆盖</b>：<c>QuerySingleAsync</c> 的 0 行/多行契约是公共 API 承诺；
/// QueryBuilder 的 UPDATE/DELETE 守卫是「静默扩大影响行数」的唯一防线（Take/OrderBy/CTE 被
/// 丢弃比报错严重）；PG <c>CreateParameter</c> 的方言 DbType 映射是原始 SQL 与键集参数共用的
/// 公共面，错映射会静默改变比较语义。</para>
/// <para>2026-12-13：sbyte/ushort/uint/ulong 的用例改为断言「值原样进入参数」——原断言
/// 依赖 Npgsql 的 <c>NpgsqlParameter.NpgsqlDbType</c> 惰性推断（共享进程级映射源），
/// 实测单跑 Unknown、全量并发下被推成 Smallint（初始化时序依赖）。</para></summary>
internal sealed class MustCoverClosureTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=mcc_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });

    private static async Task SeedAsync(DataSession<SqliteProvider> session)
    {
        await session.ExecuteAsync(Sql("CREATE TABLE mcc_rows (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO mcc_rows (id, v) VALUES (1, 10), (2, 20)"));
    }

    /// <summary>QuerySingleAsync：恰一行返回该行。</summary>
    [Test]
    public async Task QuerySingleAsync_OneRow_ReturnsIt()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        MccRow row = await session.QuerySingleAsync<MccRow>(
            $"SELECT id, v FROM mcc_rows WHERE id = {1}");

        await Assert.That(row.Id).IsEqualTo(1L);
        await Assert.That(row.V).IsEqualTo(10);
    }

    /// <summary>QuerySingleAsync：0 行抛出并报告 got 0。</summary>
    [Test]
    public async Task QuerySingleAsync_NoRows_ThrowsWithZeroCount()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.QuerySingleAsync<MccRow>($"SELECT id, v FROM mcc_rows WHERE id = {99}"));

        await Assert.That(ex!.Message).Contains("got 0");
    }

    /// <summary>QuerySingleAsync：多于 1 行提前失败（at least 2，不全量物化）。</summary>
    [Test]
    public async Task QuerySingleAsync_TwoRows_ThrowsAtLeastTwo()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.QuerySingleAsync<MccRow>($"SELECT id, v FROM mcc_rows"));

        await Assert.That(ex!.Message).Contains("at least 2");
    }

    /// <summary>SELECT 构建拒绝 Set：静默丢弃 Set 会误导调用方（ITM-563）。</summary>
    [Test]
    public async Task SelectWithSet_AsDryRun_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        // AsDryRun 对 Set+Where 返回 UPDATE 预览（不触发 SELECT 守卫）；执行路径才走 BuildSql
        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.From<MccRow>().Set(static r => r.V, 1).ToListAsync());
        await Assert.That(ex!.Message).Contains("Set()");
    }

    /// <summary>UPDATE 构建拒绝 CTE / Take（后者会静默扩大更新行数）。</summary>
    [Test]
    public async Task UpdateWithCteOrTake_BuildUpdateSql_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        await Assert.That(() => session.From<MccRow>()
                .With("c", $"SELECT id, v FROM mcc_rows")
                .Set(static r => r.V, 1)
                .BuildUpdateSql())
            .Throws<NotSupportedException>();

        await Assert.That(() => session.From<MccRow>()
                .Set(static r => r.V, 1)
                .Take(5)
                .BuildUpdateSql())
            .Throws<NotSupportedException>();
    }

    /// <summary>DELETE 构建拒绝 CTE / OrderBy（OrderBy 被丢弃会扩大删除行数）。</summary>
    [Test]
    public async Task DeleteWithCteOrOrderBy_BuildDeleteSql_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateAsync();
        await SeedAsync(session);

        await Assert.That(() => session.From<MccRow>()
                .With("c", $"SELECT id, v FROM mcc_rows")
                .Where($"id = {1}")
                .BuildDeleteSql())
            .Throws<NotSupportedException>();

        await Assert.That(() => session.From<MccRow>()
                .Where($"id = {1}")
                .OrderBy(static r => r.Id)
                .BuildDeleteSql())
            .Throws<NotSupportedException>();
    }

    /// <summary>PG CreateParameter 的方言类型映射逐类型断言（bool/数值族/char/DateTimeOffset/DateTime）。</summary>
    [Test]
    public async Task PgCreateParameter_MapsAllDeclaredTypes()
    {
        (object Value, System.Data.DbType? DbType, NpgsqlDbType? NpgsqlDbType)[] cases =
        [
            (true, System.Data.DbType.Boolean, null),
            (1.5m, System.Data.DbType.Decimal, null),
            (1.5d, System.Data.DbType.Double, null),
            ((short)1, System.Data.DbType.Int16, null),
            ((byte)1, System.Data.DbType.Byte, null),
            (1.5f, System.Data.DbType.Single, null),
            ('c', System.Data.DbType.String, null),
            (new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero), System.Data.DbType.DateTimeOffset, null),
        ];
        foreach ((object value, System.Data.DbType? dbType, NpgsqlDbType? npgsqlType) in cases)
        {
            DbParameter parameter = PostgreSqlProvider.CreateParameter("p", value);
            await Assert.That(parameter.DbType).IsEqualTo(dbType!.Value)
                .Because($"value type {value.GetType().Name}");
            if (npgsqlType is { } expectedNpgsql)
                await Assert.That(((NpgsqlParameter)parameter).NpgsqlDbType).IsEqualTo(expectedNpgsql);
        }

        // V03（2026-12-10）：sbyte/ushort/uint/ulong 无 PG 映射——PalORM 不再为这四个类型设置
        // 任何 DbType/NpgsqlDbType（显式映射面为零）；实体侧 uint 列由 PALORM016 生成期拒绝。
        // 2026-12-13：不断言驱动的推断结果——Npgsql 的 NpgsqlParameter.NpgsqlDbType 惰性推断
        // 共享进程级映射源，实测单跑为 Unknown、全量并发下被推成 Smallint（初始化时序依赖）。
        // 只断言参数值与名称未被 PalORM 改写。
        foreach (object unmapped in new object[] { (sbyte)1, (ushort)1, 1u, 1ul })
        {
            NpgsqlParameter parameter = (NpgsqlParameter)PostgreSqlProvider.CreateParameter("p", unmapped);
            await Assert.That(parameter.Value).IsEqualTo(unmapped)
                .Because($"value type {unmapped.GetType().Name} 应原样进入参数");
            await Assert.That(parameter.ParameterName).IsEqualTo("p");
        }

        // DateTime 走 NpgsqlDbType.TimestampTz（DEC-4：不依赖服务端时区隐式转换）
        NpgsqlParameter dt = (NpgsqlParameter)PostgreSqlProvider.CreateParameter(
            "p", new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc));
        await Assert.That(dt.NpgsqlDbType).IsEqualTo(NpgsqlDbType.TimestampTz);
    }
}

[Table("mcc_rows")]
internal sealed partial class MccRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}
