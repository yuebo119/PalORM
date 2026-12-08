using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>API-21（2026-12-05）：GetAllAsync 与 From&lt;T&gt;().ToListAsync() 双实现一致性。
/// <para>方案 §4.5 的"先测后决"前提：同一实体、同一会话配置下两条路径的物化结果一致。
/// 结果门禁覆盖列序契约（实体映射按声明序，任一路径列序漂移都会让 Id/Name 错位或数量不符）。</para>
/// <para><b>SQL 文本比对为何不做</b>（诚实标注）：GetAllAsync 的 SQL 走 DataSession 的
/// <c>private static class SqlSlots&lt;T&gt;</c> 静态槽，且该路径不触发 IQueryInterceptor——
/// 不放大生产可见性（B102 纪律）就没有可观测通道。SQL 形状差异由结果一致性与迁移 DDL
/// 覆盖；若未来需要文本级门禁，先给 GetAll 路径接入拦截器再补。</para></summary>
public sealed class GetAllConsistencyTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await session.ExecuteAsync(
            $"CREATE TABLE getall_probes (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await session.ExecuteAsync(
            $"INSERT INTO getall_probes (id, name) VALUES (1, 'a'), (2, 'b')");
        return session;
    }

    [Test]
    public async Task GetAll_And_Builder_RowsAreIdentical()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        List<GetAllProbeEntity> viaGetAll = await session.GetAllAsync<GetAllProbeEntity>();
        List<GetAllProbeEntity> viaBuilder = await session.From<GetAllProbeEntity>().ToListAsync();

        await Assert.That(viaGetAll.Count).IsEqualTo(viaBuilder.Count);
        for (int i = 0; i < viaGetAll.Count; i++)
        {
            await Assert.That(viaGetAll[i].Id).IsEqualTo(viaBuilder[i].Id);
            await Assert.That(viaGetAll[i].Name).IsEqualTo(viaBuilder[i].Name);
        }
    }

    [Test]
    public async Task GetAll_And_Builder_EmptyTable_ReturnEmpty()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync($"DELETE FROM getall_probes");

        await Assert.That((await session.GetAllAsync<GetAllProbeEntity>()).Count).IsEqualTo(0);
        await Assert.That((await session.From<GetAllProbeEntity>().ToListAsync()).Count).IsEqualTo(0);
    }
}

[Table("getall_probes")]
internal sealed partial class GetAllProbeEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = string.Empty;
}
