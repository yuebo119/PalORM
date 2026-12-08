using PalORM.Integration.Tests.Conformance;
using PalORM.MySql;
using PalORM.PostgreSql;

namespace PalORM.Integration.Tests;

/// <summary>API 设计审计 §7.4（2026-12-05）：能力矩阵的不支持组合必须在入口抛
/// <see cref="NotSupportedException"/>。矩阵文档见 <c>docs/API能力矩阵.md</c>；
/// SQLite 侧入口守卫由 Core 的 EntryGuardTests 与 QueryBuilderGuardTests 覆盖。</summary>
[NotInParallel("CapabilityMatrix")]
public sealed class CapabilityMatrixTests
{
    [Test]
    public async Task MySql_BulkInsertReturning_ThrowsAtEntry()
    {
        await using RemoteConformanceFixture<MySqlProvider> fixture = await ConformanceDialects.MySqlAsync();
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await fixture.Session.BulkInsertReturningAsync(
                [new CfBulkPlainEntity { Id = 9001, Name = "matrix", Amount = 1 }]));
    }

    [Test]
    public async Task VersionedEntity_BulkUpdateSetBased_ThrowsOnPostgreSql()
    {
        await using RemoteConformanceFixture<PostgreSqlProvider> fixture =
            await ConformanceDialects.PostgreSqlAsync();
#pragma warning disable PALORM031 // 本测试正是断言该组合在运行期抛 NotSupportedException
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await fixture.Session.BulkUpdateSetBasedAsync(
                [new CfVersionedEntity { Id = 9002, Name = "matrix", Version = 1 }]));
#pragma warning restore PALORM031
    }

    [Test]
    public async Task VersionedEntity_BulkUpdateSetBased_ThrowsOnMySql()
    {
        await using RemoteConformanceFixture<MySqlProvider> fixture = await ConformanceDialects.MySqlAsync();
#pragma warning disable PALORM031 // 同上
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await fixture.Session.BulkUpdateSetBasedAsync(
                [new CfVersionedEntity { Id = 9002, Name = "matrix", Version = 1 }]));
#pragma warning restore PALORM031
    }
}
