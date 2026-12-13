using MySqlConnector;

namespace PalORM.Core.Tests;

/// <summary>S03（2026-12-12 全量重读审计缺陷 1）：BulkCopy 无按操作本地文件开关的机械锁定。
/// <para>驱动若在未来版本新增 per-operation 开关，本用例会红，届时可把
/// <c>BulkInsertAsync</c> 改为按操作启用（当前策略：默认连接串走多值 INSERT，显式开启
/// 连接串才启用 BulkCopy）。</para></summary>
public sealed class BulkCopyApiSurfaceTests
{
    [Test]
    public async Task MySqlBulkCopy_HasNoPerOperationLocalInfileSwitch()
    {
        string[] properties = [.. typeof(MySqlBulkCopy).GetProperties().Select(static p => p.Name)];

        await Assert.That(properties).DoesNotContain("AllowLoadLocalInfile")
            .Because("本地文件许可只在 MySqlConnectionStringBuilder 建连接时生效（S03 探针结论）");
        await Assert.That(properties).DoesNotContain("LocalInfile");
        await Assert.That(properties).DoesNotContain("AllowLocalInfile");
        // 正向锚：已知公共面仍在（属性集变化会让断言失效时本行提示重锚）
        await Assert.That(properties).Contains("DestinationTableName");
    }
}
