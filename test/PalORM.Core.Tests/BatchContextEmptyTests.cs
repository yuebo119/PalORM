using System.Data;
using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-2（2026-12-14）：空 <see cref="DbBatch"/> 的批上下文构造显式失败，不再用
/// <c>null!</c> 让空参数集合流到下游。三家驱动的 <c>Parameters</c> 当前都默认实例化，
/// 但空批是调用方错误，应在入口拒绝而不是留给后续逻辑猜。</summary>
internal sealed class BatchContextEmptyTests
{
    [Test]
    public async Task ExecuteBatch_WithNoCommands_Throws()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        using var batch = new EmptyDbBatch();

        await Assert.That(async () => await session.ExecuteBatchWithPoisonAsync(
                batch, CommandKind.Select, CancellationToken.None))
            .Throws<InvalidOperationException>();
    }
}

/// <summary>空批替身：驱动侧（Microsoft.Data.Sqlite）不覆写 <c>CreateBatch</c>，Core 层
/// 只能用最小抽象实现锁定上下文构造契约（同 BulkUpdateBatchReuseTests.FakeBatchCommand 口径）。</summary>
internal sealed class EmptyDbBatch : DbBatch
{
    private readonly EmptyBatchCommandCollection _commands = new();

    protected override DbBatchCommandCollection DbBatchCommands => _commands;
    protected override DbConnection? DbConnection { get; set; }
    protected override DbTransaction? DbTransaction { get; set; }
    public override int Timeout { get; set; } = 30;
    protected override DbBatchCommand CreateDbBatchCommand() => throw new NotSupportedException();
    public override void Cancel() { }
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        => throw new NotSupportedException();
    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public override void Prepare() { }
    public override Task PrepareAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;
    public override int ExecuteNonQuery() => throw new NotSupportedException();
    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public override object? ExecuteScalar() => throw new NotSupportedException();
    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

internal sealed class EmptyBatchCommandCollection : DbBatchCommandCollection
{
    public override int Count => 0;
    public override bool IsReadOnly => true;

    protected override DbBatchCommand GetBatchCommand(int index)
        => throw new ArgumentOutOfRangeException(nameof(index));
    protected override void SetBatchCommand(int index, DbBatchCommand batchCommand)
        => throw new NotSupportedException();

    public override void Add(DbBatchCommand item) => throw new NotSupportedException();
    public override void Clear() { }
    public override bool Contains(DbBatchCommand item) => false;
    public override void CopyTo(DbBatchCommand[] array, int arrayIndex) { }
    public override IEnumerator<DbBatchCommand> GetEnumerator()
        => Enumerable.Empty<DbBatchCommand>().GetEnumerator();
    public override int IndexOf(DbBatchCommand item) => -1;
    public override void Insert(int index, DbBatchCommand item) => throw new NotSupportedException();
    public override bool Remove(DbBatchCommand item) => false;
    public override void RemoveAt(int index) => throw new ArgumentOutOfRangeException(nameof(index));
}
