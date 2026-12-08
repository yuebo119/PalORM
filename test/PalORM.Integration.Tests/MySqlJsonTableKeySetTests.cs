using System.Runtime.CompilerServices;
using System.Text;
using PalORM.MySql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>C01（2026-12-06）：MySQL <c>JSON_TABLE</c> 键集合形态的真库锁定测试。
/// <para><b>立项依据</b>：<c>tmp/probe-json-table</c> 实测 20K 键 0.48×（快 2.1 倍）、
/// 驱动侧分配 0.8 KB → 0；结论登记 <c>perf-budgets.md</c> 与 <c>.ai/perf-ledger.md</c>。
/// 本组用例锁定三件事：①默认路径确实发出 <c>JSON_TABLE</c>（不是碰巧结果相同的 IN）；
/// ②读/删/类型化/字符串/租户/软删六个面的结果与契约一致；③强制回退 IN 形态与
/// JSON_TABLE 形态结果逐行等价（方言形态切换的等价性证明）。</para>
/// <para><b>20K 规模</b>：单批上限（20000）的边界与探针规模一致；种子用多值 INSERT
/// 每 1000 行一条（逐行 ExecuteAsync 会产生 20K 往返，测试耗时不可接受）。</para>
/// <para><b>串行槽</b>：与全库真库测试共享 "ExtBulkTable"（建表竞态，同
/// BulkUpdateTenantRoutingTests 的登记理由）。</para></summary>
[NotInParallel("ExtBulkTable")]
public sealed class MySqlJsonTableKeySetTests
{
    private static async Task SeedLongRowsAsync<TProvider>(
        DataSession<TProvider> db, string ddl, string table, int count)
        where TProvider : IDbProvider
    {
        await db.ExecuteAsync(FormattableStringFactory.Create(ddl));
        for (int start = 1; start <= count; start += 1000)
        {
            var sb = new StringBuilder("INSERT INTO ").Append(table).Append(" (id, label) VALUES ");
            int endInclusive = Math.Min(start + 999, count);
            for (int id = start; id <= endInclusive; id++)
            {
                if (id > start) sb.Append(',');
                sb.Append('(').Append(id).Append(",'row").Append(id).Append("')");
            }
            await db.ExecuteAsync(FormattableStringFactory.Create(sb.ToString()));
        }
    }

    private static List<object> Keys(int from, int to, bool reverse = false)
    {
        var keys = new List<object>(to - from + 1);
        for (long i = from; i <= to; i++) keys.Add(i);
        // 逆序是确定性的「非顺序」输入：只影响服务端展开顺序，不引入测试随机性
        if (reverse) keys.Reverse();
        return keys;
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ReadMany_JsonTableForm_20KKeys_ReturnsAllRows()
    {
        CommandSqlCapture capture = new();
        await using DataSession<MySqlProvider> db = await MySqlWithCaptureAsync(capture);
        try
        {
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_read20k;"
                + "CREATE TABLE palorm_jt_read20k (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_read20k",
                20_000);
            capture.Clear();

            List<JsonTabRead20KRow> rows = await db.GetByKeyManyAsync<JsonTabRead20KRow>(
                Keys(1, 20_000, reverse: true));

            await Assert.That(rows.Count).IsEqualTo(20_000);
            await Assert.That(rows.Select(static r => r.Id).Distinct().Count()).IsEqualTo(20_000);
            await Assert.That(rows.All(static r => r.Label == "row" + r.Id)).IsTrue();
            await Assert.That(capture.CountContaining("JSON_TABLE(")).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_read20k");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ReadMany_StringKey_JsonTableForm_ReturnsAllRows()
    {
        CommandSqlCapture capture = new();
        await using DataSession<MySqlProvider> db = await MySqlWithCaptureAsync(capture);
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_strkey");
            await db.ExecuteAsync(
                $"CREATE TABLE palorm_jt_strkey (id VARCHAR(64) PRIMARY KEY, label VARCHAR(32) NOT NULL)");
            for (int i = 1; i <= 500; i++)
            {
                string id = "key-" + i;
                await db.ExecuteAsync(
                    $"INSERT INTO palorm_jt_strkey (id, label) VALUES ({id}, {"row" + i})");
            }
            capture.Clear();

            var keys = new List<object>(500);
            for (int i = 1; i <= 500; i++) keys.Add("key-" + i);
            List<JsonTabStringKeyRow> rows = await db.GetByKeyManyAsync<JsonTabStringKeyRow>(keys);

            await Assert.That(rows.Count).IsEqualTo(500);
            await Assert.That(rows.All(static r => r.Label == "row" + r.Id["key-".Length..])).IsTrue();
            // 字符串键走 TEXT COLUMNS 形态（VARCHAR 截断会漏匹配长键）
            await Assert.That(capture.CountContaining("COLUMNS(v TEXT PATH '$')")).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_strkey");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ReadMany_MissingAndEmptyKeys_BehaveAsDocumented()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        try
        {
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_edge;"
                + "CREATE TABLE palorm_jt_edge (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_edge",
                10);

            List<JsonTabEdgeRow> partial = await db.GetByKeyManyAsync<JsonTabEdgeRow>(
                new List<object> { 3L, 999_999L });
            await Assert.That(partial.Count).IsEqualTo(1);
            await Assert.That(partial[0].Id).IsEqualTo(3L);

            List<JsonTabEdgeRow> empty = await db.GetByKeyManyAsync<JsonTabEdgeRow>(
                Array.Empty<object>());
            await Assert.That(empty.Count).IsEqualTo(0);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_edge");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_ReadMany_ForcedInFallback_MatchesJsonTable()
    {
        await using DataSession<MySqlProvider> db = await TestDb.MySqlAsync();
        try
        {
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_fallback;"
                + "CREATE TABLE palorm_jt_fallback (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_fallback",
                2000);
            var keys = Keys(1, 2000, reverse: true);

            List<JsonTabFallbackRow> jsonTableRows =
                await db.GetByKeyManyAsync<JsonTabFallbackRow>(keys);

            // 独立实体：能力位进程内单调，不能污染同实体其它用例（类内用例可并行）
            DataSession<MySqlProvider>.ForceInFormJsonTableForTests<JsonTabFallbackInRow>();
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_fallback_in;"
                + "CREATE TABLE palorm_jt_fallback_in (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_fallback_in",
                2000);
            List<JsonTabFallbackInRow> inFormRows =
                await db.GetByKeyManyAsync<JsonTabFallbackInRow>(keys);

            long[] jsonTableIds = [.. jsonTableRows.Select(static r => r.Id).OrderBy(static id => id)];
            long[] inFormIds = [.. inFormRows.Select(static r => r.Id).OrderBy(static id => id)];
            await Assert.That(inFormIds.Length).IsEqualTo(jsonTableIds.Length);
            for (int i = 0; i < inFormIds.Length; i++)
                await Assert.That(inFormIds[i]).IsEqualTo(jsonTableIds[i]);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_fallback");
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_fallback_in");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_BulkDelete_Physical_20KKeys_JsonTableForm()
    {
        CommandSqlCapture capture = new();
        await using DataSession<MySqlProvider> db = await MySqlWithCaptureAsync(capture);
        try
        {
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_del;"
                + "CREATE TABLE palorm_jt_del (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_del",
                20_000);
            capture.Clear();

            long affected = await db.BulkDeleteAsync<JsonTabDeleteRow>(Keys(1, 20_000, reverse: true));

            await Assert.That(affected).IsEqualTo(20_000L);
            long remaining = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM palorm_jt_del");
            await Assert.That(remaining).IsEqualTo(0L);
            await Assert.That(capture.CountContaining("JSON_TABLE(")).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_del");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_BulkDelete_SoftDelete_JsonTableForm_MarksRows()
    {
        CommandSqlCapture capture = new();
        await using DataSession<MySqlProvider> db = await MySqlWithCaptureAsync(capture);
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_softdel");
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE TABLE palorm_jt_softdel (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL, "
                + "deleted_at VARCHAR(32) NULL)"));
            for (int start = 1; start <= 1000; start += 500)
            {
                var sb = new StringBuilder(
                    "INSERT INTO palorm_jt_softdel (id, label, deleted_at) VALUES ");
                for (int id = start; id < start + 500; id++)
                {
                    if (id > start) sb.Append(',');
                    sb.Append('(').Append(id).Append(",'row").Append(id).Append("',NULL)");
                }
                await db.ExecuteAsync(FormattableStringFactory.Create(sb.ToString()));
            }
            capture.Clear();

            long affected = await db.BulkDeleteAsync<JsonTabSoftDeleteRow>(Keys(1, 500));

            await Assert.That(affected).IsEqualTo(500L);
            long marked = await db.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM palorm_jt_softdel WHERE deleted_at IS NOT NULL");
            long total = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM palorm_jt_softdel");
            await Assert.That(marked).IsEqualTo(500L);
            await Assert.That(total).IsEqualTo(1000L);
            await Assert.That(capture.CountContaining("UPDATE ")).IsEqualTo(1);
            await Assert.That(capture.CountContaining("JSON_TABLE(")).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_softdel");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_BulkDelete_TypedJsonTableForm_DeletesAllRows()
    {
        CommandSqlCapture capture = new();
        await using DataSession<MySqlProvider> db = await MySqlWithCaptureAsync(capture);
        try
        {
            await SeedLongRowsAsync(
                db,
                "DROP TABLE IF EXISTS palorm_jt_typed;"
                + "CREATE TABLE palorm_jt_typed (id BIGINT PRIMARY KEY, label VARCHAR(32) NOT NULL)",
                "palorm_jt_typed",
                1000);
            capture.Clear();

            long[] keys = [.. Enumerable.Range(1, 1000).Select(static i => (long)i)];
            long affected = await db.BulkDeleteAsync<JsonTabTypedRow, long>(keys);

            await Assert.That(affected).IsEqualTo(1000L);
            long remaining = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM palorm_jt_typed");
            await Assert.That(remaining).IsEqualTo(0L);
            await Assert.That(capture.CountContaining("JSON_TABLE(")).IsEqualTo(1);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_typed");
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    public async Task MySql_Tenant_JsonTableForm_CrossTenantZeroRows()
    {
        await using var db = await TestDb.MySqlAsync();
        try
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_tenant");
            await db.ExecuteAsync(FormattableStringFactory.Create(
                "CREATE TABLE palorm_jt_tenant (id BIGINT PRIMARY KEY, tenant_id INT NOT NULL, "
                + "label VARCHAR(32) NOT NULL)"));
            var sb = new StringBuilder("INSERT INTO palorm_jt_tenant (id, tenant_id, label) VALUES ");
            for (int id = 1; id <= 200; id++)
            {
                if (id > 1) sb.Append(',');
                sb.Append('(').Append(id).Append(',').Append(id <= 100 ? 1 : 2)
                  .Append(",'row").Append(id).Append("')");
            }
            await db.ExecuteAsync(FormattableStringFactory.Create(sb.ToString()));

            db.WithTenant(1L);
            // 租户 1 视角读 1..200：跨租户的 101..200 不得可见
            List<JsonTabTenantRow> visible = await db.GetByKeyManyAsync<JsonTabTenantRow>(Keys(1, 200));
            await Assert.That(visible.Count).IsEqualTo(100);
            await Assert.That(visible.All(static r => r.TenantId == 1L)).IsTrue();

            // 租户 1 删 1..200：只删本租户 100 行
            long affected = await db.BulkDeleteAsync<JsonTabTenantRow>(Keys(1, 200));
            await Assert.That(affected).IsEqualTo(100L);
            long remaining = await db.ScalarAsync<long>($"SELECT COUNT(*) FROM palorm_jt_tenant");
            await Assert.That(remaining).IsEqualTo(100L);
        }
        finally
        {
            await db.ExecuteAsync($"DROP TABLE IF EXISTS palorm_jt_tenant");
        }
    }

    private static async Task<DataSession<MySqlProvider>> MySqlWithCaptureAsync(
        CommandSqlCapture capture)
        => await DataSession<MySqlProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = TestEnvironment.ResolveMySqlConnectionString(),
            CommandInterceptors = [capture],
        });
}

/// <summary>命令 SQL 捕获器：按片段统计执行过的 SQL，用于锁定「默认走 JSON_TABLE」。</summary>
internal sealed class CommandSqlCapture : ICommandInterceptor
{
    private readonly List<string> _sqls = [];
    private int _failedCount;

    public void Clear()
    {
        lock (_sqls) _sqls.Clear();
    }

    public int CountContaining(string fragment)
    {
        lock (_sqls) return _sqls.Count(sql => sql.Contains(fragment, StringComparison.Ordinal));
    }

    public void OnExecuting(in CommandContext context)
    {
        lock (_sqls) _sqls.Add(context.Sql);
    }

    public void OnExecuted(in CommandContext context, in CommandResult result)
    {
        // 本夹具只关心执行前 SQL 文本
    }

    /// <summary>失败事件计数（批量失败分支的拦截器断言用）。</summary>
    public int FailedCount
    {
        get { lock (_sqls) return _failedCount; }
    }

    public void OnFailed(in CommandContext context, Exception exception)
    {
        lock (_sqls) _failedCount++;
    }
}

[Table("palorm_jt_read20k")]
internal sealed partial class JsonTabRead20KRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_strkey")]
internal sealed partial class JsonTabStringKeyRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public string Id { get; set; } = "";

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_edge")]
internal sealed partial class JsonTabEdgeRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_fallback")]
internal sealed partial class JsonTabFallbackRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_fallback_in")]
internal sealed partial class JsonTabFallbackInRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_del")]
internal sealed partial class JsonTabDeleteRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_softdel")]
[SoftDelete]
internal sealed partial class JsonTabSoftDeleteRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";

    [Column("deleted_at")]
    public string? DeletedAt { get; set; }
}

[Table("palorm_jt_typed")]
internal sealed partial class JsonTabTypedRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

[Table("palorm_jt_tenant")]
[TenantAware]
internal sealed partial class JsonTabTenantRow
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("tenant_id")]
    public long TenantId { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}
