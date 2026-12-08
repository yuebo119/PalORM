using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：多键点读的<b>弹性编排</b>（事务直路 / 首发失败重试 /
/// 总预算回退执行器）与非默认键 <b>UPSERT 的唯一冲突转译</b>。
/// <para><b>缺口来源</b>：既有弹性测试用成功路径（首发直路命中），事务内多键读、
/// 首发瞬时失败后的续跑、<c>OverallDeadline</c> 强制走执行器三条分支都未执行；
/// <c>SaveAsync</c> 的唯一索引冲突（非主键约束）也没有用例。</para>
/// <para><b>断言什么</b>：重试后结果完整（瞬时失败不吞行）；总预算路径成功；唯一冲突
/// 转译为 <see cref="UniqueConstraintViolationException"/>（rather than 原始驱动异常）。</para></summary>
internal sealed class CrudResilienceCoverageTests
{
    private static FormattableString Sql(string text) => FormattableStringFactory.Create(text);

    /// <summary>事务内多键点读：activeTransaction 非空 → 直路（不走弹性执行器）。</summary>
    [Test]
    public async Task GetByKeyMany_InTransaction_TakesDirectPath()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=res_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync(Sql("CREATE TABLE res_rows (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO res_rows (id, v) VALUES (1, 10), (2, 20)"));

        await using var tx = await session.BeginTransactionAsync();
        List<ResRow> rows = await session.GetByKeyManyAsync<ResRow>(new List<object> { 1L, 2L });
        await tx.RollbackAsync();

        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows.Select(static r => r.Id).Order().SequenceEqual(new long[] { 1, 2 })).IsTrue();
    }

    /// <summary>首发瞬时失败（SQLITE_BUSY）后续跑剩余重试：结果完整。</summary>
    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "FaultyConnection 包装层由 DataSession 持有并在会话释放时 Dispose（与 FaultInjectionFixtures 同口径）")]
    public async Task GetByKeyMany_TransientFirstFailure_RetriesAndSucceeds()
    {
        await using var keeper = new SqliteConnection("Data Source=:memory:");
        await keeper.OpenAsync();
        await using (DbCommand ddl = keeper.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE res_retry_rows (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)";
            await ddl.ExecuteNonQueryAsync();
            ddl.CommandText = "INSERT INTO res_retry_rows (id, v) VALUES (1, 10), (2, 20)";
            await ddl.ExecuteNonQueryAsync();
        }
        var wrapper = new TestSupport.FaultInjection.FaultyConnection(keeper)
            .FailOnceOnCommand(1, new SqliteException("database is locked", 5));
        await using var session = new DataSession<SqliteProvider>(wrapper, new DbOptions
        {
            ConnectionString = "Data Source=:memory:",
            MaxRetries = 2,
            CircuitBreakerThreshold = 0,
        }, [], null);

        List<ResRetryRow> rows = await session.GetByKeyManyAsync<ResRetryRow>(new List<object> { 1L, 2L });

        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows.Any(static r => r.Id == 2L)).IsTrue();
    }

    /// <summary>总预算（OverallDeadline）>0 → 首发直路禁用，走执行器 fallback 分支。</summary>
    [Test]
    public async Task GetByKeyMany_OverallDeadline_UsesExecutorFallback()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = $"Data Source=res_dl_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
                MaxRetries = 2,
                CircuitBreakerThreshold = 0,
                OverallDeadline = TimeSpan.FromSeconds(30),
            });
        await session.ExecuteAsync(Sql("CREATE TABLE res_deadline_rows (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO res_deadline_rows (id, v) VALUES (3, 30)"));

        List<ResDeadlineRow> rows = await session.GetByKeyManyAsync<ResDeadlineRow>(new List<object> { 3L });

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].V).IsEqualTo(30);
    }

    /// <summary>SaveAsync（UPSERT）撞非主键唯一约束：转译为 UniqueConstraintViolationException。</summary>
    [Test]
    public async Task SaveAsync_UniqueIndexConflict_ThrowsUniqueConstraintViolation()
    {
        await using DataSession<SqliteProvider> session = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = $"Data Source=res_up_{Guid.NewGuid():N};Mode=Memory;Cache=Shared" });
        await session.ExecuteAsync(Sql(
            "CREATE TABLE res_upsert_rows (id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE, v INTEGER NOT NULL)"));
        await session.ExecuteAsync(Sql("INSERT INTO res_upsert_rows (id, code, v) VALUES (1, 'dup', 10)"));

        // 新 id 但相同的 code → 唯一索引冲突（UPSERT 只处理主键冲突）
        Exception? ex = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
            await session.SaveAsync(new ResUpsertRow { Id = 2, Code = "dup", V = 20 }));

        await Assert.That(ex!.InnerException).IsNotNull();
        long count = await session.ScalarAsync<long>(Sql("SELECT COUNT(*) FROM res_upsert_rows"));
        await Assert.That(count).IsEqualTo(1L);
    }
}

[Table("res_rows")]
internal sealed partial class ResRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("res_retry_rows")]
internal sealed partial class ResRetryRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("res_deadline_rows")]
internal sealed partial class ResDeadlineRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("v")] public int V { get; set; }
}

[Table("res_upsert_rows")]
internal sealed partial class ResUpsertRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("code")] public string Code { get; set; } = "";
    [Column("v")] public int V { get; set; }
}
