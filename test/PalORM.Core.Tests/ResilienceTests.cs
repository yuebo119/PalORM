namespace PalORM.Core.Tests;

public sealed class ResilienceTests
{
    [Test]
    public async Task ExecuteAsync_Success_ReturnsResult()
    {
        var opts = new DbOptions { ConnectionString = "dummy", MaxRetries = 2 };
        var executor = new ResilienceExecutor(opts);
        int result = await executor.ExecuteAsync(async ct =>
        {
            await Task.CompletedTask;
            return 42;
        });
        await Assert.That(result).IsEqualTo(42);
    }

    [Test]
    public async Task Constructor_NegativeCommandTimeout_ThrowsAtConstruction()
    {
        // r19/ITM-696：直接构造未 Validate 的 options 时负值会在执行期 CancelAfter(负)
        // 抛 AOORE 且不指向配置——构造期拒绝（与 RetryBackoff 守卫同族）。
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            CommandTimeout = TimeSpan.FromSeconds(-1)
        };

        await Assert.That(() => new ResilienceExecutor(opts)).Throws<ArgumentOutOfRangeException>();
    }

    // ─── RES-003（2026-09-23）：退避抖动与整次操作总预算 ───────────────

    [Test]
    public async Task DefaultBackoff_HasJitterWithinHalfToFullBounds()
    {
        // 纯指数退避在多实例同时恢复时让所有客户端对齐到达、二次打垮刚恢复的服务；
        // 抖动把到达时间摊开（50%~100% 区间），上界不变。
        TimeSpan attempt0 = ResilienceExecutor.GetDefaultBackoff(0);
        TimeSpan attempt3 = ResilienceExecutor.GetDefaultBackoff(3);
        TimeSpan attempt18 = ResilienceExecutor.GetDefaultBackoff(18);

        await Assert.That(attempt0 >= TimeSpan.FromMilliseconds(50) && attempt0 <= TimeSpan.FromMilliseconds(100))
            .IsTrue();
        await Assert.That(attempt3 >= TimeSpan.FromMilliseconds(400) && attempt3 <= TimeSpan.FromMilliseconds(800))
            .IsTrue();
        await Assert.That(attempt18 >= TimeSpan.FromSeconds(15) && attempt18 <= TimeSpan.FromSeconds(30))
            .IsTrue();

        var seen = new HashSet<long>();
        for (int i = 0; i < 50; i++) seen.Add(ResilienceExecutor.GetDefaultBackoff(0).Ticks);
        await Assert.That(seen.Count).IsGreaterThan(1);
    }

    [Test]
    public async Task ExecuteAsync_OverallDeadline_StopsRetryingAndWrapsTimeout()
    {
        // 单次尝试超时不是总时长上界：默认 MaxRetries=3 时最坏墙钟 ≈ 4 × CommandTimeout + Σ退避。
        // 设总预算后必须收敛到预算，且不再重试。
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            CommandTimeout = TimeSpan.FromSeconds(30),
            MaxRetries = 3,
            RetryBackoff = _ => TimeSpan.Zero,
            OverallDeadline = TimeSpan.FromSeconds(1)
        };
        var executor = new ResilienceExecutor(opts, static _ => true);
        int attempts = 0;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        Exception? thrown = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await executor.ExecuteAsync(async ct =>
            {
                attempts++;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 0;
            }));

        await Assert.That((bool)thrown!.Data["PalORM.InfrastructureTimeout"]!).IsTrue();
        await Assert.That(thrown!.Message).Contains("overall deadline");
        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(elapsed.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ExecuteAsync_NoOverallDeadline_WrapsCommandTimeoutInstead()
    {
        // 总预算未设（Zero）时既有语义不变：仍按单次尝试超时包装（两条路径的消息口径可区分）
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            CommandTimeout = TimeSpan.FromMilliseconds(300),
            MaxRetries = 0
        };
        var executor = new ResilienceExecutor(opts, static _ => true);

        Exception? thrown = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await executor.ExecuteAsync(async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 0;
            }));

        await Assert.That(thrown!.Message).Contains("Command timed out");
    }

    [Test]
    public async Task ExecuteAsync_RetriesOnFailure()
    {
        var opts = new DbOptions { ConnectionString = "dummy", MaxRetries = 2 };
        var executor = new ResilienceExecutor(opts, static _ => true);
        int attempts = 0;
        int result = await executor.ExecuteAsync(_ =>
        {
            attempts++;
            if (attempts < 2) throw new InvalidOperationException("transient");
            return Task.FromResult(99);
        });
        await Assert.That(result).IsEqualTo(99);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task ExecuteAsync_DeterministicFailure_DoesNotRetry()
    {
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            MaxRetries = 3,
            RetryBackoff = _ => TimeSpan.Zero
        };
        var executor = new ResilienceExecutor(opts, static _ => false);
        int attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await executor.ExecuteAsync<int>(_ =>
            {
                attempts++;
                throw new InvalidOperationException("deterministic");
            });
        });

        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task ExecuteAsync_FinalFailure_AttemptsMaxRetriesPlusOneTimes()
    {
        for (int maxRetries = 0; maxRetries <= 2; maxRetries++)
        {
            var opts = new DbOptions
            {
                ConnectionString = "dummy",
                MaxRetries = maxRetries,
                RetryBackoff = _ => TimeSpan.Zero
            };
            var executor = new ResilienceExecutor(opts, static _ => true);
            int attempts = 0;

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await executor.ExecuteAsync<int>(_ =>
                {
                    attempts++;
                    throw new InvalidOperationException("fail");
                });
            });

            await Assert.That(attempts).IsEqualTo(maxRetries + 1);
        }
    }

    [Test]
    public async Task ExecuteAsync_NegativeRetryBackoff_ReportsBackoffConfig()
    {
        // ITM-605：自定义 RetryBackoff 返回负值时，ResilienceExecutor 包装守卫应抛
        // InvalidOperationException 指向 RetryBackoff 配置（带 attempt=N），
        // 不应让 Task.Delay 抛 AOORE("delay") 不指向配置。
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            MaxRetries = 1,
            RetryBackoff = _ => TimeSpan.FromSeconds(-1)
        };
        var executor = new ResilienceExecutor(opts, static _ => true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await executor.ExecuteAsync<int>(_ => throw new InvalidOperationException("trigger retry"));
        });
        await Assert.That(ex!.Message).Contains("RetryBackoff");
        await Assert.That(ex.Message).Contains("attempt=0");
    }

    [Test]
    public async Task Constructor_OverflowTimeoutSettings_ThrowsAtConstruction()
    {
        // 2026-10-22 审计 C5：CancelAfter 的 delay 上限是 uint.MaxValue-1 ms，
        // 与 ITM-749 的 ConnectionTimeout 同族；直接构造未 Validate 的 options 也要构造期拒绝。
        await Assert.That(() => new ResilienceExecutor(new DbOptions
        {
            ConnectionString = "dummy",
            CommandTimeout = TimeSpan.FromDays(50)
        })).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ExecuteAsync_OverflowRetryBackoff_ReportsBackoffConfig()
    {
        // 2026-10-22 审计 C5：ITM-605 的守卫只查负值；超大退避仍会让 Task.Delay 抛
        // AOORE("delay") 且不指向配置。构造期包装守卫应覆盖上界并带 attempt=N。
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            MaxRetries = 1,
            RetryBackoff = _ => TimeSpan.FromDays(50)
        };
        var executor = new ResilienceExecutor(opts, static _ => true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await executor.ExecuteAsync<int>(_ => throw new InvalidOperationException("trigger retry"));
        });
        await Assert.That(ex!.Message).Contains("RetryBackoff");
        await Assert.That(ex.Message).Contains("attempt=0");
    }
    [Test]
    public async Task DefaultBackoff_LargeAttempt_IsBoundedAndNonNegative()
    {
        TimeSpan delay = ResilienceExecutor.GetDefaultBackoff(100);

        await Assert.That(delay).IsGreaterThanOrEqualTo(TimeSpan.Zero);
        await Assert.That(delay).IsLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task GeneratedId_NormalizesSignedAndUnsignedProviderValues()
    {
        await Assert.That(DataSession<PalORM.Sqlite.SqliteProvider>.NormalizeGeneratedId(42L)).IsEqualTo(42L);
        await Assert.That(DataSession<PalORM.Sqlite.SqliteProvider>.NormalizeGeneratedId(42UL)).IsEqualTo(42L);
        await Assert.That(DataSession<PalORM.Sqlite.SqliteProvider>.NormalizeGeneratedId(42U)).IsEqualTo(42L);
        await Assert.That(DataSession<PalORM.Sqlite.SqliteProvider>.NormalizeGeneratedId(0UL)).IsNull();
        await Assert.That(() => DataSession<PalORM.Sqlite.SqliteProvider>.NormalizeGeneratedId(ulong.MaxValue))
            .Throws<OverflowException>();
    }
    [Test]
    public async Task ExecuteAsync_InternalTimeoutExhausted_ThrowsTimeoutException_NotBareOce()
    {
        var opts = new DbOptions
        {
            ConnectionString = "dummy",
            MaxRetries = 1,
            RetryBackoff = _ => TimeSpan.Zero,
            CommandTimeout = TimeSpan.FromMilliseconds(30),
        };
        var executor = new ResilienceExecutor(opts);

        // 操作只响应内部超时 token，调用方 ct 未取消 → 耗尽后应为 TimeoutException 而非裸 OCE
        var ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await executor.ExecuteAsync<int>(async innerCt =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, innerCt);
                return 0;
            }));
        await Assert.That(ex!.InnerException).IsTypeOf<TaskCanceledException>();
    }

    [Test]
    public async Task ExecuteAsync_CallerCancellation_StillThrowsOce()
    {
        var opts = new DbOptions { ConnectionString = "dummy", MaxRetries = 3 };
        var executor = new ResilienceExecutor(opts);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await executor.ExecuteAsync<int>(async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 0;
            }, cts.Token));
    }
}
