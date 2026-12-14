using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>C07（2026-12-12 全量重读审计缺陷 14）：schema 名称比较器按方言单一定义
///（PG Ordinal / MySQL·SQLite OrdinalIgnoreCase），且 PG 漂移检测对同名表只采用
/// search_path 中优先级最高的 schema，不跨 schema 合并列集。
/// <para><b>修复前红</b>（多 schema 用例）：<c>current_schemas(false)</c> 把全部 search_path
/// schema 的同名表列合并——public 的落后表缺列，但另一 schema 的同名表有该列时漂移被漏报。
/// 修复后按 <c>array_position(current_schemas(false), table_schema)</c> 排序，只取首个 schema。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class PgSchemaComparisonTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_Drift_MultiSchemaSameNameTable_UsesSearchPathFirstSchema()
    {
        await using DataSession<PostgreSqlProvider> db = await PgSessionAsync();
        try
        {
            await db.ExecuteAsync($"CREATE SCHEMA IF NOT EXISTS palorm_case_extra");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_schema_probe");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_case_extra.pg_schema_probe");
            // public：落后表（缺 name 列，模拟"迁移只建不改"）；另一 schema：同表含 name
            await db.ExecuteAsync($"CREATE TABLE pg_schema_probe (id bigint PRIMARY KEY)");
            await db.ExecuteAsync($"CREATE TABLE palorm_case_extra.pg_schema_probe (id bigint, name text)");
            await db.ExecuteAsync($"SET search_path TO public, palorm_case_extra");

            MigrationResult result = await db.MigrateWithResultAsync();

            await Assert.That(result.SchemaDrift.Any(static s =>
                s.Contains("'name'", StringComparison.Ordinal)
                && s.Contains("pg_schema_probe", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"SET search_path TO public");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_schema_probe");
            await db.ExecuteAsync($"DROP SCHEMA IF EXISTS palorm_case_extra CASCADE");
            await db.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_Drift_CaseOnlyDifference_IsReported()
    {
        await using DataSession<PostgreSqlProvider> db = await PgSessionAsync();
        try
        {
            // 手工表用未引用小写列 name；实体声明 [Column("Name")]——PG 引用标识符大小写敏感，
            // 统一比较器（PG=Ordinal）下必须报漂移（修复前 ValidateSchemaAsync 曾用
            // OrdinalIgnoreCase，与漂移路径口径不一致）。
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_case_probe");
            await db.ExecuteAsync($"CREATE TABLE pg_case_probe (id bigint PRIMARY KEY, name text)");

            MigrationResult result = await db.MigrateWithResultAsync();

            await Assert.That(result.SchemaDrift.Any(static s =>
                s.Contains("'Name'", StringComparison.Ordinal)
                && s.Contains("pg_case_probe", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_case_probe");
            await db.DisposeAsync();
        }
    }

    private static Task<DataSession<PostgreSqlProvider>> PgSessionAsync()
        => DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
        });
}

[Table("pg_schema_probe")]
internal sealed partial class PgSchemaProbe
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}

[Table("pg_case_probe")]
internal sealed partial class PgCaseProbe
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("Name")]
    public string Name { get; set; } = "";
}
