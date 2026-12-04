using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P0-04（2026-12-04）：枚举主键实体的单行读/删与批量删运行时锁定。
/// <para><b>缺陷史</b>：<c>BuildKeyCastExpression</c> 的默认分支把主键值交给
/// <c>Convert.ChangeType(key, typeof(TEnum))</c>——ChangeType 的目标类型面不含枚举，
/// 每次必抛 InvalidCastException，使枚举主键实体的 Delete/GetByKey/BulkDelete 三路径
/// 全部不可用。修复后枚举按 <c>[StoreAs]</c> 存储策略产出 provider 值（与写路径同源）。</para>
/// <para>本文件锁定三路径的行为：插入后按键命中、单行删除计数、批量删除计数。</para></summary>
internal sealed class EnumPrimaryKeyTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=enumkey_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        // 枚举主键按 [StoreAs] 缺省（AsString）存 TEXT——与生成物绑定表达式同口径。
        await session.ExecuteAsync(
            $"CREATE TABLE enum_key_rows (Id TEXT PRIMARY KEY, v INTEGER NOT NULL)");
        return session;
    }

    [Test]
    public async Task Insert_GetByKey_Delete_RoundTrips()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.InsertAsync(new EnumKeyRow { Id = TicketState.Open, V = 42 });

        EnumKeyRow? fetched = await session.GetAsync<EnumKeyRow>(TicketState.Open);
        await Assert.That(fetched).IsNotNull();
        await Assert.That(fetched!.V).IsEqualTo(42);

        int deleted = await session.DeleteAsync<EnumKeyRow>(TicketState.Open);
        await Assert.That(deleted).IsEqualTo(1);
        await Assert.That((await session.GetAllAsync<EnumKeyRow>()).Count).IsEqualTo(0);
    }

    [Test]
    public async Task BulkDelete_EnumPk_RemovesRows()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.InsertAsync(new EnumKeyRow { Id = TicketState.New, V = 1 });
        await session.InsertAsync(new EnumKeyRow { Id = TicketState.Open, V = 2 });
        await session.InsertAsync(new EnumKeyRow { Id = TicketState.Closed, V = 3 });

        long deleted = await session.BulkDeleteAsync<EnumKeyRow>(
            new List<object> { TicketState.New, TicketState.Closed });

        await Assert.That(deleted).IsEqualTo(2);
        List<EnumKeyRow> rest = await session.GetAllAsync<EnumKeyRow>();
        await Assert.That(rest.Count).IsEqualTo(1);
        await Assert.That(rest[0].Id).IsEqualTo(TicketState.Open);
    }
}

internal enum TicketState
{
    New = 0,
    Open = 1,
    Closed = 2,
}

[Table("enum_key_rows")]
internal sealed partial class EnumKeyRow
{
    [Key(AutoIncrement = false)] public TicketState Id { get; set; }
    [Column("v")] public int V { get; set; }
}
