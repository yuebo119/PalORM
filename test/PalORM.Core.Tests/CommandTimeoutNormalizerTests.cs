using System.Diagnostics;

namespace PalORM.Core.Tests;

/// <summary>D4/D7 归一的语义边界（2026-11-01）。集成用例 E4 覆盖真库路径；这里锁住四条判据：
/// 成功返回也要判耗时、内层超时解包、未越线的异常原样上抛、起点为 0 时判定整体关闭。
/// 背景：E4_MySql 偶发失败（驱动中断返回部分结果，耗时判定落在截止线之前），根因是调用点
/// 把 Begin 放在实参第二位，窗口被进入方法的同步段截短；修复后本组与 E4 一起防回归。</summary>
public sealed class CommandTimeoutNormalizerTests
{
    private static long TimestampAgo(TimeSpan ago)
        => Stopwatch.GetTimestamp() - (long)(ago.TotalSeconds * Stopwatch.Frequency);

    [Test]
    public async Task SuccessWithinDeadline_ReturnsValue()
    {
        long start = Stopwatch.GetTimestamp();
        int value = await CommandTimeoutNormalizer.RunAsync(new ValueTask<int>(42), start, 5);
        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task SuccessPastDeadline_ThrowsTimeout()
    {
        long start = TimestampAgo(TimeSpan.FromSeconds(2));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(new ValueTask<int>(42), start, 1))
            .Throws<TimeoutException>();
    }

    [Test]
    public async Task SuccessWithinToleranceWindow_ThrowsTimeout()
    {
        // F15 锁定（2026-12-04，P1-11）：MySQL 驱动在 0.988~0.993s 中断查询并返回部分结果
        //（不抛异常）——成功路径必须与异常路径同用含 50ms 容差的截止线，否则部分结果被当作
        // 成功返回（静默数据错误）。
        long start = TimestampAgo(TimeSpan.FromMilliseconds(980));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(new ValueTask<int>(42), start, 1))
            .Throws<TimeoutException>();
    }

    [Test]
    public async Task SuccessJustBeforeToleranceWindow_ReturnsValue()
    {
        // 容差只覆盖最后 50ms：0.50s 完成的 1s 超时查询必须正常返回（起点取 0.50s 而非 0.90s——
        // 后者距容差线仅 50ms，全量并行负载下测试自身执行延迟即可越过截止线造成假红）。
        long start = TimestampAgo(TimeSpan.FromMilliseconds(500));
        int value = await CommandTimeoutNormalizer.RunAsync(new ValueTask<int>(42), start, 1);
        await Assert.That(value).IsEqualTo(42);
    }

    /// <summary>驱动异常的最小替身——F05（2026-12-09）起解包只对 DbException 载体生效，
    /// 原用例用 InvalidOperationException 模拟驱动包裹，按真实驱动形态（NpgsqlException/
    /// MySqlException 均派生 DbException）改用本替身。</summary>
    private sealed class DriverLikeException : System.Data.Common.DbException
    {
        public DriverLikeException() { }

        public DriverLikeException(string message) : base(message) { }

        public DriverLikeException(string message, Exception? inner) : base(message, inner) { }
    }

    [Test]
    public async Task InnerTimeoutException_IsUnwrapped()
    {
        long start = Stopwatch.GetTimestamp();
        Task<int> wrapped = Task.FromException<int>(
            new DriverLikeException("outer", new TimeoutException("inner")));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(wrapped, start, 5))
            .Throws<TimeoutException>();
    }

    [Test]
    public async Task UserExceptionWithTimeoutInner_PropagatesUnchanged()
    {
        long start = Stopwatch.GetTimestamp();
        Task<int> wrapped = Task.FromException<int>(
            new InvalidOperationException("user", new TimeoutException("inner")));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(wrapped, start, 5))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NonTimeoutExceptionBeforeDeadline_PropagatesUnchanged()
    {
        long start = Stopwatch.GetTimestamp();
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("boom"));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(failed, start, 5))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NonTimeoutExceptionPastDeadline_IsNormalizedToTimeout()
    {
        long start = TimestampAgo(TimeSpan.FromSeconds(2));
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("driver interrupt"));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(failed, start, 1))
            .Throws<TimeoutException>();
    }

    /// <summary>驱动提前量容差（2026-11-07 全量实测）：MySqlConnector 在 1 秒超时下于
    /// 0.988~0.993 秒抛 1317，比调用方观测的截止线早 7~12 ms；严格 <c>&gt;=</c> 会把中断
    /// 当成真实 SQL 错误。容差内（约 0.96 s）必须归一时超。</summary>
    [Test]
    public async Task NonTimeoutException_JustBeforeDeadline_WithinTolerance_IsNormalized()
    {
        long start = TimestampAgo(TimeSpan.FromMilliseconds(960));
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("driver interrupt"));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(failed, start, 1))
            .Throws<TimeoutException>();
    }

    /// <summary>容差外（约 0.50 s，距截止线 450 ms）仍是真实错误语义：原样上抛，
    /// 防止容差把「早于超时返回的 SQL 错误」吞成超时。起点取 0.50s 而非 0.90s——后者距
    /// 容差线（0.95s）仅 50ms，全量并行负载下测试自身执行延迟即可造成假红。</summary>
    [Test]
    public async Task NonTimeoutException_ClearlyBeforeDeadline_PropagatesUnchanged()
    {
        long start = TimestampAgo(TimeSpan.FromMilliseconds(500));
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("boom"));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(failed, start, 1))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ZeroTimestamp_DisablesElapsedCheck()
    {
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("boom"));
        await Assert.That(async () => await CommandTimeoutNormalizer.RunAsync(failed, 0L, 1))
            .Throws<InvalidOperationException>();
    }

    /// <summary>L1 锁定（c0409c3）：归一化的 TimeoutException 必须打 PalORM.InfrastructureTimeout
    /// 标记，调用方据此归入熔断。撤掉 Data[...] = true 即红。</summary>
    [Test]
    public async Task NormalizedTimeout_CarriesInfrastructureMarker()
    {
        long start = TimestampAgo(TimeSpan.FromSeconds(2));
        Task<int> failed = Task.FromException<int>(new InvalidOperationException("driver interrupt"));
        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(
            async () => await CommandTimeoutNormalizer.RunAsync(failed, start, 1));
        await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
    }

    /// <summary>Q04（2026-12-12 全量重读审计缺陷 Q5）：读入口的 D4 解包窗口只在 PG 且设置了
    /// 命令超时时启用——SQLite 无网络超时语义保持零开销，MySQL 走 D7 的完整判定窗口。</summary>
    [Test]
    public async Task RequiresReadUnwrapCheck_OnlyPostgreSqlWithTimeout()
    {
        await Assert.That(CommandTimeoutNormalizer.RequiresReadUnwrapCheck(SqlDialect.PostgreSql, 30)).IsTrue();
        await Assert.That(CommandTimeoutNormalizer.RequiresReadUnwrapCheck(SqlDialect.PostgreSql, 0)).IsFalse();
        await Assert.That(CommandTimeoutNormalizer.RequiresReadUnwrapCheck(SqlDialect.MySql, 30)).IsFalse();
        await Assert.That(CommandTimeoutNormalizer.RequiresReadUnwrapCheck(SqlDialect.Sqlite, 30)).IsFalse();
    }

    /// <summary>Q04：D4 解包的唯一实现点——驱动异常（DbException）内层超时归一为带
    /// PalORM.InfrastructureTimeout 标记的 TimeoutException；用户业务异常内层恰为超时时
    /// 原样放行（F05 口径）；内层已带标记不重复解包（幂等）。</summary>
    [Test]
    public async Task UnwrapDriverTimeout_MarksInfrastructureTimeout_AndSkipsNonDriverExceptions()
    {
        var driver = new TestDbException(new TimeoutException("command timeout"));
        TimeoutException? unwrapped = CommandTimeoutNormalizer.UnwrapDriverTimeout(driver);
        await Assert.That(unwrapped).IsNotNull();
        await Assert.That(unwrapped!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
        await Assert.That(unwrapped.InnerException).IsSameReferenceAs(driver);

        // F05：非 DbException 的业务异常不误改写成基础设施超时
        var business = new InvalidOperationException("handler", new TimeoutException("inner"));
        await Assert.That(CommandTimeoutNormalizer.UnwrapDriverTimeout(business)).IsNull();

        // 幂等：内层已带标记不再解包
        var marked = new TimeoutException("already normalized");
        marked.Data["PalORM.InfrastructureTimeout"] = true;
        await Assert.That(CommandTimeoutNormalizer.UnwrapDriverTimeout(new TestDbException(marked))).IsNull();

        // 无内层超时的驱动异常原样放行
        await Assert.That(CommandTimeoutNormalizer.UnwrapDriverTimeout(
            new TestDbException(new InvalidOperationException("sql error")))).IsNull();
    }

    /// <summary>Q04：仅解包窗口（startTimestamp = 0）——驱动内层超时被归一，但耗时判定不启用
    /// （未计时的普通异常原样上抛）。</summary>
    [Test]
    public async Task RunAsync_ZeroTimestamp_StillUnwrapsDriverTimeout()
    {
        Task<int> failed = Task.FromException<int>(new TestDbException(new TimeoutException("pg command timeout")));
        TimeoutException? ex = await Assert.ThrowsAsync<TimeoutException>(
            async () => await CommandTimeoutNormalizer.RunAsync(failed, 0L, 30));
        await Assert.That(ex!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
    }

    /// <summary>D4 测试用驱动异常（<see cref="System.Data.Common.DbException"/> 是抽象类）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:ImplementStandardExceptionConstructors",
        Justification = "测试专用异常：只用于构造带指定内层的驱动异常形态，不需要标准构造族。")]
    private sealed class TestDbException(Exception inner) : System.Data.Common.DbException(inner.Message, inner);
}
