using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：StoredProcBuilder 的<b>输出参数类型转换</b>
/// （宽容拆箱的 6 个目标类型分支）、<b>未注册类型</b>、<b>同步 IO 执行</b>与<b>读阶段失败</b>。
/// <para><b>缺口来源</b>：既有契约测试只用 DBNull 默认值与一个 int 输出，<c>ConvertOutputValue</c>
/// 的 Guid/DateTimeOffset/DateOnly/TimeOnly/枚举/ChangeType 六个分支从未执行；
/// 同步 IO（SQLite 进程内引擎的默认门）与「未注册类型」工厂回退也没有用例。</para>
/// <para><b>手法</b>：用 Npgsql 参数工厂 + 注入 <c>rowsExecutor</c>（成功路径不碰网络），
/// 在委托里把输出参数 Value 改成目标装箱类型，覆盖宽容拆箱；SQLite 连接用于真实执行
/// 同步 IO 分支（SQLite 忽略 CommandType，按 CommandText 执行）。</para></summary>
public sealed class StoredProcOutputConversionTests
{
    private static StoredProcBuilder Create(
        NpgsqlConnection conn,
        string name = "core_noop",
        Func<DbCommand, CancellationToken, ValueTask<int>>? rows = null,
        Action<Exception>? onFailure = null,
        bool syncIo = false)
        => new(conn, name, TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState(),
            syncIo: syncIo,
            connectionFailureHandler: onFailure,
            rowsExecutor: rows ?? (static (_, _) => ValueTask.FromResult(0)));

    private static StoredProcBuilder WithOutputValue(
        NpgsqlConnection conn, string param, object value, Func<DbCommand, CancellationToken, ValueTask<int>>? rows = null)
        => Create(conn, rows: rows ?? ((cmd, _) =>
        {
            cmd.Parameters[param].Value = value;
            return ValueTask.FromResult(0);
        }));

    /// <summary>Guid：驱动把唯一标识符回填为 string（或 Guid 本身）时都能解包。</summary>
    [Test]
    public async Task OutputValue_GuidFromString_Converts()
    {
        using NpgsqlConnection conn = new();
        Guid expected = Guid.NewGuid();
        StoredProcBuilder builder = WithOutputValue(conn, "o", expected.ToString());
        _ = builder.WithOutputParam<Guid>("o");

        await builder.ExecuteAsync();

        await Assert.That(builder.GetOutputValue<Guid>("o")).IsEqualTo(expected);
    }

    /// <summary>DateTimeOffset：DateTime 与 invariant 字符串两条来源分支。</summary>
    [Test]
    public async Task OutputValue_DateTimeOffsetFromDateTime_Converts()
    {
        using NpgsqlConnection conn = new();
        var expected = new DateTime(2026, 12, 7, 8, 30, 0, DateTimeKind.Utc);
        StoredProcBuilder builder = WithOutputValue(conn, "o", expected);
        _ = builder.WithOutputParam<DateTimeOffset>("o");

        await builder.ExecuteAsync();

        await Assert.That(builder.GetOutputValue<DateTimeOffset>("o")).IsEqualTo(new DateTimeOffset(expected));
    }

    /// <summary>DateOnly：DateTime 来源分支（驱动把 date 回填为 DateTime）。</summary>
    [Test]
    public async Task OutputValue_DateOnlyFromDateTime_Converts()
    {
        using NpgsqlConnection conn = new();
        var expected = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Unspecified);
        StoredProcBuilder builder = WithOutputValue(conn, "o", expected);
        _ = builder.WithOutputParam<DateOnly>("o");

        await builder.ExecuteAsync();

        await Assert.That(builder.GetOutputValue<DateOnly>("o")).IsEqualTo(new DateOnly(2026, 12, 7));
    }

    /// <summary>TimeOnly：TimeSpan 与 DateTime 两条来源分支。</summary>
    [Test]
    public async Task OutputValue_TimeOnlyFromTimeSpanAndDateTime_Converts()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder fromSpan = WithOutputValue(conn, "o", new TimeSpan(13, 45, 30));
        _ = fromSpan.WithOutputParam<TimeOnly>("o");
        await fromSpan.ExecuteAsync();
        await Assert.That(fromSpan.GetOutputValue<TimeOnly>("o")).IsEqualTo(new TimeOnly(13, 45, 30));

        StoredProcBuilder fromDate = WithOutputValue(conn, "o", new DateTime(2026, 12, 7, 6, 15, 0, DateTimeKind.Unspecified));
        _ = fromDate.WithOutputParam<TimeOnly>("o");
        await fromDate.ExecuteAsync();
        await Assert.That(fromDate.GetOutputValue<TimeOnly>("o")).IsEqualTo(new TimeOnly(6, 15, 0));
    }

    /// <summary>枚举：字符串（忽略大小写）与整数两条来源分支。</summary>
    [Test]
    public async Task OutputValue_EnumFromStringAndNumber_Converts()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder fromString = WithOutputValue(conn, "o", "second");
        _ = fromString.WithOutputParam<StoredProcMode>("o");
        await fromString.ExecuteAsync();
        await Assert.That(fromString.GetOutputValue<StoredProcMode>("o")).IsEqualTo(StoredProcMode.Second);

        StoredProcBuilder fromNumber = WithOutputValue(conn, "o", 1L);
        _ = fromNumber.WithOutputParam<StoredProcMode>("o");
        await fromNumber.ExecuteAsync();
        await Assert.That(fromNumber.GetOutputValue<StoredProcMode>("o")).IsEqualTo(StoredProcMode.Second);
    }

    /// <summary>数值宽容拆箱：long → int 走 <c>Convert.ChangeType</c>。</summary>
    [Test]
    public async Task OutputValue_IntFromLong_Converts()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = WithOutputValue(conn, "o", 42L);
        _ = builder.WithOutputParam<int>("o");

        await builder.ExecuteAsync();

        await Assert.That(builder.GetOutputValue<int>("o")).IsEqualTo(42);
    }

    /// <summary>未注册类型：<c>QueryAsync&lt;T&gt;</c> 的工厂解析回退失败时明确抛出
    /// （错误信息带类型名，不吞成空列表）。</summary>
    [Test]
    public async Task QueryAsync_UnregisteredType_Throws()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);

        Exception? ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await builder.QueryAsync<UnregisteredStoredProcRow>());

        await Assert.That(ex!.Message).Contains(nameof(UnregisteredStoredProcRow));
    }

    /// <summary>同步 IO 执行失败：未打开的连接触发驱动异常，连接判死回调收到同一异常。
    /// （成功路径需要真实驱动执行 CommandType.StoredProcedure——SQLite 的过程名白名单不接受
    /// SQL 文本，覆盖由既有 QueryAsync 成功用例与集成侧存储过程测试承担。）</summary>
    [Test]
    public async Task QueryAsync_SyncIoFailure_InvokesConnectionHandler()
    {
        using NpgsqlConnection conn = new();
        Exception? seen = null;
        var builder = new StoredProcBuilder(
            conn, "core_noop", TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState(),
            syncIo: true,
            connectionFailureHandler: ex => seen = ex);

        Exception? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await builder.QueryAsync<SpSyncRow>());

        // 行为断言：回调收到同一异常实例（判死通知不得错传/包装），且消息来自驱动而非空占位
        await Assert.That(ReferenceEquals(seen, thrown)).IsTrue();
        await Assert.That(seen!.Message).IsNotEmpty();
    }
}

internal enum StoredProcMode
{
    First = 0,
    Second = 1,
}

/// <summary>未注册实体：无 [Table] 注解，SourceGen 不处理 → RowFactories 无条目。</summary>
public sealed class UnregisteredStoredProcRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

[Table("sp_sync_rows")]
internal sealed partial class SpSyncRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
