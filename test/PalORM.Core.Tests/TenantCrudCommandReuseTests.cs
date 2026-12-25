using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

// PALORM005（N+1 检测）：本组观察点正是"循环内连续同租户 CRUD 命中/重建复用槽"——循环是被测行为的载体。
#pragma warning disable PALORM005

namespace PalORM.Core.Tests;

/// <summary>P01（2026-12-25）：多租户 CRUD 命令复用——解除 tenantFiltered 一刀切排除后，
/// Upsert/Update/GetByKey/Delete/SoftDelete 五槽对租户实体启用固定布局复用
/// （行/键参数 + 末位 @__tenant0），WithTenant 切换租户或租户类型时统一失效槽位。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "夹具：conn/keeper 所有权移交 DataSession，由测试 await using 释放。")]
public sealed class TenantCrudCommandReuseTests
{
    private const string DdlMain =
        "CREATE TABLE tcr_tenant_rows (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, name TEXT NOT NULL, qty INTEGER NOT NULL)";

    private const string DdlAll =
        DdlMain + "; CREATE TABLE tcr_tenant_soft_rows (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, qty INTEGER NOT NULL, deleted_at TEXT NULL)";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "ddl 仅由本测试类内的常量字面量传入，不来自任何外部输入。")]
    private static async Task<(DataSession<SqliteProvider> Session, SampleInterceptor Interceptor, SqliteConnection Keeper)>
        CreateSessionAsync(string ddl)
    {
        string cs = $"Data Source=tcr_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (DbCommand setup = keeper.CreateCommand())
        {
            setup.CommandText = ddl;
            await setup.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var interceptor = new SampleInterceptor();
        var session = new DataSession<SqliteProvider>(
            conn,
            new DbOptions { ConnectionString = cs, CommandInterceptors = [interceptor], MaxRetries = 0 },
            [], null);
        return (session, interceptor, keeper);
    }

    [Test]
    public async Task CrudCommandReuse_TenantEntity_ReusesPromotedCommandWritesFixedSlots()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(DdlMain);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (1, 't1', 'a', 0)");
            session.WithTenant("t1");
            interceptor.Samples.Clear();

            for (int i = 1; i <= 5; i++)
            {
                int affected = await session.UpdateAsync(
                    new TenantReuseRow { Id = 1, TenantId = "t1", Name = "n" + i, Qty = i });
                await Assert.That(affected).IsEqualTo(1);
            }

            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(1);
            List<CapturedCommandSample> updates = interceptor.Samples
                .Where(static s => s.Kind == CommandKind.Update).ToList();
            await Assert.That(updates.Count).IsEqualTo(5);
            foreach (CapturedCommandSample sample in updates)
            {
                await Assert.That(sample.ParameterCount).IsEqualTo(4)
                    .Because("P01：租户 UPDATE 复用池固定为 SET 列 2 + 主键 1 + 末位租户参数 1");
                await Assert.That(sample.LastParameterName).IsEqualTo("@__tenant0");
                await Assert.That(sample.LastParameterValue).IsEqualTo("t1");
            }
            await Assert.That(ReferenceEquals(updates[2].LastParameter, updates[3].LastParameter)).IsTrue();
            await Assert.That(ReferenceEquals(updates[3].LastParameter, updates[4].LastParameter)).IsTrue();
            await Assert.That(ReferenceEquals(updates[0].LastParameter, updates[2].LastParameter)).IsFalse()
                .Because("P01：前两次未晋升（新建命令），第三次起复用同一命令的参数池实例");

            long qty = await session.ScalarAsync<long>($"SELECT qty FROM tcr_tenant_rows WHERE id = 1");
            await Assert.That(qty).IsEqualTo(5L);
        }
    }

    [Test]
    public async Task CrudCommandReuse_TenantSwitch_UpdatesTenantValueWithoutLeak()
    {
        var (session, _, keeper) = await CreateSessionAsync(DdlMain);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (1, 't1', 'a', 0)");
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (2, 't2', 'b', 0)");

            session.WithTenant("t1");
            for (int i = 1; i <= 5; i++)
                _ = await session.UpdateAsync(new TenantReuseRow { Id = 1, TenantId = "t1", Name = "a", Qty = i });
            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(1);

            session.WithTenant("t2");
            await Assert.That(session.CrudReuseSlotsEmptyForTests).IsTrue()
                .Because("P01：WithTenant 必须 Dispose 并清空全部 CRUD 复用槽");
            for (int i = 1; i <= 3; i++)
            {
                int affected = await session.UpdateAsync(
                    new TenantReuseRow { Id = 2, TenantId = "t2", Name = "b", Qty = 7 });
                await Assert.That(affected).IsEqualTo(1);
            }
            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(2);

            // 跨租户主键（t1 的 id=1）在 t2 会话下更新 0 行——租户参数值已更新为 t2，无泄漏
            int cross = await session.UpdateAsync(
                new TenantReuseRow { Id = 1, TenantId = "t2", Name = "hack", Qty = 99 });
            await Assert.That(cross).IsEqualTo(0);
            long qty1 = await session.ScalarAsync<long>($"SELECT qty FROM tcr_tenant_rows WHERE id = 1");
            long qty2 = await session.ScalarAsync<long>($"SELECT qty FROM tcr_tenant_rows WHERE id = 2");
            await Assert.That(qty1).IsEqualTo(5L);
            await Assert.That(qty2).IsEqualTo(7L);
        }
    }

    [Test]
    public async Task CrudCommandReuse_TenantTypeSwitch_StringToInt_InvalidatesAndRebuildsSlot()
    {
        var (session, _, keeper) = await CreateSessionAsync(DdlMain);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (1, 't1', 'a', 0)");

            session.WithTenant("t1");
            for (int i = 1; i <= 5; i++)
                _ = await session.UpdateAsync(new TenantReuseRow { Id = 1, TenantId = "t1", Name = "a", Qty = i });
            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(1);

            session.WithTenant(42);
            await Assert.That(session.CrudReuseSlotsEmptyForTests).IsTrue();
            for (int i = 0; i < 3; i++)
            {
                int affected = await session.UpdateAsync(
                    new TenantReuseRow { Id = 1, TenantId = "42", Name = "a", Qty = i });
                await Assert.That(affected).IsEqualTo(0);
            }
            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(2)
                .Because("P01：租户值类型切换后槽被清空并重建，不把 int 值写进旧 string 强类型参数");
        }
    }

    [Test]
    public async Task CrudCommandReuse_TenantAllFiveSlots_Work()
    {
        var (session, interceptor, keeper) = await CreateSessionAsync(DdlAll);
        await using var _keeper = keeper;
        await using (session)
        {
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (1, 't1', 'a', 0)");
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_rows (id, tenant_id, name, qty) VALUES (2, 't1', 'b', 0)");
            await session.ExecuteAsync(
                $"INSERT INTO tcr_tenant_soft_rows (id, tenant_id, qty, deleted_at) VALUES (10, 't1', 0, NULL)");
            session.WithTenant("t1");
            interceptor.Samples.Clear();

            for (int i = 0; i < 5; i++)
                await Assert.That(await session.GetAsync<TenantReuseRow>(1L)).IsNotNull();
            for (int i = 1; i <= 5; i++)
                await Assert.That(await session.UpdateAsync(
                    new TenantReuseRow { Id = 1, TenantId = "t1", Name = "n" + i, Qty = i })).IsEqualTo(1);
            for (int i = 1; i <= 5; i++)
            {
                TenantReuseRow saved = await session.SaveAsync(
                    new TenantReuseRow { Id = 1, TenantId = "t1", Name = "u" + i, Qty = i + 10 });
                await Assert.That(saved.Id).IsEqualTo(1);
            }
            for (int i = 0; i < 5; i++)
                _ = await session.DeleteAsync<TenantReuseRow>(2L);
            for (int i = 0; i < 5; i++)
                _ = await session.DeleteAsync<TenantSoftReuseRow>(10L);

            await Assert.That(session.ReusableCommandPromotionCount).IsEqualTo(5)
                .Because("P01：GetByKey/Update/Upsert/Delete/SoftDelete 五槽各晋升一次并复用");

            foreach (CommandKind kind in (CommandKind[])
                     [CommandKind.Select, CommandKind.Update, CommandKind.Upsert, CommandKind.Delete])
            {
                List<CapturedCommandSample> samples = interceptor.Samples
                    .Where(sample => sample.Kind == kind).ToList();
                await Assert.That(samples.Count).IsGreaterThanOrEqualTo(5);
                foreach (CapturedCommandSample sample in samples)
                {
                    await Assert.That(sample.LastParameterName).IsEqualTo("@__tenant0")
                        .Because($"P01：{kind} 槽复用池末位参数恒为租户参数");
                    await Assert.That(sample.LastParameterValue).IsEqualTo("t1");
                }
            }
            await Assert.That(interceptor.Samples
                .Where(static sample => sample.Kind == CommandKind.Delete)
                .All(static sample => sample.ParameterCount == 2)).IsTrue();
            await Assert.That(interceptor.Samples
                .Where(static sample => sample.Kind == CommandKind.Select)
                .All(static sample => sample.ParameterCount == 2)).IsTrue();

            long deletedAtSet = await session.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM tcr_tenant_soft_rows WHERE deleted_at IS NOT NULL");
            await Assert.That(deletedAtSet).IsEqualTo(1L);
            long physicalGone = await session.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM tcr_tenant_rows WHERE id = 2");
            await Assert.That(physicalGone).IsEqualTo(0L);
        }
    }
}

internal sealed class CapturedCommandSample
{
    public CommandKind Kind { get; init; }
    public int ParameterCount { get; init; }
    public string? LastParameterName { get; init; }
    public object? LastParameterValue { get; init; }
    public DbParameter? LastParameter { get; init; }
}

internal sealed class SampleInterceptor : ICommandInterceptor
{
    public readonly List<CapturedCommandSample> Samples = [];

    public void OnExecuting(in CommandContext context)
    {
        DbParameterCollection? parameters = context.Parameters;
        DbParameter? last = parameters is { Count: > 0 } ? parameters[parameters.Count - 1] : null;
        Samples.Add(new CapturedCommandSample
        {
            Kind = context.Kind,
            ParameterCount = parameters?.Count ?? 0,
            LastParameterName = last?.ParameterName,
            LastParameterValue = last?.Value,
            LastParameter = last,
        });
    }

    public void OnExecuted(in CommandContext context, in CommandResult result) { }

    public void OnFailed(in CommandContext context, Exception exception) { }
}

[TenantAware]
[Table("tcr_tenant_rows")]
internal sealed partial class TenantReuseRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }

    [Required] [Column("tenant_id")] public string TenantId { get; set; } = "";

    [Column("name")] public string Name { get; set; } = "";

    [Column("qty")] public long Qty { get; set; }
}

[TenantAware]
[SoftDelete]
[Table("tcr_tenant_soft_rows")]
internal sealed partial class TenantSoftReuseRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }

    [Required] [Column("tenant_id")] public string TenantId { get; set; } = "";

    [Column("qty")] public long Qty { get; set; }

    [Column("deleted_at")] public string? DeletedAt { get; set; }
}
