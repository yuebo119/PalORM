using System.Reflection;
using PalORM.Sqlite;

// 旧名转发测试必须调用 Obsolete 成员（预期 CS0618）——文件级豁免仅限本文件。
#pragma warning disable CS0618

namespace PalORM.Core.Tests;

/// <summary>API-09（2026-12-05）：Include/ThenInclude/AsSplitQuery 改名兼容层。
/// <para>旧名标 Obsolete（warning）：消息明确"不装配导航对象"；实现转发到新名，
/// SQL 逐字节等价。新名是唯一文档入口。</para></summary>
public sealed class QueryBuilderRenameCompatibilityTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });

    [Test]
    public async Task IncludeEqualsJoinRelated_SqlByteEqual()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        string oldSql = session.From<RenameChildEntity>()
            .Include<RenameParentEntity>(c => c.ParentId, p => p.Id).ToSql();
        string newSql = session.From<RenameChildEntity>()
            .JoinRelated<RenameParentEntity>(c => c.ParentId, p => p.Id).ToSql();

        await Assert.That(oldSql).IsEqualTo(newSql);
    }

    [Test]
    public async Task ThenIncludeEqualsThenJoinRelated_SqlByteEqual()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        string oldSql = session.From<RenameChildEntity>()
            .Include<RenameParentEntity>(c => c.ParentId, p => p.Id)
            .ThenInclude<RenameParentEntity, RenameChildEntity>(p => p.Id, c => c.ParentId)
            .ToSql();
        string newSql = session.From<RenameChildEntity>()
            .JoinRelated<RenameParentEntity>(c => c.ParentId, p => p.Id)
            .ThenJoinRelated<RenameParentEntity, RenameChildEntity>(p => p.Id, c => c.ParentId)
            .ToSql();

        await Assert.That(oldSql).IsEqualTo(newSql);
    }

    [Test]
    public async Task AsSplitQueryEqualsSplitJoinQuery_SqlByteEqual()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        string oldSql = session.From<RenameChildEntity>().AsSplitQuery().ToSql();
        string newSql = session.From<RenameChildEntity>().SplitJoinQuery().ToSql();

        await Assert.That(oldSql).IsEqualTo(newSql);
    }

    [Test]
    public async Task OldNames_CarryObsoleteWarningWithNavMessage()
    {
        foreach (string name in new[] { "Include", "ThenInclude", "AsSplitQuery" })
        {
            MethodInfo method = typeof(QueryBuilder<>).GetMethods().First(m => m.Name == name);
            ObsoleteAttribute? obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
            await Assert.That(obsolete).IsNotNull();
            await Assert.That(obsolete!.IsError).IsFalse();
            if (name != "AsSplitQuery")
            {
                await Assert.That((obsolete!.Message ?? "").Contains("does not materialize navigation", StringComparison.Ordinal)).IsTrue();
            }
        }
    }

    /// <summary>API-12：ExecuteNonQueryAsync 旧名转发到 ExecuteUpdateAsync，执行结果一致。</summary>
    [Test]
    public async Task ExecuteNonQueryLegacy_ForwardsToExecuteUpdate()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync(
            $"CREATE TABLE rename_children (id INTEGER PRIMARY KEY, parent_id INTEGER NOT NULL)");
        await session.InsertAsync(new RenameChildEntity { Id = 1, ParentId = 2 });

        int legacy = await session.From<RenameChildEntity>()
            .Set(c => c.ParentId, 3L).Where($"id = {1L}").ExecuteNonQueryAsync();
        int current = await session.From<RenameChildEntity>()
            .Set(c => c.ParentId, 4L).Where($"id = {1L}").ExecuteUpdateAsync();

        await Assert.That(legacy).IsEqualTo(1);
        await Assert.That(current).IsEqualTo(1);
    }
}

[Table("rename_parents")]
internal sealed partial class RenameParentEntity
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = string.Empty;
}

[Table("rename_children")]
internal sealed partial class RenameChildEntity
{
    [Key]
    public long Id { get; set; }
    [Column("parent_id")]
    public long ParentId { get; set; }
}
