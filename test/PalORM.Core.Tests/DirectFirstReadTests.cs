using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>B05（2026-12-12 缺陷 11）：直通判定不依赖执行器是否已创建——首次弹性路径
/// 创建执行器后，读路径应继续走首发直路（原判定要求 <c>_resilience is null</c>，
/// 执行器一经创建即永久失去直通）。7.8.0 移除熔断后，直通条件只剩「未设总预算」。</summary>
public sealed class DirectFirstReadTests
{
    [Test]
    public async Task DirectFirstRead_StaysAllowedAfterExecutorCreated()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = "Data Source=:memory:",
                MaxRetries = 1,
            });
        await session.MigrateAsync();

        // 配置了弹性语义：读路径经执行器（触发惰性创建）
        _ = await session.GetAllAsync<DirectFirstProbe>();

        await Assert.That(session.Resilience).IsNotNull();
        await Assert.That(session.DirectFirstReadAllowed).IsTrue()
            .Because("未设总预算时，执行器已创建不应使读路径永久离开直通分支");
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
