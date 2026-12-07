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
        => new(this, sql, parameterNames);

    /// <summary>计划命令（主连接；不进入直查复用槽——计划自己持有命令）。</summary>
    internal DbCommand CreateCompiledCommand() => CreateCommand();

    internal DbTransaction? CompiledTransaction => GetActiveTransaction();

    internal int CompiledTimeoutSeconds => _commandTimeoutSeconds;

    internal bool CompiledSyncRowRead => PreferSynchronousRowRead;

    internal int CompiledCapacity<T>() where T : class, new() => GetMaterializedCapacity<T>();

    /// <summary>当前是否处于并行读作用域——编译计划的并发守卫（契约 ⑤，2026-11-24）。</summary>
    internal bool CompiledParallelReadsActive => _operationState.ParallelReadsEnabled;

    internal void CompiledRecordCount<T>(int count) where T : class, new() => RecordMaterializedCount<T>(count);
}
