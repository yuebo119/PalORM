using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>C08（2026-12-12 全量重读审计缺陷 14）：PG 迁移后的 ANALYZE 只在本次确有 DDL
/// （新建表）时执行，且只分析涉及的表。
/// <para><b>修复前</b>：每次 MigrateAsync 后无条件执行全库 <c>ANALYZE;</c>——幂等重迁在大表上
/// 白付数十秒采样。修复后：迁移前查缺失表集合，为空即跳过；非空时只 ANALYZE 新建表与
/// 新建索引所在表。</para>
/// <para>观测面：ANALYZE 与迁移 DDL 都经统一内核（<c>CommandKind.Setup/Ddl</c> + isInternal），
/// 打开 <see cref="DbOptions.InterceptInternalCommands"/> 时拦截器可见。</para>
/// <para>串行槽：共享 "ExtBulkTable"（迁移建表与其它真库测试互斥）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class PgMigrationAnalyzeTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task Pg_Migrate_AnalyzeOnlyWhenTablesWereCreated()
    {
        string connectionString = TestEnvironment.ResolvePostgreSqlConnectionString();
        await using DataSession<PostgreSqlProvider> db = await DataSession<PostgreSqlProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = connectionString,
                InterceptInternalCommands = true,
            });
        var recorder = new SqlCaptureInterceptor();
        db.AddCommandInterceptor(recorder);
        try
        {
            // 制造"本次确有新建表"的形态：删掉 probe 表 → 本批迁移必须重建它
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_analyze_probe");
            await db.MigrateAsync();

            // 第一次：含 ANALYZE，且目标包含本次新建的 probe 表
            await Assert.That(recorder.Sql.Any(static s =>
                s.StartsWith("ANALYZE", StringComparison.Ordinal))).IsTrue();
            await Assert.That(recorder.Sql.Any(static s =>
                s.StartsWith("ANALYZE", StringComparison.Ordinal)
                && s.Contains("pg_analyze_probe", StringComparison.Ordinal))).IsTrue();

            // 第二次：全部对象已存在 → 零新建表 → 跳过 ANALYZE（修复前此处仍有全库 ANALYZE;）
            recorder.Sql.Clear();
            await db.MigrateAsync();
            await Assert.That(recorder.Sql.Any(static s =>
                s.StartsWith("ANALYZE", StringComparison.Ordinal))).IsFalse();
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS pg_analyze_probe");
        }
    }

    private sealed class SqlCaptureInterceptor : ICommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public void OnExecuting(in CommandContext context) => Sql.Add(context.Sql);

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
        }

        public void OnFailed(in CommandContext context, Exception exception)
        {
        }
    }
}

[Table("pg_analyze_probe")]
internal sealed partial class PgAnalyzeProbe
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}
