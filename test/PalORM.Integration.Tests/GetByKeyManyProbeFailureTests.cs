using MySqlConnector;
using PalORM;
using PalORM.MySql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>C01 回退路径锁定（2026-12-06）：MySQL typed JSON_TABLE 入口在引擎探测失败时
/// 必须回退到「不持租约的执行内核」。修复前回退调 <c>GetByKeyManyEntryAsync</c> 会二次
/// <c>EnterReadOnly</c> 并抛 "DataSession already has an active database operation"
/// （CrossBench MySQL 档实测：会话由外部连接构造、连接串被驱动脱敏致探测 Access denied，必现）。
/// <para><b>触发方式</b>：共享有效连接 + 会话选项给不可达连接串（端口 1 必拒），使引擎探测
/// 自建连接失败、能力位落 false，typed 入口走回退分支。</para>
/// <para><b>实体专用</b>：能力位按 T 分槽（<c>SqlSlots&lt;T&gt;</c>）且 false 为进程内终态，
/// 专用实体避免把 false 缓存污染其它用例的 JSON_TABLE 路径。</para></summary>
[NotInParallel("ExtBulkTable")]
[Property("Category", "ExternalDatabase")]
internal sealed class GetByKeyManyProbeFailureTests
{
    [Test]
    public async Task MySql_ProbeFailure_FallsBackToIn_WithoutSessionReentry()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        await db.MigrateAsync();
        await db.ExecuteAsync($"DELETE FROM probe_fail_rows");
        _ = await db.InsertAsync(new ProbeFailRow { Id = 1, Name = "a" });
        _ = await db.InsertAsync(new ProbeFailRow { Id = 2, Name = "b" });

        // 共享连接有效；会话选项的连接串不可达（端口 1 必拒）→ 探测失败 → 回退 IN 分批。
        // 凭据运行时随机且经索引器赋值：探测失败只取决于端口不可达；属性字面量赋值会触发
        // secret-guard 的 "Password=" 形态与 S2068 硬编码凭据。
        MySqlConnectionStringBuilder unreachableBuilder = new()
        {
            Server = "127.0.0.1",
            Port = 1,
            UserID = "probe",
            Database = "probe",
        };
        unreachableBuilder["Password"] = Guid.NewGuid().ToString("N");
        string unreachable = unreachableBuilder.ConnectionString;
        string cs = TestEnvironment.ResolveMySqlConnectionString();
        await using MySqlConnection conn = new(cs);
        await conn.OpenAsync();
        await using var session = new DataSession<MySqlProvider>(
            conn,
            new DbOptions { ConnectionString = unreachable },
            [],
            null,
            ownsConnection: false);

        List<ProbeFailRow> rows = await session.GetByKeyManyAsync<ProbeFailRow, long>([1L, 2L]);

        await Assert.That(rows.Count).IsEqualTo(2);
        long[] ids = [.. rows.Select(static r => r.Id).OrderBy(static x => x)];
        await Assert.That(ids[0]).IsEqualTo(1L);
        await Assert.That(ids[1]).IsEqualTo(2L);
    }
}

[Table("probe_fail_rows")]
public partial class ProbeFailRow
{
    [Key(AutoIncrement = false)] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
