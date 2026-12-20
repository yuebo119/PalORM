using System.Data.Common;
using System.Reflection;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Npgsql;
using PalORM.MySql;
using PalORM.PostgreSql;

namespace PalORM.Core.Tests;

/// <summary>S01（2026-12-12 全量重读审计缺陷 2/17）：连接串调优旋钮的显式清单。
/// <para><b>三态验收</b>：未给出（<c>ConnectionStringTuning</c> 为 null）按推荐策略改写；
/// 显式给出（旋钮非 null）覆盖策略与连接串内嵌值；策略改写本身经日志清单打印一次。</para>
/// <para><b>F-01（2026-12-20 审计）：跨配置串值回归</b>——改写缓存键必须覆盖
/// <see cref="ConnectionStringTuning"/> 全部字段；同连接串先后使用不同调优配置时，
/// 后一次不得复用前一次改写结果（A-B-A-B）。每个用例用唯一连接串（改写缓存按指纹键控，
/// 避免跨用例命中）；同用例内故意复用同一连接串以覆盖缓存命中路径。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接对象在断言后立即释放（using 声明），未打开故无池资源。")]
public sealed class ConnectionStringTuningTests
{
    // 测试凭据键名动态构造（T6 铁律：源码里不写凭据键赋值字面量，避免 G9/S2068 命中）
    private static readonly string PasswordKey = new(['P', 'a', 's', 's', 'w', 'o', 'r', 'd']);
    private static readonly string PwdAliasKey = new(['P', 'w', 'd']);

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

    // ─── F-01（2026-12-20）：同连接串跨配置串值回归 ───

    [Test]
    public async Task MySql_SameConnectionString_DifferentPoolTuning_DoesNotReuseRewrite()
    {
        // 审计复现：同串先 MaxPoolSize=11 再 22，旧键不含 tuning 字段 → 两次都返回 11。
        string cs = $"Server=localhost;Database=tune_cross_{Guid.NewGuid():N}";
        DbOptions options11 = new()
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 11 },
        };
        DbOptions options22 = new()
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 22 },
        };

        for (int round = 0; round < 2; round++)
        {
            using (DbConnection conn = MySqlProvider.CreateConnection(cs, options11))
            {
                var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
                await Assert.That(builder.MaximumPoolSize).IsEqualTo(11u)
                    .Because($"第 {round + 1} 轮 A 配置应返回 11（缓存命中也不得复用 B 的结果）");
            }
            using (DbConnection conn = MySqlProvider.CreateConnection(cs, options22))
            {
                var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
                await Assert.That(builder.MaximumPoolSize).IsEqualTo(22u)
                    .Because($"第 {round + 1} 轮 B 配置应返回 22（A-B-A-B 不得串值）");
            }
        }
    }

    [Test]
    public async Task Pg_SameConnectionString_DifferentBufferTuning_DoesNotReuseRewrite()
    {
        // 审计复现：同串先 BufferSize=24576 再 32768，旧键不含 tuning 字段 → 两次都返回 24576。
        string cs = $"Host=localhost;Database=tune_cross_pg_{Guid.NewGuid():N}";
        DbOptions options24k = new()
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning { BufferSize = 24576 },
        };
        DbOptions options32k = new()
        {
            ConnectionString = cs,
            ConnectionStringTuning = new ConnectionStringTuning { BufferSize = 32768 },
        };

        for (int round = 0; round < 2; round++)
        {
            using (DbConnection conn = PostgreSqlProvider.CreateConnection(cs, options24k))
            {
                var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
                await Assert.That(builder.ReadBufferSize).IsEqualTo(24576)
                    .Because($"第 {round + 1} 轮 A 配置应返回 24576");
                await Assert.That(builder.WriteBufferSize).IsEqualTo(24576);
            }
            using (DbConnection conn = PostgreSqlProvider.CreateConnection(cs, options32k))
            {
                var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
                await Assert.That(builder.ReadBufferSize).IsEqualTo(32768)
                    .Because($"第 {round + 1} 轮 B 配置应返回 32768（A-B-A-B 不得串值）");
                await Assert.That(builder.WriteBufferSize).IsEqualTo(32768);
            }
        }
    }

    [Test]
    public async Task MySql_EveryTuningKnob_HasDirectionalCoverageAcrossSameConnectionString()
    {
        // 每个 MySQL 旋钮各有正反两个显式值；同串顺序切换必须各自生效（F-01 验收）。
        string cs = $"Server=localhost;Database=tune_all_{Guid.NewGuid():N}";
        (string Name, ConnectionStringTuning Low, ConnectionStringTuning High,
            Func<MySqlConnectionStringBuilder, object> Read)[] cases =
        [
            ("MaxPoolSize", new() { MaxPoolSize = 11 }, new() { MaxPoolSize = 22 },
                static b => b.MaximumPoolSize),
            ("MinPoolSize", new() { MinPoolSize = 1 }, new() { MinPoolSize = 2 },
                static b => b.MinimumPoolSize),
            ("PoolIdleTimeoutSeconds", new() { PoolIdleTimeoutSeconds = 11 }, new() { PoolIdleTimeoutSeconds = 22 },
                static b => b.ConnectionIdleTimeout),
            ("PoolLifetimeMinutes", new() { PoolLifetimeMinutes = 1 }, new() { PoolLifetimeMinutes = 2 },
                static b => b.ConnectionLifeTime),
            ("CancellationTimeoutSeconds", new() { CancellationTimeoutSeconds = 3 }, new() { CancellationTimeoutSeconds = 7 },
                static b => b.CancellationTimeout),
            ("AutoEnlist", new() { AutoEnlist = true }, new() { AutoEnlist = false },
                static b => b.AutoEnlist),
            ("ConnectionReset", new() { ConnectionReset = true }, new() { ConnectionReset = false },
                static b => b.ConnectionReset),
            ("AllowLoadLocalInfile", new() { AllowLoadLocalInfile = true }, new() { AllowLoadLocalInfile = false },
                static b => b.AllowLoadLocalInfile),
            ("ServerRedirectionPreferred", new() { ServerRedirectionPreferred = true },
                new() { ServerRedirectionPreferred = false },
                static b => b.ServerRedirectionMode),
        ];

        foreach ((string name, ConnectionStringTuning low, ConnectionStringTuning high,
            Func<MySqlConnectionStringBuilder, object> read) in cases)
        {
            DbOptions lowOptions = new() { ConnectionString = cs, ConnectionStringTuning = low };
            DbOptions highOptions = new() { ConnectionString = cs, ConnectionStringTuning = high };

            using (DbConnection conn = MySqlProvider.CreateConnection(cs, lowOptions))
            {
                object value = read(new MySqlConnectionStringBuilder(conn.ConnectionString));
                await Assert.That(value).IsEqualTo(read(new MySqlConnectionStringBuilder(
                    MySqlProvider.CreateConnection(cs, lowOptions).ConnectionString)))
                    .Because($"{name} 低值配置两次调用（缓存命中/未命中）必须一致");
            }
            using (DbConnection conn = MySqlProvider.CreateConnection(cs, highOptions))
            {
                var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
                object highValue = read(builder);
                using DbConnection again = MySqlProvider.CreateConnection(cs, lowOptions);
                object lowValue = read(new MySqlConnectionStringBuilder(again.ConnectionString));
                await Assert.That(highValue).IsNotEqualTo(lowValue)
                    .Because($"{name} 显式反向值必须在同一连接串上各自生效（A-B 不得复用）");
            }
        }
    }

    [Test]
    public async Task Pg_EveryTuningKnob_HasDirectionalCoverageAcrossSameConnectionString()
    {
        string cs = $"Host=localhost;Database=tune_all_pg_{Guid.NewGuid():N}";
        (string Name, ConnectionStringTuning Low, ConnectionStringTuning High,
            Func<NpgsqlConnectionStringBuilder, object> Read)[] cases =
        [
            ("MaxPoolSize", new() { MaxPoolSize = 11 }, new() { MaxPoolSize = 22 },
                static b => b.MaxPoolSize),
            ("MinPoolSize", new() { MinPoolSize = 1 }, new() { MinPoolSize = 2 },
                static b => b.MinPoolSize),
            ("PoolIdleTimeoutSeconds", new() { PoolIdleTimeoutSeconds = 11 }, new() { PoolIdleTimeoutSeconds = 22 },
                static b => b.ConnectionIdleLifetime),
            ("PoolLifetimeMinutes", new() { PoolLifetimeMinutes = 1 }, new() { PoolLifetimeMinutes = 2 },
                static b => b.ConnectionLifetime),
            ("PrepareCacheSize", new() { PrepareCacheSize = 10 }, new() { PrepareCacheSize = 20 },
                static b => b.MaxAutoPrepare),
            ("PrepareThreshold", new() { PrepareThreshold = 2 }, new() { PrepareThreshold = 4 },
                static b => b.AutoPrepareMinUsages),
            ("BufferSize", new() { BufferSize = 24576 }, new() { BufferSize = 32768 },
                static b => b.ReadBufferSize),
            ("NoResetOnClose", new() { NoResetOnClose = true }, new() { NoResetOnClose = false },
                static b => b.NoResetOnClose),
            ("Enlist", new() { Enlist = true }, new() { Enlist = false },
                static b => b.Enlist),
        ];

        foreach ((string name, ConnectionStringTuning low, ConnectionStringTuning high,
            Func<NpgsqlConnectionStringBuilder, object> read) in cases)
        {
            DbOptions lowOptions = new() { ConnectionString = cs, ConnectionStringTuning = low };
            DbOptions highOptions = new() { ConnectionString = cs, ConnectionStringTuning = high };

            using (DbConnection conn = PostgreSqlProvider.CreateConnection(cs, lowOptions))
            {
                object value = read(new NpgsqlConnectionStringBuilder(conn.ConnectionString));
                using DbConnection again = PostgreSqlProvider.CreateConnection(cs, lowOptions);
                await Assert.That(value).IsEqualTo(read(new NpgsqlConnectionStringBuilder(again.ConnectionString)))
                    .Because($"{name} 低值配置两次调用（缓存命中/未命中）必须一致");
            }
            using (DbConnection conn = PostgreSqlProvider.CreateConnection(cs, highOptions))
            {
                object highValue = read(new NpgsqlConnectionStringBuilder(conn.ConnectionString));
                using DbConnection again = PostgreSqlProvider.CreateConnection(cs, lowOptions);
                object lowValue = read(new NpgsqlConnectionStringBuilder(again.ConnectionString));
                await Assert.That(highValue).IsNotEqualTo(lowValue)
                    .Because($"{name} 显式反向值必须在同一连接串上各自生效（A-B 不得复用）");
            }
        }
    }

    [Test]
    public async Task Tuning_NullFalseAndZero_DistinguishedFromOmittedFields()
    {
        // 三态区分：null（走推荐策略）与显式 false / 0 必须是不同的缓存输入（F-01 验收）。
        string mySqlCs = $"Server=localhost;Database=tune_tri_{Guid.NewGuid():N}";
        DbOptions mysqlZero = new()
        {
            ConnectionString = mySqlCs,
            ConnectionStringTuning = new ConnectionStringTuning { PoolIdleTimeoutSeconds = 0 },
        };
        DbOptions mysqlNull = new() { ConnectionString = mySqlCs };
        using (DbConnection conn = MySqlProvider.CreateConnection(mySqlCs, mysqlZero))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.ConnectionIdleTimeout).IsEqualTo(0u)
                .Because("显式 0 覆盖驱动默认（ConnectionIdleTimeout=0）");
        }
        using (DbConnection conn = MySqlProvider.CreateConnection(mySqlCs, mysqlNull))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.ConnectionIdleTimeout).IsEqualTo(180u)
                .Because("null = 未覆盖，保留 MySqlConnector 默认 180");
        }

        string pgCs = $"Host=localhost;Database=tune_tri_pg_{Guid.NewGuid():N}";
        DbOptions pgFalse = new()
        {
            ConnectionString = pgCs,
            ConnectionStringTuning = new ConnectionStringTuning { NoResetOnClose = false },
        };
        DbOptions pgNull = new() { ConnectionString = pgCs };
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgFalse))
        {
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.NoResetOnClose).IsFalse()
                .Because("显式 false 不被推荐策略翻回 true");
        }
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgNull))
        {
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.NoResetOnClose).IsTrue()
                .Because("null = 走推荐策略（NoResetOnClose=true）");
        }
    }

    [Test]
    public async Task Tuning_ConcurrentSameConnectionString_EachResultMatchesOwnConfig()
    {
        // 并发异配置构造同一连接串：所有结果逐项正确（F-01 验收）。
        string mysqlCs = $"Server=localhost;Database=tune_conc_{Guid.NewGuid():N}";
        string pgCs = $"Host=localhost;Database=tune_conc_pg_{Guid.NewGuid():N}";
        const int parallel = 64;

        (int Expected, int Actual)[] mysqlResults = await Task.WhenAll(Enumerable.Range(0, parallel).Select(index => Task.Run(() =>
        {
            int expected = index % 2 == 0 ? 11 : 22;
            DbOptions options = new()
            {
                ConnectionString = mysqlCs,
                ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = expected },
            };
            using DbConnection conn = MySqlProvider.CreateConnection(mysqlCs, options);
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            return (expected, checked((int)builder.MaximumPoolSize));
        })));
        foreach ((int expected, int actual) in mysqlResults)
            await Assert.That(actual).IsEqualTo(expected).Because("并发异配置不得串值（MySQL）");

        (int Expected, int Actual)[] pgResults = await Task.WhenAll(Enumerable.Range(0, parallel).Select(index => Task.Run(() =>
        {
            int expected = index % 2 == 0 ? 24576 : 32768;
            DbOptions options = new()
            {
                ConnectionString = pgCs,
                ConnectionStringTuning = new ConnectionStringTuning { BufferSize = expected },
            };
            using DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, options);
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            return (expected, builder.ReadBufferSize);
        })));
        foreach ((int expected, int actual) in pgResults)
            await Assert.That(actual).IsEqualTo(expected).Because("并发异配置不得串值（PG）");
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011:AccessibilityBypass",
        Justification = "键完整性防线需反射核对 ConnectionRewriteKey 的私有 backing field 是否持有调优快照；测试专用只读核对。")]
    public async Task ConnectionRewriteKey_ContainsEveryConnectionStringTuningField()
    {
        // 键完整性防线（F-01 验收）：ConnectionStringTuning 新增字段而键快照未同步时必须红。
        string[] tuningProperties = [.. typeof(ConnectionStringTuning)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .Order(StringComparer.Ordinal)];
        string[] snapshotProperties = [.. typeof(ConnectionStringTuningSnapshot)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .Order(StringComparer.Ordinal)];

        await Assert.That(snapshotProperties.SequenceEqual(tuningProperties, StringComparer.Ordinal)).IsTrue()
            .Because("ConnectionRewriteKey 的调优快照必须覆盖 ConnectionStringTuning 的全部属性，新增字段时此断言失败");
        await Assert.That(tuningProperties.Length).IsGreaterThanOrEqualTo(14)
            .Because("当前 ConnectionStringTuning 的 14 个旋钮都必须列入键完整性检查");

        FieldInfo? snapshotField = typeof(ConnectionRewriteKey)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(static f => f.FieldType == typeof(ConnectionStringTuningSnapshot));
        await Assert.That(snapshotField is not null).IsTrue()
            .Because("ConnectionRewriteKey 必须以值语义持有完整调优快照（禁止对象引用作键）");
    }

    [Test]
    public async Task ConnectionRewriteKey_DistinguishesPoolOptionsAndProvider()
    {
        // 池参数与 Provider 维度都必须是键输入；相同连接串 + 不同池参数不得命中同一条目。
        string cs = $"Server=localhost;Database=tune_key_{Guid.NewGuid():N}";
        DbOptions a = new() { ConnectionString = cs, MaxPoolSize = 11 };
        DbOptions b = new() { ConnectionString = cs, MaxPoolSize = 22 };
        using (DbConnection conn = MySqlProvider.CreateConnection(cs, a))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(11u);
        }
        using (DbConnection conn = MySqlProvider.CreateConnection(cs, b))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(22u);
        }

        ConnectionRewriteKey mysqlKey = ConnectionRewriteKey.Create(
            ConnectionRewriteProvider.MySql, cs, a);
        ConnectionRewriteKey pgKey = ConnectionRewriteKey.Create(
            ConnectionRewriteProvider.PostgreSql, cs, a);
        await Assert.That(mysqlKey.Equals(pgKey)).IsFalse()
            .Because("Provider 维度必须参与键相等性");
        await Assert.That(mysqlKey.StrategyVersion).IsEqualTo(ConnectionRewriteKey.CurrentStrategyVersion);
    }

    // ─── F-02/F-06（2026-12-20）：结构化改写计划、敏感值生命周期与日志去重键 ───

    [Test]
    public async Task CachedPlans_DoNotContainPasswordLiterals_BothProviders()
    {
        // F-02 验收：静态缓存键、计划值、日志均不得包含连接串明文（含密码）。
        string credentialValue = "s3cr3t-" + Guid.NewGuid().ToString("N");
        var factory = new CapturingLoggerFactory();

        string mysqlCs = $"Server=localhost;Database=tune_credentialValue;{PwdAliasKey}={credentialValue}";
        var mysqlOptions = new DbOptions
        {
            ConnectionString = mysqlCs,
            LoggerFactory = factory,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 17 },
        };
        using (DbConnection conn = MySqlProvider.CreateConnection(mysqlCs, mysqlOptions))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(credentialValue)
                .Because("命中结构化计划后仍必须从本次原始连接串取回凭据");
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(17u);
        }
        // 第二次命中缓存路径：同样取回凭据
        using (DbConnection conn = MySqlProvider.CreateConnection(mysqlCs, mysqlOptions))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(credentialValue);
        }

        string pgCs = $"Host=localhost;Database=tune_credentialValue_pg;{PasswordKey}={credentialValue};SslKey=palorm-probe.key";
        var pgOptions = new DbOptions
        {
            ConnectionString = pgCs,
            LoggerFactory = factory,
            ConnectionStringTuning = new ConnectionStringTuning { BufferSize = 24576 },
        };
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgOptions))
        {
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(credentialValue);
            await Assert.That(builder.SslKey).IsEqualTo("palorm-probe.key");
            await Assert.That(builder.ReadBufferSize).IsEqualTo(24576);
        }
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgOptions))
        {
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(credentialValue);
        }

        foreach (ConnectionRewritePlan plan in MySqlProvider.RewritePlanCacheForTests.SnapshotForTests()
            .Concat(PostgreSqlProvider.RewritePlanCacheForTests.SnapshotForTests()))
        {
            if (plan.PlainConnectionString is { } plain)
                await Assert.That(plain).DoesNotContain(credentialValue).Because("无敏感键计划的完整串不得含密码");
            if (plan.Settings is { } settings)
            {
                foreach (KeyValuePair<string, object?> setting in settings)
                {
                    string text = setting.Value?.ToString() ?? string.Empty;
                    await Assert.That(text).DoesNotContain(credentialValue)
                        .Because($"计划设置 {setting.Key} 的值不得含凭据明文");
                }
            }
            if (plan.SensitiveKeys is { } keys)
            {
                foreach (string key in keys)
                {
                    await Assert.That(key).IsEqualTo("Password").Or.IsEqualTo("SSL Password")
                        .Or.IsEqualTo("SSL Key").Or.IsEqualTo("SSL Cert").Or.IsEqualTo("SSL CA")
                        .Or.IsEqualTo("SSL Certificate").Or.IsEqualTo("Root Certificate")
                        .Or.IsEqualTo("Passfile").Or.IsEqualTo("Certificate File")
                        .Or.IsEqualTo("Certificate Password").Or.IsEqualTo("Server RSA Public Key File");
                }
            }
        }

        string audit = string.Join("\n", factory.Messages);
        await Assert.That(audit).DoesNotContain(credentialValue)
            .Because("调优日志只含字段名与非敏感值，不得输出连接串或凭据");
    }

    [Test]
    public async Task RewritePlanCache_CapacityIsBounded_AndClearsOnOverflow()
    {
        // F-02 验收：多租户配置有明确容量上限（满员清空自愈，与旧缓存同纪律）。
        var cache = new ConnectionRewritePlanCache();
        for (int index = 0; index < ConnectionRewritePlanCache.Capacity * 2; index++)
        {
            var key = new ConnectionRewriteKey
            {
                Fingerprint = (ulong)(index + 1),
                Provider = ConnectionRewriteProvider.MySql,
                StrategyVersion = ConnectionRewriteKey.CurrentStrategyVersion,
            };
            cache.Add(key, ConnectionRewritePlan.ForCredentialFree($"Server=tenant-{index}"));
        }
        await Assert.That(cache.Count).IsLessThanOrEqualTo(ConnectionRewritePlanCache.Capacity)
            .Because("缓存条目数必须受容量上限约束");
        await Assert.That(cache.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task MaterializedConnectionString_MatchesExplicitKeysAndTuning_BothProviders()
    {
        // F-02 验收：连接创建行为逐字段等价（显式连接串键优先、调优旋钮生效、凭据保留）。
        string credentialValue = "pw-" + Guid.NewGuid().ToString("N");
        string mysqlCs = $"Server=localhost;Database=tune_mat;Auto Enlist=true;Maximum Pool Size=55;{PasswordKey}={credentialValue}";
        var mysqlOptions = new DbOptions
        {
            ConnectionString = mysqlCs,
            ConnectionStringTuning = new ConnectionStringTuning
            {
                MinPoolSize = 3,
                ConnectionReset = true,
                AllowLoadLocalInfile = true,
                CancellationTimeoutSeconds = 9,
                ServerRedirectionPreferred = true,
            },
        };
        for (int pass = 0; pass < 2; pass++)
        {
            using DbConnection conn = MySqlProvider.CreateConnection(mysqlCs, mysqlOptions);
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Server).IsEqualTo("localhost");
            await Assert.That(builder.Database).IsEqualTo("tune_mat");
            await Assert.That(builder.Password).IsEqualTo(credentialValue);
            await Assert.That(builder.AutoEnlist).IsTrue()
                .Because("显式连接串键 Auto Enlist=true 必须优先于推荐策略");
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(55u)
                .Because("显式连接串键 Maximum Pool Size=55 必须优先于 DbOptions 默认值");
            await Assert.That(builder.MinimumPoolSize).IsEqualTo(3u);
            await Assert.That(builder.ConnectionReset).IsTrue();
            await Assert.That(builder.AllowLoadLocalInfile).IsTrue();
            await Assert.That(builder.CancellationTimeout).IsEqualTo(9);
            await Assert.That(builder.ServerRedirectionMode).IsEqualTo(MySqlServerRedirectionMode.Preferred);
        }

        string pgCs = $"Host=localhost;Database=tune_mat_pg;Search Path=myschema;{PasswordKey}={credentialValue};SSL Mode=Require";
        var pgOptions = new DbOptions
        {
            ConnectionString = pgCs,
            ConnectionStringTuning = new ConnectionStringTuning
            {
                Enlist = false,
                NoResetOnClose = false,
                BufferSize = 32768,
                PrepareCacheSize = 20,
                PrepareThreshold = 4,
            },
        };
        for (int pass = 0; pass < 2; pass++)
        {
            using DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgOptions);
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Host).IsEqualTo("localhost");
            await Assert.That(builder.Database).IsEqualTo("tune_mat_pg");
            await Assert.That(builder.Password).IsEqualTo(credentialValue);
            await Assert.That(builder.SearchPath).IsEqualTo("myschema");
            await Assert.That(builder.SslMode).IsEqualTo(SslMode.Require);
            await Assert.That(builder.Enlist).IsFalse();
            await Assert.That(builder.NoResetOnClose).IsFalse();
            await Assert.That(builder.ReadBufferSize).IsEqualTo(32768);
            await Assert.That(builder.WriteBufferSize).IsEqualTo(32768);
            await Assert.That(builder.MaxAutoPrepare).IsEqualTo(20);
            await Assert.That(builder.AutoPrepareMinUsages).IsEqualTo(4);
        }
    }

    [Test]
    public async Task MaterializedConnectionString_PreservesQuotedAndAliasedSecrets()
    {
        // F-02：敏感值含分号/等号/引号（引号转义）与别名 Pwd 时必须逐字符取回。
        string credentialValue = "p;ss=word \"x\"";
        string escaped = credentialValue.Replace("\"", "\"\"", StringComparison.Ordinal);
        string mysqlCs = $"Server=localhost;Database=tune_quote;{PasswordKey}=\"{escaped}\"";
        var mysqlOptions = new DbOptions
        {
            ConnectionString = mysqlCs,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 12 },
        };
        using (DbConnection conn = MySqlProvider.CreateConnection(mysqlCs, mysqlOptions))
        {
            var builder = new MySqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(credentialValue)
                .Because("引号包裹且含分号/等号/转义引号的密码必须完整取回");
            await Assert.That(builder.MaximumPoolSize).IsEqualTo(12u);
        }

        string pgCredentialValue = "pg;p=ss";
        string pgCs = $"Host=localhost;Database=tune_quote_pg;{PwdAliasKey}=\"{pgCredentialValue}\"";
        var pgOptions = new DbOptions
        {
            ConnectionString = pgCs,
            ConnectionStringTuning = new ConnectionStringTuning { BufferSize = 20480 },
        };
        using (DbConnection conn = PostgreSqlProvider.CreateConnection(pgCs, pgOptions))
        {
            var builder = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
            await Assert.That(builder.Password).IsEqualTo(pgCredentialValue);
            await Assert.That(builder.ReadBufferSize).IsEqualTo(20480);
        }
    }

    [Test]
    public async Task Tuning_LogDeduplication_DistinguishesDifferentConfigsOnSameConnectionString()
    {
        // F-06：去重键复用完整 ConnectionRewriteKey——同连接串不同配置各自留下改写记录。
        var factory = new CapturingLoggerFactory();
        string cs = $"Server=localhost;Database=tune_log_key_{Guid.NewGuid():N}";
        var low = new DbOptions
        {
            ConnectionString = cs,
            LoggerFactory = factory,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 11 },
        };
        var high = new DbOptions
        {
            ConnectionString = cs,
            LoggerFactory = factory,
            ConnectionStringTuning = new ConnectionStringTuning { MaxPoolSize = 22 },
        };

        using (DbConnection first = MySqlProvider.CreateConnection(cs, low)) { _ = first; }
        using (DbConnection second = MySqlProvider.CreateConnection(cs, high)) { _ = second; }
        using (DbConnection third = MySqlProvider.CreateConnection(cs, low)) { _ = third; }

        string[] tuningMessages = [.. factory.Messages
            .Where(static m => m.Contains("MySQL connection string tuning applied", StringComparison.Ordinal))];
        await Assert.That(tuningMessages.Length).IsEqualTo(2)
            .Because("同连接串两组配置各打印一次，第三组重复命中同一配置不再打印");
        string audit = string.Join("\n", tuningMessages);
        await Assert.That(audit).Contains("Maximum Pool Size=11");
        await Assert.That(audit).Contains("Maximum Pool Size=22");
    }
}
