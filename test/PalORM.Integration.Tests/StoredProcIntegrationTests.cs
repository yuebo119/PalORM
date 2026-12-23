using PalORM.Integration.Tests.Conformance;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>API-24 缺口收口（2026-12-05）：StoredProc 的真库契约。
/// <para>SQLite 无存储过程（入口即拒绝），single-use 与事务绑定契约改在 PG/MySQL 真库验证：
/// ① single-use：同一 builder 第二次执行抛 InvalidOperationException；
/// ② 事务绑定：过程写在事务内执行后回滚必须撤销（未绑事务则会提交，断言有判别力）；
/// ③ 未注册类型失败不消耗 single-use（ITM-424/692）。</para></summary>
[NotInParallel("StoredProcIntegration")]
public sealed class StoredProcIntegrationTests
{
    private const string ProcNoop = "sp_probe_noop";
    private const string ProcInsert = "sp_probe_insert";

    private static async Task PreparePostgreSqlAsync(DataSession<PostgreSqlProvider> db)
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS sp_probe_log");
        await db.ExecuteAsync($"CREATE TABLE sp_probe_log (id BIGINT NOT NULL)");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_noop");
        await db.ExecuteAsync($"CREATE OR REPLACE PROCEDURE sp_probe_noop() LANGUAGE sql AS $$ SELECT 1 $$");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_insert");
        await db.ExecuteAsync(
            $"CREATE OR REPLACE PROCEDURE sp_probe_insert() LANGUAGE sql AS $$ INSERT INTO sp_probe_log (id) VALUES (1) $$");
    }

    private static async Task PrepareMySqlAsync(DataSession<MySqlProvider> db)
    {
        await db.ExecuteAsync($"DROP TABLE IF EXISTS sp_probe_log");
        await db.ExecuteAsync($"CREATE TABLE sp_probe_log (id BIGINT NOT NULL)");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_noop");
        await db.ExecuteAsync($"CREATE PROCEDURE sp_probe_noop() SELECT 1");
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_insert");
        await db.ExecuteAsync($"CREATE PROCEDURE sp_probe_insert() INSERT INTO sp_probe_log (id) VALUES (1)");
    }

    private static async Task AssertSingleUseAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        StoredProcBuilder proc = db.StoredProc(ProcNoop);
        await proc.ExecuteAsync();
        InvalidOperationException? second = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await proc.ExecuteAsync());
        await Assert.That(second!.Message.Contains("single-use", StringComparison.Ordinal)).IsTrue();
    }

    private static async Task AssertTransactionRollbackAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        // WithTransaction：会话级事务绑定，StoredProcBuilder 读 operationState 的当前事务；
        // 委托抛异常触发回滚并清理绑定（显式 Begin/Rollback 后绑定仍在，Npgsql 会拒绝把
        // 已完成事务绑到后续命令）。
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.WithTransaction(async ct =>
            {
                await db.StoredProc(ProcInsert).ExecuteAsync(ct);
                throw new InvalidOperationException("force rollback");
            }));

        long rows = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM sp_probe_log");
        await Assert.That(rows).IsEqualTo(0);
    }

    private static async Task AssertUnregisteredTypeKeepsBuilderAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        StoredProcBuilder proc = db.StoredProc(ProcNoop);
        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await proc.QueryAsync<UnregisteredSpEntity>());
        await Assert.That(failure!.Message.Contains("single-use", StringComparison.Ordinal)).IsFalse();
        // 未注册类型失败未消耗 builder：同一实例仍可执行。
        await proc.ExecuteAsync();
    }

    /// <summary>A1：存储过程<b>成功返回结果集</b>的公共入口（MySQL 过程可返回行集；
    /// PG 的 CALL 不返回行集故不适用）。锁定行工厂解析、列序校验与读取物化路径。</summary>
    [Test]
    public async Task MySql_QueryAsync_ReturnsProcedureResultSet()
    {
        await using var db = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
        });
        await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_select");
        await db.ExecuteAsync($"CREATE PROCEDURE sp_probe_select() SELECT 7 AS id, 'seven' AS name");
        try
        {
            List<SpSelectRow> rows = await db.StoredProc("sp_probe_select").QueryAsync<SpSelectRow>();

            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Id).IsEqualTo(7L);
            await Assert.That(rows[0].Name).IsEqualTo("seven");
        }
        finally
        {
            await db.ExecuteAsync($"DROP PROCEDURE IF EXISTS sp_probe_select");
        }
    }

    [Test]
    public async Task PostgreSql_SingleUseAndTransactionAndUnregisteredType()
    {
        await using RemoteConformanceFixture<PostgreSqlProvider> fixture =
            await ConformanceDialects.PostgreSqlAsync();
        await PreparePostgreSqlAsync(fixture.Session);
        await AssertSingleUseAsync(fixture.Session);
        await PreparePostgreSqlAsync(fixture.Session);
        await AssertTransactionRollbackAsync(fixture.Session);
        await AssertUnregisteredTypeKeepsBuilderAsync(fixture.Session);
    }

    [Test]
    public async Task MySql_SingleUseAndTransactionAndUnregisteredType()
    {
        await using RemoteConformanceFixture<MySqlProvider> fixture =
            await ConformanceDialects.MySqlAsync();
        await PrepareMySqlAsync(fixture.Session);
        await AssertSingleUseAsync(fixture.Session);
        await PrepareMySqlAsync(fixture.Session);
        await AssertTransactionRollbackAsync(fixture.Session);
        await AssertUnregisteredTypeKeepsBuilderAsync(fixture.Session);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
    Justification = "Negative-test fixture: passed only as a type argument (unregistered type path); never instantiated by design.")]
private sealed class UnregisteredSpEntity;
}

/// <summary>存储过程返回行集的映射实体（列序与过程 SELECT 一致）。</summary>
[Table("sp_probe_select_result")]
internal sealed partial class SpSelectRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
