using System.Data.Common;

namespace PalORM;

/// <summary>池化空闲会话租出前的轻量探活（2026-10-22 P2-2 共享实现；PG/MySQL 共用）。
/// <para><b>不接入接口默认实现</b>：<see cref="IDbProvider.ValidateConnectionAsync"/> 的默认
/// 必须保持 <see cref="Task.CompletedTask"/>——SQLite 无探活原语，未覆写的第三方 Provider
/// 也不应凭空多一次往返。本 helper 只由覆写了该 static virtual 的 Provider 显式调用。</para></summary>
internal static class ConnectionValidator
{
    /// <summary>探活命令的超时上限（秒）——探活语义是"快速失败"，不随用户 commandTimeout 放大。</summary>
    internal const int ValidateTimeoutSeconds = 5;

    internal static async Task ValidateAsync(
        DbConnection connection, int commandTimeoutSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using DbCommand command = connection.CreateCommand();
        command.CommandTimeout = commandTimeoutSeconds > 0
            ? Math.Min(commandTimeoutSeconds, ValidateTimeoutSeconds)
            : ValidateTimeoutSeconds;
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }
}
