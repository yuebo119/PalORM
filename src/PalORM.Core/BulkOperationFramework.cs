using System.ComponentModel;
using System.Data.Common;

namespace PalORM;

/// <summary>Internal contract: not a public API. 批量写入骨架共享助手——三 Provider（SQLite/MySQL/PG）的 probe + cleanup 模式收敛。
/// <para><b>ITM-412 防漂移锚点</b>：此前 MultiValueBulkInsert 与 PostgreSqlProvider 各自复制
/// ProbeBinderAsync + DisposePreservingAsync，两侧分叉即温床。本类作为单一实现点，修改一处全生效。</para>
/// <para>异常保留模式：cleanup 失败的异常挂到主异常的 Data 字典（不替换原始失败）——
/// 调用方可通过 Data 键追溯清理链。</para>
/// <para><b>可见性</b>：标 public 而非 internal——PalORM.PostgreSql / PalORM.MySql / PalORM.Sqlite
/// 是独立程序集，需跨程序集访问。仍是 PalORM 内部 API（不写入公共文档/不保证兼容）。</para></summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class BulkOperationFramework
{
    /// <summary>批量写入共用的插入元数据前置守卫——审计 2026-09-19 PROV-010：四处同型守卫
    /// （PG 入口 / MySQL 入口 / MySQL ExecuteBulkCopyAsync / Core MultiValueBulkInsert）收敛为
    /// 单一实现点，消除复制粘贴漂移（MySQL 同文件双份守卫是漂移实证）。
    /// ITM-637 口径：守卫先于空列表短路——未注册类型与空/非空列表一致抛。</summary>
    /// <returns>已验证的写入元数据与表名（InsertColumns 非空）。</returns>
    public static (CrudMetadata Metadata, string TableName) EnsureInsertMetadata(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        // L1（2026-12-06）：一次取注册表快照，替代 CrudMetadatas/TableNames 两次独立
        // Volatile.Read + 属性判空——两次读之间若发生 Register/热重载，可能取到跨版本
        // 混用的元数据与表名（与 Insert/Update 的 r19/ITM-703 单快照纪律对齐）。
        PalORM_Runtime.RuntimeRegistryState state = PalORM_Runtime.CurrentState;
        if (!state._crudMetadatas.TryGetValue(entityType, out CrudMetadata metadata)
            || !state._tableNames.TryGetValue(entityType, out string? tableName)
            || metadata.Columns.Insert.Count == 0)
            throw new InvalidOperationException(
                $"Type '{entityType.Name}' has no generated insert metadata.");
        return (metadata, tableName);
    }

    /// <summary>探测 binder 生成的参数数量与列数一致——不一致即抛 InvalidOperationException。
    /// 探测命令独立释放，cleanup 异常挂 Data 不替换原始失败。</summary>
    /// <param name="conn">用于创建 probe 命令的连接。</param>
    /// <param name="binder">源生成器生成的参数绑定委托。</param>
    /// <param name="first">用首行实体调用 binder。</param>
    /// <param name="columnCount">期望的列数（来自 metadata.Columns.Insert.Count）。</param>
    /// <param name="typeName">实体类型名，用于错误消息。</param>
    /// <param name="cleanupDataKey">probe 命令清理失败时挂 Data 的键名（如 PalORM.ProbeCommandCleanupException）。</param>
    /// <param name="ct">取消令牌。ITM-784(r21)：当前无消费点（binder 与 CreateCommand 均同步）——
    /// 保留参数是为公共 async API 的取消令牌一致性（G25），未来探测引入可取消 IO 时立即生效。</param>
    public static async ValueTask ProbeBinderAsync(
        DbConnection conn,
        Action<DbCommand, object, int> binder,
        object first,
        int columnCount,
        string typeName,
        string cleanupDataKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(cleanupDataKey);
        DbCommand probeCommand = conn.CreateCommand();
        Exception? probeException = null;
        try
        {
            binder(probeCommand, first, 0);
            if (probeCommand.Parameters.Count != columnCount)
                throw new InvalidOperationException(
                    $"Type '{typeName}' generated {columnCount} insert columns but " +
                    $"{probeCommand.Parameters.Count} parameters.");
        }
        catch (Exception exception)
        {
            probeException = exception;
            throw;
        }
        finally
        {
            await DisposePreservingAsync(probeCommand, probeException, cleanupDataKey).ConfigureAwait(false);
        }
    }

    /// <summary>R14：Provider 能力探测（如 MySQL <c>local_infile</c>）失败计数。
    /// <para><b>为什么需要</b>：探测故障与"能力关闭"都会让批量路径降级到慢形态
    /// （MySQL 多值 INSERT vs BulkCopy 差约 4.84×），原降级路径静默无痕——生产上
    /// "突然变慢"无从归因。纯进程内计数，不依赖 LoggerFactory（默认会话是 NullLogger）。</para>
    /// <para>公开为 public 是为了让三个独立 Provider 程序集都能上报（Provider 不依赖
    /// Core 的内部可见成员），仍是 PalORM 内部 API，不写入公共文档、不保证兼容。</para></summary>
    public static void RecordCapabilityProbeFailure()
        => System.Threading.Interlocked.Increment(ref _capabilityProbeFailures);

    private static long _capabilityProbeFailures;

    /// <summary>累计能力探测失败次数——正常运行应恒为 0，增长即批量写入在静默降级。</summary>
    public static long CapabilityProbeFailures =>
        System.Threading.Interlocked.Read(ref _capabilityProbeFailures);

    /// <summary>资源清理——cleanup 失败的异常挂到主异常 Data，不替换原始失败。
    /// 通用接口（IAsyncDisposable）覆盖 DbCommand/DbTransaction/NpgsqlBinaryImporter 等全部资源。
    /// <para><b>无取消参数（ITM-747 r20）</b>：释放路径不接受 CancellationToken——原签名的
    /// <c>ct</c> 从未被消费（仅透传），公共 API 带令牌会诱导调用方以为释放受取消约束。
    /// 释放必须尽力完成，不受取消影响（CancellationToken.None 语义由实现固定）。</para></summary>
    /// <param name="resource">待释放的资源（DbCommand/DbTransaction/importer 等）。</param>
    /// <param name="primaryException">主异常；为 null（成功路径）时 cleanup 失败**向外传播**
    /// （ITM-660：when-filter false 不捕获——释放失败必须可见，不静默吞，B26）。</param>
    /// <param name="dataKey">cleanup 异常挂 Data 的键名（如 PalORM.CommandCleanupException）。</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031",
        Justification = "释放是清理路径；异常附加到主异常，不能替换原始批量写失败。")]
    public static async ValueTask DisposePreservingAsync(
        IAsyncDisposable resource,
        Exception? primaryException,
        string dataKey)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(dataKey);
        try { await resource.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanupException) when (primaryException is not null)
        {
            primaryException.Data[dataKey] = cleanupException;
        }
    }

    /// <summary>提交超时包装的跨程序集入口（ITM-910 收敛，r24）——Provider 批量路径
    /// （PG COPY / MySQL LOAD DATA）自管事务的 COMMIT 复用 Core 的单一实现
    /// （<see cref="TransactionCleanup.CommitWithTimeoutAsync"/>）。此前 PG/MySQL 各持一份
    /// 近乎逐字同构的私有复制体（仅消息文案差异），尾注声称"已抽到单一实现不再存在复制体"
    /// 与实现漂移——本入口兑现该声明。
    /// <para><b>消息文本变化</b>：原复制体的 "Bulk insert commit timed out after {n}s."
    /// 收敛为 Core 版 "Commit timed out after {n}s; the server-side transaction state is unknown."
    /// （无测试断言旧文案；InfrastructureTimeout 标记与调用方判定语义不变）。</para></summary>
    public static ValueTask CommitWithTimeoutAsync(
        DbTransaction transaction, int commandTimeoutSeconds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return TransactionCleanup.CommitWithTimeoutAsync(transaction, commandTimeoutSeconds, ct: ct);
    }

    /// <summary>有界回滚的跨程序集入口——Provider 批量路径（PG COPY / MySQL LOAD DATA）复用 Core 的
    /// 单一实现（<see cref="TransactionCleanup.RollbackPreservingAsync"/>），不各自复制。
    /// <para><b>为什么需要它</b>：MySQL 批量失败路径此前只依赖驱动 Dispose 的隐式回滚，而隐式回滚
    /// 发生在异常传播路径上且无超时上界——网络黑洞下把一次快速失败拖成永久卡死；回滚失败与未尝试
    /// 回滚在诊断上也不可区分（PalORM.RollbackException / RollbackTimeoutException 永不出现）。</para>
    /// <para><b>语义</b>与 Core 实现（<see cref="TransactionCleanup.RollbackPreservingAsync"/>）逐字一致：
    /// <paramref name="rollbackTimeoutSeconds"/> ≤ 0 统一归一为默认 30 秒有界等待（S09：回滚不是业务命令，
    /// 不存在「无限等待」语义）；超时挂 PalORM.RollbackTimeoutException，回滚自身失败挂
    /// PalORM.RollbackException，两者都附加到主异常 Data，不替换原始失败。
    /// <paramref name="ct"/> 为调用方取消（与秒数超时经链接 CTS 共同约束；同步 IO 分支仅查 ct）。</para></summary>
    public static ValueTask RollbackPreservingAsync(
        DbTransaction transaction, Exception primaryException,
        int rollbackTimeoutSeconds = TransactionCleanup.DefaultRollbackTimeoutSeconds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(primaryException);
        return TransactionCleanup.RollbackPreservingAsync(
            transaction, primaryException, rollbackTimeoutSeconds, ct: ct);
    }

    /// <summary>失败提交后跳过回滚的裁决（ITM-870，r23）——Provider 批量路径（PG COPY / MySQL
    /// LOAD DATA）的跨程序集入口：<b>服务端返回错误</b>的 COMMIT 已由服务端终止事务（PG/MySQL
    /// 文档口径），后续 RollbackAsync 只会得到 "transaction already completed" 噪音并多一次徒劳
    /// 往返；连接类失败（取消/超时/IO）服务端状态未知，照常回滚。
    /// <para><b>A3（2026-11-24）</b>：只服务网络方言，故固定传 <see cref="SqlDialect.PostgreSql"/>
    /// ——该参数只用于 SQLite 例外判定（SQLite 恒不跳过），PG 与 MySQL 语义相同。
    /// 本入口无 SQLite 调用方；SQLite 批量走 <c>RowPreparedBulkInsert</c> 并显式传 Sqlite。</para>
    /// 返回 true = 已在主异常 Data 标记跳过（调用方不再回滚）。</summary>
    public static bool TrySkipRollbackAfterCommitFailure(Exception primaryException)
    {
        ArgumentNullException.ThrowIfNull(primaryException);
        return TransactionCleanup.TrySkipRollbackAfterCommitFailure(SqlDialect.PostgreSql, primaryException);
    }

    /// <summary>B02a（2026-12-12 缺陷 S2）：批量写失败后的回滚裁决——Provider 两处内联表达式
    /// （PG COPY / MySQL LOAD DATA）收敛到此。语义与 <c>TransactionCompletionState.ShouldRollback</c>
    /// 同源：未尝试提交 → 必回滚；提交失败且服务端已终止事务 → 跳过（调用方不再回滚）。
    /// 批量骨架没有「提交成功」态（成功不进 catch），故无需该标志。</summary>
    public static bool ShouldRollbackAfterFailure(bool commitAttempted, Exception primaryException)
    {
        ArgumentNullException.ThrowIfNull(primaryException);
        return !commitAttempted
            || !TransactionCleanup.TrySkipRollbackAfterCommitFailure(SqlDialect.PostgreSql, primaryException);
    }
}
