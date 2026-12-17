using System.Data;
using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>B03（2026-12-12 缺陷：MySQL 默认键段逐行 SaveCoreAsync）的验收锁定：
/// BulkMerge 默认键段的往返次数与行数无关——每批恒定「一条多值 INSERT + 一条
/// <c>SELECT LAST_INSERT_ID()</c>」，不随行数线性增长（原逐行 SaveCoreAsync 是 N 次往返）。
/// <para>用假 MySQL Provider 统计命令执行次数：功能正确性由 Integration 真库用例
/// <c>MySql_BulkMerge_SetBased_RoundTrip</c> 覆盖，本用例只锁定往返形态（方言选路与行数无关）。</para></summary>
public sealed class MySqlBulkMergeRoundTripTests
{
    [Test]
    public async Task BulkMerge_DefaultKeySegment_RoundTripCountIndependentOfRowCount()
    {
        await using MySqlProbeConnection connection = new();
        await using DataSession<MySqlProbeProvider> session =
            new(connection, new DbOptions { ConnectionString = "probe" }, []);

        List<MySqlMergeProbe> five = NewRows(5);
        List<MySqlMergeProbe> thousand = NewRows(1000);

        long fiveCount = await session.BulkMergeAsync(five);
        int fiveExecutes = connection.ExecuteCount;

        connection.Reset();
        long thousandCount = await session.BulkMergeAsync(thousand);
        int thousandExecutes = connection.ExecuteCount;

        await Assert.That(fiveCount).IsEqualTo(5L);
        await Assert.That(thousandCount).IsEqualTo(1000L);
        await Assert.That(thousandExecutes).IsEqualTo(fiveExecutes)
            .Because("往返次数只取决于批数，与行数无关（每批 INSERT + LAST_INSERT_ID 恒定两次）");
        await Assert.That(fiveExecutes).IsGreaterThan(0);
    }

    private static List<MySqlMergeProbe> NewRows(int count)
    {
        var rows = new List<MySqlMergeProbe>(count);
        for (int i = 0; i < count; i++)
            rows.Add(new MySqlMergeProbe { Name = $"row-{i}" });
        return rows;
    }
}

/// <summary>假 MySQL Provider：方言选 MySql、不支持 RETURNING，命令执行计数并返回假值。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "CA1812",
    Justification = "仅承载静态成员，用作 DataSession<TProvider> 的类型参数（假 Provider 不实例化）")]
internal sealed class MySqlProbeProvider : IDbProvider
{
    public static string Name => "MySqlProbe";
    public static SqlDialect Dialect => SqlDialect.MySql;
    public static DbConnection CreateConnection(string connectionString) => new MySqlProbeConnection();
    public static DbConnection CreateConnection(string connectionString, DbOptions options)
        => new MySqlProbeConnection();
    public static string QuoteIdentifier(string identifier) => $"`{identifier}`";
    public static string QuoteQualifiedIdentifier(string? schema, string identifier) => QuoteIdentifier(identifier);
    public static string GetLimitOffsetClause(int? limit, int? offset) => string.Empty;
    public static bool SupportsReturningClause => false;
    public static string CurrentTimestampExpression => "CURRENT_TIMESTAMP";
    public static string GetParameterPlaceholder(int index) => $"@p{index}";
    public static DbParameter CreateParameter(string name, object? value)
        => new BulkFailureParameter { ParameterName = name, Value = value };
    public static int ConfigureSchemaCommand(
        DbCommand command, string tableName, string? schema = null)
        => throw new NotSupportedException();
}

/// <summary>假连接：统计 ExecuteNonQuery/ExecuteScalar 调用次数，返回让内核推进的假值。</summary>
internal sealed class MySqlProbeConnection : DbConnection
{
    private int _executes;

    public int ExecuteCount => _executes;

    public void Reset() => _executes = 0;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString
    {
        get => "probe";
        set { _ = value; }
    }

    public override string Database => "probe";
    public override string DataSource => "probe";
    public override string ServerVersion => "8.0";
    public override ConnectionState State => ConnectionState.Open;
    public override void Open() { }
    public override Task OpenAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Close() { }
    public override void ChangeDatabase(string databaseName) { }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        => new MySqlProbeTransaction();
    protected override DbCommand CreateDbCommand() => new MySqlProbeCommand(this);

    private sealed class MySqlProbeTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection? DbConnection => null;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class MySqlProbeCommand(MySqlProbeConnection connection) : DbCommand
    {
        private readonly BulkFailureParameterCollection _parameters = new(null);

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        protected override DbParameter CreateDbParameter() => new BulkFailureParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => throw new NotSupportedException();

        public override int ExecuteNonQuery()
        {
            connection._executes++;
            return 1;
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            connection._executes++;
            return Task.FromResult(1);
        }

        public override object? ExecuteScalar()
        {
            connection._executes++;
            return ScalarValue();
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            connection._executes++;
            return Task.FromResult<object?>(ScalarValue());
        }

        /// <summary>D1（2026-12-15）：证明条件探测查询的假响应——会话步长 1、表无触发器；
        /// 其余 LAST_INSERT_ID 返回批首值 1。</summary>
        private long ScalarValue()
        {
            if (CommandText.Contains("auto_increment_increment", StringComparison.Ordinal))
                return 1L;
            if (CommandText.Contains("information_schema.TRIGGERS", StringComparison.Ordinal))
                return 0L;
            return 1L;
        }

        public override void Prepare() { }
    }
}

/// <summary>B03 用例实体：自增主键（单列无转换器，满足 MySQL 集合化插入条件）。</summary>
[Table("my_merge_probe")]
internal sealed partial class MySqlMergeProbe
{
    [Key]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;
}
