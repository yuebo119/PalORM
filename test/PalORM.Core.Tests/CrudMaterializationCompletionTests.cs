using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Core.Tests.TestSupport.FaultInjection;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>F05（2026-12-25）：CRUD 多路物化绕过统一物化内核时，物化阶段异常漏发 OnFailed、
/// 观测不收尾（UpsertWithReturning 甚至先记成功）。修复后 11 处物化迁入
/// <c>ExecuteReaderMaterializeWithPoisonAsync</c>——物化异常一律 OnFailed 一次、OnExecuted 零次。
/// <para>触发手段：① 实体列挂 <see cref="IValueConverter{TModel,TProvider}"/>，其 FromProvider 抛
/// FormatException（行工厂内抛）；② <see cref="FaultyConnection.FailReaderAtRow"/> 在诊断读取
/// 物化循环内抛错（批量诊断裸读路径）。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "夹具：keeper 连接由测试 finally/await using 释放，会话持有传入连接并随 DisposeAsync 释放。")]
public sealed class CrudMaterializationCompletionTests
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "ddl/seedSql 仅由本测试类内的常量字面量传入，不来自任何外部输入。")]
    private static async Task<(DataSession<SqliteProvider> Session, CountingCommandInterceptor Interceptor, SqliteConnection Keeper)>
        CreateSessionAsync(string ddl, string seedSql)
    {
        string cs = $"Data Source=f05_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (DbCommand setup = keeper.CreateCommand())
        {
            setup.CommandText = ddl;
            await setup.ExecuteNonQueryAsync();
            setup.CommandText = seedSql;
            await setup.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var interceptor = new CountingCommandInterceptor();
        var session = new DataSession<SqliteProvider>(
            conn,
            new DbOptions { ConnectionString = cs, CommandInterceptors = [interceptor] },
            [], null);
        return (session, interceptor, keeper);
    }

    [Test]
    public async Task GetAsync_RowFactoryThrows_NotifiesOnFailedOnce_AndDoesNotNotifyOnExecutedForFailedCommand()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await Assert.ThrowsAsync<FormatException>(async () => await session.GetAsync<F05ConvRow>(1L));
            await Assert.That(interceptor.Executing).IsEqualTo(1);
            await Assert.That(interceptor.Executed).IsEqualTo(0);
            await Assert.That(interceptor.Failed).IsEqualTo(1);
            await Assert.That(interceptor.LastFailure).IsAssignableTo<FormatException>();
        }
    }

    [Test]
    public async Task GetAllAsync_RowFactoryThrows_NotifiesOnFailedOnce()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await Assert.ThrowsAsync<FormatException>(async () => await session.GetAllAsync<F05ConvRow>());
            await Assert.That(interceptor.Executed).IsEqualTo(0);
            await Assert.That(interceptor.Failed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetByKeyManyAsync_RowFactoryThrows_NotifiesOnFailedOnce()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await Assert.ThrowsAsync<FormatException>(
                async () => await session.GetByKeyManyAsync<F05ConvRow>(new object[] { 1L }));
            await Assert.That(interceptor.Executed).IsEqualTo(0);
            await Assert.That(interceptor.Failed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ParallelGetByKey_RowFactoryThrows_NotifiesOnFailedOnce()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await using (session.ForParallelReads())
            {
                await Assert.ThrowsAsync<FormatException>(async () => await session.GetAsync<F05ConvRow>(1L));
            }
            await Assert.That(interceptor.Executed).IsEqualTo(0);
            await Assert.That(interceptor.Failed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task InsertWithReturningAsync_RowFactoryThrows_NotifiesOnFailedOnce()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await Assert.ThrowsAsync<FormatException>(
                async () => await session.InsertAsync(new F05ConvRow { Val = 5 }));
            await Assert.That(interceptor.Executed).IsEqualTo(0);
            await Assert.That(interceptor.Failed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task UpsertWithReturningAsync_RowFactoryThrows_DoesNotRecordSuccessCompletion()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_conv_rows (id INTEGER PRIMARY KEY, val TEXT NOT NULL)",
            "INSERT INTO f05_conv_rows (id, val) VALUES (1, '10')");
        await using var _keeper = keeper;
        await using (session)
        {
            await Assert.ThrowsAsync<FormatException>(
                async () => await session.SaveAsync(new F05ConvRow { Id = 1, Val = 5 }));
            await Assert.That(interceptor.Executed).IsEqualTo(0)
                .Because("F05：物化必须先于 Complete——物化抛异常时不得先记成功（OnExecuted）");
            await Assert.That(interceptor.Failed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task DiagnoseBulkUpdateConflicts_ReadFailure_NotifiesOnFailedOnce()
    {
        var boom = new InvalidOperationException("F05 diagnose read failure");
        string cs = $"Data Source=f05_diag_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (DbCommand setup = keeper.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE f05_diag_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, version INTEGER NOT NULL)";
            await setup.ExecuteNonQueryAsync();
            setup.CommandText = "INSERT INTO f05_diag_rows (id, name, version) VALUES (1, 'a', 3)";
            await setup.ExecuteNonQueryAsync();
        }
        var interceptor = new CountingCommandInterceptor();
        var faulty = new FaultyConnection(keeper).FailReaderAtRow(commandOrdinal: 1, row: 1, boom);
        await using var session = new DataSession<SqliteProvider>(
            faulty,
            new DbOptions { ConnectionString = cs, CommandInterceptors = [interceptor], MaxRetries = 0 },
            [], null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.DiagnoseBulkUpdateConflictsAsync<F05DiagRow, long>([1L], [3L]));

        await Assert.That(interceptor.Executed).IsEqualTo(0);
        await Assert.That(interceptor.Failed).IsEqualTo(1);
    }

    [Test]
    public async Task GetAsync_RowFactoryThrowsInInterceptorOnExecuted_DoesNotReportOnFailed()
    {
        // 对照：物化成功、OnExecuted 自身抛异常——按 DataSession.Commands.cs 既有契约传播给
        // 调用方但不触发 OnFailed（不得把已成功命令误报为失败）。
        var (session, interceptor, keeper) = await CreateSessionAsync(
            "CREATE TABLE f05_plain_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
            "INSERT INTO f05_plain_rows (id, name) VALUES (1, 'a')");
        await using var _keeper = keeper;
        interceptor.OnExecutedAction = static () => throw new InvalidOperationException("interceptor callback failure");
        await using (session)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.GetAsync<F05PlainRow>(1L));
            await Assert.That(interceptor.Executed).IsEqualTo(1);
            await Assert.That(interceptor.Failed).IsEqualTo(0);
        }
    }
}

internal sealed class CountingCommandInterceptor : ICommandInterceptor
{
    public int Executing;
    public int Executed;
    public int Failed;
    public Exception? LastFailure;
    public Action? OnExecutedAction;

    public void OnExecuting(in CommandContext context) => Interlocked.Increment(ref Executing);

    public void OnExecuted(in CommandContext context, in CommandResult result)
    {
        Interlocked.Increment(ref Executed);
        OnExecutedAction?.Invoke();
    }

    public void OnFailed(in CommandContext context, Exception exception)
    {
        Interlocked.Increment(ref Failed);
        LastFailure = exception;
    }
}

internal sealed class ThrowingFromProviderConverter : IValueConverter<int, string>
{
    public string ToProvider(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int FromProvider(string value)
        => throw new FormatException("F05 injected row conversion failure");
}

[Table("f05_conv_rows")]
internal sealed partial class F05ConvRow
{
    [Key] [Column("id")] public long Id { get; set; }

    [Column("val")]
    [Converter(typeof(ThrowingFromProviderConverter))]
    public int Val { get; set; }
}

[Table("f05_plain_rows")]
internal sealed partial class F05PlainRow
{
    [Key] [Column("id")] public long Id { get; set; }

    [Column("name")] public string Name { get; set; } = "";
}

[Table("f05_diag_rows")]
internal sealed partial class F05DiagRow
{
    [Key] [Column("id")] public long Id { get; set; }

    [Column("name")] public string Name { get; set; } = "";

    [ConcurrencyCheck] [Column("version")] public long Version { get; set; }
}
