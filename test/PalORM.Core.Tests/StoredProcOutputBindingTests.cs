using System.Data;
using System.Data.Common;
using Npgsql;

namespace PalORM.Core.Tests;

[Projection]
internal sealed class SpOutRow
{
    public long Id { get; set; }
}

/// <summary>D（7.9.0）：StoredProcBuilder 输出参数绑定——WithInputOutputParam 与完成回调重载。
/// <para>用注入的 rowsExecutor / readerExecutor 驱动两条执行路径（不访问网络）；真库 PG/MySQL
/// 的 OUT/INOUT 用例见 Integration.Tests。</para></summary>
public sealed class StoredProcOutputBindingTests
{
    private static StoredProcBuilder Create(
        NpgsqlConnection conn,
        Func<DbCommand, CancellationToken, ValueTask<int>>? rows = null,
        Func<DbCommand, CancellationToken, ValueTask<CommandReader>>? reader = null)
        => new(conn, "core_proc", TimeSpan.FromSeconds(5),
            static (n, v) => new NpgsqlParameter(n, v ?? DBNull.Value),
            new SessionOperationState(),
            rowsExecutor: rows ?? (static (_, _) => ValueTask.FromResult(0)),
            readerExecutor: reader);

    private static DbParameter FindParameter(DbCommand command, string name)
    {
        for (int i = 0; i < command.Parameters.Count; i++)
        {
            if (command.Parameters[i].ParameterName == name)
                return command.Parameters[i];
        }
        throw new InvalidOperationException($"Parameter '{name}' not found.");
    }

    [Test]
    public async Task ExecuteAsync_OutputCallback_InvokedOnceWithValue()
    {
        using NpgsqlConnection conn = new();
        int calls = 0;
        int? received = null;
        StoredProcBuilder builder = Create(conn, rows: (cmd, _) =>
        {
            FindParameter(cmd, "out1").Value = 42;
            return ValueTask.FromResult(0);
        });
        builder.WithOutputParam<int?>("out1", value =>
        {
            calls++;
            received = value;
        });

        await builder.ExecuteAsync();

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(received).IsEqualTo(42);
        await Assert.That(builder.GetOutputValue<int?>("out1")).IsEqualTo(42);
    }

    [Test]
    public async Task ExecuteAsync_OutputCallback_DbNull_ReceivesDefault()
    {
        using NpgsqlConnection conn = new();
        int calls = 0;
        int? received = -1;
        StoredProcBuilder builder = Create(conn);
        builder.WithOutputParam<int?>("out1", value =>
        {
            calls++;
            received = value;
        });

        await builder.ExecuteAsync();

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(received).IsNull();
    }

    [Test]
    public async Task ExecuteAsync_OutputCallbackException_Propagates()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        builder.WithOutputParam<int>("out1", _ => throw new InvalidOperationException("callback failed"));

        await Assert.That(async () => await builder.ExecuteAsync())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ExecuteAsync_Failure_DoesNotInvokeOutputCallback()
    {
        using NpgsqlConnection conn = new();
        bool called = false;
        StoredProcBuilder builder = Create(conn,
            rows: static (_, _) => ValueTask.FromException<int>(new InvalidOperationException("boom")));
        builder.WithOutputParam<int>("out1", _ => called = true);

        await Assert.That(async () => await builder.ExecuteAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(called).IsFalse();
    }

    [Test]
    public async Task QueryAsync_OutputCallback_InvokedOnceAfterRowsMaterialized()
    {
        using NpgsqlConnection conn = new();
        int calls = 0;
        long? received = null;
        using var table = new DataTable();
        table.Columns.Add("Id", typeof(long));
        table.Rows.Add(7L);
        StoredProcBuilder builder = Create(conn, reader: (cmd, _) =>
        {
            FindParameter(cmd, "out1").Value = 77L;
            return ValueTask.FromResult(new CommandReader { Reader = table.CreateDataReader() });
        });
        builder.WithOutputParam<long?>("out1", value =>
        {
            calls++;
            received = value;
        });

        List<SpOutRow> rows = await builder.QueryAsync<SpOutRow>();

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].Id).IsEqualTo(7L);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(received).IsEqualTo(77L);
    }

    [Test]
    public async Task QueryAsync_ReaderFailure_DoesNotInvokeOutputCallback()
    {
        using NpgsqlConnection conn = new();
        bool called = false;
        StoredProcBuilder builder = Create(conn,
            reader: static (_, _) => ValueTask.FromException<CommandReader>(
                new InvalidOperationException("reader failed")));
        builder.WithOutputParam<int>("out1", _ => called = true);

        await Assert.That(async () => await builder.QueryAsync<SpOutRow>())
            .Throws<InvalidOperationException>();
        await Assert.That(called).IsFalse();
    }

    [Test]
    public async Task QueryAsync_OutputCallbackException_Propagates()
    {
        using NpgsqlConnection conn = new();
        using var table = new DataTable();
        table.Columns.Add("Id", typeof(long));
        table.Rows.Add(1L);
        StoredProcBuilder builder = Create(conn,
            reader: (_, _) => ValueTask.FromResult(new CommandReader { Reader = table.CreateDataReader() }));
        builder.WithOutputParam<int>("out1", _ => throw new InvalidOperationException("callback failed"));

        await Assert.That(async () => await builder.QueryAsync<SpOutRow>())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithInputOutputParam_SetsDirectionAndInitialValue_AndReadsOutput()
    {
        using NpgsqlConnection conn = new();
        ParameterDirection? direction = null;
        object? initial = null;
        StoredProcBuilder builder = Create(conn, rows: (cmd, _) =>
        {
            DbParameter parameter = cmd.Parameters[0];
            direction = parameter.Direction;
            initial = parameter.Value;
            parameter.Value = 9;
            return ValueTask.FromResult(0);
        });
        builder.WithInputOutputParam("io", 7);

        await builder.ExecuteAsync();

        await Assert.That(direction).IsEqualTo(ParameterDirection.InputOutput);
        await Assert.That(initial).IsEqualTo(7);
        await Assert.That(builder.GetOutputValue<int>("io")).IsEqualTo(9);
    }

    [Test]
    public async Task WithInputOutputParam_BeforeExecute_GetOutputValueThrows()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);
        builder.WithInputOutputParam("io", 7);

        await Assert.That(() => builder.GetOutputValue<int>("io"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithOutputParam_Callback_UnsupportedType_ThrowsAtDeclaration()
    {
        using NpgsqlConnection conn = new();
        StoredProcBuilder builder = Create(conn);

        await Assert.That(() => builder.WithOutputParam<object>("out1", _ => { }))
            .Throws<ArgumentException>();
        await Assert.That(() => builder.WithOutputParam<int>("out1", null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithOutputParam_Callback_EnumAndNullableSupported()
    {
        using NpgsqlConnection conn = new();
        SpOutStatus? received = null;
        StoredProcBuilder builder = Create(conn, rows: (cmd, _) =>
        {
            FindParameter(cmd, "out1").Value = "Ready";
            return ValueTask.FromResult(0);
        });
        builder.WithOutputParam<SpOutStatus?>("out1", value => received = value);

        await builder.ExecuteAsync();

        await Assert.That(received).IsEqualTo(SpOutStatus.Ready);
    }
}

internal enum SpOutStatus
{
    Idle,
    Ready,
}
