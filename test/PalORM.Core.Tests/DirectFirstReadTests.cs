using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>B05（2026-12-12 缺陷 11）：直通判定不依赖执行器是否已创建——首次弹性路径
/// 创建执行器后，只要熔断器仍闭合，读路径应继续走首发直路（原判定要求
/// <c>_resilience is null</c>，执行器一经创建即永久失去直通，首次瞬时失败后的读路径
/// 再也回不到零开销直路）。</summary>
public sealed class DirectFirstReadTests
{
    [Test]
    public async Task DirectFirstRead_StaysAllowedAfterExecutorCreatedWhileCircuitClosed()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = "Data Source=:memory:",
                MaxRetries = 1,
                CircuitBreakerThreshold = 1,
                CircuitBreakerScope = CircuitBreakerScope.Session,
            });
        await session.MigrateAsync();

        // 配置了弹性语义：读路径经执行器（触发惰性创建），熔断器保持闭合
        _ = await session.GetAllAsync<DirectFirstProbe>();

        await Assert.That(session.Resilience).IsNotNull();
        await Assert.That(session.DirectFirstReadAllowed).IsTrue()
            .Because("熔断器闭合时，执行器已创建不应使读路径永久离开直通分支");
        await Assert.That((await session.GetAllAsync<DirectFirstProbe>()).Count).IsEqualTo(0);
    }
}

[Table("direct_first_probe")]
public sealed partial class DirectFirstProbe
{
    [Key]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;
}
