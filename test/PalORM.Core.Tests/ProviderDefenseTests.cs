using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>V03（2026-12-10）：三 Provider 防御检查的锁定测试。
/// <c>CreateConnection(null)</c> 此前在 SQLite/MySQL/PG 分别落到驱动构造/指纹计算/builder 解析，
/// 抛出 NRE 或驱动内部异常而非参数异常——公共入口的 null 应按 <see cref="ArgumentNullException"/>
/// （与 options 参数同口径）。修复前本测试红（方案 §4.4 P3 族）。</summary>
public sealed class ProviderDefenseTests
{
    [Test]
    public async Task CreateConnection_NullConnectionString_ThrowsArgumentNull()
    {
        var options = new DbOptions { ConnectionString = "Data Source=:memory:" };

        await Assert.That(() => SqliteProvider.CreateConnection(null!, options))
            .Throws<ArgumentNullException>()
            .Because("SQLite 入口 null 连接串必须按参数异常");
        await Assert.That(() => PostgreSqlProvider.CreateConnection(null!, options))
            .Throws<ArgumentNullException>()
            .Because("PG 入口 null 连接串此前落到 builder 解析（NRE）");
        await Assert.That(() => MySqlProvider.CreateConnection(null!, options))
            .Throws<ArgumentNullException>()
            .Because("MySQL 入口 null 连接串此前落到指纹计算（NRE）");
    }

    [Test]
    public async Task CreateConnection_NullOptions_ThrowsArgumentNull()
    {
        await Assert.That(() => SqliteProvider.CreateConnection("Data Source=:memory:", null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => PostgreSqlProvider.CreateConnection("Host=localhost", null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => MySqlProvider.CreateConnection("Server=localhost", null!))
            .Throws<ArgumentNullException>();
    }
}
