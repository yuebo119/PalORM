using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>ResultListReader（2026-10-02）：结果集物化内核的边界——空结果、恰好装满初始容量、
/// 首次溢出、多次扩容、首行回调只在有行时调用一次、物化异常原样上抛。
/// 用 SQLite 递归 CTE 现造 N 行，断言行序、行数与溢出路径的精确容量。</summary>
public sealed class ResultListReaderTests
{
    private sealed class Row
    {
        public long Id { get; init; }
    }

    private static Row Map(DbDataReader reader) => new() { Id = reader.GetInt64(0) };

    [Test]
    [Arguments(0, 16)]
    [Arguments(1, 16)]
    [Arguments(16, 16)]
    [Arguments(17, 16)]
    [Arguments(5000, 16)]
    [Arguments(300, 1)]
    public async Task ReadAll_ReturnsEveryRowInOrder(int rowCount, int initialCapacity)
    {
        await using SqliteConnection conn = await OpenAsync();
        await using DbDataReader reader = await QueryRowsAsync(conn, rowCount);

        List<Row> rows = await ResultListReader.ReadAllAsync(reader, Map, initialCapacity, CancellationToken.None);

        await Assert.That(rows.Count).IsEqualTo(rowCount);
        for (int i = 0; i < rows.Count; i++)
            await Assert.That(rows[i].Id).IsEqualTo(i + 1);
        // 溢出路径一次精确分配；未溢出时容量即初始容量（与原 new List<T>(n) 形态一致）
        int expectedCapacity = rowCount > initialCapacity ? rowCount : initialCapacity;
        await Assert.That(rows.Capacity).IsEqualTo(expectedCapacity);
    }

    [Test]
    [Arguments(0, 0)]
    [Arguments(1, 1)]
    [Arguments(40, 1)]
    public async Task ReadAll_InvokesFirstRowCallbackOnlyWhenRowsExist(int rowCount, int expectedCalls)
    {
        await using SqliteConnection conn = await OpenAsync();
        await using DbDataReader reader = await QueryRowsAsync(conn, rowCount);
        int calls = 0;

        _ = await ResultListReader.ReadAllAsync(reader, Map, 16, CancellationToken.None, _ => calls++);

        await Assert.That(calls).IsEqualTo(expectedCalls);
    }

    [Test]
    public async Task ReadAll_FactoryThrowsInOverflowPath_PropagatesOriginalException()
    {
        await using SqliteConnection conn = await OpenAsync();
        await using DbDataReader reader = await QueryRowsAsync(conn, 200);

        await Assert.That(async () => await ResultListReader.ReadAllAsync<Row>(
                reader,
                r => r.GetInt64(0) == 150 ? throw new InvalidOperationException("row 150") : Map(r),
                16,
                CancellationToken.None))
            .Throws<InvalidOperationException>()
            .WithMessage("row 150", StringComparison.Ordinal);
    }

    /// <summary>P05（2026-12-25）：异步溢出循环入口必须显式检查取消——读取器忽略 ct 时
    /// （真实驱动取消可能被吞）也要在溢出循环前抛出 OperationCanceledException。</summary>
    [Test]
    public async Task ResultListReader_AsyncOverflow_ThrowsOnCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using var reader = new InfiniteRowReader();

        await Assert.That(async () => await ResultListReader.ReadAllAsync(reader, Map, 16, cts.Token))
            .Throws<OperationCanceledException>();
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<DbDataReader> QueryRowsAsync(SqliteConnection conn, int rowCount)
    {
        DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = "WITH RECURSIVE s(i) AS (SELECT 1 WHERE @n > 0 UNION ALL SELECT i + 1 FROM s WHERE i < @n) "
            + "SELECT i FROM s ORDER BY i";
        DbParameter n = cmd.CreateParameter();
        n.ParameterName = "@n";
        n.Value = rowCount;
        cmd.Parameters.Add(n);
        return await cmd.ExecuteReaderAsync();
    }
}

/// <summary>P05 测试用读取器：忽略 CancellationToken 恒返回有行，用于验证溢出循环入口的显式取消检查。</summary>
internal sealed class InfiniteRowReader : DbDataReader
{
    private long _value;

    public override int FieldCount => 1;
    public override bool HasRows => true;
    public override bool IsClosed => false;
    public override int RecordsAffected => 0;
    public override int Depth => 0;
    public override object this[int ordinal] => _value;
    public override object this[string name] => _value;

    public override bool Read() => true;
    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public override bool NextResult() => false;
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
    public override byte GetByte(int ordinal) => throw new NotSupportedException();
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
        => throw new NotSupportedException();
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
        => throw new NotSupportedException();
    public override string GetDataTypeName(int ordinal) => "INTEGER";
    public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
    public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
    public override double GetDouble(int ordinal) => throw new NotSupportedException();
    public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    public override Type GetFieldType(int ordinal) => typeof(long);
    public override float GetFloat(int ordinal) => throw new NotSupportedException();
    public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
    public override short GetInt16(int ordinal) => throw new NotSupportedException();
    public override int GetInt32(int ordinal) => checked((int)_value);
    public override long GetInt64(int ordinal) => ++_value;
    public override string GetName(int ordinal) => "i";
    public override int GetOrdinal(string name) => 0;
    public override string GetString(int ordinal) => _value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public override object GetValue(int ordinal) => ++_value;
    public override int GetValues(object[] values) => 0;
    public override bool IsDBNull(int ordinal) => false;
}
