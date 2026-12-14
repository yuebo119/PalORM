#pragma warning disable CS0618 // IQueryInterceptor 自 7.2.0 标 Obsolete（v9 删除）；本用例锁定其既有的 OnAfter 异常契约
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>Q10（2026-12-12 全量重读审计缺陷 Q11）：<c>IQueryInterceptor.OnAfter</c> 抛异常时
/// 观测单独归类为后置拦截器失败。
/// <para>修复前：模板先置 outcome=success 再调 OnAfter，异常被 catch-when 过滤器
///（outcome != "success"）放过——观测误记 success、OnError 不触发；现在 outcome 记
/// "interceptor_after_error"，异常原样传播，且不触发 OnError（避免拦截器异常递归通知）。</para></summary>
public sealed class OnAfterFailureObservationTests
{
    [Test]
    public async Task OnAfterThrows_PropagatesWithoutOnError_AndSessionStaysUsable()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS oafe_probe (Id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await db.InsertAsync(new OafeProbe { Id = 1, Name = "a" });

        var interceptor = new ThrowOnceOnAfterInterceptor();
        db.AddInterceptor(interceptor);

        // 第一次：core 已产出数据，OnAfter 抛异常沿调用方传播（builder 查询走 ExecutionTemplate；
        // 直查族 GetAsync 是独立路径，不在本用例覆盖面内）
        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await db.From<OafeProbe>().Where($"Id = {1L}").ToListAsync());
        await Assert.That(thrown!.Message).IsEqualTo("after-boom");
        // OnError 不得被调用（拦截器自己的异常不再递归通知）
        await Assert.That(interceptor.OnErrorCount).IsEqualTo(0);
        await Assert.That(interceptor.AfterCount).IsEqualTo(1);

        // 会话未被判死、数据仍可读（"数据已返回"的可用面证据）
        List<OafeProbe> rows = await db.From<OafeProbe>().Where($"Id = {1L}").ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("a");
    }

    private sealed class ThrowOnceOnAfterInterceptor : IQueryInterceptor
    {
        public int AfterCount;
        public int OnErrorCount;

        public void OnBefore(QueryContext context)
        {
        }

        public void OnAfter(QueryContext context, TimeSpan elapsed, int rowCount)
        {
            AfterCount++;
            if (AfterCount == 1)
            {
                throw new InvalidOperationException("after-boom");
            }
        }

        public void OnError(QueryContext context, Exception exception) => OnErrorCount++;
    }
}

[Table("oafe_probe")]
internal sealed partial class OafeProbe
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}
