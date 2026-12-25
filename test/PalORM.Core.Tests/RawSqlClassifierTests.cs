using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

[Table("s04_probe")]
internal sealed partial class S04ProbeRow
{
    [Key] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

/// <summary>S04（2026-12-12 全量重读审计缺陷 4）：原始 SQL 连接态分类。
/// <para><b>只读形态不置脏</b>：<c>SELECT</c>/<c>VALUES</c>/<c>SHOW</c>/<c>EXPLAIN</c>/只读
/// <c>WITH</c> 不再让下一次池化租出多付复位往返；写入/DDL/会话命令/多语句/无法判定一律置脏
/// （宁多复位一次，不吞会话状态泄漏）。对抗面覆盖：注释前缀、CTE 主语句判定、多语句。</para></summary>
public sealed class RawSqlClassifierTests
{
    [Test]
    [Arguments("SELECT 1", false)]
    [Arguments("  select * from t", false)]
    [Arguments("-- comment\nSELECT 1", false)]
    [Arguments("/* block */ SELECT 1", false)]
    [Arguments("-- a\n/* b */ SELECT 1", false)]
    [Arguments("WITH x AS (SELECT 1) SELECT * FROM x", false)]
    [Arguments("WITH RECURSIVE x(n) AS (SELECT 1) SELECT * FROM x", false)]
    [Arguments("WITH a AS (SELECT 1), b AS (SELECT 2) SELECT * FROM a, b", false)]
    [Arguments("WITH a (c1) AS (SELECT 1) SELECT * FROM a", false)]
    [Arguments("VALUES (1), (2)", false)]
    [Arguments("SHOW TABLES", false)]
    [Arguments("EXPLAIN SELECT 1", false)]
    [Arguments("INSERT INTO t VALUES (1)", true)]
    [Arguments("UPDATE t SET a = 1", true)]
    [Arguments("DELETE FROM t", true)]
    [Arguments("CREATE TABLE t (a INT)", true)]
    [Arguments("ALTER TABLE t ADD b INT", true)]
    [Arguments("DROP TABLE t", true)]
    [Arguments("SET search_path = public", true)]
    [Arguments("PRAGMA foreign_keys = ON", true)]
    [Arguments("WITH x AS (SELECT 1) UPDATE t SET a = 1", true)]
    [Arguments("WITH x AS (SELECT 1) SELECT 1; UPDATE t SET a = 1", true)]
    [Arguments("SELECT 1; SELECT 2", true)]
    // F04（2026-12-25）：只读语句内的会话副作用函数/用户变量赋值置脏
    [Arguments("SELECT set_config('search_path', 's2', false)", true)]
    [Arguments("SELECT pg_advisory_lock(12345)", true)]
    [Arguments("SELECT pg_advisory_lock_shared(12345)", true)]
    [Arguments("SELECT GET_LOCK('job', 10)", true)]
    [Arguments("SELECT RELEASE_LOCK('job')", true)]
    [Arguments("SELECT RELEASE_ALL_LOCKS()", true)]
    [Arguments("SELECT @tenant := 42", true)]
    [Arguments("SELECT 1, pg_advisory_lock (42)", true)]
    [Arguments("WITH x AS (SELECT set_config('a', 'b', false)) SELECT * FROM x", true)]
    // 引号标识符/字符串/注释内文本不参与判定
    [Arguments("  SELECT /* c */ \"set_config\" FROM t", false)]
    [Arguments("SELECT 'set_config(' AS txt, 'pg_advisory_lock(' FROM t", false)]
    [Arguments("SELECT 'a:=b' AS txt FROM t", false)]
    [Arguments("SELECT 1 -- set_config('a','b',false)", false)]
    [Arguments("SELECT 1 /* pg_advisory_lock(1) := */", false)]
    [Arguments("SELECT my_func(set_config)", false)]
    [Arguments("", true)]
    [Arguments("   ", true)]
    [Arguments("/* unclosed", true)]
    [Arguments("garbage", true)]
    public async Task MayMutate_ClassifiesByFirstKeyword(string sql, bool expected)
        => await Assert.That(RawSqlClassifier.MayMutateConnectionState(sql)).IsEqualTo(expected);

    [Test]
    public async Task SideEffectFunctionInsideStringLiteralOrComment_StaysReadOnly()
    {
        // F04：副作用函数名出现在字符串、引号标识符、行/块注释或美元引号内均不触发置脏。
        const string sql = """
            SELECT 'set_config(' AS a, "pg_advisory_lock(" AS b, $tag$ get_lock('x', 1) $tag$ AS c
            -- release_lock('x')
            /* postgresql advisory := */
            FROM t
            """;

        await Assert.That(RawSqlClassifier.MayMutateConnectionState(sql)).IsFalse();
    }
}

/// <summary>S04 会话级行为：只读原始 SQL 不置脏，写入/DDL 仍置脏。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接所有权移交 DataSession（会话 DisposeAsync 释放）；keeper 由测试 await using 释放。")]
public sealed class RawSqlSessionDirtyStateTests
{
    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Keeper)> OpenAsync()
    {
        string cs = $"Data Source=s04_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE s04_probe (Id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var session = new DataSession<SqliteProvider>(
            conn, new DbOptions { ConnectionString = cs }, [], null);
        return (session, keeper);
    }

    [Test]
    public async Task ReadOnlyRawSql_DoesNotMarkConnectionStateDirty()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        await using (session)
        {
            _ = await session.QueryAsync<S04ProbeRow>($"SELECT Id, name FROM s04_probe");
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse()
                .Because("只读原始 SQL 不再置脏（S04）");

            _ = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM s04_probe");
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse();

            _ = await session.QueryStructsAsync<S04ProbeStruct>(
                $"SELECT Id, name FROM s04_probe");
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse();
        }
    }

    [Test]
    public async Task WriteRawSql_StillMarksConnectionStateDirty()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        await using (session)
        {
            _ = await session.ExecuteAsync($"INSERT INTO s04_probe (Id, name) VALUES (1, 'a')");
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsTrue()
                .Because("写入语句仍置脏（保守面）");
        }
    }

    [Test]
    public async Task RawSqlSideEffectSelect_ReturnsDirtyTrue_AndPlainSelectStaysClean()
    {
        // F04：同一会话内先执行普通 SELECT 保持不脏，再执行含 set_config 调用的 SELECT
        //（SQLite 无此函数会在准备期失败）——脏位在命令执行前分类，置脏不受执行失败影响。
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        await using (session)
        {
            _ = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM s04_probe");
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse();

            await Assert.ThrowsAsync<Exception>(async () => await session.ScalarAsync<long>(
                $"SELECT set_config('search_path', 's2', false)"));
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsTrue()
                .Because("F04：只读语句里的 PG set_config 调用必须置脏，池化归还后才会复位会话态");
        }
    }

    [Test]
    public async Task ReadOnlyCompiledQuery_DoesNotMarkDirty()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        await using (session)
        {
            using CompiledQuery<S04ProbeRow, SqliteProvider> plan = session.Compile<S04ProbeRow>(
                "SELECT Id, name FROM s04_probe");
            _ = await plan.ExecuteAsync();
            await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse()
                .Because("只读编译计划不置脏（构造期分类，S04）");
        }
    }
}

[Projection]
internal readonly record struct S04ProbeStruct(long Id, string name);
