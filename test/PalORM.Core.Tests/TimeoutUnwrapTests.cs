using System.Data.Common;

namespace PalORM.Core.Tests;

/// <summary>F05（2026-12-09，P1-03）：超时解包判据——只有"驱动异常（DbException）包裹的
/// 未标记内层超时"才改写为基础设施超时；用户业务异常内层恰为 TimeoutException 时原样传播。</summary>
public sealed class TimeoutUnwrapTests
{
    /// <summary>驱动异常的最小替身（DbException 不可直接实例化；CA1032 要求的标准构造仅为
    /// 分析器合规，测试只用 message+inner 形态）。</summary>
    private sealed class FakeDriverException : DbException
    {
        public FakeDriverException() { }

        public FakeDriverException(string message) : base(message) { }

        public FakeDriverException(string message, Exception? inner) : base(message, inner) { }
    }

    [Test]
    public async Task UserExceptionWithTimeoutInner_IsNotRewritten()
    {
        var userException = new InvalidOperationException(
            "business failure", new TimeoutException("inner timeout"));

        TimeoutException? mapped = CommandTimeoutNormalizer.NormalizeOnce(
            userException, startTimestamp: 0, timeoutSeconds: 0);

        await Assert.That(mapped).IsNull()
            .Because("非 DbException 载体不做超时解包——用户业务异常原样传播");
    }

    [Test]
    public async Task DriverExceptionWithUnmarkedTimeoutInner_IsUnwrapped()
    {
        var driverException = new FakeDriverException(
            "driver failure", new TimeoutException("driver timeout"));

        TimeoutException? mapped = CommandTimeoutNormalizer.NormalizeOnce(
            driverException, startTimestamp: 0, timeoutSeconds: 0);

        await Assert.That(mapped).IsNotNull();
        await Assert.That(mapped!.Data.Contains("PalORM.InfrastructureTimeout")).IsTrue();
        await Assert.That(mapped.InnerException).IsSameReferenceAs(driverException);
    }

    [Test]
    public async Task DriverExceptionWithMarkedTimeoutInner_IsNotUnwrappedAgain()
    {
        var marked = new TimeoutException("already palorm timeout");
        marked.Data["PalORM.InfrastructureTimeout"] = true;
        var driverException = new FakeDriverException("driver failure", marked);

        TimeoutException? mapped = CommandTimeoutNormalizer.NormalizeOnce(
            driverException, startTimestamp: 0, timeoutSeconds: 0);

        await Assert.That(mapped).IsNull()
            .Because("已带基础设施标记的内层超时不重复解包（幂等）");
    }
}
