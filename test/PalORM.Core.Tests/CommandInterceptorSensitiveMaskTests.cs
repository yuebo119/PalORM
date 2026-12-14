using Microsoft.Extensions.Logging;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-2/P1-7（2026-12-06）：命令级敏感参数掩码与拦截器所有权。
/// <para><b>T5-T9</b>：builder 写路径的 <c>[SensitiveData]</c> 列掩码经
/// <c>IQuerySessionResilience</c> 进入 <see cref="CommandContext.SensitiveParameterMasks"/>——
/// 全路径命令审计（含一次影响多行的 SET 更新）在 <c>logParameters: true</c> 下必须输出掩码，
/// 明文不得进入日志参数面。</para>
/// <para><b>T24</b>：所有权规则——<c>DbOptions.*Interceptors</c> 归调用方，会话从不 Dispose；
/// <c>Add*Interceptor</c> 加项归会话，池化与非池化都在会话释放时 Dispose。</para></summary>
public sealed class CommandInterceptorSensitiveMaskTests
{
    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    /// <summary>捕获内核事件的最小拦截器：记录掩码表与参数值快照。</summary>
    private sealed class CapturingCommandInterceptor : ICommandInterceptor
    {
        public readonly List<CommandKind> Kinds = [];
        public readonly List<IReadOnlyDictionary<string, string>?> MaskTables = [];
        public readonly List<List<(string Name, object? Value)>> ParameterSnapshots = [];

        public void OnExecuting(in CommandContext context)
        {
            Kinds.Add(context.Kind);
            MaskTables.Add(context.SensitiveParameterMasks);
            var snapshot = new List<(string, object?)>();
            for (int i = 0; i < context.Parameters.Count; i++)
                snapshot.Add((context.Parameters[i].ParameterName, context.Parameters[i].Value));
            ParameterSnapshots.Add(snapshot);
        }

        public void OnExecuted(in CommandContext context, in CommandResult result) { }
        public void OnFailed(in CommandContext context, Exception exception) { }
    }

    private static async Task<DataSession<SqliteProvider>> CreateAsync(
        ILogger? auditLogger = null, params ICommandInterceptor[] sessionInterceptors)
    {
        var options = new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            CommandInterceptors = auditLogger is null
                ? null
                : [new AuditCommandInterceptor(auditLogger, logParameters: true)],
        };
        var session = await DataSession<SqliteProvider>.CreateAsync(options);
        await session.ExecuteAsync(
            $"CREATE TABLE masking_e2e (id INTEGER PRIMARY KEY, name TEXT NOT NULL, secret_value TEXT NOT NULL)");
        await session.InsertAsync(new MaskingE2EEntity { Name = "a", SensitiveValue = "seed-a" });
        await session.InsertAsync(new MaskingE2EEntity { Name = "b", SensitiveValue = "seed-b" });
        foreach (ICommandInterceptor interceptor in sessionInterceptors)
            session.AddCommandInterceptor(interceptor);
        return session;
    }

    [Test]
    public async Task MultiRowSetUpdate_SensitiveColumn_CommandAuditLogsMaskNotPlaintext()
    {
        // T8 + T9：一次影响多行的 SET 更新（批量更新语义）走内核 → AuditCommandInterceptor
        // 必须拿到掩码表并以掩码替代原值。
        var logger = new RecordingLogger();
        await using DataSession<SqliteProvider> session = await CreateAsync(logger);

        int affected = await session.From<MaskingE2EEntity>()
            .Set(e => e.SensitiveValue, "multi-row-secret")
            .Where($"id > {0L}")
            .ExecuteUpdateAsync();

        await Assert.That(affected).IsEqualTo(2);
        string audit = string.Join("\n", logger.Messages);
        await Assert.That(audit.Contains("***MASKED***", StringComparison.Ordinal)).IsTrue()
            .Because("命令级审计必须经掩码表脱敏（P1-2 的核心缺口）");
        await Assert.That(audit.Contains("multi-row-secret", StringComparison.Ordinal)).IsFalse()
            .Because("敏感 SET 值绝不得进入命令审计日志");
        // 值本身已写入数据库（脱敏只影响日志）
        MaskingE2EEntity? reloaded = await session.GetAsync<MaskingE2EEntity>(1L);
        await Assert.That(reloaded!.SensitiveValue).IsEqualTo("multi-row-secret");
    }

    [Test]
    public async Task BuilderWrite_CommandContextCarriesSensitiveMaskTable()
    {
        // T7：内核收到的 CommandContext 携带非 null 掩码表，且键为参数名。
        var capture = new CapturingCommandInterceptor();
        await using DataSession<SqliteProvider> session = await CreateAsync(auditLogger: null, capture);

        await session.From<MaskingE2EEntity>()
            .Set(e => e.SensitiveValue, "masked-input")
            .Where($"id = {1L}")
            .ExecuteUpdateAsync();

        int updateIndex = capture.Kinds.IndexOf(CommandKind.Update);
        await Assert.That(updateIndex).IsGreaterThanOrEqualTo(0);
        IReadOnlyDictionary<string, string>? masks = capture.MaskTables[updateIndex];
        await Assert.That(masks is not null).IsTrue()
            .Because("Set([SensitiveData] 列) 必须经内核 context 传掩码表");
        await Assert.That(masks!.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(masks.Values.Contains("***MASKED***")).IsTrue();
    }

    [Test]
    public async Task BuilderWrite_NormalColumn_LeavesMaskTableNull()
    {
        // 对照：非敏感列 SET 不产生掩码表（零分配路径保持）。
        var capture = new CapturingCommandInterceptor();
        await using DataSession<SqliteProvider> session = await CreateAsync(auditLogger: null, capture);

        await session.From<MaskingE2EEntity>()
            .Set(e => e.Name, "renamed")
            .Where($"id = {1L}")
            .ExecuteUpdateAsync();

        int updateIndex = capture.Kinds.IndexOf(CommandKind.Update);
        await Assert.That(updateIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(capture.MaskTables[updateIndex] is null).IsTrue();
    }

    /// <summary>Q02（2026-12-12 全量重读审计缺陷 Q2）：敏感列掩码登记下沉到 CreateBinding——
    /// 按 <c>[SensitiveData]</c> 列做 IN 过滤时，每个值参数都必须进掩码表（原实现只覆盖 SET）。</summary>
    [Test]
    public async Task BuilderRead_WhereInOnSensitiveColumn_RegistersMaskForEveryValue()
    {
        var capture = new CapturingCommandInterceptor();
        await using DataSession<SqliteProvider> session = await CreateAsync(auditLogger: null, capture);

        _ = await session.From<MaskingE2EEntity>()
            .WhereIn(e => e.SensitiveValue, ["seed-a", "seed-b"])
            .ToListAsync();

        int selectIndex = capture.Kinds.LastIndexOf(CommandKind.Select);
        await Assert.That(selectIndex).IsGreaterThanOrEqualTo(0);
        IReadOnlyDictionary<string, string>? masks = capture.MaskTables[selectIndex];
        await Assert.That(masks is not null).IsTrue()
            .Because("按 [SensitiveData] 列做 IN 过滤时参数必须登记掩码（Q02）");
        await Assert.That(masks!.Count).IsEqualTo(2);
        await Assert.That(masks.Values.All(static mask => mask == "***MASKED***")).IsTrue();
    }

    /// <summary>Q02：keyset 续页的 WHERE 比较参数（orderBy 为敏感列时）同样登记掩码。</summary>
    [Test]
    public async Task BuilderRead_KeysetPaginationOnSensitiveColumn_RegistersMaskForCursor()
    {
        var capture = new CapturingCommandInterceptor();
        await using DataSession<SqliteProvider> session = await CreateAsync(auditLogger: null, capture);

        _ = await session.From<MaskingE2EEntity>()
            .ToPageAsync(10, e => e.SensitiveValue, lastValue: "seed-b", descending: false);

        bool anyMasked = capture.MaskTables.Any(static table =>
            table is not null && table.Values.Any(static mask => mask == "***MASKED***"));
        await Assert.That(anyMasked).IsTrue()
            .Because("keyset 续页的 WHERE 比较参数必须登记敏感列掩码（Q02）");
    }

    private sealed class TrackedInterceptor : ICommandInterceptor, IDisposable
    {
        public bool Disposed;
        public void OnExecuting(in CommandContext context) { }
        public void OnExecuted(in CommandContext context, in CommandResult result) { }
        public void OnFailed(in CommandContext context, Exception exception) { }
        public void Dispose() => Disposed = true;
    }

    private sealed class TrackedQueryInterceptor : IQueryInterceptor, IDisposable
    {
        public bool Disposed;
        public void OnBefore(QueryContext context) { }
        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount) { }
        public void OnError(QueryContext context, Exception exception) { }
        public void Dispose() => Disposed = true;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "被跟踪的拦截器由会话持有并在 DisposeAsync 中按所有权规则释放或刻意不释放；"
            + "本测试断言的就是「谁负责释放」，引用存活到会话释放之后。")]
    [Test]
    public async Task NonPooledSession_DisposesAddedInterceptors_ButNotOptionsInterceptors()
    {
        // T24：非池化会话——Add* 加项归会话（必须释放）；DbOptions.* 归调用方（不得释放）。
        var optionsCommand = new TrackedInterceptor();
        var optionsQuery = new TrackedQueryInterceptor();
        var addedCommand = new TrackedInterceptor();
        var addedQuery = new TrackedQueryInterceptor();
        var options = new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            CommandInterceptors = [optionsCommand],
            Interceptors = [optionsQuery],
        };
        DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(options);
        session.AddCommandInterceptor(addedCommand);
        session.AddInterceptor(addedQuery);

        await session.DisposeAsync();

        await Assert.That(addedCommand.Disposed).IsTrue().Because("AddCommandInterceptor 加项归会话");
        await Assert.That(addedQuery.Disposed).IsTrue().Because("AddInterceptor 加项归会话");
        await Assert.That(optionsCommand.Disposed).IsFalse()
            .Because("DbOptions.CommandInterceptors 归调用方，会话从不 Dispose");
        await Assert.That(optionsQuery.Disposed).IsFalse()
            .Because("DbOptions.Interceptors 归调用方（原非池化路径会误释放，P1-7 对齐）");
    }
}
