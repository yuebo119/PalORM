using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Table("q04_timeout_probe")]
internal sealed partial class Q04TimeoutRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("name")] public string name { get; set; } = "";
}

/// <summary>Q04（2026-12-12 全量重读审计缺陷 Q5）：PG 读入口的命令超时归一。
/// <para><b>防什么</b>：读入口的超时窗口原只对 MySQL 启用（D7 部分结果语义的必要面），
/// PG 读超时时驱动异常原样上抛——调用方按 <see cref="TimeoutException"/> 捕获与熔断判定
/// （<c>PalORM.InfrastructureTimeout</c> 标记）全部落空；写入口同场景已归一，读写行为分叉。</para>
/// <para><b>注入方式</b>：<c>WHERE pg_sleep(2) IS NULL</c>（实测合法的 PG 布尔比较）让读查询
/// 真实超过 1 秒命令超时，走驱动取消路径——不依赖故障注入包装。</para></summary>
[NotInParallel("ExtBulkTable")]
internal sealed class ReadTimeoutDialectTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task PostgreSql_BuilderListRead_Timeout_SurfacesInfrastructureTimeout()
    {
        await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
            // 直通配置（零重试且熔断禁用）——Q04 的缺口面：默认弹性配置下 ResilienceExecutor
            // 会顺带解包驱动超时，掩盖读入口自身不归一的缺陷。
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });
        await db.ExecuteAsync($"DROP TABLE IF EXISTS q04_timeout_probe");
        await db.ExecuteAsync($"CREATE TABLE q04_timeout_probe (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO q04_timeout_probe (id, name) VALUES (1, 'a')");
        try
        {
            TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
                await db.From<Q04TimeoutRow>()
                    .Where($"pg_sleep({2.0d}) IS NULL")
                    .WithCommandTimeout(1)
                    .ToListAsync());
            await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue()
                .Because("PG 读超时必须归一为带基础设施标记的 TimeoutException（Q04）");
            await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue()
                .Because("PG 读超时必须归一为带基础设施标记的 TimeoutException（Q04）");
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS q04_timeout_probe");
        }
    }
}
