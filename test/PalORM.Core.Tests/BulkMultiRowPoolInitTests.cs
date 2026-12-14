using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>C1 &amp; C2（2026-12-03）锁定测试：
/// <list type="bullet">
/// <item>C1：多行批量参数池（BulkInsert / BulkInsertReturning / BulkUpdateBatch / BulkUpsert）
/// 必须按行步长初始化全部行的 DbType，不能仅初始化第 0 行。</item>
/// <item>C2：UNNEST 逐列数组填充器在复用数组时必须对 null 槽写回 default，
/// 防止跨批复用时残留上一批的非空值。</item>
/// </list></summary>
[NotInParallel("PoolInitProbe")]
public sealed class BulkMultiRowPoolInitTests
{
    private static readonly List<DbType[]> CapturedPoolDbTypes = [];

    [Test]
    public async Task C1_MultiValueBulkInsert_InitializesDbTypeForEveryRowInPool()
    {
        // MultiValueBulkInsert 仅在非单批（触发参数池复用）时走 poolUsable 路径；
        // 使用较小批量或直接经批量返回/Upsert/Update 验证池初始化。
        CapturedPoolDbTypes.Clear();
        await using var session = await DataSession<RecordingPoolDialectProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=c1_ins_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync(
            $"CREATE TABLE c1_pool_items (id INTEGER PRIMARY KEY, opt_num INTEGER, payload BLOB)");

        var rows = new List<C1PoolItem>
        {
            new() { Id = 1, OptNum = 10, Payload = [1, 2] },
            new() { Id = 2, OptNum = null, Payload = null },
            new() { Id = 3, OptNum = 30, Payload = [3] },
        };

        // 1) BatchInsertReturningAsync（3 行，每行 2 个插入列：opt_num, payload）
        CapturedPoolDbTypes.Clear();
        await session.BulkInsertReturningAsync(rows);
        await Assert.That(CapturedPoolDbTypes.Count).IsGreaterThanOrEqualTo(1);
        DbType[] retTypes = CapturedPoolDbTypes[^1];
        // 共 3 行 × 2 列 = 6 个参数：每行的 col0=Int32, col1=Binary
        await Assert.That(retTypes.Length).IsEqualTo(6);
        for (int r = 0; r < 3; r++)
        {
            await Assert.That(retTypes[r * 2]).IsEqualTo(DbType.Int32);
            await Assert.That(retTypes[r * 2 + 1]).IsEqualTo(DbType.Binary);
        }

        // 2) BatchUpsertAsync（经 BulkMergeAsync 走非默认主键批量 Upsert，3 行 × 3 列：id, opt_num, payload）
        CapturedPoolDbTypes.Clear();
        await session.BulkMergeAsync(rows);
        await Assert.That(CapturedPoolDbTypes.Count).IsGreaterThanOrEqualTo(1);
        DbType[] upsertTypes = CapturedPoolDbTypes[^1];
        await Assert.That(upsertTypes.Length).IsEqualTo(9);
        for (int r = 0; r < 3; r++)
        {
            await Assert.That(upsertTypes[r * 3 + 1]).IsEqualTo(DbType.Int32);
            await Assert.That(upsertTypes[r * 3 + 2]).IsEqualTo(DbType.Binary);
        }

        // 3) BulkUpdateBatchAsync（3 行，每行 3 列：opt_num, payload, id）
        CapturedPoolDbTypes.Clear();
        await session.BulkUpdateSetBasedAsync(rows);
        await Assert.That(CapturedPoolDbTypes.Count).IsGreaterThanOrEqualTo(1);
        DbType[] updateTypes = CapturedPoolDbTypes[^1];
        await Assert.That(updateTypes.Length).IsEqualTo(9);
        for (int r = 0; r < 3; r++)
        {
            await Assert.That(updateTypes[r * 3]).IsEqualTo(DbType.Int32);
            await Assert.That(updateTypes[r * 3 + 1]).IsEqualTo(DbType.Binary);
        }

        // 4) MultiValueBulkInsert（触发 poolUsable 需要多于 1 批：用 batchSize=2 插 3 行）
        CapturedPoolDbTypes.Clear();
        await session.BulkInsertAsync(rows, batchSize: 2);
        await Assert.That(CapturedPoolDbTypes.Count).IsGreaterThanOrEqualTo(1);
        // 首批 2 行 × 2 列 = 4 个参数：两行都必须已设置 Int32 和 Binary
        DbType[] multiInsertTypes = CapturedPoolDbTypes[0];
        await Assert.That(multiInsertTypes.Length).IsEqualTo(4);
        for (int r = 0; r < 2; r++)
        {
            await Assert.That(multiInsertTypes[r * 2]).IsEqualTo(DbType.Int32);
            await Assert.That(multiInsertTypes[r * 2 + 1]).IsEqualTo(DbType.Binary);
        }
    }

    [Test]
    public async Task C2_UnnestFillColumnArrays_OverwritesStaleNonNullWithNullOnReuse()
    {
        // C2（2026-12-03）：复用数组跨批填充时，第 2 批的 null 必须覆写第 1 批残留的非空值。
        CrudMetadata meta = PalORM_Runtime.CrudMetadatas[typeof(C2NullableUnnestEntity)];
        await Assert.That(meta.Bindings.CreateUpdateColumnArrays).IsNotNull();
        await Assert.That(meta.Bindings.FillUpdateColumnArrays).IsNotNull();
        await Assert.That(meta.Bindings.CreateUpsertColumnArrays).IsNotNull();
        await Assert.That(meta.Bindings.FillUpsertColumnArrays).IsNotNull();

        var batch1 = new object[]
        {
            new C2NullableUnnestEntity
            {
                Id = 1,
                OptInt = 42,
                OptStatus = C2Status.Active,
                OptJson = new C2JsonPayload { Tag = "first" },
            },
            new C2NullableUnnestEntity
            {
                Id = 2,
                OptInt = 99,
                OptStatus = C2Status.Paused,
                OptJson = new C2JsonPayload { Tag = "second" },
            },
        };
        var batch2 = new object[]
        {
            new C2NullableUnnestEntity
            {
                Id = 1,
                OptInt = null,
                OptStatus = null,
                OptJson = null,
            },
            new C2NullableUnnestEntity
            {
                Id = 2,
                OptInt = 7,
                OptStatus = C2Status.Active,
                OptJson = new C2JsonPayload { Tag = "kept" },
            },
        };

        // UPDATE 复用数组验证
        Array[] updateArrays = meta.Bindings.CreateUpdateColumnArrays!(2);
        meta.Bindings.FillUpdateColumnArrays!(batch1, 0, 2, updateArrays, 0);
        meta.Bindings.FillUpdateColumnArrays!(batch2, 0, 2, updateArrays, 0);

        // UPDATE 列序：opt_int (0), opt_status (1), opt_json (2), id (3)
        int?[] updInts = (int?[])updateArrays[0];
        string?[] updStatuses = (string?[])updateArrays[1];
        string?[] updJsons = (string?[])updateArrays[2];

        await Assert.That(updInts[0]).IsNull();
        await Assert.That(updInts[1]).IsEqualTo(7);
        await Assert.That(updStatuses[0]).IsNull();
        await Assert.That(updStatuses[1]).IsEqualTo("Active");
        await Assert.That(updJsons[0]).IsNull();
        await Assert.That(updJsons[1]).IsNotNull();

        // UPSERT 复用数组验证
        Array[] upsertArrays = meta.Bindings.CreateUpsertColumnArrays!(2);
        meta.Bindings.FillUpsertColumnArrays!(batch1, 0, 2, upsertArrays, 0);
        meta.Bindings.FillUpsertColumnArrays!(batch2, 0, 2, upsertArrays, 0);

        // UPSERT 列序：id (0), opt_int (1), opt_status (2), opt_json (3)
        int?[] upsInts = (int?[])upsertArrays[1];
        string?[] upsStatuses = (string?[])upsertArrays[2];
        string?[] upsJsons = (string?[])upsertArrays[3];

        await Assert.That(upsInts[0]).IsNull();
        await Assert.That(upsInts[1]).IsEqualTo(7);
        await Assert.That(upsStatuses[0]).IsNull();
        await Assert.That(upsStatuses[1]).IsEqualTo("Active");
        await Assert.That(upsJsons[0]).IsNull();
        await Assert.That(upsJsons[1]).IsNotNull();
    }

    /// <summary>记录执行时命令参数 DbType 的薄包装 Provider：声称 PG 方言（使 BulkUpdateBatch/
    /// BulkUpsert/MultiValueBulkInsert 走多行参数池路径），底层用 SQLite 内存连接执行。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
        Justification = "Used as generic type argument TProvider for DataSession<TProvider>.")]
    private sealed class RecordingPoolDialectProvider : IDbProvider
    {
        public static SqlDialect Dialect => SqlDialect.PostgreSql;
        public static string Name => "RecordingPool";
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
            Justification = "Ownership is transferred to RecordingPoolConnection.")]
        public static DbConnection CreateConnection(string connectionString, DbOptions options)
            => new RecordingPoolConnection(new SqliteConnection(connectionString));
        public static DbParameter CreateParameter(string name, object? value)
            => new SqliteParameter(name, value ?? DBNull.Value);
        public static string QuoteIdentifier(string identifier) => SqliteProvider.QuoteIdentifier(identifier);
        public static string QuoteQualifiedIdentifier(string? schema, string identifier)
            => SqliteProvider.QuoteQualifiedIdentifier(schema, identifier);
        public static string GetParameterPlaceholder(int index) => ParameterNameCache.GetName(index);
        public static bool SupportsReturningClause => true;
        public static string CurrentTimestampExpression => SqliteProvider.CurrentTimestampExpression;
        public static int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null)
            => SqliteProvider.ConfigureSchemaCommand(command, tableName, schema);
        public static bool IsUniqueViolation(Exception exception) => SqliteProvider.IsUniqueViolation(exception);
        public static bool IsTransient(Exception exception) => SqliteProvider.IsTransient(exception);
        public static bool IsConnectionFailure(Exception exception) => SqliteProvider.IsConnectionFailure(exception);
        public static Task<long> BulkInsertAsync<T>(
            DbConnection conn, DbTransaction? transaction, IReadOnlyList<T> entities,
            int batchSize, int commandTimeoutSeconds, CancellationToken ct,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) where T : class, new()
            => MultiValueBulkInsert.ExecuteAsync(
                conn, transaction, entities,
                new BulkContext(batchSize, 999, QuoteIdentifier, CreateParameter, commandTimeoutSeconds, isolationLevel),
                ct);
    }

    private sealed class RecordingPoolConnection(SqliteConnection inner) : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value ?? string.Empty;
        }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => inner.BeginTransaction(isolationLevel);
        protected override DbCommand CreateDbCommand() => new RecordingPoolCommand(inner.CreateCommand(), this);
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RecordingPoolCommand(SqliteCommand inner, DbConnection conn) : DbCommand
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
            Justification = "Test command wrapper forwards internal generated SQL.")]
        public override string CommandText
        {
            get => inner.CommandText;
            set => inner.CommandText = value ?? string.Empty;
        }
        public override int CommandTimeout
        {
            get => inner.CommandTimeout;
            set => inner.CommandTimeout = value;
        }
        public override CommandType CommandType
        {
            get => inner.CommandType;
            set => inner.CommandType = value;
        }
        public override bool DesignTimeVisible
        {
            get => inner.DesignTimeVisible;
            set => inner.DesignTimeVisible = value;
        }
        public override UpdateRowSource UpdatedRowSource
        {
            get => inner.UpdatedRowSource;
            set => inner.UpdatedRowSource = value;
        }
        protected override DbConnection? DbConnection { get; set; } = conn;
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = (SqliteTransaction?)value;
        }
        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        private void RecordDbTypes()
        {
            if (inner.Parameters.Count == 0) return;
            var types = new DbType[inner.Parameters.Count];
            for (int i = 0; i < inner.Parameters.Count; i++)
                types[i] = inner.Parameters[i].DbType;
            CapturedPoolDbTypes.Add(types);
        }

        public override int ExecuteNonQuery()
        {
            RecordDbTypes();
            // UPDATE ... FROM (VALUES ...) 在 SQLite 语法不同，只需验证进入执行时参数池的 DbType
            if (inner.CommandText.Contains("FROM (VALUES", StringComparison.Ordinal))
                return 3;
            return inner.ExecuteNonQuery();
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            RecordDbTypes();
            if (inner.CommandText.Contains("FROM (VALUES", StringComparison.Ordinal))
                return Task.FromResult(3);
            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        public override object? ExecuteScalar()
        {
            RecordDbTypes();
            return inner.ExecuteScalar();
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            RecordDbTypes();
            return inner.ExecuteReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior, CancellationToken cancellationToken)
        {
            RecordDbTypes();
            return inner.ExecuteReaderAsync(behavior, cancellationToken)
                .ContinueWith<DbDataReader>(static t => t.Result, cancellationToken,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

[Table("c1_pool_items")]
public sealed partial class C1PoolItem
{
    [Key] public long Id { get; set; }
    [Column("opt_num")] public int? OptNum { get; set; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819",
        Justification = "Test entity maps byte[] BLOB column.")]
    [Column("payload")] public byte[]? Payload { get; set; }
}

public enum C2Status
{
    Active,
    Paused,
}

public sealed class C2JsonPayload
{
    public string Tag { get; set; } = "";
}

[JsonSerializable(typeof(C2JsonPayload))]
internal sealed partial class C2JsonContext : JsonSerializerContext;

[Table("c2_nullable_unnest")]
public sealed partial class C2NullableUnnestEntity
{
    [Key(AutoIncrement = false)] public long Id { get; set; }
    [Column("opt_int")] public int? OptInt { get; set; }
    [Column("opt_status")] public C2Status? OptStatus { get; set; }
    [Column("opt_json")]
    [OwnedJson(typeof(C2JsonContext))]
    public C2JsonPayload? OptJson { get; set; }
}
