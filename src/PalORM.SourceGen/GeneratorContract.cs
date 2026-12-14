namespace PalORM.SourceGen;

/// <summary>生成器与运行时之间的契约协议版本（P1-8/D9，2026-12-06）。
/// <para>生成物在用户程序集编译，引用 <c>PalORM.Core</c> 的内部契约类型（<c>RegistryFragment</c>、
/// <c>CrudMetadata</c> 等）。Core 与 SourceGen 是两个独立 NuGet 包，用户可任意组合版本——
/// 本常量随生成的注册代码写入 <c>RegistryFragment.ApiVersion</c>，运行时
/// <c>PalORM_Runtime.Register</c> 校验不匹配即抛带迁移指引的异常。</para>
/// <para><b>递增规则</b>：删除/改名/改类型/改构造签名/给新增成员加 <c>required</c>
/// 都属破坏性变更，必须同时递增本值与 <c>PalORM_Runtime.ContractApiVersion</c>，
/// 并由测试 <c>ContractApiVersionTests</c> 锁定两者一致。纯加法不递增。</para></summary>
internal static class GeneratorContract
{
    /// <summary>当前协议版本（与 PalORM.Core 的 <c>PalORM_Runtime.ContractApiVersion</c> 同步）。
    /// v2（7.2.0）：删除 <c>CrudMetadata.Sqls</c> 字段与 legacy 6 参构造（API-26 内部契约收口）。
    /// v3（7.7.0）：B06 移除旧生成器回退面——<c>CrudBindings</c> 八个委托成员去可空、
    /// 删除兼容构造重载。
    /// v4（7.7.0）：G01——<c>CommandSqlSet</c> 的 <c>UpsertReturning</c> / <c>UpsertMySql</c>
    /// 由整串 SQL 改为 <c>UpsertSqlParts</c> 切段描述（运行时单模板拼装，删除文本手术）。</summary>
    internal const int ApiVersion = 4;
}
