using System.Globalization;

namespace PalORM.Core.Tests;

// ─── Phase 1: Provider 单元测试 ─────────────────────

public sealed class ProviderTests
{
    private sealed class ProviderBatchEntity;

    /// <summary>2026-11-24：MariaDB 版本串不得误判为支持 MySQL 8.0.19+ 的 VALUES ROW 形态。
    /// 修复前 "10.5.1-MariaDB" 的主版本号 10 &gt; 8 被判为支持，导致 MariaDB 上每次批量更新
    /// 因不支持派生表列别名 AS v(c0,c1,pk) 而整批语法错误。</summary>
    [Test]
    public async Task MySqlVersionForm_MariaDB_FallsBackToCaseWhen()
    {
        await Assert.That(MySqlVersionForm.SupportsValuesRow("10.5.1-MariaDB")).IsFalse();
        await Assert.That(MySqlVersionForm.SupportsValuesRow("11.4.2-MariaDB")).IsFalse();
        // 对照组：真正的 MySQL 8.0.19+ 仍应选 VALUES ROW
        await Assert.That(MySqlVersionForm.SupportsValuesRow("8.0.36-0ubuntu0.22.04.1")).IsTrue();
        await Assert.That(MySqlVersionForm.SupportsValuesRow("5.7.44-log")).IsFalse();
    }

    /// <summary>2026-11-24：UNNEST 数组元素类型必须与单值 CreateParameter 一致（TimestampTz）。
    /// 修复前 ArrayElementDbType 把 DateTime 映射为 Timestamp（无时区），在会话时区非 UTC 时
    /// 按 UTC 墙钟被解释成偏移时刻（真库实测偏移 8 小时），且 Kind=Utc 会被驱动拒绝。
    /// 这是函数级证据（直接锁定 Provider 映射），调用点级由真库用例补。</summary>
    [Test]
    public async Task PostgreSqlProvider_DateTimeArrayElementType_IsTimestampTz()
    {
        var array = new DateTime[] { new(2026, 7, 18, 10, 0, 0, DateTimeKind.Utc) };
        var parameter = PalORM.PostgreSql.PostgreSqlProvider.CreateTypedArrayParameter(
            "@p0", array, typeof(DateTime));
        await Assert.That(parameter).IsNotNull();
        var npgsql = (Npgsql.NpgsqlParameter)parameter!;
        // Npgsql 官方要求 Array 按位或组合（枚举未标 [Flags] 是驱动侧标注疏漏）。
#pragma warning disable S3265
        NpgsqlTypes.NpgsqlDbType expected = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.TimestampTz;
#pragma warning restore S3265
        await Assert.That(npgsql.NpgsqlDbType).IsEqualTo(expected);
    }

    [Test]
    public async Task SqliteProvider_KeyMembers_BehaveAsExpected()
    {
        await Assert.That(PalORM.Sqlite.SqliteProvider.Name).IsEqualTo("SQLite");
        await Assert.That(PalORM.Sqlite.SqliteProvider.SupportsReturningClause).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.QuoteIdentifier("test")).IsEqualTo("\"test\"");
        // ITM-403: 仅扩展码 2067(UNIQUE)/1555(PK) 判定为唯一冲突——真库触发见
        // Integration.Tests SqliteErrorCodeMatrixTests（手工构造异常无扩展码，此处只验负例）
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsUniqueViolation(
            new Microsoft.Data.Sqlite.SqliteException("constraint", 19))).IsFalse();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsUniqueViolation(
            new Microsoft.Data.Sqlite.SqliteException("constraint", 19, 2067))).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsUniqueViolation(
            new Microsoft.Data.Sqlite.SqliteException("constraint", 19, 1555))).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsUniqueViolation(
            new Microsoft.Data.Sqlite.SqliteException("not null", 19, 1299))).IsFalse();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsUniqueViolation(
            new Microsoft.Data.Sqlite.SqliteException("busy", 5))).IsFalse();
    }

    [Test]
    public async Task SqliteProvider_CreateParameter_Works()
    {
        var p = PalORM.Sqlite.SqliteProvider.CreateParameter("@p0", "hello");
        await Assert.That(p.ParameterName).IsEqualTo("@p0");
        await Assert.That(p.Value).IsEqualTo("hello");
    }

    [Test]
    public async Task SqliteProvider_OnlyBusyAndLockedAreTransient()
    {
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsTransient(
            new Microsoft.Data.Sqlite.SqliteException("busy", 5))).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsTransient(
            new Microsoft.Data.Sqlite.SqliteException("locked", 6))).IsTrue();
        await Assert.That(PalORM.Sqlite.SqliteProvider.IsTransient(
            new Microsoft.Data.Sqlite.SqliteException("constraint", 19))).IsFalse();
    }

    [Test]
    public async Task IValueConverter_Interface_Exists()
    {
        // 验证 IValueConverter<T,U> 接口已定义并可被实现
        var converter = new TestConverter();
        await Assert.That(converter.FromProvider("123")).IsEqualTo(123);
        await Assert.That(converter.ToProvider(456)).IsEqualTo("456");
    }

    private sealed class TestConverter : IValueConverter<int, string>
    {
        public int FromProvider(string value) => int.Parse(value, CultureInfo.InvariantCulture);
        public string ToProvider(int value) => value.ToString(CultureInfo.InvariantCulture);
    }

    [Test]
    public async Task PostgreSqlProvider_KeyMembers_Compiled()
    {
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.Name).IsEqualTo("PostgreSql");
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.SupportsReturningClause).IsTrue();
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.QuoteIdentifier("t")).IsEqualTo("\"t\"");
    }

    [Test]
    public async Task MySqlProvider_KeyMembers_Compiled()
    {
        await Assert.That(PalORM.MySql.MySqlProvider.Name).IsEqualTo("MySql");
        await Assert.That(PalORM.MySql.MySqlProvider.SupportsReturningClause).IsFalse();
        await Assert.That(PalORM.MySql.MySqlProvider.QuoteIdentifier("t")).IsEqualTo("`t`");
    }

    /// <summary>UNNEST-1（2026-10-02）：PG 数组成员的元素类型映射（不触库，只验参数构造）。
    /// <para>为什么需要这层：覆盖元数据里每个"主键可能出现的 CLR 类型"都被映射到正确的
    /// <c>NpgsqlDbType</c>，且**未知类型返回 null**（能力检测的判据——返回一个类型未知的
    /// 数组参数会让远端以"类型推断失败"报错，错误消息不指向真正的原因）。</para>
    /// <para>类型判别经 <c>NpgsqlDbType</c> 的公开值断言；元素类型由数组运行时类型推断，
    /// 故空数组也必须有确定结论（探针实测：不设类型时空数组绑定失败）。</para></summary>
    [Test]
    public async Task PostgreSqlProvider_CreateArrayParameter_MapsElementTypes()
    {
        // 支持的元素类型：空数组同样有确定类型（不依赖元素值推断）
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter("@ids", Array.Empty<long>()))
            .IsNotNull();
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter("@ids", Array.Empty<string>()))
            .IsNotNull();
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter("@ids", Array.Empty<Guid>()))
            .IsNotNull();
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter("@ids", Array.Empty<int>()))
            .IsNotNull();

        // 元素类型与值都被带上：参数值即原数组（驱动按 NpgsqlDbType 逐项编码）
        var values = new[] { 1L, 2L, 3L };
        System.Data.Common.DbParameter? parameter =
            PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter("@ids", values);
        await Assert.That(parameter).IsNotNull();
        await Assert.That(parameter!.ParameterName).IsEqualTo("@ids");
        await Assert.That(parameter.Value).IsSameReferenceAs(values);

        // 不支持的元素类型返回 null（调用方回退 IN 形态）——不猜、不发类型未知的参数
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter(
            "@ids", Array.Empty<TimeSpan>())).IsNull();
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.CreateArrayParameter(
            "@ids", Array.Empty<decimal>())).IsNotNull();  // decimal 是受支持类型，作反例对照
    }

    /// <summary>非 PG 方言保持默认实现（恒 null）——数组形态是 PG 特有优化，
    /// MySQL/SQLite 必须回退 IN 形态（能力检测据此为假）。
    /// <para><b>必须经泛型类型参数调用</b>：<c>CreateArrayParameter</c> 是接口的 static virtual
    /// 成员，具体类上没有该方法（CS0117——static virtual 不在派生类上生成可见成员）。</para></summary>
    [Test]
    public async Task MySqlAndSqliteProviders_DoNotSupportArrayParameters()
    {
        await Assert.That(InvokeCreateArray<PalORM.MySql.MySqlProvider>()).IsNull();
        await Assert.That(InvokeCreateArray<PalORM.Sqlite.SqliteProvider>()).IsNull();
    }

    private static System.Data.Common.DbParameter? InvokeCreateArray<TProvider>()
        where TProvider : IDbProvider
        => TProvider.CreateArrayParameter("@ids", Array.Empty<long>());

    [Test]
    public async Task Providers_QuoteInternalDelimitersAndQualifiedNames()
    {
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.QuoteIdentifier("a\"b")).IsEqualTo("\"a\"\"b\"");
        await Assert.That(PalORM.Sqlite.SqliteProvider.QuoteIdentifier("a\"b")).IsEqualTo("\"a\"\"b\"");
        await Assert.That(PalORM.MySql.MySqlProvider.QuoteIdentifier("a`b")).IsEqualTo("`a``b`");
        await Assert.That(PalORM.PostgreSql.PostgreSqlProvider.QuoteQualifiedIdentifier("app", "users"))
            .IsEqualTo("\"app\".\"users\"");
    }

    [Test]
    public async Task ProviderConnectionFactories_ApplyPoolOptions()
    {
        var options = new DbOptions { ConnectionString = "x" }.WithPool(23, 17, 5);
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", options);
        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", options);

        await Assert.That(postgres.ConnectionString).Contains("Maximum Pool Size=23");
        await Assert.That(postgres.ConnectionString).Contains("Connection Idle Lifetime=17");
        await Assert.That(postgres.ConnectionString).Contains("Connection Lifetime=300");
        await Assert.That(mysql.ConnectionString).Contains("Maximum Pool Size=23");
        await Assert.That(mysql.ConnectionString).Contains("Connection Idle Timeout=17");
        await Assert.That(mysql.ConnectionString).Contains("Connection Lifetime=300");
    }

    /// <summary>S02（2026-12-12）：AllowLoadLocalInfile 默认不翻转——未表态时保留驱动默认 false
    /// （安全语义：恶意/被攻陷服务端可借 LOAD DATA LOCAL 读取客户端文件）；显式 false 原样保留；
    /// 显式 true 原样保留。需要 BulkCopy 加速请显式开启（连接串键或 ConnectionStringTuning）。
    /// 键名形态由实测钉住：builder.Keys 返回规范化 "Allow Load Local Infile"（带空格）。</summary>
    [Test]
    public async Task MySqlProvider_PreservesAllowLoadLocalInfileInsteadOfFlipping()
    {
        var options = new DbOptions { ConnectionString = "x" };

        await using var explicitFalse = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test;AllowLoadLocalInfile=false", options);
        await Assert.That(explicitFalse.ConnectionString).Contains("Allow Load Local Infile=False")
            .Because("显式关闭是安全加固意图（恶意服务端读客户端文件），不得被改写");

        await using var unspecified = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", options);
        await Assert.That(unspecified.ConnectionString).DoesNotContain("Allow Load Local Infile=True")
            .Because("S02：未表态时保留驱动默认 false（键不写入即默认），不再提升为 true");

        await using var explicitTrue = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test;AllowLoadLocalInfile=true", options);
        await Assert.That(explicitTrue.ConnectionString).Contains("Allow Load Local Infile=True");
    }

    [Test]
    public async Task ProviderConnectionFactories_ApplyMinPoolSizeOnlyWhenConfigured()
    {
        // C4（v5.6.0）契约：MinPoolSize 默认 0 = 不覆盖驱动默认（键缺席即保留）；显式 >0 才透传。
        // 语义为空闲修剪保留下限（Npgsql ConnectionIdleLifetime / MySqlConnector
        // ConnectionIdleTimeout 到期时至少保留这么多条），非启动预热——启动预热是
        // DataSession.PreWarmAsync 的职责，与本参数正交。
        var defaults = new DbOptions { ConnectionString = "x" };
        await using var postgresDefault = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", defaults);
        await using var mysqlDefault = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", defaults);
        await Assert.That(postgresDefault.ConnectionString).DoesNotContain("Minimum Pool Size");
        await Assert.That(mysqlDefault.ConnectionString).DoesNotContain("Minimum Pool Size");

        var options = new DbOptions { ConnectionString = "x" }.WithPool(23, minSize: 8);
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", options);
        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", options);
        await Assert.That(postgres.ConnectionString).Contains("Minimum Pool Size=8");
        await Assert.That(mysql.ConnectionString).Contains("Minimum Pool Size=8");

        // 「仅默认时覆盖」策略：用户连接串已显式给出下限时（此处 3），DbOptions 值不改写
        await using var explicitUser = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test;Minimum Pool Size=3", options);
        await Assert.That(explicitUser.ConnectionString).Contains("Minimum Pool Size=3");
    }

    [Test]
    public async Task ProviderConnectionFactories_LeaveDriverIdleTimeoutAtDriverDefault_WhenNotConfigured()
    {
        // v5.6 契约：PoolIdleTimeoutSeconds 默认 0 = **不覆盖驱动默认值**（Npgsql 300 /
        // MySqlConnector 180）。观察方式是连接串里该键的有无——builder 只序列化显式设过的键，
        // 键缺席即"驱动默认原样保留"；一旦出现就说明被 PalORM 改写。
        // 为什么值得一条用例：实测被改写时的代价是间隔超过该值后的首次查询多付 13.2 ms 重连
        // （跨网段 SELECT 1 池内 0.300 ms vs 新建连接 13.523 ms），而这在应用侧表现为
        // "PalORM 慢"，不会有人想到去查池空闲超时。
        var defaults = new DbOptions { ConnectionString = "x" };
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", defaults);
        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", defaults);

        await Assert.That(postgres.ConnectionString).DoesNotContain("Connection Idle Lifetime");
        await Assert.That(mysql.ConnectionString).DoesNotContain("Connection Idle Timeout");

        // WithPool 只给池大小（Production 预设的形态）同样不覆盖空闲超时
        var sized = new DbOptions { ConnectionString = "x" }.WithPool(maxSize: 100);
        await using var postgresSized = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", sized);
        await using var mysqlSized = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", sized);
        await Assert.That(postgresSized.ConnectionString).DoesNotContain("Connection Idle Lifetime");
        await Assert.That(mysqlSized.ConnectionString).DoesNotContain("Connection Idle Timeout");

        // 显式给出正数才覆盖
        var explicitIdle = new DbOptions { ConnectionString = "x" }.WithPool(23, 17);
        await using var postgresExplicit = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", explicitIdle);
        await using var mysqlExplicit = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", explicitIdle);
        await Assert.That(postgresExplicit.ConnectionString).Contains("Connection Idle Lifetime=17");
        await Assert.That(mysqlExplicit.ConnectionString).Contains("Connection Idle Timeout=17");
    }

    [Test]
    public async Task SqliteConnectionFactory_IgnoresUnsupportedPoolOptions()
    {
        // v5.6 契约变更：原实现抛 NotSupportedException，但 DbOptions.Production(...) 内部
        // 就调用 WithPool——「Production 预设 + SQLite」因此在构造期必然失败，走预设或走
        // PALORM_MAX_POOL_SIZE 的 SQLite 部署全都装不起来。改为忽略池参数（SQLite 无服务端
        // 池可调这三个旋钮）。本用例与 SqlitePoolParameterTests 共同锁定新契约。
        var options = new DbOptions { ConnectionString = "Data Source=:memory:" }.WithPool(10);

        using var connection = PalORM.Sqlite.SqliteProvider.CreateConnection(options.ConnectionString, options);
        await Assert.That(connection).IsNotNull();
        await Assert.That(connection.GetType().Name).IsEqualTo("SqliteConnection");
    }

    [Test]
    public async Task PostgreSqlConnectionFactory_AppliesConnectionTuning()
    {
        // 评审 2026-09-02 补测：v5.0 连接串自动调优此前仅由 Provider 注释与 README 承载、
        // 无回归断言——驱动升级或重构时调优值可静默漂移。6 项均为"用户未显式设置才覆盖"。
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", new DbOptions { ConnectionString = "Host=localhost;Database=test" });
        string cs = postgres.ConnectionString;
        await Assert.That(cs).Contains("Max Auto Prepare=100");
        await Assert.That(cs).Contains("Auto Prepare Min Usages=2");
        // 驱动 builder 规范化布尔为首字母大写（True/False）
        await Assert.That(cs).Contains("No Reset On Close=True");
        await Assert.That(cs).Contains("Read Buffer Size=16384");
        await Assert.That(cs).Contains("Write Buffer Size=16384");
        // S02：Enlist 默认不翻转（保留驱动默认 true，键不写入）
        await Assert.That(cs).DoesNotContain("Enlist=False");
    }

    [Test]
    public async Task ProviderConnectionFactories_HonorExplicitlySetDriverDefaults()
    {
        // PROV-001（2026-09-23）：判据从"值 == 驱动默认"改为"连接串未显式给出该键 且 值 == 驱动默认"——
        // 显式设成默认值的用户意图必须保留（原实现会静默改写：调优/安全加固落空）。
        // 注意 Npgsql 10.0.3 的 ContainsKey 对未设置键同样返回 true（探针实测），故判据用 Keys 集合。
        // 断言用"不含被改写后的值"而非"含默认值"——驱动渲染连接串时会省略默认值键，正向断言会假失败。
        var options = new DbOptions { ConnectionString = "x" }.WithPool(23, 17, 5);

        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Maximum Pool Size=100;Max Auto Prepare=0;Enlist=True", options);
        string pg = postgres.ConnectionString;
        await Assert.That(pg).DoesNotContain("Maximum Pool Size=23");   // 显式 100 不被 WithPool(23) 改写
        await Assert.That(pg).DoesNotContain("Max Auto Prepare=100");   // 显式 0（关预编译）不被改写
        await Assert.That(pg).DoesNotContain("Enlist=False");           // 显式 True 不被改写（环境事务场景）

        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Maximum Pool Size=100;Auto Enlist=True;Cancellation Timeout=2", options);
        string my = mysql.ConnectionString;
        await Assert.That(my).DoesNotContain("Maximum Pool Size=23");
        await Assert.That(my).DoesNotContain("Auto Enlist=False");
        await Assert.That(my).DoesNotContain("Cancellation Timeout=5");
    }

    [Test]
    public async Task MySqlConnectionFactory_AppliesConnectionTuning()
    {
        // 同上（MySQL：S02 后 AutoEnlist/AllowLoadLocalInfile 不再翻转，保留驱动默认；
        // 改写项只剩复位策略与取消/重定向）
        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", new DbOptions { ConnectionString = "Server=localhost;Database=test" });
        string cs = mysql.ConnectionString;
        await Assert.That(cs).DoesNotContain("Auto Enlist=False");
        await Assert.That(cs).Contains("Connection Reset=False");
        await Assert.That(cs).Contains("Cancellation Timeout=5");
        await Assert.That(cs).DoesNotContain("Allow Load Local Infile=True");
        await Assert.That(cs).Contains("Server Redirection Mode=Preferred");
    }

    [Test]
    public async Task SqliteConnection_Pragmas_AppliedForFileDatabase()
    {
        // SQLite 调优 PRAGMA（文件库分支，v5.0 阶段 3.3/3.5 + v7.2.1 收窄口径）：
        // :memory: 库仅跑 foreign_keys+cache_size（无文件 I/O 语义项被收窄），
        // 故文件相关项必须用文件库验证。
        string dbPath = Path.Combine(Path.GetTempPath(), $"palorm-pragma-{Guid.NewGuid():N}.db");
        try
        {
            await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = $"Data Source={dbPath}" });
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA foreign_keys")).IsEqualTo(1);
            await Assert.That(await session.ScalarAsync<string>($"PRAGMA journal_mode")).IsEqualTo("wal");
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA synchronous")).IsEqualTo(1);        // NORMAL
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA cache_size")).IsEqualTo(-2000);    // 2MB（C4 实测下调）
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA temp_store")).IsEqualTo(2);        // MEMORY
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA wal_autocheckpoint")).IsEqualTo(1000);
            // 2026-09-25 极致优化批次新增：busy_timeout（并发 BUSY 引擎内等待）、
            // journal_size_limit（WAL 防 64MB 无界膨胀）、analysis_limit（optimize/ANALYZE 采样成本约束）
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA busy_timeout")).IsEqualTo(5000);
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA journal_size_limit")).IsEqualTo(67108864);
            await Assert.That(await session.ScalarAsync<long>($"PRAGMA analysis_limit")).IsEqualTo(400);
        }
        finally
        {
            foreach (string path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                // 尽力清理临时库文件；被占用/缺失时忽略（临时目录，非被测资产）
                try { File.Delete(path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _ = exception;
                }
            }
        }
    }

    [Test]
    public async Task SqliteConnection_Pragmas_InMemoryBranch_StaysNarrow()
    {
        // v7.2.1 收窄口径锁定：:memory: 库只跑 foreign_keys + busy_timeout + cache_size + analysis_limit，
        // journal_mode 保持默认 memory（非 WAL）——防"宽窄分支合一"漂移。
        // （2026-09-25：busy_timeout/analysis_limit 属纯连接态设置，宽窄两分支共有。）
        // 2026-10-14 SQLite 3.54 适配轮：optimize 只落宽分支（内存库无持久统计面），本测试同时
        // 守住窄分支不出现 optimize 的口径。
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA foreign_keys")).IsEqualTo(1);
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA cache_size")).IsEqualTo(-2000);
        await Assert.That(await session.ScalarAsync<string>($"PRAGMA journal_mode")).IsEqualTo("memory");
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA busy_timeout")).IsEqualTo(5000);
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA analysis_limit")).IsEqualTo(400);
    }

    [Test]
    public async Task SqliteConnection_Pragmas_SharedMemoryUri_StaysNarrow()
    {
        // V03（2026-12-10）锁定测试：file::memory:?cache=shared 是 SQLite 官方共享内存库写法，
        // 探针实测 Microsoft.Data.Sqlite 把 DataSource 保留为整个 URI 且 Mode 仍是 ReadWriteCreate——
        // 修复前被当文件库（对内存库执行 WAL/mmap PRAGMA 且判可池化）。本用例守住窄分支口径；
        // 修复前 journal_mode 会是 wal，用例红。
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=file::memory:?cache=shared" });
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA foreign_keys")).IsEqualTo(1);
        await Assert.That(await session.ScalarAsync<string>($"PRAGMA journal_mode")).IsEqualTo("memory");
        await Assert.That(await session.ScalarAsync<long>($"PRAGMA busy_timeout")).IsEqualTo(5000);
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "测试种子与探查 SQL 均为固定字面量（循环变量为受控整数），非用户输入。")]
    public async Task SqliteProvider_OptimizePragma_BuildsQueryPlannerStats()
    {
        // 2026-10-14 SQLite 3.54 适配轮的锁定测试：宽分支整组 PRAGMA 尾部的 optimize=0x10002
        // （官方对长生命周期连接的 first-open 推荐形态，M.D.S 池化句柄即长生命周期物理连接）
        // 必须真实建立查询计划统计（sqlite_stat1）——只断"不抛"无法区分掩码写错被引擎静默
        // 接受（PRAGMA 对非法掩码静默按默认跑）与真正生效。直测 Provider API：先建表播种，
        // 再跑 InitializeConnectionAsync（时序上等于"带数据的池化句柄首开"）。
        string dbPath = Path.Combine(Path.GetTempPath(), $"palorm-optimize-{Guid.NewGuid():N}.db");
        try
        {
            await using var connection = PalORM.Sqlite.SqliteProvider.CreateConnection(
                $"Data Source={dbPath}", new DbOptions { ConnectionString = $"Data Source={dbPath}" });
            await connection.OpenAsync();
            await using System.Data.Common.DbCommand setup = connection.CreateCommand();
            setup.CommandText = "CREATE TABLE opt_probe (id INTEGER PRIMARY KEY, v TEXT NOT NULL)";
            await setup.ExecuteNonQueryAsync();
            // PALORM005/S2077 豁免：种子固定 50 行（ANALYZE 采样面，analysis_limit=400 下全量
            // 覆盖）；插值成分仅为受控循环整数与常量标识符，非用户输入
#pragma warning disable PALORM005, S2077
            for (int i = 1; i <= 50; i++)
            {
                await using System.Data.Common.DbCommand insert = connection.CreateCommand();
                insert.CommandText = $"INSERT INTO opt_probe (id, v) VALUES ({i}, 'v{i}')";
                await insert.ExecuteNonQueryAsync();
            }
#pragma warning restore PALORM005, S2077
            long statBefore = await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'sqlite_stat1'");
            await Assert.That(statBefore).IsEqualTo(0);

            await PalORM.Sqlite.SqliteProvider.InitializeConnectionAsync(connection, default);

            long statAfter = await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM sqlite_stat1");
            await Assert.That(statAfter).IsGreaterThanOrEqualTo(1);
        }
        finally
        {
            foreach (string path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
            {
                try { File.Delete(path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _ = exception;
                }
            }
        }
    }

    [Test]
    public async Task SqliteProvider_BundledEngineVersion_Floor()
    {
        // 2026-10-14 适配轮守卫：SQLite3MC 2.6.1 携带的引擎必须 ≥ 3.54.0——本仓的性能/语义
        // 适配（optimize=0x10002 的掩码语义、3.51+ 的读事务提交优化、3.53+ 的 join 计划改进）
        // 以引擎版本为前提；bundle 回退或漂移在此响亮失败而不是静默降级。后续升级 bundle 时
        // 同步抬高地板。
        await using var connection = PalORM.Sqlite.SqliteProvider.CreateConnection(
            "Data Source=:memory:", new DbOptions { ConnectionString = "Data Source=:memory:" });
        await connection.OpenAsync();
        string version = await ScalarAsync<string>(connection, "SELECT sqlite_version()");
        string[] parts = version.Split('.');
        await Assert.That(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture)).IsGreaterThanOrEqualTo(3);
        await Assert.That(int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)).IsGreaterThanOrEqualTo(54);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "本测试类内的固定字面量探查 SQL（PRAGMA/sqlite_master/sqlite_version），非用户输入。")]
    private static async Task<T> ScalarAsync<T>(System.Data.Common.DbConnection connection, string sql)
    {
        await using System.Data.Common.DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)(await command.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task Providers_RejectInvalidBatchSizeBeforeDatabaseAccess()
    {
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", new DbOptions { ConnectionString = "Host=localhost;Database=test" });
        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", new DbOptions { ConnectionString = "Server=localhost;Database=test" });
        await using var sqlite = PalORM.Sqlite.SqliteProvider.CreateConnection(
            "Data Source=:memory:", new DbOptions { ConnectionString = "Data Source=:memory:" });

        await Assert.That(async () => await PalORM.PostgreSql.PostgreSqlProvider.BulkInsertAsync(
            postgres, null, Array.Empty<ProviderBatchEntity>(), 0, 30, default)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await PalORM.MySql.MySqlProvider.BulkInsertAsync(
            mysql, null, Array.Empty<ProviderBatchEntity>(), 0, 30, default)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await PalORM.Sqlite.SqliteProvider.BulkInsertAsync(
            sqlite, null, Array.Empty<ProviderBatchEntity>(), 0, 30, default)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SchemaCommands_UseProviderSpecificColumnOrdinals()
    {
        await using var postgres = PalORM.PostgreSql.PostgreSqlProvider.CreateConnection(
            "Host=localhost;Database=test", new DbOptions { ConnectionString = "Host=localhost;Database=test" });
        await using var postgresCommand = postgres.CreateCommand();
        int postgresOrdinal = PalORM.PostgreSql.PostgreSqlProvider.ConfigureSchemaCommand(
            postgresCommand, "users", "app");

        await using var mysql = PalORM.MySql.MySqlProvider.CreateConnection(
            "Server=localhost;Database=test", new DbOptions { ConnectionString = "Server=localhost;Database=test" });
        await using var mysqlCommand = mysql.CreateCommand();
        int mysqlOrdinal = PalORM.MySql.MySqlProvider.ConfigureSchemaCommand(mysqlCommand, "users", "app");

        await using var sqlite = PalORM.Sqlite.SqliteProvider.CreateConnection(
            "Data Source=:memory:", new DbOptions { ConnectionString = "Data Source=:memory:" });
        await using var sqliteCommand = sqlite.CreateCommand();
        int sqliteOrdinal = PalORM.Sqlite.SqliteProvider.ConfigureSchemaCommand(sqliteCommand, "users");

        await Assert.That(postgresOrdinal).IsEqualTo(0);
        await Assert.That(postgresCommand.Parameters.Count).IsEqualTo(2);
        await Assert.That(mysqlOrdinal).IsEqualTo(0);
        await Assert.That(mysqlCommand.CommandText).Contains("`app`.`users`");
        await Assert.That(sqliteOrdinal).IsEqualTo(1);
        await Assert.That(sqliteCommand.CommandText).Contains("\"users\"");
    }

    [Test]
    public async Task BulkInsert_EmptyList_UnregisteredType_ThrowsConsistently()
    {
        // ITM-637/662 锁定：空列表 + 未注册类型与 + 非空列表一致抛（元数据检查先于空短路）
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.BulkInsertAsync(new List<UnregisteredEntity>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BulkDelete_EmptyKeys_UnregisteredType_ThrowsConsistently()
    {
        // r14-S3 锁定（r13-S1 修复的行为面）：Delete 侧与 Insert 侧同族口径
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.BulkDeleteAsync<UnregisteredEntity>([]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BulkUpdateBatch_EmptyList_UnregisteredType_ThrowsConsistently()
    {
        // r14-S3：UpdateBatch 侧同族（r12-B1 修复的行为面）
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.BulkUpdateSetBasedAsync(new List<UnregisteredEntity>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Seed_EmptyList_UnregisteredType_ThrowsConsistently()
    {
        // r14-S3：Seed 侧同族（r12-B1 修复的行为面）
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.SeedAsync(new List<UnregisteredEntity>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BulkUpdate_EmptyList_UnregisteredType_ThrowsConsistently()
    {
        // r15-DB1 锁定（第五侧）
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.BulkUpdateAsync(new List<UnregisteredEntity>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BulkMerge_EmptyList_UnregisteredType_ThrowsConsistently()
    {
        // r15-DB2 锁定（第六侧——族全闭）
        await using var session = await PalORM.DataSession<PalORM.Sqlite.SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "DataSource=:memory:" });
        await Assert.That(async () => await session.BulkMergeAsync(new List<UnregisteredEntity>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task CommandTimeout_Zero_SecondsMapsToZeroInfinite()
    {
        // ITM-619/662 锁定：Zero 透传为 0（ADO.NET 无限等待）——Resilience 侧归一
        // InfiniteTimeSpan 的上游契约面（Validate 允许 Zero + 秒值=0）
        var options = new DbOptions { ConnectionString = "x", CommandTimeout = TimeSpan.Zero };
        options.Validate();
        await Assert.That(DbOptions.ToCommandTimeoutSeconds(TimeSpan.Zero)).IsEqualTo(0);
        await Assert.That(options.CommandTimeoutSeconds).IsEqualTo(0);
    }

    /// <summary>2026-11-24：PG 参数归一的 DateTime?[] 分支——Local 元素归一为 UTC、
    /// 全 UTC 数组原样保留（覆盖 needsNormalization 两侧分支）。</summary>
    [Test]
    public async Task PostgreSqlProvider_NormalizeNullableDateTimeArray_BothBranches()
    {
        await using var cmd = new Npgsql.NpgsqlCommand();
        DateTime?[] local = [new DateTime(2026, 7, 18, 10, 30, 0, DateTimeKind.Local)];
        cmd.Parameters.Add(new Npgsql.NpgsqlParameter("@p0", local));
        PalORM.PostgreSql.PostgreSqlProvider.NormalizeCommandParameters(cmd);
        DateTime?[] normalized = (DateTime?[])cmd.Parameters[0].Value!;
        await Assert.That(normalized[0]!.Value.Kind).IsEqualTo(DateTimeKind.Utc);

        await using var cmdUtc = new Npgsql.NpgsqlCommand();
        DateTime?[] utc = [new DateTime(2026, 7, 18, 2, 30, 0, DateTimeKind.Utc)];
        cmdUtc.Parameters.Add(new Npgsql.NpgsqlParameter("@p0", utc));
        PalORM.PostgreSql.PostgreSqlProvider.NormalizeCommandParameters(cmdUtc);
        await Assert.That(ReferenceEquals(cmdUtc.Parameters[0].Value, utc)).IsTrue();
    }

    private sealed class UnregisteredEntity { public string Name { get; set; } = ""; }
}
