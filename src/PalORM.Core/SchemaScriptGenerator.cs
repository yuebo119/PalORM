namespace PalORM;

/// <summary>M1-06（2026-12-17，7.8.0）：schema 差异脚本生成器——对照实体元数据与库内列/索引，
/// 产出建表、加列（<c>ALTER TABLE … ADD COLUMN …</c>）、加索引（<c>CREATE INDEX</c>）与
/// 加唯一约束（<c>CREATE UNIQUE INDEX</c>）的 SQL 文本。只产出文本、不执行——产物人工审核后
/// 落成 <c>Migrations/*.sql</c> 脚本并随实体同次提交。
/// <para>不改变 <see cref="DataSession{TProvider}.MigrateAsync"/> 的「只建不改」语义；与版本化
/// 迁移执行器（<see cref="MigrationRunner{TProvider}"/>）配套使用：</para>
/// </summary>
/// <typeparam name="TProvider">数据库 Provider 类型（决定方言 DDL 与库内元数据查询）。</typeparam>
public sealed class SchemaScriptGenerator<TProvider>
    where TProvider : IDbProvider
{
    private readonly DataSession<TProvider> _session;

    /// <summary>以会话创建生成器（读取库内现有 schema 用会话连接）。</summary>
    /// <param name="session">数据库会话。</param>
    public SchemaScriptGenerator(DataSession<TProvider> session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>生成单个实体的差异脚本列表（按执行顺序：建表 DDL（表缺失时）→ ADD COLUMN →
    /// CREATE [UNIQUE] INDEX）。实体表结构与库内一致时返回空列表。</summary>
    /// <typeparam name="T">已注册的 [Table] 实体类型。</typeparam>
    public ValueTask<IReadOnlyList<string>> GenerateAsync<T>(CancellationToken ct = default)
        where T : class, new()
        => _session.GenerateSchemaScriptsForEntityAsync(typeof(T), ct);

    /// <summary>生成全部已注册实体的差异脚本（按表名 Ordinal 排序，逐实体拼接）。</summary>
    public async ValueTask<IReadOnlyList<string>> GenerateAsync(CancellationToken ct = default)
    {
        List<string> scripts = [];
        foreach (Type entityType in PalORM_Runtime.TableNames.Keys
            .OrderBy(static type => PalORM_Runtime.TableNames[type], StringComparer.Ordinal))
        {
            IReadOnlyList<string> entityScripts =
                await _session.GenerateSchemaScriptsForEntityAsync(entityType, ct).ConfigureAwait(false);
            scripts.AddRange(entityScripts);
        }
        return scripts;
    }
}
