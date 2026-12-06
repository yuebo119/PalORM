using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>
/// F-08 锁定测试（2026-12-03）：哨兵主键的 <c>SaveAsync</c> 路由。
/// <para><b>缺陷形态</b>：<c>HasDefaultKey</c> 原实现只把 CLR <c>default</c> 当哨兵——对
/// <c>[Key(AutoIncrement = false)] string Id</c> 的 <c>Id = ""</c> 与 <c>int</c> 主键的
/// <c>int.MinValue</c> 判定为"非默认键"，<c>SaveAsync</c> 走 UPSERT 分支：表里已有同键行时
/// 静默更新而不是插入，撞库的唯一键永远不会暴露。修复后两者都判定为哨兵键 → 走 INSERT，
/// 与既有行冲突时抛 <see cref="UniqueConstraintViolationException"/>（与 InsertAsync 同型）。</para>
/// <para>测试须在修复前红（Upsert 更新成功、不抛）且修复后绿；同时断言原行数据未被改写——
/// 只断言"抛异常"不足以区分"INSERT 撞键"与"其它路径失败"。</para>
/// </summary>
internal sealed class SentinelKeySaveTests
{
    [Test]
    public async Task SaveAsync_EmptyStringKey_CollidesWithExistingRow_ThrowsUniqueViolation()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync(
            $"CREATE TABLE sentinel_key_rows (id TEXT NOT NULL PRIMARY KEY, value INTEGER NOT NULL)");

        // 表内已存在 Id = "" 的行
        await session.InsertAsync(new SentinelStringKeyRow { Id = "", Value = 1 });

        // 修复前：HasDefaultKey("") 为 false → UPSERT 更新既有行，不抛、不插入
        // 修复后：判定为哨兵键 → INSERT 撞主键 → UniqueConstraintViolationException
        await Assert.ThrowsAsync<UniqueConstraintViolationException>(
            async () => await session.SaveAsync(new SentinelStringKeyRow { Id = "", Value = 99 }));

        // 原行未被改写（证明走的是 INSERT 而不是 UPSERT 更新）
        SentinelStringKeyRow? reloaded = await session.GetAsync<SentinelStringKeyRow>("");
        await Assert.That(reloaded).IsNotNull();
        await Assert.That(reloaded!.Value).IsEqualTo(1L);
    }

    [Test]
    public async Task SaveAsync_IntMinValueKey_CollidesWithExistingRow_ThrowsUniqueViolation()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync(
            $"CREATE TABLE sentinel_int_key_rows (Id INTEGER NOT NULL PRIMARY KEY, value INTEGER NOT NULL)");

        await session.InsertAsync(new SentinelIntKeyRow { Id = int.MinValue, Value = 1 });

        // 修复前：default(int) == 0，int.MinValue 视为非默认键 → UPSERT 更新既有行
        // 修复后：int.MinValue 判定为哨兵键 → INSERT 撞主键
        await Assert.ThrowsAsync<UniqueConstraintViolationException>(
            async () => await session.SaveAsync(new SentinelIntKeyRow { Id = int.MinValue, Value = 99 }));

        SentinelIntKeyRow? reloaded = await session.GetAsync<SentinelIntKeyRow>(int.MinValue);
        await Assert.That(reloaded).IsNotNull();
        await Assert.That(reloaded!.Value).IsEqualTo(1L);
    }

    private static Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });
}

#region Test Entities
[Table("sentinel_key_rows")]
internal sealed partial class SentinelStringKeyRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public string Id { get; set; } = "";
    [Column("value")]
    public long Value { get; set; }
}

[Table("sentinel_int_key_rows")]
internal sealed partial class SentinelIntKeyRow
{
    [Key(AutoIncrement = false)]
    public int Id { get; set; }
    [Column("value")]
    public long Value { get; set; }
}
#endregion
