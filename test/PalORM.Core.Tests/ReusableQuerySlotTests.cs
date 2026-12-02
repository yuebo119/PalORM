using Microsoft.Data.Sqlite;
using PalORM;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>A9（2026-10-01 全 API 逐项轮）：读查询命令复用槽（PL-2 泛化）的行为锁定——
/// 晋升（同 SQL 第 3 次）、复用命中的参数重挂正确性（改值后返回新结果）、
/// 交替形状安全性、并行读作用域禁用、会话 Dispose 释放。
/// <para>循环内的 PALORM005（N+1 检测）以局部 pragma 精确抑制：被测行为正是
/// "同会话循环执行同形状查询"的复用本身（非反模式；对齐 GetByKeyCommandReuseTests 先例）。</para></summary>
public sealed class ReusableQuerySlotTests
{
    private static DataSession<SqliteProvider> NewSession(SqliteConnection conn)
        => new(conn, new DbOptions { ConnectionString = conn.ConnectionString },
            [], null);

    private static async Task<SqliteConnection> NewConnWithRowsAsync()
    {
        var conn = new SqliteConnection($"Data Source=rqs_{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        try
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE rqs_rows(id INTEGER PRIMARY KEY, name TEXT NOT NULL, qty INTEGER NOT NULL);
                INSERT INTO rqs_rows(id, name, qty) VALUES (1, 'a', 5), (2, 'b', 50), (3, 'c', 500);
                """;
            await cmd.ExecuteNonQueryAsync();
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    [Test]
    public async Task SameShape_ThreeRuns_PromotesCommandIntoSlot()
    {
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        for (int run = 0; run < 3; run++)
        {
#pragma warning disable PALORM005
            _ = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
#pragma warning restore PALORM005
        }

        await Assert.That(session._querySlot!.Command).IsNotNull();
        await Assert.That(session._querySlot!.ServedOps)
            .IsGreaterThanOrEqualTo(ReusableQuerySlot.PromotionThreshold);
    }

    [Test]
    public async Task SameShape_DifferentValues_ReusedCommandReturnsFilteredResults()
    {
        // 参数重挂正确性（最重要）：第 2/3 次走复用命令，参数值变化后结果必须随参数变——
        // 若复用时未清/未重挂参数，将返回首次的行集（静默错）。
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        List<RqsProbeRow> first = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
        await Assert.That(first.Count).IsEqualTo(2);
        List<RqsProbeRow> second = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
        await Assert.That(second.Count).IsEqualTo(2);
        List<RqsProbeRow> third = await session.From<RqsProbeRow>().Where($"qty > {100}").ToListAsync();
        await Assert.That(third.Count).IsEqualTo(1);
        await Assert.That(third[0].Name).IsEqualTo("c");
    }

    [Test]
    public async Task AlternatingShapes_ResultsStayCorrect()
    {
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        // A/B 形状交替：单槽抖动场景——每次都可能是"未晋升→新建+替换"，结果必须恒正确
        for (int round = 0; round < 4; round++)
        {
#pragma warning disable PALORM005
            List<RqsProbeRow> byQty = await session.From<RqsProbeRow>()
                .Where($"qty > {20}").OrderBy(r => r.Id).ToListAsync();
#pragma warning restore PALORM005

            await Assert.That(byQty.Count).IsEqualTo(2);

#pragma warning disable PALORM005
            RqsProbeRow? one = await session.From<RqsProbeRow>()
                .Where($"id = {1}").FirstOrDefaultAsync();
#pragma warning restore PALORM005
            await Assert.That(one).IsNotNull();
            await Assert.That(one!.Name).IsEqualTo("a");
        }
    }

    [Test]
    public async Task AlternatingShapes_PerShapeCounting_NeverPromotes()
    {
        // C15（2026-10-12 全量审读修复）：晋升计数按形状——交替形态（A/B/A/B…）永不晋升，
        // 保持每操作新建命令。原实现计数全体未命中：交替形态总第 3 次操作后每次未命中都
        // Dispose+重建晋升命令（比不晋升更差），本断言在旧实现上为红（Command 非空）。
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        for (int round = 0; round < 6; round++)
        {
#pragma warning disable PALORM005
            _ = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
            _ = await session.From<RqsProbeRow>().Where($"name = {"b"}").ToListAsync();
#pragma warning restore PALORM005
        }

        await Assert.That(session._querySlot!.Command).IsNull();
    }

    [Test]
    public async Task DirectAndBuilderReuse_StringNullIntSequence_DoesNotBypassTypeGuard()
    {
        // C4（2026-12-03）：string -> null -> int 序列不得穿透 ReusableQuerySlot 类型守卫
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        // 先晋升 Builder 复用槽（第 3 次起晋升并绑定 string 参数）
        for (int i = 0; i < 4; i++)
        {
#pragma warning disable PALORM005
            _ = await session.From<RqsProbeRow>().Where($"name = {"a"}").ToListAsync();
#pragma warning restore PALORM005
        }
        await Assert.That(session._querySlot!.Command).IsNotNull();
        // 传入 null 擦除参数 Value
        _ = await session.From<RqsProbeRow>().Where($"name = {(string?)null}").ToListAsync();
        // 传入 int：必须触发类型快照失配并回退新建命令，槽内旧命令参数不能被覆写为 int
        _ = await session.From<RqsProbeRow>().Where($"name = {123}").ToListAsync();
        await Assert.That(session._querySlot!.Command!.Parameters[0].Value).IsEqualTo(DBNull.Value);

        // 直查路径同款验证
        for (int i = 0; i < 4; i++)
        {
#pragma warning disable PALORM005
            _ = await session.QueryAsync<RqsProbeRow>($"SELECT id, name, qty FROM rqs_rows WHERE name = {"a"}");
#pragma warning restore PALORM005
        }
        await Assert.That(session._querySlot!.Command).IsNotNull();
        _ = await session.QueryAsync<RqsProbeRow>($"SELECT id, name, qty FROM rqs_rows WHERE name = {(string?)null}");
        _ = await session.QueryAsync<RqsProbeRow>($"SELECT id, name, qty FROM rqs_rows WHERE name = {456}");
        await Assert.That(session._querySlot!.Command!.Parameters[0].Value).IsEqualTo(DBNull.Value);
    }

    [Test]
    public async Task SingleKeyReuse_IntKeyAndConverterLongKey_NeverSkipConverterAfterPromotion()
    {
        // C5（2026-12-03）：int 主键实体或带 ValueConverter 的 long 主键实体，
        // 传 long 键连续调用 5 次（跨第 3 次晋升阈值），第 4-5 次仍须执行转换与溢出检查。
        await using var conn = new SqliteConnection($"Data Source=c5_{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE c5_int_pk(id INTEGER PRIMARY KEY, label TEXT NOT NULL);
                INSERT INTO c5_int_pk(id, label) VALUES (1, 'one');
                CREATE TABLE c5_conv_long_pk(id INTEGER PRIMARY KEY, label TEXT NOT NULL);
                INSERT INTO c5_conv_long_pk(id, label) VALUES (1001, 'shifted');
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        await using var session = NewSession(conn);

        // 1) int 主键实体：前 4 次传 1L 触发晋升，第 5 次传超 int 范围的 long 必须仍抛 OverflowException
        for (int i = 0; i < 4; i++)
        {
#pragma warning disable PALORM005
            C5IntPkRow? found = await session.GetAsync<C5IntPkRow>(1L);
#pragma warning restore PALORM005
            await Assert.That(found).IsNotNull();
        }
        await Assert.ThrowsAsync<OverflowException>(async () =>
            await session.GetAsync<C5IntPkRow>((long)int.MaxValue + 10L));

        // 2) 带 ValueConverter(+1000) 的 long 主键实体：传 1L 连续 5 次，第 4-5 次必须仍加 1000 命中 id=1001
        for (int i = 0; i < 5; i++)
        {
#pragma warning disable PALORM005
            C5ConvLongPkRow? found = await session.GetAsync<C5ConvLongPkRow>(1L);
#pragma warning restore PALORM005
            await Assert.That(found).IsNotNull();
            await Assert.That(found!.Label).IsEqualTo("shifted");
        }
    }

    [Test]
    public async Task ParallelReadScope_DisablesPromotion()
    {
        await using var conn = await NewConnWithRowsAsync();
        await using var session = NewSession(conn);

        await using (session.ForParallelReads())
        {
            for (int run = 0; run < 3; run++)
            {
#pragma warning disable PALORM005
                _ = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
#pragma warning restore PALORM005
            }
            // 并行读作用域内并发 reader 不能共用命令 → 不晋升（槽保持空）
            await Assert.That(session._querySlot!.Command).IsNull();
        }

        // 作用域退出后恢复晋升
        for (int run = 0; run < 3; run++)
        {
#pragma warning disable PALORM005
            _ = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
#pragma warning restore PALORM005
        }
        await Assert.That(session._querySlot!.Command).IsNotNull();
    }

    [Test]
    public async Task SessionDispose_ReleasesPromotedCommand()
    {
        var conn = await NewConnWithRowsAsync();
        var session = NewSession(conn);

        for (int run = 0; run < 3; run++)
        {
#pragma warning disable PALORM005
            _ = await session.From<RqsProbeRow>().Where($"qty > {20}").ToListAsync();
#pragma warning restore PALORM005
        }
        await Assert.That(session._querySlot!.Command).IsNotNull();

        await session.DisposeAsync();
        // DisposeReusableQueryCommandAsync 释放命令并清槽引用（幂等）
        await Assert.That(session._querySlot!.Command).IsNull();
        await conn.DisposeAsync();
    }
}

[Table("rqs_rows")]
internal sealed partial class RqsProbeRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("qty")]
    public int Qty { get; set; }
}

[Table("c5_int_pk")]
internal sealed partial class C5IntPkRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    public int Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}

internal sealed class C5ShiftLongConverter : IValueConverter<long, long>
{
    public long ToProvider(long value) => value + 1000L;
    public long FromProvider(long value) => value - 1000L;
}

[Table("c5_conv_long_pk")]
internal sealed partial class C5ConvLongPkRow
{
    [Key(AutoIncrement = false)]
    [Column("id")]
    [Converter(typeof(C5ShiftLongConverter))]
    public long Id { get; set; }

    [Column("label")]
    public string Label { get; set; } = "";
}
