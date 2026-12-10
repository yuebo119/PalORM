using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F12（2026-12-09，P1-10）：`BulkInsertReturningAsync`/`BulkMergeAsync` 的默认键行
/// 只在需要回填（自增整型主键）时解析 RETURNING 主键——Guid/string 主键的非回填形态
/// 不得因 `NormalizeGeneratedId` 的意外类型检查抛异常。</summary>
public sealed class BulkReturningNonIntegerKeyTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
    {
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=guidkey_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.MigrateAsync();
        return session;
    }

    [Test]
    public async Task GuidKey_BulkInsertReturning_DoesNotThrowUnexpectedType()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        GuidKeyProbe[] entities =
        [
            new() { Id = Guid.NewGuid(), V = "a" },
            new() { Id = Guid.NewGuid(), V = "b" },
        ];
        long rows = await session.BulkInsertReturningAsync(entities);

        await Assert.That(rows).IsEqualTo(2L);
        long count = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM guid_key_probe");
        await Assert.That(count).IsEqualTo(2L);
    }

    [Test]
    public async Task GuidKey_BulkMerge_DoesNotThrowUnexpectedType()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        Guid id = Guid.NewGuid();
        long first = await session.BulkMergeAsync([new GuidKeyProbe { Id = id, V = "v1" }]);
        long second = await session.BulkMergeAsync([new GuidKeyProbe { Id = id, V = "v2" }]);

        await Assert.That(first).IsEqualTo(1L);
        await Assert.That(second).IsEqualTo(1L);
        string? value = await session.ScalarAsync<string>(
            $"SELECT v FROM guid_key_probe WHERE id = {id}");
        await Assert.That(value).IsEqualTo("v2");
    }
}

[Table("guid_key_probe")]
public sealed class GuidKeyProbe
{
    [Key(AutoIncrement = false)] [Column("id")] public Guid Id { get; set; }
    [Column("v")] public string V { get; set; } = "";
}
