using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S2b（2026-12-05）：命令拦截器覆盖矩阵——I2 不变量「任何公共执行入口至少产生一次
/// <see cref="ICommandInterceptor"/> 事件」的机械化验收。
/// <para><b>覆盖口径</b>：每个入口按「至少 1 次 OnExecuting」断言（内部可能有探测/预热命令，
/// 只断言下限）；写入口额外断言 OnExecuted.Rows 非空。SQLite 可执行的入口全部列入；
/// 存储过程在 SQLite 入口即拒绝（能力守卫），Provider 内部 COPY 骨架按方案 §4.7 白名单
/// 保留直执行（覆盖缺口登记在 API 参考的拦截器矩阵）。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession；keeper 由测试释放（与其他测试同口径）。")]
public sealed class CommandInterceptorCoverageTests
{
    private sealed class CountingInterceptor : ICommandInterceptor
    {
        public int ExecutingCount;
        public int ExecutedCount;
        public readonly List<CommandKind> Kinds = [];
        public readonly List<int?> Rows = [];
        public readonly List<bool> InTransactions = [];

        public void OnExecuting(in CommandContext context)
        {
            ExecutingCount++;
            Kinds.Add(context.Kind);
            InTransactions.Add(context.InTransaction);
        }

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
            ExecutedCount++;
            Rows.Add(result.Rows);
        }

        public void OnFailed(in CommandContext context, Exception exception) { }
    }

    private sealed record Harness(
        DataSession<SqliteProvider> Session, SqliteConnection Keeper, CountingInterceptor Interceptor);

    private static async Task<Harness> OpenAsync()
    {
        string cs = $"Data Source=cmdcover_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText =
                "CREATE TABLE cover_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL);" +
                "CREATE TABLE cover_soft (id INTEGER PRIMARY KEY, name TEXT NOT NULL, deleted_at TEXT);";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var interceptor = new CountingInterceptor();
        var options = new DbOptions
        {
            ConnectionString = cs,
            CommandInterceptors = [interceptor],
        };
        return new Harness(new DataSession<SqliteProvider>(conn, options, [], null), keeper, interceptor);
    }

    private static async Task SeedAsync(SqliteConnection keeper)
    {
        await using SqliteCommand seed = keeper.CreateCommand();
        seed.CommandText = "INSERT INTO cover_rows (id, name, score) VALUES (1, 'a', 10), (2, 'b', 20);";
        await seed.ExecuteNonQueryAsync();
    }

    private static async Task<T> WithSessionAsync<T>(Func<Harness, SqliteConnection, Task<T>> body)
    {
        Harness harness = await OpenAsync();
        await using var _keeper = harness.Keeper;
        await SeedAsync(harness.Keeper);
        return await body(harness, harness.Keeper);
    }

    [Test]
    public async Task PointReads_TriggerCommandEvents()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            _ = await h.Session.GetAsync<CoverRow>(1L);
            _ = await h.Session.GetAllAsync<CoverRow>();
            _ = await h.Session.GetByKeyManyAsync<CoverRow>([1L, 2L]);
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(3);
            await Assert.That(h.Interceptor.Kinds).Contains(CommandKind.Select);
            return 0;
        });
    }

    [Test]
    public async Task BuilderReads_TriggerCommandEvents()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            await h.Session.From<CoverRow>().Where($"score > {0L}").ToListAsync();
            await h.Session.From<CoverRow>().Where($"score > {0L}").FirstOrDefaultAsync();
            await h.Session.From<CoverRow>().CountAsync();
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(3);
            return 0;
        });
    }

    [Test]
    public async Task RawSqlReads_TriggerCommandEvents()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            _ = await h.Session.QueryAsync<CoverRow>($"SELECT id, name, score FROM cover_rows");
            _ = await h.Session.ScalarAsync<long>($"SELECT COUNT(*) FROM cover_rows");
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(2);
            return 0;
        });
    }

    [Test]
    public async Task SingleRowWrites_TriggerCommandEventsWithRows()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            var row = new CoverRow { Id = 3, Name = "c", Score = 30 };
            _ = await h.Session.InsertAsync(row);
            row.Name = "cc";
            _ = await h.Session.UpdateAsync(row);
            _ = await h.Session.DeleteAsync<CoverRow>(row.Id);
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(3);
            await Assert.That(h.Interceptor.Kinds).Contains(CommandKind.Insert);
            await Assert.That(h.Interceptor.Kinds).Contains(CommandKind.Update);
            await Assert.That(h.Interceptor.Kinds).Contains(CommandKind.Delete);
            await Assert.That(h.Interceptor.ExecutedCount).IsGreaterThanOrEqualTo(3);
            await Assert.That(h.Interceptor.Rows.Exists(static r => r is not null)).IsTrue();
            return 0;
        });
    }

    [Test]
    public async Task BulkWrites_TriggerCommandEvents()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            List<CoverRow> rows = [new() { Id = 10, Name = "x", Score = 1 }, new() { Id = 11, Name = "y", Score = 2 }];
            _ = await h.Session.BulkInsertAsync(rows);
            foreach (CoverRow row in rows)
                row.Score += 1;
            _ = await h.Session.BulkUpdateAsync(rows);
            _ = await h.Session.BulkDeleteAsync<CoverRow>([10L, 11L]);
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(3);
            return 0;
        });
    }

    [Test]
    public async Task RawExecuteAndBatch_TriggerCommandEvents()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            _ = await h.Session.ExecuteAsync($"UPDATE cover_rows SET score = score WHERE id = {1L}");
            using (SessionBatch<SqliteProvider> batch = h.Session.CreateBatch())
            {
                batch.Append($"UPDATE cover_rows SET score = {1L} WHERE id = {1L}");
                batch.Append($"UPDATE cover_rows SET score = {2L} WHERE id = {2L}");
                await batch.ExecuteNonQueryAsync();
            }
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(2);
            await Assert.That(h.Interceptor.Kinds).Contains(CommandKind.Raw);
            return 0;
        });
    }

    [Test]
    public async Task TransactionWrappedCommand_TriggersWithInTransaction()
    {
        await WithSessionAsync(async (h, _keeper) =>
        {
            using DbTransaction tx = await h.Session.BeginTransactionAsync();
            await h.Session.ExecuteAsync($"UPDATE cover_rows SET score = {5L} WHERE id = {1L}");
            await tx.CommitAsync();
            await Assert.That(h.Interceptor.ExecutingCount).IsGreaterThanOrEqualTo(1);
            await Assert.That(h.Interceptor.InTransactions).Contains(true);
            return 0;
        });
    }

    [Test]
    public async Task NoRegistration_ProducesNoEvents()
    {
        string cs = $"Data Source=cmdcover_none_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using var _keeper = keeper;
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE cover_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var session = new DataSession<SqliteProvider>(conn, new DbOptions { ConnectionString = cs }, [], null);

        // 未注册拦截器：内核走无拦截分支，不产生事件（仅验证不抛与可达）
        _ = await session.GetAllAsync<CoverRow>();
        await Assert.That(session.CommandInterceptorCountForTests).IsEqualTo(0);
    }
}

[Table("cover_rows")]
internal sealed partial class CoverRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("score")] public long Score { get; set; }
}
