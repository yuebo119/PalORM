namespace PalORM;

/// <summary>S07（2026-12-10）：连接态复位策略——收窄形态（只声明动作，不做通用生命周期框架）。
/// <para><b>驱动的两条路径</b>：池化会话租出（上一租期脏）与非池化会话释放（脏标记置位）。
/// 各 Provider 按自身驱动的会话态复位能力选择策略，库内路径统一按本枚举分派：</para>
/// <list type="bullet">
/// <item><see cref="None"/>：无连接级会话态可复位（SQLite——PRAGMA 由句柄登记在初始化期重置）。</item>
/// <item><see cref="ResetCommand"/>：原地命令复位（PG <c>RESET ALL; RESET ROLE</c> + 重放连接串会话参数）。</item>
/// <item><see cref="CloseAndReopen"/>：租出时关闭重开连接、释放时清驱动池（MySQL——
/// <c>COM_RESET_CONNECTION</c> 释放服务端语句而驱动客户端映射不清，池复用的连接对象会携带
/// 过期 prepared 映射，下一会话 Prepare 撞 1243）。</item>
/// <item><see cref="DriverPoolReset"/>：仅释放时清驱动池（第三方驱动的保守形态）。</item>
/// </list>
/// <para>与 <see cref="IDbProvider.PreservesPreparedStatementsOnReset"/> 的分工：后者声明
/// "复位动作后预编译映射是否仍一致"（供组合推理），本枚举声明"复位动作本身"。</para></summary>
public enum SessionResetStrategy
{
    /// <summary>无动作——Provider 无连接级会话态需要复位。</summary>
    None,

    /// <summary>原地命令复位（<see cref="IDbProvider.ResetConnectionStateAsync"/>）。</summary>
    ResetCommand,

    /// <summary>租出时关闭重开连接；释放时清驱动池。</summary>
    CloseAndReopen,

    /// <summary>仅释放时清驱动池（池复用的连接对象不得携带过期驱动状态）。</summary>
    DriverPoolReset,
}
