namespace PalORM;

/// <summary>M1（2026-12-17，7.8.0）：版本化迁移执行器——按 <c>[SqlFile("Migrations/…")]</c> 编译期
/// 嵌入脚本清单执行 up/down，并维护 <c>__PalORM_Migrations</c> 版本表（version/name/checksum/applied_at）。
/// <para><b>脚本发现</b>：源生成器在 emit 阶段收集 <c>Migrations/</c> 前缀下的 [SqlFile] 方法为清单
/// （版本名取文件名去扩展名，down 脚本命名 <c>{version}.down.sql</c>），checksum 为方言段解析后
/// SQL 常量的 SHA-256 并在编译期固化；运行期经 <see cref="MigrationRegistry"/> 按程序集读取，零反射。</para>
/// <para><b>执行顺序与锁</b>：up 按版本升序（已执行版本比对 checksum，不一致拒绝并报版本号；重复执行
/// 无副作用），down 按倒序回退所有已执行且 version &gt; targetVersion 的版本（缺 down 脚本在预检阶段
/// 拒绝并列出缺失版本号）；全程复用与 <see cref="DataSession{TProvider}.MigrateAsync"/> 同一把迁移锁。</para>
/// <para><b>与 MigrateAsync 互斥</b>：检测到版本表存在时 <c>MigrateAsync</c> 抛明确异常（错误消息含表名
/// 与替代入口），两套机制不混用；空库上两者都可启动。</para>
/// <para><b>down 语义边界</b>：只保证结构回退、不保证数据回退；生产回滚优先前滚。</para></summary>
/// <typeparam name="TProvider">数据库 Provider 类型。</typeparam>
public sealed class MigrationRunner<TProvider>
    where TProvider : IDbProvider
{
    private readonly DataSession<TProvider> _session;

    /// <summary>以会话创建迁移执行器。会话须处于可用状态（已建连）；执行期间不得与同一会话的
    /// 其他操作交错（迁移执行持会话操作门禁）。</summary>
    /// <param name="session">执行迁移的数据库会话。</param>
    public MigrationRunner(DataSession<TProvider> session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>按版本升序执行待应用的 up 脚本：自举版本表、校验已执行版本的 checksum
    ///（篡改/变更即拒绝并报版本号）、执行新脚本并写入版本行。返回本次新应用的版本名（升序）。</summary>
    public ValueTask<IReadOnlyList<string>> MigrateUpAsync(CancellationToken ct = default)
        => _session.MigrateScriptsUpAsync(null, ct);

    /// <summary>按版本升序执行截至 <paramref name="targetVersion"/>（含）的待应用 up 脚本
    ///（用于分段上线或测试逐版本验证：v1 建表与 v2 加列加索引分步应用）。返回本次新应用的版本名。</summary>
    /// <param name="targetVersion">目标版本（该版本及之前全部应用）。</param>
    /// <param name="ct">取消令牌。</param>
    public ValueTask<IReadOnlyList<string>> MigrateUpAsync(
        string targetVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetVersion);
        return _session.MigrateScriptsUpAsync(targetVersion, ct);
    }

    /// <summary>按版本降序回退所有已执行且 version &gt; <paramref name="targetVersion"/> 的版本
    ///（保留 targetVersion 及其之前）。缺任一待回退版本的 down 脚本即拒绝并报缺失版本号。
    /// 返回本次回退的版本名（降序）。</summary>
    /// <param name="targetVersion">要回退到的目标版本（该版本保留）；传空串或使用无参重载表示回退全部。</param>
    /// <param name="ct">取消令牌。</param>
    public ValueTask<IReadOnlyList<string>> MigrateDownAsync(
        string targetVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetVersion);
        return _session.MigrateScriptsDownAsync(targetVersion, ct);
    }

    /// <summary>回退全部已应用版本（按版本降序执行 down）。返回本次回退的版本名（降序）。</summary>
    public ValueTask<IReadOnlyList<string>> MigrateDownAsync(CancellationToken ct = default)
        => _session.MigrateScriptsDownAsync("", ct);
}
