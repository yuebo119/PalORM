using System.Data.Common;

namespace PalORM;

public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    /// <summary>创建编译查询计划（M3，2026-10-31 极致性能轮）——同形状、稳定参数类型的重复查询
    /// 用计划把 SQL 构建、形状哈希与参数对象创建从每调用一次降为每计划一次。
    /// <para><b>SQL 契约</b>：逐字执行，默认过滤（软删/租户）不适用（与 QueryAsync 同口径）；
    /// 多租户/软删场景请在 SQL 中自行携带条件。<paramref name="parameterNames"/> 按位置绑定，
    /// 名称须与 SQL 占位符一致且以 '@' 开头。计划是会话级对象（命令绑定主连接），
    /// 须在会话释放前 Dispose。</para></summary>
    /// <remarks>
    /// <para><b>本入口接受调用方提供的 SQL 文本，不转义、不参数化</b>：<paramref name="sql"/> 逐字进入驱动。</para>
    /// <para><b>调用方责任</b>：只传可信来源或白名单校验后的值；用户输入必须走参数化路径
    /// （<paramref name="parameterNames"/> 配合 `@pN` 占位符）；控制字符不在本入口的运行时防线内。</para>
    /// <para><b>安全替代</b>：列名与排序方向用枚举映射，表名用白名单，值一律参数化。</para>
    /// </remarks>
    public CompiledQuery<T, TProvider> Compile<T>(string sql, params string[] parameterNames)
        where T : class, new()
    {
        var plan = new CompiledQuery<T, TProvider>(this, sql, parameterNames);
        RegisterCompiledQuery(plan);
        return plan;
    }

    // ── F08（2026-12-09，P1-06）：计划清册与释放兜底 ─────────────────────
    // 计划不被会话自动释放是文档契约（调用方须在会话释放前 Dispose）；但调用方遗忘时，
    // 会话真实释放必须兜底清理——否则计划的命令/参数随会话死亡泄漏。
    // 池化归还<b>不</b>清理（计划跨租期复用是池化收益：命令按连接引用一致性自行重建）。
    private readonly Lock _compiledQueryLock = new();
    private List<ISessionCompiledQuery>? _compiledQueries;

    private void RegisterCompiledQuery(ISessionCompiledQuery query)
    {
        lock (_compiledQueryLock)
            (_compiledQueries ??= []).Add(query);
    }

    internal void UnregisterCompiledQuery(ISessionCompiledQuery query)
    {
        lock (_compiledQueryLock)
            _compiledQueries?.Remove(query);
    }

    /// <summary>会话真实释放前的兜底清理——逐个释放未 Dispose 的计划。
    /// 快照后锁外释放（计划的会话兜底释放面会回注销，不可持锁重入）。首个异常返回给调用方
    /// 按主异常保留约定挂链。</summary>
    internal ValueTask<Exception?> DisposeLeakedCompiledQueriesAsync()
    {
        ISessionCompiledQuery[] leaked;
        lock (_compiledQueryLock)
        {
            if (_compiledQueries is not { Count: > 0 })
                return new ValueTask<Exception?>((Exception?)null);
            leaked = [.. _compiledQueries];
            _compiledQueries.Clear();
        }
        Exception? primary = null;
        foreach (ISessionCompiledQuery query in leaked)
        {
            try { query.DisposeFromSession(); }
            catch (Exception exception) { primary ??= exception; }
        }
        return new ValueTask<Exception?>(primary);
    }

    /// <summary>F08：编译计划 Dispose 的配置门禁——与并发 ExecuteAsync 互斥（计划命令在飞行中
    /// 被释放会产 ObjectDisposedException 或未定义行为；门禁把误用变成明确的
    /// "active database operation" 失败）。</summary>
    internal SessionOperationState.SessionOperationLease EnterConfigGate() => _operationState.EnterConfigGate();

    /// <summary>计划命令（主连接；不进入直查复用槽——计划自己持有命令）。</summary>
    internal DbCommand CreateCompiledCommand() => CreateCommand();

    internal DbTransaction? CompiledTransaction => GetActiveTransaction();

    internal int CompiledTimeoutSeconds => _commandTimeoutSeconds;

    internal bool CompiledSyncRowRead => PreferSynchronousRowRead;

    internal int CompiledCapacity<T>() where T : class => GetMaterializedCapacity<T>();

    /// <summary>R1（2026-12-15）：编译计划首行列序校验开关（与直查族共享同一 DbOptions）。</summary>
    internal bool CompiledValidateColumnOrder => _options.ValidateQueryColumnOrder;

    /// <summary>A-05（7.9.0）：编译计划按列名映射开关。</summary>
    internal bool CompiledMapQueryColumnsByName => _options.MapQueryColumnsByName;

    /// <summary>当前是否处于并行读作用域——编译计划的并发守卫（契约 ⑤，2026-11-24）。</summary>
    internal bool CompiledParallelReadsActive => _operationState.ParallelReadsEnabled;

    internal void CompiledRecordCount<T>(int count) where T : class => RecordMaterializedCount<T>(count);
}
