using PalORM.Sqlite;

// 断言"误用形态抛异常"时会丢弃链式返回值，PALORM059 命中是预期（同 QueryBuilderValueSemanticsTests）。
#pragma warning disable PALORM059

namespace PalORM.Core.Tests;

/// <summary>P0-1（2026-12-14）：Where/Having 的条件本体不得带 AND/OR/WHERE/HAVING 前缀。
/// 带前缀会产出 <c>(AND x)</c> 这类无效 SQL（SQLite 报 near "AND"）；构建期显式拒绝，
/// 内部（非开头）的 AND 仍是合法条件文本。</summary>
internal sealed class QueryClausePrefixGuardTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    [Test]
    public async Task Where_LeadingAndPrefix_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryBuilder<PrefixGuardEntity> builder = session.From<PrefixGuardEntity>();

        await Assert.That(() => builder.Where($"AND name = {"x"}"))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Where_LeadingOrPrefix_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryBuilder<PrefixGuardEntity> builder = session.From<PrefixGuardEntity>();

        await Assert.That(() => builder.Where($"OR name = {"x"}"))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task OrWhere_LeadingOrPrefix_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryBuilder<PrefixGuardEntity> builder = session.From<PrefixGuardEntity>();

        await Assert.That(() => builder.OrWhere($"OR name = {"x"}"))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Having_LeadingAndPrefix_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryBuilder<PrefixGuardEntity> builder = session.From<PrefixGuardEntity>();

        await Assert.That(() => builder.Having($"AND name = {"x"}"))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Where_InternalAndKeyword_IsAllowed()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        QueryBuilder<PrefixGuardEntity> builder = session.From<PrefixGuardEntity>();
        builder.Where($"name = {"x"} AND id > {1}");

        string sql = builder.BuildSql();

        await Assert.That(sql).Contains("name = @p0 AND id > @p1");
    }
}

[Table("prefix_guard")]
internal sealed partial class PrefixGuardEntity
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";
}
