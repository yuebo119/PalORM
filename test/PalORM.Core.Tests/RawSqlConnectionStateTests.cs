using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>原始 SQL 入口的会话连接态标脏回归（P1-3）。
/// <para><c>QueryBuilder.Raw</c> 与 <c>QueryMultipleAsync</c> 此前只调用 Provider 钩子，
/// 而 PG/MySQL 的默认钩子是空操作，池化会话不会在下一租期复位 GUC/角色/会话变量。</para></summary>
public sealed class RawSqlConnectionStateTests
{
    [Test]
    public async Task Raw_MarksSessionConnectionStateDirty_OnlyOnExecution()
    {
        // 建表本身属原生 SQL（MigrateAsync 会标脏）——共享内存库保活建表会话，
        // 另起干净会话做"构建期不标脏 / 执行期标脏"的断言
        string connectionString = $"Data Source=rawdirty_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using DataSession<SqliteProvider> setup = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString });
        await setup.MigrateAsync();

        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = connectionString });

        await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse();

        // F06（2026-12-09，P1-04）：构建期不标脏——ToSql 预览不改变连接态
        QueryBuilder<RawStateProbe> builder = session.From<RawStateProbe>().Raw("WHERE 1=1");
        _ = builder.ToSql();
        await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsFalse();

        // 执行含 Raw 的查询后才置脏（下一次租出/释放据此复位连接态）
        _ = await builder.ToListAsync();
        await Assert.That(session.ConnectionStateMayBeDirtyForTests).IsTrue();
    }

    [Test]
    public async Task QueryMultiple_ClassifiesConnectionStateBySql()
    {
        // S04：只读多结果集查询不再置脏（原实现无条件置脏）。
        await using (DataSession<SqliteProvider> readOnly = await CreateSessionAsync())
        {
            await using (GridReader grid = await readOnly
                .QueryMultipleAsync<RawStateProbe>($"SELECT 1"))
            {
                _ = grid;
            }
            await Assert.That(readOnly.ConnectionStateMayBeDirtyForTests).IsFalse()
                .Because("只读原始 SQL 不置脏（S04）");
        }

        // 会话命令（PRAGMA）或多语句仍置脏（保守面）。
        await using (DataSession<SqliteProvider> mutating = await CreateSessionAsync())
        {
            await using (GridReader grid = await mutating
                .QueryMultipleAsync<RawStateProbe>($"PRAGMA foreign_keys = ON; SELECT 1"))
            {
                _ = grid;
            }
            await Assert.That(mutating.ConnectionStateMayBeDirtyForTests).IsTrue()
                .Because("会话命令与多语句一律置脏（S04 保守面）");
        }
    }

    private static Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=rawdirty_{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
        });
}

[Table("raw_state_probe")]
internal sealed class RawStateProbe
{
    [Key] public long Id { get; set; }

    [Column("name")] public string Name { get; set; } = "";
}
