namespace PalORM;

/// <summary>迁移结果（2026-10-31）——成功与失败共用的结构化报告。</summary>
/// <param name="Tables">本次迁移涉及的实体表名（DDL 已提交执行；MySQL 上可能部分已提交）。</param>
/// <param name="CreatedIndexes">执行成功且未被幂等跳过的索引 DDL。</param>
/// <param name="SkippedIndexes">重名对象幂等跳过的索引 DDL。</param>
/// <param name="FailedIndexes">失败的索引 DDL 与异常类型名。</param>
/// <param name="Transactional">true 表示该方言走事务 DDL（PG/SQLite）。</param>
/// <param name="RolledBack">true 表示失败路径已回滚（MySQL 恒 false）。</param>
public sealed record MigrationResult(
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> CreatedIndexes,
    IReadOnlyList<string> SkippedIndexes,
    IReadOnlyList<MigrationFailure> FailedIndexes,
    bool Transactional,
    bool RolledBack)
{
    /// <summary>迁移后的 schema 漂移清单：实体声明了而库内不存在的列
    /// （句式 <c>Column '{列}' not found in table '{表}'</c>，与 ValidateSchemaAsync 一致）。
    /// <para>仅在 <see cref="DbOptions.ValidateMigrationDrift"/> 开启时填充，默认空集合。
    /// 非空不代表迁移失败：<c>MigrateAsync</c> 只建不改，加列需外部迁移工具；本字段把
    /// "迁移返回成功但 schema 没跟上"从运行期报错提前到调用点可见。</para></summary>
    public IReadOnlyList<string> SchemaDrift { get; init; } = [];
}

/// <summary>迁移失败项——索引 DDL 原文与异常类型名（不含异常消息，避免拓扑信息泄露）。</summary>
/// <param name="Statement">失败的索引 DDL 原文。</param>
/// <param name="ErrorType">异常类型名（不透传 Message，避免泄露主机/端口/库名等拓扑信息）。</param>
public sealed record MigrationFailure(string Statement, string ErrorType);
