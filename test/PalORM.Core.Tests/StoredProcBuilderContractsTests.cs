using Npgsql;

namespace PalORM.Core.Tests;

/// <summary>StoredProcBuilder 契约补测（2026-12-06，T1-diff 缺口轮）：
/// ① 过程名白名单的合法与非法形态；② 输出参数的可空泛型解包与未登记类型分支；
/// ③ 未执行读取、名字不存在、DBNull 默认值三个读取分支；④ 一次性契约；
/// ⑤ 执行失败回调（FLT4-4）与读阶段失败回调（M12）。
/// SQLite 驱动不支持 Output 参数与 StoredProcedure 命令类型，故用 Npgsql 类型搭配注入的
/// 执行委托：成功路径不碰网络，失败路径用未打开连接的驱动异常驱动。</summary>
public sealed class StoredProcBuilderContractsTests
{
    private static StoredProcBuilder Create(
        NpgsqlConnection conn,
        string name = "core_noop",
        Action<Exception>? onFailure = null,
        Func<System.Data.Common.DbCommand, CancellationToken, ValueTask<int>>? rows = null)
        => new(conn, name, TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState(),
            connectionFailureHandler: onFailure,
            rowsExecutor: rows ?? (static (_, _) => ValueTask.FromResult(0)));

    [Test]
    [Arguments("proc")]
    [Arguments("dbo.proc")]
    [Arguments("_p1")]
    [Arguments("s.p.r")]
    public async Task ProcedureName_Valid_Accepted(string name)
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn, name);

        await Assert.That(await builder.ExecuteAsync()).IsEqualTo(0)
            .Because("合法过程名应可构造并执行");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("1abc")]
    [Arguments("a b")]
    [Arguments("a.")]
    [Arguments(".a")]
    [Arguments("a-b")]
    [Arguments("a..b")]
    public async Task ProcedureName_Invalid_Throws(string name)
    {
        using NpgsqlConnection conn = new();

        await Assert.That(() => Create(conn, name)).Throws<ArgumentException>();
    }

    [Test]
    public async Task ProcedureName_Null_Throws()
    {
        using NpgsqlConnection conn = new();

        await Assert.That(() => Create(conn, null!)).Throws<ArgumentException>();
    }

    [Test]
    public async Task GetOutputValue_BeforeExecute_Throws()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        builder.WithOutputParam<int>("out1");

        await Assert.That(() => builder.GetOutputValue<int>("out1"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task GetOutputValue_UnknownName_AfterExecute_Throws()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        builder.WithOutputParam<int?>("out1");
        await builder.ExecuteAsync();

        await Assert.That(() => builder.GetOutputValue<int>("missing"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task GetOutputValue_DbNull_ReturnsDefault_ForNullableAndUnmapped()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        builder.WithOutputParam<string>("s");
        builder.WithOutputParam<byte[]>("bin");
        builder.WithOutputParam<object>("unknown");
        await builder.ExecuteAsync();

        await Assert.That(builder.GetOutputValue<string>("s")).IsNull();
        await Assert.That(builder.GetOutputValue<byte[]>("bin")).IsNull();
        await Assert.That(builder.GetOutputValue<object>("unknown")).IsNull();
    }

    [Test]
    public async Task Execute_Twice_ThrowsSingleUse()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        await builder.ExecuteAsync();

        await Assert.That(async () => await builder.ExecuteAsync())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Execute_Failure_InvokesConnectionFailureHandler()
    {
        using NpgsqlConnection conn = new();
        Exception? seen = null;
        StoredProcBuilder builder = Create(conn, onFailure: ex => seen = ex,
            rows: static (_, _) => ValueTask.FromException<int>(new InvalidOperationException("boom")));

        await Assert.That(async () => await builder.ExecuteAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(seen!).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task QueryAsync_UnregisteredType_Throws()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);

        await Assert.That(async () => await builder.QueryAsync<UnregisteredProcRow>())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task QueryAsync_ClosedConnection_InvokesHandler()
    {
        using NpgsqlConnection conn = new();
        Exception? seen = null;
        var builder = new StoredProcBuilder(conn, "core_noop", TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState(),
            connectionFailureHandler: ex => seen = ex);

        await Assert.That(async () => await builder.QueryAsync<CompiledRow>())
            .Throws<Exception>();
        await Assert.That(seen!).IsTypeOf<InvalidOperationException>()
            .Because("读阶段打开失败须通知会话判死（M12）");
    }

    [Test]
    public async Task QueryAsync_Failure_MarksExecuted_SoSecondCallThrowsSingleUse()
    {
        using NpgsqlConnection conn = new();
        var builder = new StoredProcBuilder(conn, "core_noop", TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState());

        try { await builder.QueryAsync<CompiledRow>(); } catch (Exception) { /* 连接未打开属预期 */ }

        await Assert.That(async () => await builder.ExecuteAsync())
            .Throws<InvalidOperationException>();
    }
}

/// <summary>未在 SourceGen 注册表登记的类型：QueryAsync 必须在元数据校验处失败。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
    Justification = "Negative-test fixture: passed only as a type argument (unregistered type path); never instantiated by design.")]
internal sealed class UnregisteredProcRow
{
    public long Id { get; set; }
}
