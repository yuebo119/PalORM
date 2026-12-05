using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-5（2026-12-05）：租户切换必须失效直查复用槽。
/// <para><b>背景</b>：直查槽（<c>_querySlot</c>）的参数类型快照在首次绑定时捕获，之后执行只
/// 就地刷新值、不校验类型。同一会话把租户值从 <c>string</c> 换成 <c>long</c>（或池化会话
/// 跨租期换了租户类型）时，新类型值会写进旧类型参数：强类型驱动拒绝，或隐式转换后使
/// 租户过滤值不等价。</para>
/// <para><b>本测试锁定的行为</b>：<c>WithTenant</c> 调用后直查槽的命令被释放
///（<see cref="DataSession{TProvider}.QuerySlotPromotedForTests"/> 归 false）。它不断言类型
/// 混用后的查询结果：类型混用本身是调用方错误，框架的职责是不把错误值写进旧类型参数。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession（同 CountSqlAllocationTests 口径）。")]
public sealed class TenantScopedSlotInvalidationTests
{
    [Test]
    public async Task WithTenant_AfterSlotPromotion_InvalidatesReusableQuerySlot()
    {
        string cs = $"Data Source=slottenant_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText =
                "CREATE TABLE slot_tenant_entities (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, value INTEGER NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }

        var connection = new SqliteConnection(cs);
        await connection.OpenAsync();
        await using var session = new DataSession<SqliteProvider>(
            connection, new DbOptions { ConnectionString = cs }, [], null);

        session.WithTenant("tenant-a");
        for (var i = 0; i < 4; i++)
            _ = await session.CountAsync<SlotTenantEntity>();
        await Assert.That(session.QuerySlotPromotedForTests).IsTrue();

        session.WithTenant(42);
        await Assert.That(session.QuerySlotPromotedForTests).IsFalse();
    }
}

[Table("slot_tenant_entities")]
[TenantAware]
internal sealed partial class SlotTenantEntity
{
    [Key] public long Id { get; set; }
    [Column("tenant_id")] public string TenantId { get; set; } = string.Empty;
    [Column("value")] public long Value { get; set; }
}
