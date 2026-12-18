using System.Data.Common;

namespace PalORM;

/// <summary>数据库 Provider 接口——C# 11 static abstract interface。
/// <para><b>为什么用 static abstract</b>: 编译时分发，零虚调用开销。泛型 DataSession&lt;TProvider&gt; 的每个 Provider
/// 实例在 JIT 编译时独立特化，运行时零分支判断、零接口查找。</para>
/// <para><b>为什么不是 DI 注册</b>: Provider 是编译时常量——一个项目只用一种数据库。DI 容器注册增加启动开销和复杂度。</para>
/// <para><b>扩展方式</b>: Provider 之间零引用、零耦合；但新增 SQL 方言还需同步扩展
/// Core 的 SqlDialect 枚举、CommandSqlByDialect 等按方言展开的类型以及 SourceGen 的
/// SqlGenerationDialect——"实现本接口"只覆盖连接/参数/批量层（ITM-331b 已裁决：
/// 确有第四 Provider 需求时再议，文档已收窄）。</para></summary>
public interface IDbProvider
{
    /// <summary>Provider 名称（PostgreSql / MySql / SQLite）。</summary>
    static abstract string Name { get; }

    /// <summary>SQL 方言标识。</summary>
    static abstract SqlDialect Dialect { get; }

    /// <summary>创建应用连接池配置的数据库连接。</summary>
    static abstract DbConnection CreateConnection(string connectionString, DbOptions options);

    /// <summary>引用单段标识符，并转义 Provider 对应的内部引用符。
    /// <para><b>第三方 Provider 契约（ITM-674）</b>：跨 Provider 共享的缓存键仅含
    /// <c>(Type, SqlDialect)</c>——同一 <see cref="SqlDialect"/> 的不同 Provider 实现
    /// <b>必须</b>产生相同的引用语义（同样的 <see cref="QuoteIdentifier"/> 输出）。
    /// 引用语义不同的变体请使用独立 <see cref="SqlDialect"/> 值或实现私有缓存。</para></summary>
    static abstract string QuoteIdentifier(string identifier);

    /// <summary>分别引用 schema 与表名，避免把点分名称误作单个标识符。
    /// 各 Provider 自行实现——虽然三方言实现高度相似，但 C# static virtual 默认实现
    /// 无法调用同接口的 static abstract 成员（CS8926），故不做默认实现。</summary>
    static abstract string QuoteQualifiedIdentifier(string? schema, string identifier);

    /// <summary>是否支持 RETURNING 子句（PG/SQLite ✅，MySQL ❌）。</summary>
    static abstract bool SupportsReturningClause { get; }

    /// <summary>数据库当前时间表达式，用于软删除等服务端时间写入。</summary>
    static abstract string CurrentTimestampExpression { get; }

    /// <summary>参数占位符生成（@p{N}）。统一格式，三 Provider 共享默认实现。
    /// <para>PG-1（2026-09-26）：改走 <see cref="ParameterNameCache"/> 预建表——原插值形态在
    /// BulkDelete 满批调用一次生成 5000 个新字符串（<c>new string[5000]</c> + 5000 次拼接）；
    /// 缓存形态输出逐字节相同（<c>string.Concat("@p", index)</c>），索引取用零分配。</para></summary>
    static virtual string GetParameterPlaceholder(int index)
        => ParameterNameCache.GetName(index);

    /// <summary>创建 DbParameter。避免 QueryBuilder.Where() 中 CreateCommand() 资源泄漏。</summary>
    static abstract DbParameter CreateParameter(string name, object? value);

    /// <summary>B（7.9.0）：应用 Provider 私有参数类型提示（如 PostgreSQL 的 <c>"jsonb"</c>）。
    /// <para>默认实现抛 <see cref="NotSupportedException"/>——未覆写本钩子的第三方 Provider
    /// 仍可编译并正常使用默认路径，仅调用 <c>SqlParam.WithProviderType</c> 时明确拒绝。
    /// 实现方在参数按 CLR 值类型完成创建与映射之后调用（提示覆盖默认推断）。</para></summary>
    static virtual void ApplyParameterTypeHint(DbParameter parameter, string providerType)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        throw new NotSupportedException(
            $"This provider does not support provider-specific parameter type hints (requested '{providerType}'). " +
            "Use SqlParam.WithDbType for generic DbType hints.");
    }

    /// <summary>OPT-9（2026-12-03）：强类型泛型参数工厂——默认返回 null（由调用方回退
    /// <see cref="CreateParameter(string, object?)"/>），PostgreSQL 等强类型驱动覆写为
    /// <c>new NpgsqlParameter&lt;T&gt;(name, value)</c> 实现零装箱参数创建。</summary>
    static virtual DbParameter? CreateTypedParameter<T>(string name, T value)
        => null;

    /// <summary>OPT-9（2026-12-03）：强类型就地赋值——若驱动参数支持泛型 <c>TypedValue</c> 则零装箱写入，
    /// 否则回退 <see cref="DbParameter.Value"/>。</summary>
    static virtual void SetParameterValue<T>(DbParameter parameter, T value)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        parameter.Value = (object?)value ?? DBNull.Value;
    }

    /// <summary>H11（2026-12-03）：把参数池中的源参数复制到 <see cref="DbBatchCommand"/> 的目标参数，
    /// 允许 Provider 保留扩展类型（如 PG 的 <c>NpgsqlDbType</c>）。默认复制 Name/DbType/Value。</summary>
    static virtual void CopyParameterValue(DbParameter source, DbParameter target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        target.ParameterName = source.ParameterName;
        target.DbType = source.DbType;
        target.Value = source.Value;
    }

    /// <summary>执行前对<b>已绑定</b>参数做方言归一（值级）。默认无操作。
    /// <para><b>为什么需要它</b>：<see cref="CreateParameter"/> 的归一只在「创建参数时值已知」才生效。
    /// 写入路径有两类情形绕过它：①生成 binder 用 <c>cmd.CreateParameter()</c>（驱动工厂）建参后
    /// 再逐个写 <c>Value</c>（单条 Insert/Update/Delete）；②参数池先建对象（值为
    /// <see cref="DBNull"/>），值由 binder 在逐行循环里填（批量 UPDATE/UPSERT）。PostgreSQL 的
    /// DateTime→UTC 归一（ADR-X DEC-4）因此对这两类通路失效，<c>Kind=Local</c> 会被
    /// <c>timestamptz</c> 拒绝并抛 <c>InvalidCastException</c>。</para>
    /// <para>把归一挂到执行叶子，覆盖全部写入口且不依赖生成物新增元数据；重复归一必须幂等。</para></summary>
    static virtual void NormalizeCommandParameters(DbCommand command) { }

    /// <summary>执行前对 <see cref="DbBatch"/> 中<b>单条子命令</b>的已绑定参数做方言归一（值级）。
    /// 默认无操作。
    /// <para><b>为什么需要独立成员</b>：<see cref="DbBatchCommand"/> 不是 <see cref="DbCommand"/>，
    /// 无法传给 <see cref="NormalizeCommandParameters(DbCommand)"/>；而批量路径（<c>SessionBatch</c>、
    /// <c>QueryPipeline</c>、批分页）的参数全部挂在子命令上，外层 batch 无参数集合。缺这一支会让
    /// 批路径成为归一的盲区（与 2026-11-24 发现的 reader/scalar 叶子缺口同族）。</para>
    /// <para><b>与 <see cref="NormalizeCommandParameters(DbCommand)"/> 的关系</b>：两者共用同一份
    /// 值级归一逻辑，Provider 实现应让后者委托前者或共用私有方法，避免两套判据漂移。</para></summary>
    static virtual void NormalizeBatchCommandParameters(DbBatchCommand command) { }

    /// <summary>创建<b>数组</b>参数（2026-10-02，UNNEST 形态用）。
    /// <para><b>元素类型由 <paramref name="values"/> 的运行时元素类型推断</b>——生成物构造的是
    /// 类型化数组（<c>long[]</c>/<c>string[]</c>/…），数组元素类型即参数类型；调用方无需另传
    /// DbType（平行映射会与生成物元素类型构成第二个真源，必然漂移）。调用方保证传类型化数组
    /// 而非 <c>object[]</c>（<c>BuildDeleteKeyArray</c> 的返回即类型化数组）。</para>
    /// <para><b>返回 null 表示该 Provider 或该元素类型不支持数组参数</b>（默认实现恒返回 null）：
    /// 调用方据此回退到既有形态（IN 占位符列表）。MySQL/SQLite 无数组类型，未覆写本默认实现。</para>
    /// <para><b>参数名带 @ 前缀</b>（与 <see cref="CreateParameter"/> 同约定）。</para></summary>
    static virtual DbParameter? CreateArrayParameter(string name, Array values)
        => null;

    /// <summary>按<b>显式元素类型</b>创建数组参数（UNNEST 阶段 B：批量 UPDATE/UPSERT 的每列一数组）。
    /// <para>与 <see cref="CreateArrayParameter"/> 的分工：后者从数组运行时类型推断（单键数组够用），
    /// 本形态由调用方给出元素类型（生成物已静态确定，见 <c>UpdateColumnArrayElementTypes</c>），
    /// 省一次推断且不依赖"数组元素类型一定可被运行时观察到"。</para>
    /// <para>返回 null 表示该 Provider 或该元素类型不支持数组形态，调用方回退 VALUES 形态。
    /// 默认实现恒返回 null（与 <see cref="CreateArrayParameter"/> 同族：非 PG 方言无数组类型）。</para></summary>
    static virtual DbParameter? CreateTypedArrayParameter(string name, Array values, Type elementType)
        => null;

    /// <summary>判断数据库异常是否属于可安全重试的瞬时故障。</summary>
    static virtual bool IsTransient(Exception exception)
        => exception is DbException { IsTransient: true };

    /// <summary>连接被判死的判定（外部终止、socket 断开）。<b>与 <see cref="IsTransient"/> 分开</b>：
    /// 瞬时故障重试原操作即可，连接判死必须先重建物理连接——重试一条注定失败的命令没有意义。
    /// 命中后会话在下次建命令前重建连接，配合 <c>WithRetry()</c> 即为调用方透明的自愈。
    /// 默认只认传输层异常；各 Provider 按自己的驱动异常补全。</summary>
    static virtual bool IsConnectionFailure(Exception exception)
        => exception is IOException or System.Net.Sockets.SocketException;

    /// <summary>连接打开后的<b>同步</b>初始化钩子；默认无操作。
    /// 与 <see cref="InitializeConnectionAsync"/> 内容等价，供「连接判死重建」的同步路径使用
    /// （FLT-4，2026-11-04）：重建发生在建命令之前，无法 await。<b>两处必须同步维护。</b></summary>
    static virtual void InitializeConnection(DbConnection connection) { }

    /// <summary>连接打开后的初始化钩子（如 SQLite 的 PRAGMA 配置）。默认无操作。
    /// 主连接由 DataSession.CreateAsync 在连接打开后、会话可用前调用；
    /// 读路由连接与并行读作用域连接由会话在打开后调用——
    /// 两类连接均经初始化，取消与超时保护对其生效。
    /// <para><b>池化复用</b>：同一物理连接（驱动池化句柄）可被多个会话先后取用。Provider 可记住
    /// "已完整初始化"的物理连接，复用时只重设必须每会话保证的项（SQLite：调优 PRAGMA 每物理连接
    /// 一次，<c>foreign_keys</c> 每次重设）；作废时机见 <see cref="InvalidateConnectionInitialization"/>。</para></summary>
    static virtual Task InitializeConnectionAsync(DbConnection connection, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>会话层即将在连接上执行用户会话 SQL（<see cref="DbOptions.SessionSetupSql"/> /
    /// <see cref="DbOptions.ReadSessionSetupSql"/>）时调用：该物理连接的连接态随后可能被改写
    /// （含部分执行后失败）。记住了"已完整初始化"判定的 Provider 应在此作废该判定，使该物理连接
    /// 下次被取用时 <see cref="InitializeConnectionAsync"/> 走完整路径。默认无操作。</summary>
    static virtual void InvalidateConnectionInitialization(DbConnection connection)
    {
    }

    /// <summary>判断异常是否为唯一约束冲突——调用方无需分别 catch 三驱动的专有异常
    /// （SqliteException 19 / MySqlException 1062 / PostgresException 23505，ITM-314）。默认 false。</summary>
    static virtual bool IsUniqueViolation(Exception exception) => false;

    /// <summary>判断 DDL 异常是否为"架构对象已存在"（迁移幂等兜底）。
    /// 默认 false；无 CREATE INDEX IF NOT EXISTS 语法的方言（MySQL）覆盖为真实判定。</summary>
    static virtual bool IsDuplicateSchemaObject(Exception exception) => false;

    /// <summary>是否实现迁移锁原语（2026-12-10，默认 false）。为 true 时 Core 在迁移 DDL
    /// 前后调用 <see cref="TryAcquireMigrationLockAsync"/> / <see cref="ReleaseMigrationLockAsync"/>。
    /// SQLite 无跨进程锁原语，保持默认 false（迁移事务已持文件写锁）。</summary>
    static virtual bool SupportsMigrationLock => false;

    /// <summary>迁移锁键。默认空串；实现方返回能区分目标库的稳定键。
    /// <para>MySQL 的 <c>GET_LOCK</c> 命名空间是<b>服务器级</b>，不同库必须用不同键，
    /// 否则同实例上的两个库会互相阻塞；PostgreSQL advisory lock 本身库级隔离，键只需恒定。</para>
    /// <para><b>跨版本契约</b>：键格式一旦发布必须保持不可变——不同 PalORM 版本的实例只有
    /// 生成相同键才能互斥；变更格式须启用新前缀并保留旧格式的获取路径，否则滚动发布期间
    /// 新旧实例会同时迁移。</para></summary>
    static virtual string GetMigrationLockKey(DbConnection connection) => string.Empty;

    /// <summary>尝试获取迁移锁（2026-12-10）。返回 false 表示在 <paramref name="timeout"/> 内未获取；
    /// 锁原语自身执行失败应抛驱动异常（由调用方按迁移失败处理）。
    /// <para><b>连接约束</b>：锁由该连接承载，必须在同一连接上调用
    /// <see cref="ReleaseMigrationLockAsync"/>（PG advisory lock 与 MySQL GET_LOCK 均为连接级）。
    /// <paramref name="timeout"/> 为 <see cref="Timeout.InfiniteTimeSpan"/> 时无限等待；
    /// <see cref="TimeSpan.Zero"/> 表示单次非阻塞尝试。</para>
    /// <para><b>事务参数（2026-12-11）</b>：调用方已有活动事务时必须把它挂到锁命令上
    /// （Npgsql 拒绝在事务中执行未挂事务的命令）；锁本身不受事务回滚影响。</para></summary>
    static virtual Task<bool> TryAcquireMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction,
        string lockKey, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(true);

    /// <summary>释放迁移锁（2026-12-10）。连接已断开时允许静默失败（锁随会话释放），
    /// 不得因此覆盖迁移本身抛出的异常。<paramref name="transaction"/> 与获取时保持一致。</summary>
    static virtual Task ReleaseMigrationLockAsync(
        DbConnection connection, DbTransaction? transaction, string lockKey, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>会话层即将在连接上执行<b>可能改写连接态</b>的用户 SQL 时调用
    /// （原生 SQL、存储过程、批量脚本、DDL、<c>GetRawConnection</c>）。
    /// <para>与 <see cref="InvalidateConnectionInitialization"/> 的分工：后者表示"必须重新完整初始化"，
    /// 本钩子表示"连接态不再可信，但只需重设会话级关键项"。SQLite 实现把已初始化句柄标记为脏，
    /// 下一次会话初始化只重设 <c>foreign_keys</c> 而跳过整组 PRAGMA（干净句柄连这一步都跳过）。</para>
    /// <para>默认无操作——网络驱动没有需要复位的连接级会话状态。</para></summary>
    static virtual void MarkConnectionStateUnknown(DbConnection connection)
    {
    }

    /// <summary>2026-10-22 终审 P1-8：池化会话租出且上一租期执行过可能改写连接态的 SQL 时，
    /// 清除连接级会话状态（GUC/角色/会话变量）。默认无操作——SQLite 由
    /// <see cref="InitializeConnectionAsync"/> 的脏标记复位。PG 实现用 RESET ALL; RESET ROLE
    /// （不 deallocate prepared statements）；MySQL 用 COM_RESET_CONNECTION。</summary>
    static virtual Task ResetConnectionStateAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>D01（2026-12-09）：<see cref="ResetConnectionStateAsync"/> 之后驱动客户端的
    /// 预编译语句映射是否仍与服务端语句一致。
    /// <para><b>为什么需要它（P0-01）</b>：MySQL 的 <c>COM_RESET_CONNECTION</c> 释放服务端全部
    /// 语句，但 MySqlConnector 的客户端预编译映射不清——<c>PrepareAsync</c> 被短路，旧
    /// statement id 持续发往服务端（1243）。此时复位路径必须改走"关闭重开连接"使两端同时
    /// 归零。PG 的 RESET ALL 不销毁 prepared statements（与驱动 auto-prepare 缓存一致），
    /// SQLite 的 PRAGMA 复位同样不涉及语句缓存，保持默认 true。</para></summary>
    static virtual bool PreservesPreparedStatementsOnReset => true;

    /// <summary>D02（2026-12-09）：丢弃与该连接关联的驱动连接池。释放路径的会话态复位失败时
    /// 使用——脏物理连接仍在驱动池中会被下一逻辑会话取用，清池使其被销毁（池内其余空闲连接
    /// 一并重建；罕见路径，正确性优先）。默认无操作。</summary>
    static virtual void ClearPool(DbConnection connection) { }

    /// <summary>S07（2026-12-10）：连接态复位策略——租出/释放两条路径的动作单一声明。
    /// 默认 <see cref="SessionResetStrategy.ResetCommand"/>（有 <see cref="ResetConnectionStateAsync"/>
    /// 实现即用）；SQLite 覆写 <see cref="SessionResetStrategy.None"/>（PRAGMA 由句柄登记覆盖）；
    /// MySQL 覆写 <see cref="SessionResetStrategy.CloseAndReopen"/>（复位释放服务端语句而驱动映射不清）。
    /// 与 <see cref="PreservesPreparedStatementsOnReset"/> 的分工见枚举文档（动作 vs 一致性声明）。</summary>
    static virtual SessionResetStrategy SessionResetStrategy => SessionResetStrategy.ResetCommand;

    /// <summary>2026-10-22 终审 P2-2：池化空闲会话租出前的轻量探活。默认无操作；
    /// PG/MySQL 执行 SELECT 1（短命令超时）。失败即抛，池丢弃会话换新。</summary>
    static virtual Task ValidateConnectionAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>复用命令晋升（同形态第 3 次操作）时是否执行一次 <c>PrepareAsync</c>。
    /// <para>MySQL 无自动预编译（文本协议逐次解析），开启后复用槽的长会话/池化会话拿到
    /// 预编译收益；PostgreSQL 由驱动 <c>MaxAutoPrepare</c> 自动完成，无需重复；
    /// SQLite 的语句随命令对象缓存，也无需。默认 false。</para></summary>
    static virtual bool PrepareReusedCommands => false;

    /// <summary>是否支持把多条独立只读查询合并为一次 <see cref="DbBatch"/> 往返
    /// （会话级 <c>CreatePipeline()</c>）。默认 false；PostgreSQL 覆盖为 true。</summary>
    static virtual bool SupportsQueryPipeline => false;

    /// <summary>查询管道单次往返能承载的最大语句数。默认 0 = 不支持；Provider 覆盖。</summary>
    static virtual int MaxPipelineCommands => 0;

    /// <summary>是否优先使用同步 ADO.NET I/O（默认 false）。
    /// <para>仅对"异步 API 内部本身就是同步执行"的进程内驱动（SQLite）有意义：异步形态
    /// 每命令/每行多付 Task 与状态机脚手架，真实 I/O 并未异步化。Provider 覆写为 true 后，
    /// 会话在叶子执行点改用 <c>ExecuteNonQuery/ExecuteScalar/ExecuteReader/Read</c>，
    /// 这些点仍先做 <c>ct.ThrowIfCancellationRequested()</c> 以保留取消前置检查。
    /// 网络驱动的默认实现必须保持 false（同步调用会阻塞线程直到往返完成）。</para></summary>
    static virtual bool PreferSynchronousIo => false;

    /// <summary>是否支持在<b>全量物化</b>（ToList/GetAll/QueryAsync）的逐行读取中使用同步
    /// <see cref="System.Data.Common.DbDataReader.Read"/>——仅在
    /// <see cref="DbOptions.UseSynchronousRowRead"/> 同时开启时生效。默认 false。
    /// <para>MySQL 实测同步读约 998 ns/行 vs 异步 1846~2043 ns/行（5 轮 × 20 次中位）；
    /// 代价是结果集仍在流式输出时会阻塞调用线程。流式 API（QueryAsyncEnumerable/ForEach）
    /// 不使用本开关。</para></summary>
    static virtual bool SupportsSynchronousRowRead => false;

    /// <summary>批量插入默认实现：<b>必须覆写</b>（P3-16，API 设计规范 Provider 扩展点层）。
    /// 默认实现直接抛 <see cref="NotSupportedException"/>，第三方 Provider 漏覆写时在首次
    /// 批量插入运行期失败；各 Provider 应覆盖为驱动级高效实现。
    /// <para>ITM-557: <paramref name="commandTimeoutSeconds"/> 为会话 CommandTimeout——
    /// 批量命令必须应用，否则慢库上按驱动默认（约 30s）超时，与配置意图相反。</para>
    /// <para>r6-N2: <paramref name="isolationLevel"/> 为会话 WithIsolationLevel 值——自开事务遵从（原裸驱动默认）。</para>
    /// <para>r7-O1 登记：isolationLevel 默认参使 ct 非末位（二者不可兼得）；且 static virtual
    /// 接口加参对库外旧签名实现是形态断裂（dispatch 落默认 throw）——破坏性变更，
    /// 5.x minor 内消化（外部 Provider 实现需同步签名，CHANGELOG 注明）。</para></summary>
    static virtual Task<long> BulkInsertAsync<T>(DbConnection conn, DbTransaction? transaction,
        IReadOnlyList<T> entities, int batchSize, int commandTimeoutSeconds, CancellationToken ct,
        System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted)  // r6-N2：会话隔离级别透传
        where T : class, new()
    {
        throw new NotSupportedException("Override BulkInsertAsync in your provider for optimized bulk insert.");
    }

    /// <summary>配置 Schema 列查询命令，并返回结果集中列名所在的序号。</summary>
    static abstract int ConfigureSchemaCommand(DbCommand command, string tableName, string? schema = null);
}
