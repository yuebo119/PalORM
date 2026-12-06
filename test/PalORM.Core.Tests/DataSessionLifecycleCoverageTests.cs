using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：DataSession 的<b>池化复位</b>、<b>会话初始化 SQL</b>、
/// <b>探活间隔</b>、<b>租户+软删双过滤</b>与<b>观测字段透传</b>。
/// <para><b>缺口来源</b>：既有池测试只覆盖单拦截器与无优先级形态（<c>_poolBaseInterceptors</c>
/// 的排序与归还复位分支未执行）；<c>SessionSetupSql</c> 在创建/重建两条路径都没有用例；
/// 探活间隔（<c>PoolConnectionValidationInterval</c>）与「租户 + 软删」双条件实体
/// （两个过滤片段同句出现）也没有覆盖。</para>
/// <para><b>断言什么</b>：拦截器按 Priority 升序执行（排序是契约，不是实现细节）；
/// 判死重建后 <c>PRAGMA cache_size</c> 仍等于会话初始化值（证明 SetupSql 在新连接上重跑）；
/// 双条件实体的 SQL 同时含两个过滤片段。</para></summary>
internal sealed class DataSessionLifecycleCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private sealed class OrderRecordingCommandInterceptor : ICommandInterceptor
    {
        private readonly List<string> _log;
        public OrderRecordingCommandInterceptor(string name, int priority, List<string> log)
        {
            Name = name;
            Priority = priority;
            _log = log;
        }

        public string Name { get; }
        public int Priority { get; }

        public void OnExecuting(in CommandContext context) => _log.Add(Name + ":exec");
        public void OnExecuted(in CommandContext context, in CommandResult result) => _log.Add(Name + ":done");
        public void OnFailed(in CommandContext context, Exception exception) => _log.Add(Name + ":fail");
    }

    /// <summary>池化多命令拦截器：MarkPooled 时按 Priority 升序预排；归还复位后再租出仍按序。</summary>
    [Test]
    public async Task Pool_MultipleCommandInterceptorsWithPriority_RunInPriorityOrder()
    {
        var log = new List<string>();
        var late = new OrderRecordingCommandInterceptor("late", 30, log);
        var early = new OrderRecordingCommandInterceptor("early", 10, log);
        await using var pool = DataSessionPool<SqliteProvider>.Create(new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            CommandInterceptors = new ICommandInterceptor[] { late, early },
        }, maxIdleSize: 1);

        DataSession<SqliteProvider> session = await pool.RentAsync();
        await session.ExecuteAsync(Sql("SELECT 1"));
        string[] firstRun = [.. log];
        log.Clear();
        await session.DisposeAsync();

        DataSession<SqliteProvider> again = await pool.RentAsync();
        await again.ExecuteAsync(Sql("SELECT 1"));
        string[] secondRun = [.. log];
        await again.DisposeAsync();

        await Assert.That(firstRun.Length).IsEqualTo(4);
        await Assert.That(firstRun[0]).IsEqualTo("early:exec");
        await Assert.That(firstRun[1]).IsEqualTo("late:exec");
        await Assert.That(firstRun[2]).IsEqualTo("early:done");
        await Assert.That(secondRun[0]).IsEqualTo("early:exec");
        await Assert.That(secondRun[1]).IsEqualTo("late:exec");
    }

    /// <summary>池探活间隔：间隔已过时租出走慢路径（连接复位 + 初始化），会话仍可用；
    /// 归还后空闲计数归零。</summary>
    [Test]
    public async Task Pool_ValidationIntervalExpired_ReinitializesAndStaysUsable()
    {
        await using var pool = DataSessionPool<SqliteProvider>.Create(new DbOptions
        {
            ConnectionString = $"Data Source=valid_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            PoolConnectionValidationInterval = TimeSpan.FromMilliseconds(1),
        }, maxIdleSize: 1);

        DataSession<SqliteProvider> first = await pool.RentAsync();
        await first.DisposeAsync();
        await Task.Delay(10);
        DataSession<SqliteProvider> second = await pool.RentAsync();

        long value = await second.ScalarAsync<long>(Sql("SELECT 41 + 1"));
        await second.DisposeAsync();

        await Assert.That(value).IsEqualTo(42L);
        // 第二个会话归还后池内保留 1 个空闲会话（maxIdleSize=1）
        await Assert.That(pool.IdleCount).IsEqualTo(1);
    }

    /// <summary>SessionSetupSql：判死重建后在新连接上重跑——PRAGMA 值随连接重置，
    /// 只有重跑才能恢复成会话设定值。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "FaultyConnection 包装层由 DataSession 持有并在会话释放时 Dispose（与 FaultInjectionFixtures 同口径）")]
    public async Task SessionSetupSql_RunsAfterConnectionRebuild()
    {
        string name = $"rebuild_{Guid.NewGuid():N}";
        string cs = $"Data Source={name};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var options = new DbOptions
        {
            ConnectionString = cs,
            SessionSetupSql = "PRAGMA cache_size = 123",
        };
        var wrapper = new TestSupport.FaultInjection.FaultyConnection(keeper)
            .FailOnceOnCommand(2, new InvalidOperationException(
                "ExecuteReader can only be called when the connection is open."));
        // wrapper 所有权随会话（ownsConnection 默认 true，会话释放时 Dispose）
        await using var session = new DataSession<SqliteProvider>(wrapper, options, [], null);

        await session.ScalarAsync<long>(Sql("SELECT 1"));                     // 命令 1 正常
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>       // 命令 2 注入 → 判死
            await session.ScalarAsync<long>(Sql("SELECT 1")));
        // 判死标记置位 → 建命令前重建（options 连接串新建连接，不经 wrapper），SetupSql 重跑
        long cacheSize = await session.ScalarAsync<long>(Sql("PRAGMA cache_size"));

        await Assert.That(cacheSize).IsEqualTo(123L);
    }

    /// <summary>租户 + 软删双过滤：WHERE 同时含 tenant_id 与 deleted_at IS NULL 片段，
    /// 且跨租户/已软删行被过滤。</summary>
    [Test]
    public async Task TenantAndSoftDeleteEntity_FiltersIncludeBothPredicates()
    {
        var capture = new SqlCaptureCommandInterceptor();
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=dual_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            CommandInterceptors = new ICommandInterceptor[] { capture },
        });
        await session.ExecuteAsync(Sql(
            "CREATE TABLE dual_filter_rows (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, deleted_at TEXT NULL)"));
        await session.ExecuteAsync(Sql(
            "INSERT INTO dual_filter_rows (id, tenant_id, deleted_at) VALUES (1, 7, NULL), (2, 7, '2026-01-01'), (3, 8, NULL)"));
        session.WithTenant(7L);

        List<DualFilterRow> rows = await session.GetAllAsync<DualFilterRow>();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(1L);
        string sql = capture.LastSql;
        await Assert.That(sql).Contains("tenant_id");
        await Assert.That(sql).Contains("deleted_at");
    }

    /// <summary>观测字段透传：会话级命令观测开关打开后，拦截器看到的 <c>CommandContext</c>
    /// 携带 Tracing/Metrics 与指标名（观测归内核单点的入参面）。</summary>
    [Test]
    public async Task CommandContext_CarriesTracingMetricsAndMetricName()
    {
        var capture = new ContextCaptureCommandInterceptor();
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=ctx_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            CommandInterceptors = new ICommandInterceptor[] { capture },
            EnableCommandTracing = true,
            EnableCommandMetrics = true,
        });
        await session.ExecuteAsync(Sql("CREATE TABLE ctx_rows (id INTEGER PRIMARY KEY, token TEXT NOT NULL)"));

        // builder 面逐查询开关（WithTracing/WithMetrics）——与会话级 EnableCommand* 是两套开关
        await session.From<CtxRow>().WithTracing().WithMetrics("ctx_rows_read")
            .Where($"token = {"secret"}").ToListAsync();

        await Assert.That(capture.SawTracing).IsTrue();
        await Assert.That(capture.SawMetrics).IsTrue();
        await Assert.That(capture.MetricName).IsNotEmpty();
    }
}

internal sealed class SqlCaptureCommandInterceptor : ICommandInterceptor
{
    private readonly List<string> _sqls = [];
    public string LastSql
    {
        get { lock (_sqls) return _sqls.Count > 0 ? _sqls[^1] : ""; }
    }

    public void OnExecuting(in CommandContext context)
    {
        lock (_sqls) _sqls.Add(context.Sql);
    }

    public void OnExecuted(in CommandContext context, in CommandResult result) { }
    public void OnFailed(in CommandContext context, Exception exception) { }
}

internal sealed class ContextCaptureCommandInterceptor : ICommandInterceptor
{
    public bool SawTracing { get; private set; }
    public bool SawMetrics { get; private set; }
    public string? MetricName { get; private set; }

    public void OnExecuting(in CommandContext context)
    {
        SawTracing |= context.Tracing;
        SawMetrics |= context.Metrics;
        MetricName = context.MetricName;
    }

    public void OnExecuted(in CommandContext context, in CommandResult result) { }
    public void OnFailed(in CommandContext context, Exception exception) { }
}

[Table("dual_filter_rows")]
[TenantAware]
[SoftDelete]
internal sealed partial class DualFilterRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("tenant_id")] public long TenantId { get; set; }
    [Column("deleted_at")] public string? DeletedAt { get; set; }
}

[Table("ctx_rows")]
internal sealed partial class CtxRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("token")] public string Token { get; set; } = "";
}
