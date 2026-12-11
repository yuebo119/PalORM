using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>M2（2026-12-10）：<see cref="QueryBuilderExtensions.ResilienceContext.Resolve"/>
/// 四级解析链的来源顺序锁定——已有执行器 → 代际一致复用会话执行器 → options 快照新建
/// → 回退会话执行器。反向验证：交换第 2、3 级顺序，代际一致用例与快照用例必须变红。
/// 语义分量：错误顺序会让「From 之后 With* 重建 builder」的快照语义失效（改配置影响既有 builder）。</summary>
public sealed class ResilienceContextTests
{
    [Test]
    public async Task Resolve_ExistingExecutor_WinsOverEverything()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var existing = new ResilienceExecutor(
            SnapshotOptions(1), static _ => false, typeof(SqliteProvider));
        var context = new QueryBuilderExtensions.ResilienceContext(
            Configured: true, DirectFirst: false,
            Existing: existing, Session: session, Generation: GenerationOf(session) + 1,
            OptionsSnapshot: SnapshotOptions(2), IsTransient: static _ => true,
            ProviderType: typeof(SqliteProvider));

        await Assert.That(ReferenceEquals(context.Resolve(), existing)).IsTrue();
    }

    [Test]
    public async Task Resolve_SameGeneration_SharesSessionExecutor()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var context = new QueryBuilderExtensions.ResilienceContext(
            Configured: true, DirectFirst: false,
            Existing: null, Session: session, Generation: GenerationOf(session),
            OptionsSnapshot: SnapshotOptions(3), IsTransient: static _ => true,
            ProviderType: typeof(SqliteProvider));

        // 代际一致优先于 options 快照——返回会话执行器本身（同一引用）
        await Assert.That(ReferenceEquals(context.Resolve(), SessionExecutor(session))).IsTrue();
    }

    [Test]
    public async Task Resolve_StaleGenerationWithSnapshot_BuildsNewExecutorNotSessionOne()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var context = new QueryBuilderExtensions.ResilienceContext(
            Configured: true, DirectFirst: false,
            Existing: null, Session: session, Generation: GenerationOf(session) + 1,
            OptionsSnapshot: SnapshotOptions(2),
            IsTransient: static _ => true,
            ProviderType: typeof(SqliteProvider));

        ResilienceExecutor resolved = context.Resolve();
        await Assert.That(ReferenceEquals(resolved, SessionExecutor(session))).IsFalse();
        // 快照的 IsTransient 被采用（会话执行器用的是自己的判定）
        await Assert.That(context.IsTransientException(new InvalidOperationException())).IsTrue();
    }

    [Test]
    public async Task Resolve_StaleGenerationWithoutSnapshot_FallsBackToSessionExecutor()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        var context = new QueryBuilderExtensions.ResilienceContext(
            Configured: true, DirectFirst: false,
            Existing: null, Session: session, Generation: GenerationOf(session) + 1,
            OptionsSnapshot: null, IsTransient: null, ProviderType: null);

        await Assert.That(ReferenceEquals(context.Resolve(), SessionExecutor(session))).IsTrue();
    }

    private static DbOptions SnapshotOptions(int maxRetries)
        => new() { ConnectionString = "Data Source=:memory:", MaxRetries = maxRetries };

    private static int GenerationOf(DataSession<SqliteProvider> session)
        => ((IQuerySessionResilience)session).ResilienceGeneration;

    private static ResilienceExecutor SessionExecutor(DataSession<SqliteProvider> session)
        => ((IQuerySessionResilience)session).GetResilienceExecutor();

    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=res_ctx_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
        });
}
