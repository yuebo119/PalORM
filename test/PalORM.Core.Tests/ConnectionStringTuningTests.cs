using System.Data.Common;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Npgsql;
using PalORM.MySql;
using PalORM.PostgreSql;

namespace PalORM.Core.Tests;

/// <summary>S01（2026-12-12 全量重读审计缺陷 2/17）：连接串调优旋钮的显式清单。
/// <para><b>三态验收</b>：未给出（<c>ConnectionStringTuning</c> 为 null）按推荐策略改写；
/// 显式给出（旋钮非 null）覆盖策略与连接串内嵌值；策略改写本身经日志清单打印一次。
/// 每个用例用唯一连接串（改写缓存按指纹键控，避免跨用例命中）。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接对象在断言后立即释放（using 声明），未打开故无池资源。")]
public sealed class ConnectionStringTuningTests
{
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<string> Messages { get; } = [];

        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => messages.Add(formatter(state, exception));
    }

    [Test]
    public async Task MySql_NoTuning_NullFallsBackToRecommendedStrategy()
    {
        string cs = $"Server=localhost;Database=tune_no_{Guid.NewGuid():N}";
        using DbConnection conn = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);

        await Assert.That(builder.AutoEnlist).IsTrue()
            .Because("S02：AutoEnlist 默认不翻转（保留驱动默认 true），需要关闭请显式设置");
        await Assert.That(builder.AllowLoadLocalInfile).IsFalse()
            .Because("S02：未表态时保留驱动默认 false（安全语义，不再提升）");
        await Assert.That(builder.ConnectionReset).IsFalse()
            .Because("ConnectionReset 归入复位策略并保持改写（驱动默认 true→false）");
    }

    [Test]
    public async Task MySql_ExplicitTuning_OverridesStrategy()
    {
        string cs = $"Server=localhost;Database=tune_yes_{Guid.NewGuid():N}";
        var options = new DbOptions
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning
            {
                AutoEnlist = true,
                AllowLoadLocalInfile = true,
                MaxPoolSize = 42,
            },
        };
        using DbConnection conn = MySqlProvider.CreateConnection(cs, options);
        var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);

        // S02 后这两个旋钮默认不再翻转——显式值的判别力靠与驱动默认相反的方向体现。
        await Assert.That(builder.AutoEnlist).IsTrue().Because("显式 true 覆盖驱动默认（true 与默认同值）");
        await Assert.That(builder.AllowLoadLocalInfile).IsTrue()
            .Because("显式 true 覆盖驱动默认 false（S02 后默认不提升，只有显式才开）");
        await Assert.That(builder.MaximumPoolSize).IsEqualTo(42u).Because("显式池上限覆盖默认策略值");
    }

    [Test]
    public async Task MySql_ConnectionStringKey_StillWinsOverTuningWhenOmitted()
    {
        // 三态的第三面：连接串显式给出的键，在对应旋钮为 null 时不被策略改写
        string cs = $"Server=localhost;Database=tune_cs_{Guid.NewGuid():N};Auto Enlist=true";
        using DbConnection conn = MySqlProvider.CreateConnection(cs, new DbOptions { ConnectionString = cs });
        var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);

        await Assert.That(builder.AutoEnlist).IsTrue()
            .Because("连接串显式键优先于推荐策略（PROV-001 语义保持）");
    }

    [Test]
    public async Task Pg_ExplicitTuning_OverridesStrategy()
    {
        string cs = $"Host=localhost;Database=tune_pg_{Guid.NewGuid():N}";
        var options = new DbOptions
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning
            {
                Enlist = true,
                NoResetOnClose = false,
                BufferSize = 24576,
            },
        };
        using DbConnection conn = PostgreSqlProvider.CreateConnection(cs, options);
        var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);

        await Assert.That(builder.Enlist).IsTrue().Because("显式 Enlist=true 覆盖推荐策略（策略默认改 false）");
        await Assert.That(builder.NoResetOnClose).IsFalse().Because("显式 false 不被策略翻转");
        await Assert.That(builder.ReadBufferSize).IsEqualTo(24576);
        await Assert.That(builder.WriteBufferSize).IsEqualTo(24576);
    }

    [Test]
    public async Task Tuning_LogsAppliedChangesOnceForBothProviders()
    {
        var factory = new CapturingLoggerFactory();
        string mysqlCs = $"Server=localhost;Database=tune_log_{Guid.NewGuid():N}";
        string pgCs = $"Host=localhost;Database=tune_log_{Guid.NewGuid():N}";

        using (DbConnection conn = MySqlProvider.CreateConnection(
            mysqlCs, new DbOptions { ConnectionString = mysqlCs, LoggerFactory = factory }))
        {
            _ = conn;
        }
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(
            pgCs, new DbOptions { ConnectionString = pgCs, LoggerFactory = factory }))
        {
            _ = conn;
        }

        string audit = string.Join("\n", factory.Messages);
        await Assert.That(audit).Contains("MySQL connection string tuning applied")
            .Because("启动时打印一次实际改写清单（S01 验收）");
        // S02 后 AutoEnlist/AllowLoadLocalInfile 默认不翻转——清单只剩复位策略旋钮。
        await Assert.That(audit).Contains("Connection Reset=False");
        await Assert.That(audit).DoesNotContain("Allow Load Local Infile");
        await Assert.That(audit).Contains("PostgreSQL connection string tuning applied");
        await Assert.That(audit).Contains("No Reset On Close=True");
        await Assert.That(audit).DoesNotContain("Enlist=False");
    }
}
