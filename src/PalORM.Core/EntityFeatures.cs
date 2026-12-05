using System.ComponentModel;

namespace PalORM;

/// <summary>Internal contract: not a public API. 编译期确定的实体能力标志，运行时据此启用
/// 软删除、多租户等行为。
/// <para><b>可见性</b>（T12，2026-12-06）：生成代码在用户程序集编译并直接引用
/// <c>global::PalORM.EntityFeatures</c>——不可改 internal（旧生成物会 MissingMethod），
/// 列入 <c>internal-contract-types.txt</c> 并标 <see cref="EditorBrowsableAttribute"/> Never。</para></summary>
[Flags]
[EditorBrowsable(EditorBrowsableState.Never)]
public enum EntityFeatures
{
    /// <summary>无附加能力。</summary>
    None = 0,
    /// <summary>软删除（实体标注 <see cref="SoftDeleteAttribute"/>）。</summary>
    SoftDelete = 1,
    /// <summary>多租户感知（实体标注 <see cref="TenantAwareAttribute"/>）。</summary>
    TenantAware = 2
}
