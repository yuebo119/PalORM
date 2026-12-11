using System.Collections;
using System.Data;
using System.Data.Common;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>R1（2026-12-10）：<c>ValidateConnectionAsync</c> 共享实现的等价性锁定。
/// 锁定四条不变量：SQL 恒为 <c>SELECT 1</c>；超时 =
/// <c>commandTimeoutSeconds &gt; 0 ? min(x, 5) : 5</c>；标量执行恰好一次；
/// 接口默认实现保持 no-op（SQLite 不探活）。反向验证：把 helper 的 SQL 改为 SELECT 2
/// 或把 min 上限改为 6，本文件必须变红。</summary>
public sealed class ConnectionValidationTests
{
    [Test]
    [Arguments(0, 5)]
    [Arguments(1, 1)]
    [Arguments(3, 3)]
    [Arguments(5, 5)]
    [Arguments(10, 5)]
    [Arguments(-3, 5)]
    public async Task Providers_ValidateConnection_AppliesSqlTimeoutAndExecutionInvariants(
        int configuredTimeout, int expectedTimeout)
    {
        using var mySqlConnection = new RecordingConnection();
        await MySqlProvider.ValidateConnectionAsync(mySqlConnection, configuredTimeout, CancellationToken.None);
        await Assert.That(mySqlConnection.LastCommand!.CommandText).IsEqualTo("SELECT 1");
        await Assert.That(mySqlConnection.LastCommand.CommandTimeout).IsEqualTo(expectedTimeout);
        await Assert.That(mySqlConnection.LastCommand.ExecuteScalarCalls).IsEqualTo(1);

        using var pgConnection = new RecordingConnection();
        await PostgreSqlProvider.ValidateConnectionAsync(pgConnection, configuredTimeout, CancellationToken.None);
        await Assert.That(pgConnection.LastCommand!.CommandText).IsEqualTo("SELECT 1");
        await Assert.That(pgConnection.LastCommand.CommandTimeout).IsEqualTo(expectedTimeout);
        await Assert.That(pgConnection.LastCommand.ExecuteScalarCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Providers_ValidateConnection_NullConnection_ThrowsArgumentNull()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => MySqlProvider.ValidateConnectionAsync(null!, 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => PostgreSqlProvider.ValidateConnectionAsync(null!, 0, CancellationToken.None));
    }

    [Test]
    public async Task Sqlite_ValidateConnection_InterfaceDefaultRemainsNoOp()
    {
        // 需求：默认实现必须保持 Task.CompletedTask——SQLite 不探活、未覆写的第三方
        // Provider 也不应凭空多一次往返。若把 helper 接到接口默认实现上，本用例会红。
        // static virtual 成员只能经类型参数或实现类型调用；SQLite 未覆写，经泛型约束
        // 解析到接口默认实现。
        using var connection = new RecordingConnection();
        await InvokeValidate<SqliteProvider>(connection, 5, CancellationToken.None);
        await Assert.That(connection.CommandsCreated).IsEqualTo(0);
    }

    private static Task InvokeValidate<TProvider>(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
        where TProvider : IDbProvider
        => TProvider.ValidateConnectionAsync(connection, commandTimeoutSeconds, ct);

    private sealed class RecordingConnection : DbConnection
    {
        internal RecordingCommand? LastCommand { get; private set; }

        internal int CommandsCreated { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => string.Empty;

        public override string DataSource => string.Empty;

        public override string ServerVersion => string.Empty;

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close()
        {
        }

        public override void Open() => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand()
        {
            CommandsCreated++;
            LastCommand = new RecordingCommand();
            return LastCommand;
        }
    }

    private sealed class RecordingCommand : DbCommand
    {
        private readonly RecordingParameterCollection _parameters = new();

        internal int ExecuteScalarCalls { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => _parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => 1;

        public override void Prepare()
        {
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            ExecuteScalarCalls++;
            return Task.FromResult<object?>(1);
        }

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => throw new NotSupportedException();
    }

    private sealed class RecordingParameterCollection : DbParameterCollection
    {
        public override int Count => 0;

        public override object SyncRoot => this;

        public override int Add(object value) => throw new NotSupportedException();

        public override void AddRange(Array values) => throw new NotSupportedException();

        public override void Clear()
        {
        }

        public override bool Contains(object value) => false;

        public override bool Contains(string value) => false;

        public override void CopyTo(Array array, int index)
        {
        }

        public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();

        public override int IndexOf(object value) => -1;

        public override int IndexOf(string parameterName) => -1;

        public override void Insert(int index, object value) => throw new NotSupportedException();

        public override void Remove(object value) => throw new NotSupportedException();

        public override void RemoveAt(int index) => throw new NotSupportedException();

        public override void RemoveAt(string parameterName) => throw new NotSupportedException();

        protected override DbParameter GetParameter(int index) => throw new NotSupportedException();

        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();

        protected override void SetParameter(int index, DbParameter value) => throw new NotSupportedException();

        protected override void SetParameter(string parameterName, DbParameter value)
            => throw new NotSupportedException();
    }
}
