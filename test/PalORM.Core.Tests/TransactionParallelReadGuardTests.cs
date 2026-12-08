using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-6（2026-12-05）：并行读作用域与事务的双向互斥。
/// <para><b>背景</b>：作用域内的读走池连接、事务内的写走主连接。原守卫只检查事务流的
/// 所有者（<c>_transactionOwner</c>），手动 <c>BeginTransactionAsync</c> 发布的事务不设该字段，
/// 因此"先 Begin 再 ForParallelReads"可以进入作用域，随后的并行读在事务外执行；反向
/// "先 Fork 再 Begin/WithTransaction"在旧实现同样不被拒绝。</para>
/// <para>本组锁定三条入口守卫：两条顺序都必须响亮失败。</para></summary>
public sealed class TransactionParallelReadGuardTests
{
    private static Task<DataSession<SqliteProvider>> OpenAsync()
        => DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=txparallel_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
        });

    [Test]
    public async Task ManualTransaction_ThenForParallelReads_Throws()
    {
        await using DataSession<SqliteProvider> session = await OpenAsync();
        await using DbTransaction transaction = await session.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var scope = session.ForParallelReads();
        });
    }

    [Test]
    public async Task ParallelReadScope_ThenBeginTransaction_Throws()
    {
        await using DataSession<SqliteProvider> session = await OpenAsync();
        await using var scope = session.ForParallelReads();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await session.BeginTransactionAsync();
        });
    }
}
