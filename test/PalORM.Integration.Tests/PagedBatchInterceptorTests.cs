using System.Data.Common;
using Npgsql;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Table("q06_page_probe")]
internal sealed partial class Q06PageRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("name")] public string name { get; set; } = "";
}

/// <summary>Q06（2026-12-12 全量重读审计缺陷 Q7）：查询拦截器在单往返批分页上的三段式。
/// <para><b>防什么</b>：批分页门禁原带「无拦截器/无观测」条件——注册拦截器或有 tracing/metrics
/// 时分页回退经典路径，一次分页两次往返；且批路径自身没有查询拦截器事件（OnBefore/OnAfter
/// 缺失，审计与耗时统计看不到分页）。现门禁只保留方言与事务条件，事件由批内核补齐。</para></summary>
[NotInParallel("ExtBulkTable")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "包装连接由会话持有并随 DataSession.DisposeAsync 释放（wrapper.Dispose 转发 inner）；分析器不追踪该链路。")]
internal sealed class PagedBatchInterceptorTests
{
    private sealed class RecordingQueryInterceptor : IQueryInterceptor
    {
        public int Befores { get; private set; }
        public int Afters { get; private set; }
        public List<int> RowCounts { get; } = [];
        public List<Exception> Errors { get; } = [];

        public void OnBefore(QueryContext context) => Befores++;

        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount)
        {
            Afters++;
            RowCounts.Add(rowCount);
        }

        public void OnError(QueryContext context, Exception exception) => Errors.Add(exception);
    }

    /// <summary>Q06：DbBatch 创建计数包装——「一次分页一个 DbBatch」即单往返的直接证据
    /// （经典路径的 COUNT 与页 SELECT 是两条独立命令，不建批）。</summary>
    private sealed class BatchCountingConnection(NpgsqlConnection inner) : DbConnection
    {
        public int BatchCreations { get; private set; }

        protected override DbBatch CreateDbBatch()
        {
            BatchCreations++;
            return inner.CreateBatch();
        }

        protected override DbCommand CreateDbCommand() => inner.CreateCommand();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override System.Data.ConnectionState State => inner.State;
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);
        public override void Close() => inner.Close();
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
            => inner.BeginTransaction(isolationLevel);

        protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
            System.Data.IsolationLevel isolationLevel, CancellationToken cancellationToken)
            => await inner.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task PostgreSql_BatchedPage_UsesSingleDbBatchWithInterceptorAndTracing()
    {
        var interceptor = new RecordingQueryInterceptor();
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();
        var inner = new NpgsqlConnection(cs);
        await inner.OpenAsync();
        var wrapper = new BatchCountingConnection(inner);
        await using var db = new DataSession<PostgreSqlProvider>(
            wrapper,
            new DbOptions { ConnectionString = cs },
            [interceptor],
            null);
        await db.ExecuteAsync($"DROP TABLE IF EXISTS q06_page_probe");
        await db.ExecuteAsync($"CREATE TABLE q06_page_probe (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");
        try
        {
            await db.ExecuteAsync(
                $"INSERT INTO q06_page_probe (id, name) VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d'),(5,'e'),(6,'f'),(7,'g'),(8,'h'),(9,'i'),(10,'j')");

            // 预热一次（首次分页建 DbBatch 并触发连接批能力探测缓存）
            _ = await db.From<Q06PageRow>().ToPageAsync(3, static row => row.id, lastValue: 0L, descending: false);
            int batchesBefore = wrapper.BatchCreations;

            int beforesBefore = interceptor.Befores;
            int aftersBefore = interceptor.Afters;
            (List<Q06PageRow> rows, long total) = await db.From<Q06PageRow>()
                .WithTracing()
                .ToPageAsync(3, static row => row.id, lastValue: 0L, descending: false);

            await Assert.That(rows.Count).IsEqualTo(3);
            await Assert.That(total).IsEqualTo(10);
            // 单往返：一次分页恰建一个 DbBatch（经典路径为 0，COUNT 与页 SELECT 各一次往返）
            await Assert.That(wrapper.BatchCreations - batchesBefore).IsEqualTo(1);
            await Assert.That(interceptor.Befores - beforesBefore).IsEqualTo(1);
            await Assert.That(interceptor.Afters - aftersBefore).IsEqualTo(1);
            await Assert.That(interceptor.RowCounts[^1]).IsEqualTo(3);
            await Assert.That(interceptor.Errors.Count).IsEqualTo(0);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS q06_page_probe");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task MySql_InTransactionBatchedPage_TriggersQueryInterceptorThreePhase()
    {
        var interceptor = new RecordingQueryInterceptor();
        await using var db = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
            Interceptors = [interceptor],
        });
        await db.ExecuteAsync($"DROP TABLE IF EXISTS q06_page_probe");
        await db.ExecuteAsync($"CREATE TABLE q06_page_probe (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL)");
        try
        {
            await db.ExecuteAsync(
                $"INSERT INTO q06_page_probe (id, name) VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d'),(5,'e')");

            int beforesBefore = interceptor.Befores;
            int aftersBefore = interceptor.Afters;
            (List<Q06PageRow> rows, long total) = await db.From<Q06PageRow>()
                .ToPageAsync(2, static row => row.id, lastValue: 0L, descending: false);

            await Assert.That(rows.Count).IsEqualTo(2);
            await Assert.That(total).IsEqualTo(5);
            await Assert.That(interceptor.Befores - beforesBefore).IsEqualTo(1);
            await Assert.That(interceptor.Afters - aftersBefore).IsEqualTo(1);
            await Assert.That(interceptor.RowCounts[^1]).IsEqualTo(2);
            await Assert.That(interceptor.Errors.Count).IsEqualTo(0);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS q06_page_probe");
        }
    }
}
