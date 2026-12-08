using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>列子集更新（by-name 重载）的入口守卫与选择语义补测（2026-12-06，T1-diff 缺口轮）。
/// 表达式树形态的成功路径由 UpdateColumnsTests 覆盖；此处锁定 ① 三个参数守卫、
/// ② 不可更新列（主键/并发令牌）在访问数据库前拒绝、③ 列名与属性名混合与重复项去重。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession；keeper 由测试释放。")]
public sealed class PartialUpdateContractsTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _keeper;
        internal DataSession<SqliteProvider> Session { get; }

        private Fixture(SqliteConnection keeper, DataSession<SqliteProvider> session)
        {
            _keeper = keeper;
            Session = session;
        }

        internal static async Task<Fixture> CreateAsync()
        {
            string cs = $"Data Source=partialcontracts_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var keeper = new SqliteConnection(cs);
            await keeper.OpenAsync().ConfigureAwait(false);
            await using (DbCommand init = keeper.CreateCommand())
            {
                init.CommandText =
                    "CREATE TABLE partial_update_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL, version INTEGER NOT NULL);"
                    + "INSERT INTO partial_update_rows (id, name, score, version) VALUES (1, 'orig', 10, 0);";
                await init.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            var session = await DataSession<SqliteProvider>.CreateAsync(new DbOptions { ConnectionString = cs })
                .ConfigureAwait(false);
            return new Fixture(keeper, session);
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            await _keeper.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static PartialUpdateRow Row(string name = "new", long score = 99) => new()
    {
        id = 1,
        name = name,
        score = score,
        version = 0,
    };

    [Test]
    public async Task NullEntity_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync<PartialUpdateRow>(null!, ["name"]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task EmptyColumnSpan_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(Row(), ReadOnlySpan<string>.Empty))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task NullColumnExpression_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(
                Row(), (Expression<Func<PartialUpdateRow, object?>>)null!))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task UnknownColumn_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(Row(), ["nope"]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task PrimaryKeyColumn_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(Row(), ["id"]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ConcurrencyColumn_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(Row(), ["version"]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ColumnNameAndPropertyNameMixed_WithDuplicates_Updates()
    {
        await using Fixture f = await Fixture.CreateAsync();

        int affected = await f.Session.UpdateColumnsAsync(Row(), ["name", "score", "name"]);

        await Assert.That(affected).IsEqualTo(1);
        PartialUpdateRow? stored = await f.Session.GetAsync<PartialUpdateRow>(1L);
        await Assert.That(stored!.name).IsEqualTo("new");
        await Assert.That(stored.score).IsEqualTo(99L);
    }

    [Test]
    public async Task SingleExpressionOverload_NullColumn_Throws()
    {
        await using Fixture f = await Fixture.CreateAsync();

        await Assert.That(async () => await f.Session.UpdateColumnsAsync(
                Row(), (Expression<Func<PartialUpdateRow, object?>>)null!, default))
            .Throws<ArgumentException>();
    }
}
