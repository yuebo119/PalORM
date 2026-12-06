using System.Runtime.CompilerServices;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>ADR-P v2（2026-12-06）：版本化批量更新行级冲突诊断的真库锁定测试。
/// <para><b>契约</b>：<c>BulkUpdateAsync</c> 保持计数级（冲突只抛异常）；诊断是显式只读入口，
/// 返回 <see cref="BulkUpdateConflictKind.Missing"/>（删除/软删/跨租户，与更新同视角）与
/// <see cref="BulkUpdateConflictKind.VersionMismatch"/>（可见但版本已变）。</para>
/// <para><b>三方言</b>：诊断固定走分批 <c>IN</c>（失败路径，非热路径），真库验证覆盖
/// 驱动绑定、默认过滤（软删 + 租户）与版本列读取三件方言相关行为。</para>
/// <para><b>串行槽</b>：真库用例共享 "ExtBulkTable"（建表竞态，同既有登记）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class BulkUpdateConflictDiagnosisTests
{
    private static async Task PrepareAsync<TProvider>(
        DataSession<TProvider> db, string table, bool softDelete = false, bool tenant = false)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(FormattableStringFactory.Create($"DROP TABLE IF EXISTS {table}"));
        string ddl = $"CREATE TABLE {table} (id INT PRIMARY KEY, name VARCHAR(32) NOT NULL, version INT NOT NULL";
        string columns = "id, name, version";
        string values = "(1, 'a', 1), (2, 'b', 1), (3, 'c', 1)";
        if (tenant)
        {
            ddl += ", tenant_id INT NOT NULL";
            columns += ", tenant_id";
            values = "(1, 'a', 1, 7), (2, 'b', 1, 7), (3, 'c', 1, 7)";
        }
        if (softDelete)
        {
            ddl += ", deleted_at VARCHAR(32) NULL";
            columns += ", deleted_at";
            values = "(1, 'a', 1, NULL), (2, 'b', 1, NULL), (3, 'c', 1, NULL)";
            if (tenant)
                values = "(1, 'a', 1, 7, NULL), (2, 'b', 1, 7, NULL), (3, 'c', 1, 7, NULL)";
        }
        ddl += ")";
        await db.ExecuteAsync(FormattableStringFactory.Create(ddl));
        await db.ExecuteAsync(FormattableStringFactory.Create(
            $"INSERT INTO {table} ({columns}) VALUES {values}"));
    }

    private static async Task RunCoreScenarioAsync<TProvider, TRow>(
        DataSession<TProvider> db, string table)
        where TProvider : IDbProvider
        where TRow : class, new()
    {
        await PrepareAsync(db, table);
        // 删 id=3：制造 Missing；id=2 保持库内 version=1 而期望 999：制造 VersionMismatch
        await db.ExecuteAsync(FormattableStringFactory.Create(
            $"DELETE FROM {table} WHERE id = 3"));

        IReadOnlyList<BulkUpdateConflict<int>> conflicts =
            await db.DiagnoseBulkUpdateConflictsAsync<TRow, int>(
                [2, 1, 3, 99], [999L, 1L, 1L, 1L]);

        // 按输入顺序：id=2 版本不匹配、id=3 缺失、id=99 缺失；id=1 匹配不入结果
        await Assert.That(conflicts.Count).IsEqualTo(3);
        await Assert.That(conflicts[0].Key).IsEqualTo(2);
        await Assert.That(conflicts[0].Kind).IsEqualTo(BulkUpdateConflictKind.VersionMismatch);
        await Assert.That(conflicts[0].CurrentVersion).IsEqualTo(1L);
        await Assert.That(conflicts[1].Key).IsEqualTo(3);
        await Assert.That(conflicts[1].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
        await Assert.That(conflicts[1].CurrentVersion).IsNull();
        await Assert.That(conflicts[2].Key).IsEqualTo(99);
        await Assert.That(conflicts[2].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
    }

    [Test]
    public async Task Sqlite_Diagnose_RowLevelAttribution()
    {
        await using var db = await TestDb.SqliteAsync();
        await RunCoreScenarioAsync<SqliteProvider, DiagCoreRow>(db, "palorm_diag_core");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task PostgreSql_Diagnose_RowLevelAttribution()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        try
        {
            await RunCoreScenarioAsync<PostgreSqlProvider, DiagCorePgRow>(db, "palorm_diag_core_pg");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_diag_core_pg");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_Diagnose_RowLevelAttribution()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await RunCoreScenarioAsync<MySqlProvider, DiagCoreMyRow>(db, "palorm_diag_core_my");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_diag_core_my");
        }
    }

    [Test]
    public async Task Sqlite_Diagnose_SoftDeletedAndCrossTenant_ReportedMissing()
    {
        await using var db = await TestDb.SqliteAsync();
        await PrepareAsync(db, "palorm_diag_filter", softDelete: true, tenant: true);
        await db.ExecuteAsync(
            $"UPDATE palorm_diag_filter SET tenant_id = 2 WHERE id = 2");
        await db.ExecuteAsync(
            $"UPDATE palorm_diag_filter SET tenant_id = 1 WHERE id IN (1, 3)");
        await db.ExecuteAsync(
            $"UPDATE palorm_diag_filter SET deleted_at = '2026-12-06' WHERE id = 3");

        db.WithTenant(1L);
        IReadOnlyList<BulkUpdateConflict<int>> conflicts =
            await db.DiagnoseBulkUpdateConflictsAsync<DiagFilterRow, int>(
                [1, 2, 3], [1L, 1L, 1L]);

        // id=1 可见且版本匹配；id=2 跨租户、id=3 已软删——与更新的 WHERE 同视角，均归 Missing
        await Assert.That(conflicts.Count).IsEqualTo(2);
        await Assert.That(conflicts[0].Key).IsEqualTo(2);
        await Assert.That(conflicts[0].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
        await Assert.That(conflicts[1].Key).IsEqualTo(3);
        await Assert.That(conflicts[1].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_Diagnose_SoftDeletedAndCrossTenant_ReportedMissing()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await PrepareAsync(db, "palorm_diag_filter_my", softDelete: true, tenant: true);
            await db.ExecuteAsync(
                $"UPDATE palorm_diag_filter_my SET tenant_id = 2 WHERE id = 2");
            await db.ExecuteAsync(
                $"UPDATE palorm_diag_filter_my SET tenant_id = 1 WHERE id IN (1, 3)");
            await db.ExecuteAsync(
                $"UPDATE palorm_diag_filter_my SET deleted_at = '2026-12-06' WHERE id = 3");

            db.WithTenant(1L);
            IReadOnlyList<BulkUpdateConflict<int>> conflicts =
                await db.DiagnoseBulkUpdateConflictsAsync<DiagFilterMyRow, int>(
                    [1, 2, 3], [1L, 1L, 1L]);

            await Assert.That(conflicts.Count).IsEqualTo(2);
            await Assert.That(conflicts[0].Key).IsEqualTo(2);
            await Assert.That(conflicts[1].Key).IsEqualTo(3);
            await Assert.That(conflicts.All(
                static c => c.Kind == BulkUpdateConflictKind.Missing)).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_diag_filter_my");
        }
    }

    [Test]
    public async Task Sqlite_Diagnose_AfterSuccessfulBulkUpdate_ReportsAllMismatch()
    {
        await using var db = await TestDb.SqliteAsync();
        await PrepareAsync(db, "palorm_diag_after");
        List<DiagAfterRow> rows = await db.GetAllAsync<DiagAfterRow>();
        await Assert.That(rows.Count).IsEqualTo(3);

        // 同版本批量更新成功：库内 version 1 → 2，实体回填为 2
        long affected = await db.BulkUpdateAsync(rows);
        await Assert.That(affected).IsEqualTo(3L);
        await Assert.That(rows.All(static r => r.Version == 2)).IsTrue();

        // 拿旧版本（1）诊断：三行全部 VersionMismatch，当前版本 2
        IReadOnlyList<BulkUpdateConflict<int>> stale =
            await db.DiagnoseBulkUpdateConflictsAsync<DiagAfterRow, int>(
                [1, 2, 3], [1L, 1L, 1L]);
        await Assert.That(stale.Count).IsEqualTo(3);
        await Assert.That(stale.All(
            static c => c.Kind == BulkUpdateConflictKind.VersionMismatch && c.CurrentVersion == 2L)).IsTrue();

        // 新版本诊断：零冲突（诊断与更新后的内存状态一致）
        IReadOnlyList<BulkUpdateConflict<int>> fresh =
            await db.DiagnoseBulkUpdateConflictsAsync<DiagAfterRow, int>(
                [1, 2, 3], [2L, 2L, 2L]);
        await Assert.That(fresh.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Sqlite_Diagnose_StringKey_Supported()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE palorm_diag_strkey (id VARCHAR(64) PRIMARY KEY, name VARCHAR(32) NOT NULL, version INT NOT NULL)");
        await db.ExecuteAsync(
            $"INSERT INTO palorm_diag_strkey (id, name, version) VALUES ('a', 'x', 3), ('b', 'y', 4)");

        IReadOnlyList<BulkUpdateConflict<string>> conflicts =
            await db.DiagnoseBulkUpdateConflictsAsync<DiagStringKeyRow, string>(
                ["a", "b", "c"], [3L, 9L, 1L]);

        await Assert.That(conflicts.Count).IsEqualTo(2);
        await Assert.That(conflicts[0].Key).IsEqualTo("b");
        await Assert.That(conflicts[0].Kind).IsEqualTo(BulkUpdateConflictKind.VersionMismatch);
        await Assert.That(conflicts[0].CurrentVersion).IsEqualTo(4L);
        await Assert.That(conflicts[1].Key).IsEqualTo("c");
        await Assert.That(conflicts[1].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
    }

    [Test]
    public async Task Sqlite_Diagnose_ValidatesInputsAndMetadata()
    {
        await using var db = await TestDb.SqliteAsync();
        await PrepareAsync(db, "palorm_diag_nover");

        // 长度不等：显式失败（不静默截断）
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await db.DiagnoseBulkUpdateConflictsAsync<DiagCoreRow, int>([1, 2], [1L]));

        // 无 [ConcurrencyCheck]：不是版本化实体，诊断无意义
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.DiagnoseBulkUpdateConflictsAsync<DiagNoVersionRow, int>([1], [1L]));

        // 空集合：不发 SQL、返回空
        IReadOnlyList<BulkUpdateConflict<int>> empty =
            await db.DiagnoseBulkUpdateConflictsAsync<DiagCoreRow, int>([], []);
        await Assert.That(empty.Count).IsEqualTo(0);
    }
}

[Table("palorm_diag_core")]
internal sealed partial class DiagCoreRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }
}

[Table("palorm_diag_core_pg")]
internal sealed partial class DiagCorePgRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }
}

[Table("palorm_diag_core_my")]
internal sealed partial class DiagCoreMyRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }
}

[Table("palorm_diag_filter")]
[SoftDelete]
[TenantAware]
internal sealed partial class DiagFilterRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }

    [Column("tenant_id")]
    public long TenantId { get; set; }

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}

[Table("palorm_diag_filter_my")]
[SoftDelete]
[TenantAware]
internal sealed partial class DiagFilterMyRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }

    [Column("tenant_id")]
    public long TenantId { get; set; }

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}

[Table("palorm_diag_after")]
internal sealed partial class DiagAfterRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }
}

[Table("palorm_diag_strkey")]
internal sealed partial class DiagStringKeyRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public string Id { get; set; } = "";

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("version")]
    [ConcurrencyCheck]
    public int Version { get; set; }
}

[Table("palorm_diag_nover")]
internal sealed partial class DiagNoVersionRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";
}
