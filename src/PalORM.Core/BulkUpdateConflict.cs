namespace PalORM;

/// <summary>版本化批量更新冲突的行级归因种类（<see cref="DataSession{TProvider}.DiagnoseBulkUpdateConflictsAsync{T,TKey}"/>，ADR-P v2）。</summary>
public enum BulkUpdateConflictKind
{
    /// <summary>键在诊断视角内不存在——行被删除、已软删，或不属于当前租户（诊断与更新同视角）。</summary>
    Missing = 0,

    /// <summary>行存在且可见，但库内版本与调用方的期望版本不一致（并发写已提交）。</summary>
    VersionMismatch = 1,
}

/// <summary>版本化批量更新的行级冲突条目（ADR-P v2 的可选诊断能力）。
/// <para><b>定位</b>：<c>BulkUpdateAsync</c> 的默认契约保持计数级（冲突只抛
/// <see cref="ConcurrencyConflictException"/>，不携带键列表）；本类型只由显式诊断入口返回，
/// 不在更新热路径上产生任何成本。</para>
/// <para><b>与更新的同视角</b>：诊断查询沿用会话的默认过滤（软删与租户），因此
/// “更新会命中 0 行”的键（被删除、已软删、跨租户）一律归为
/// <see cref="BulkUpdateConflictKind.Missing"/>——若绕过过滤，调用方会看到“行存在且版本匹配”
/// 而更新仍失败，归因反而失真。</para>
/// <para><b>键类型</b>：诊断只支持整型与字符串主键（版本列的 int/long 由 PALORM012 限定）。</para></summary>
/// <typeparam name="TKey">主键类型。</typeparam>
/// <param name="Key">冲突键（按调用方输入的原值返回）。</param>
/// <param name="Kind">冲突种类。</param>
/// <param name="CurrentVersion">行存在时的库内版本；<see cref="BulkUpdateConflictKind.Missing"/> 时为 null。</param>
public sealed record BulkUpdateConflict<TKey>(
    TKey Key, BulkUpdateConflictKind Kind, long? CurrentVersion)
    where TKey : notnull;
