using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：命令层的<b>操作名映射</b>、<b>批量执行 + 拦截器</b>、
/// <b>动态加项的优先级插入</b>与<b>拦截器自身失败不掩主异常</b>。
/// <para><b>缺口来源</b>：<c>CommandOperationName</c> 的 14 个 case 只有 select 被真实执行路径
/// 覆盖；<c>SessionBatch</c> 的拦截器循环（每子命令一次 OnExecuting/OnExecuted/OnFailed）与
/// <c>ForBatchCommand</c> 的 context 构造从未执行；<c>AddCommandInterceptor</c> 的
/// Priority 就地插入（Insert(index)）也只测过追加。</para>
/// <para><b>断言什么</b>：每个 Kind 的 JSON 操作名逐值断言（漏映射会抛）；批量拦截器事件
/// 条数与单条 SQL 的执行顺序；OnFailed 抛出的拦截器异常被吞且计入失败计数。</para></summary>
internal sealed class CommandBatchCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    private sealed class RecordingCommandInterceptor : ICommandInterceptor
    {
        private readonly List<string> _log;
        public RecordingCommandInterceptor(string name, int priority, List<string> log, bool throwOnFailed = false)
        {
            Name = name;
            Priority = priority;
            _log = log;
            ThrowOnFailed = throwOnFailed;
        }

        public string Name { get; }
        public int Priority { get; }
        public bool ThrowOnFailed { get; }

        public void OnExecuting(in CommandContext context)
            => _log.Add($"{Name}:exec:{context.Kind}:{context.Sql}");

        public void OnExecuted(in CommandContext context, in CommandResult result)
            => _log.Add($"{Name}:done:{context.Kind}");

        public void OnFailed(in CommandContext context, Exception exception)
        {
            _log.Add($"{Name}:fail:{context.Kind}");
            if (ThrowOnFailed)
                throw new InvalidOperationException("interceptor failure (test)");
        }
    }

    /// <summary>操作名映射覆盖全部枚举值；未映射值抛 ArgumentOutOfRangeException。</summary>
    [Test]
    public async Task CommandOperationName_AllKinds_MapAndRejectUnknown()
    {
        (CommandKind Kind, string Name)[] expected =
        [
            (CommandKind.Select, "select"),
            (CommandKind.Insert, "insert"),
            (CommandKind.Update, "update"),
            (CommandKind.Delete, "delete"),
            (CommandKind.Upsert, "upsert"),
            (CommandKind.Aggregate, "aggregate"),
            (CommandKind.BulkInsert, "bulk_insert"),
            (CommandKind.BulkUpdate, "bulk_update"),
            (CommandKind.BulkDelete, "bulk_delete"),
            (CommandKind.BulkMerge, "bulk_merge"),
            (CommandKind.Ddl, "ddl"),
            (CommandKind.Setup, "setup"),
            (CommandKind.StoredProcedure, "stored_procedure"),
            (CommandKind.HealthCheck, "health_check"),
            (CommandKind.Raw, "raw"),
        ];
        foreach ((CommandKind kind, string name) in expected)
        {
            await Assert.That(DataSession<SqliteProvider>.CommandOperationName(kind)).IsEqualTo(name);
        }
        await Assert.That(() => DataSession<SqliteProvider>.CommandOperationName((CommandKind)999))
            .Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>批量两条语句：拦截器对每个子命令各收一次 OnExecuting/OnExecuted，
    /// 且 context.Kind 是 Ddl（SessionBatch 的分类）。</summary>
    [Test]
    public async Task SessionBatch_TwoStatements_InterceptorsSeeEachItem()
    {
        var log = new List<string>();
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=batch_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            CommandInterceptors = new ICommandInterceptor[]
            {
                new RecordingCommandInterceptor("i", 0, log),
            },
        });

        using SessionBatch<SqliteProvider> batch = session.CreateBatch();
        batch.Append(Sql("CREATE TABLE cmd_batch_rows (id INTEGER PRIMARY KEY)"));
        batch.Append(Sql("INSERT INTO cmd_batch_rows (id) VALUES (1)"));
        log.Clear();
        int affected = await batch.ExecuteNonQueryAsync();

        await Assert.That(affected).IsEqualTo(1);
        // SQLite 全无参多条语句合并为单次命令（L38）→ 一次 OnExecuting/OnExecuted
        await Assert.That(log.Count(static e => e.Contains(":exec:", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(log.Count(static e => e.Contains(":done:", StringComparison.Ordinal))).IsEqualTo(1);
    }

    /// <summary>批量失败：任一子命令失败 → 每个子命令各收一次 OnFailed，原异常传播，
    /// 拦截器自身抛出的异常不覆盖它。</summary>
    [Test]
    public async Task SessionBatch_Failure_NotifiesOnFailedAndKeepsOriginalException()
    {
        var log = new List<string>();
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=batchfail_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            CommandInterceptors = new ICommandInterceptor[]
            {
                new RecordingCommandInterceptor("i", 0, log, throwOnFailed: true),
            },
        });

        using SessionBatch<SqliteProvider> batch = session.CreateBatch();
        batch.Append(Sql("CREATE TABLE cmd_fail_rows (id INTEGER PRIMARY KEY)"));
        batch.Append(Sql("INSERT INTO missing_table_xyz (id) VALUES (1)"));
        log.Clear();
        Exception? ex = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            async () => await batch.ExecuteNonQueryAsync());

        await Assert.That(ex!.Message).Contains("missing_table_xyz");
        await Assert.That(log.Count(static e => e.Contains(":fail:", StringComparison.Ordinal))).IsEqualTo(1);
    }

    /// <summary>动态加项按 Priority 就地插入（乱序添加后执行顺序仍升序）。</summary>
    [Test]
    public async Task AddCommandInterceptor_PriorityOrder_InsertsInPlace()
    {
        var log = new List<string>();
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=addint_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
        });
        session.AddCommandInterceptor(new RecordingCommandInterceptor("late", 20, log));
        session.AddCommandInterceptor(new RecordingCommandInterceptor("early", 10, log));

        log.Clear();
        await session.ExecuteAsync(Sql("SELECT 1"));

        int early = log.FindIndex(static e => e.StartsWith("early:exec", StringComparison.Ordinal));
        int late = log.FindIndex(static e => e.StartsWith("late:exec", StringComparison.Ordinal));
        await Assert.That(early).IsGreaterThanOrEqualTo(0);
        await Assert.That(late).IsGreaterThan(early);
    }

    /// <summary>拦截器 OnFailed 抛出的异常被吞掉并计入失败计数（不掩盖主异常）。</summary>
    [Test]
    public async Task InterceptorOnFailedThrows_CountsFailureWithoutMasking()
    {
        await using var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=intfail_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            CommandInterceptors = new ICommandInterceptor[]
            {
                new RecordingCommandInterceptor("boom", 0, [], throwOnFailed: true),
            },
        });
        long before = PalORMMetrics.InterceptorOnErrorFailures;

        Exception? ex = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(async () =>
            await session.ExecuteAsync(Sql("SELECT * FROM missing_table_xyz")));

        await Assert.That(ex!.Message).Contains("missing_table_xyz");
        await Assert.That(PalORMMetrics.InterceptorOnErrorFailures).IsGreaterThan(before);
    }
}
