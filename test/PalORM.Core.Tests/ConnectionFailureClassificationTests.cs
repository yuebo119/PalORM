using System.Data.Common;
using PalORM.MySql;
using PalORM.PostgreSql;

namespace PalORM.Core.Tests;

/// <summary>S08（2026-12-12 全量重读审计缺陷 16）：连接判死与瞬时错误判定分离。
/// <para><b>防什么</b>：三方言的判死函数首条都是 <c>DbException { IsTransient: true }</c>——
/// 驱动瞬态（PG 序列化失败 40001、MySQL 锁等待超时 1205 等）被一并判成连接故障，触发
/// 不必要的连接重建。判死应只看驱动状态与错误码，消息子串仅为末位兜底。</para></summary>
public sealed class ConnectionFailureClassificationTests
{
    /// <summary>驱动瞬态替身：<c>IsTransient = true</c> 但不是连接故障。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:ImplementStandardExceptionConstructors",
        Justification = "测试专用异常：只用于构造 IsTransient=true 的驱动异常形态。")]
    private sealed class TransientDbException(string message) : DbException(message)
    {
        public override bool IsTransient => true;
    }

    [Test]
    public async Task TransientDriverException_IsNotTreatedAsConnectionFailure()
    {
        var transient = new TransientDbException("could not serialize access due to concurrent update");

        await Assert.That(PostgreSqlProvider.IsConnectionFailure(transient)).IsFalse()
            .Because("PG 序列化失败是事务级瞬态，不是连接故障（S08）");
        await Assert.That(MySqlProvider.IsConnectionFailure(transient)).IsFalse()
            .Because("MySQL 锁等待超时等瞬态不是连接故障（S08）");
    }

    [Test]
    public async Task DriverExceptionsWithoutConnectionSignals_AreNotConnectionFailures()
    {
        // NpgsqlException 无 SqlState、无内层网络异常 → 不判死（消息兜底只认驱动特有形态）
        await Assert.That(PostgreSqlProvider.IsConnectionFailure(
            new Npgsql.NpgsqlException("column does not exist"))).IsFalse();
        // MySQL 的业务错误码形态（构造受限）用瞬态替身代表：无连接信号即不判死
        await Assert.That(MySqlProvider.IsConnectionFailure(
            new TransientDbException("syntax error"))).IsFalse();
    }

    [Test]
    public async Task BrokenConnectionMessages_AreStillConnectionFailures()
    {
        // 消息兜底末位：无服务端错误码的连接损坏形态仍判死（三方言断连自愈依赖此面）
        await Assert.That(MySqlProvider.IsConnectionFailure(
            new InvalidOperationException("Connection must be valid and open; current state is Broken"))).IsTrue();
        await Assert.That(PostgreSqlProvider.IsConnectionFailure(
            new InvalidOperationException("Connection is not open"))).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsConnectionFailure(
            new InvalidOperationException("ExecuteReader can only be called when the connection is open."))).IsTrue();
    }
}
