using PalORM.MySql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

[Table("palorm_pipeline_mysql_probe")]
internal sealed partial class PipelineMySqlRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("name")] public string name { get; set; } = "";
    [Column("value")] public long value { get; set; }
}

/// <summary>Q01b：批路径物化失败的注入载体——token 存非 GUID 字符串，GetGuid 解析抛异常。</summary>
[Table("palorm_pipeline_bad_probe")]
internal sealed partial class PipelineBadRow
{
    [Key(AutoIncrement = false)][Column("id")] public long id { get; set; }
    [Column("token")] public Guid token { get; set; }
}

/// <summary>Q01b：记录命令拦截器事件（批路径物化失败的收尾断言）。</summary>
internal sealed class PipelineFailureInterceptor : ICommandInterceptor
{
    public List<Exception> Failures { get; } = [];
    public int ExecutedCount { get; private set; }

    public void OnExecuting(in CommandContext context) { }

    public void OnExecuted(in CommandContext context, in CommandResult result) => ExecutedCount++;

    public void OnFailed(in CommandContext context, Exception exception) => Failures.Add(exception);
}

/// <summary>查询管道的 MySQL 批处理路径：一次 <c>MySqlBatch</c> 承载多条独立查询，
/// 结果集顺序/参数命名/事务绑定与 PostgreSQL 路径一致。</summary>
[NotInParallel("ExtBulkTable")]
internal sealed class QueryPipelineMySqlTests
{
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task MySql_Pipeline_MatchesSequential_AndHonorsTransaction()
    {
        await using var session = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString()
        });
        await session.ExecuteAsync($"DROP TABLE IF EXISTS palorm_pipeline_mysql_probe");
        await session.ExecuteAsync(
            $"CREATE TABLE palorm_pipeline_mysql_probe (id BIGINT PRIMARY KEY, name VARCHAR(64) NOT NULL, value BIGINT NOT NULL)");
        try
        {
            await session.ExecuteAsync(
                $"INSERT INTO palorm_pipeline_mysql_probe (id, name, value) VALUES (1, 'a', 10), (2, 'b', 20), (3, 'c', 30)");

            var pipeline = session.CreatePipeline();
            PipelineQuery<PipelineMySqlRow, MySqlProvider> list =
                pipeline.Query(session.From<PipelineMySqlRow>().Where($"`value` >= {20L}"));
            PipelineFirst<PipelineMySqlRow, MySqlProvider> first =
                pipeline.QueryFirst(session.From<PipelineMySqlRow>().Where($"`id` = {2L}"));
            PipelineScalar<MySqlProvider> count =
                pipeline.Count(session.From<PipelineMySqlRow>());
            await pipeline.ExecuteAsync();
            await Assert.That(list.Value.Select(static row => row.id).ToArray()).IsEquivalentTo([2L, 3L]);
            await Assert.That(first.Value?.id).IsEqualTo(2L);
            await Assert.That(count.Value).IsEqualTo(3L);
            pipeline.Dispose();

            await using (var transaction = await session.BeginTransactionAsync())
            {
                await session.InsertAsync(new PipelineMySqlRow { id = 4, name = "d", value = 40 });
                var inTransaction = session.CreatePipeline();
                PipelineScalar<MySqlProvider> inCount =
                    inTransaction.Count(session.From<PipelineMySqlRow>());
                await inTransaction.ExecuteAsync();
                await Assert.That(inCount.Value).IsEqualTo(4L);
                inTransaction.Dispose();
                await transaction.RollbackAsync();
            }

            var afterRollback = session.CreatePipeline();
            PipelineScalar<MySqlProvider> afterCount =
                afterRollback.Count(session.From<PipelineMySqlRow>());
            await afterRollback.ExecuteAsync();
            await Assert.That(afterCount.Value).IsEqualTo(3L);
            afterRollback.Dispose();
        }
        finally
        {
            await session.ExecuteAsync($"DROP TABLE IF EXISTS palorm_pipeline_mysql_probe");
        }
    }

    /// <summary>Q01b：MySQL 走真批路径（<c>MySqlBatch</c>）——物化失败必须触发命令拦截器
    /// OnFailed（原实现只判死，<c>Completion.Fail</c> 从不调用，观测与审计收尾落空）。</summary>
    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task MySql_Pipeline_MaterializationFailure_NotifiesCommandFailed()
    {
        var interceptor = new PipelineFailureInterceptor();
        await using var session = await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
            CommandInterceptors = [interceptor],
        });
        await session.ExecuteAsync($"DROP TABLE IF EXISTS palorm_pipeline_bad_probe");
        await session.ExecuteAsync(
            $"CREATE TABLE palorm_pipeline_bad_probe (id BIGINT PRIMARY KEY, token VARCHAR(64) NOT NULL)");
        try
        {
            await session.ExecuteAsync(
                $"INSERT INTO palorm_pipeline_bad_probe (id, token) VALUES (1, 'not-a-guid')");
            int executedBefore = interceptor.ExecutedCount;

            var pipeline = session.CreatePipeline();
            _ = pipeline.Query(session.From<PipelineBadRow>());
            await Assert.That(async () => await pipeline.ExecuteAsync())
                .Throws<InvalidCastException>();
            pipeline.Dispose();

            await Assert.That(interceptor.Failures.Count).IsEqualTo(1);
            await Assert.That(interceptor.ExecutedCount).IsEqualTo(executedBefore);
        }
        finally
        {
            await session.ExecuteAsync($"DROP TABLE IF EXISTS palorm_pipeline_bad_probe");
        }
    }
}
