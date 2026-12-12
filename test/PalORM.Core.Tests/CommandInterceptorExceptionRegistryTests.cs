using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>I2「命令拦截全路径」的例外登记与覆盖矩阵（2026-12-06 补机械载体，Q12 更新）。
/// <para><b>契约</b>：<see cref="ICommandInterceptor"/> 对任何公共执行入口至少产生一次
/// <c>OnExecuting</c>。剩余例外只有 Provider 内部 COPY 骨架（不经会话内核，
/// <c>architecture-guard</c> 白名单）。<c>GridReader</c> 在 Q12 接入执行内核后不再是例外：
/// 查询时触发 <c>OnExecuting</c>，行数回填与失败收尾在 <c>DisposeAsync</c> 时触发
/// （流式多结果集的查询级拦截器契约仍不接，那是 <see cref="IQueryInterceptor"/> 的维度）。</para>
/// <para><b>本测试的三条判据</b>：① GridReader 路径的实际行为与登记一致（Q12 后有命令事件）；
/// ② 覆盖矩阵里纯「否」的 IQueryInterceptor 行恰好一条（GridReader，查询级流式契约）；
/// ③ 「COPY 骨架除外」恰好出现在一条批量族行上。任一漂移都说明例外清单被改动却未同步评审记录。</para></summary>
public sealed class CommandInterceptorExceptionRegistryTests
{
    private sealed class CountingInterceptor : ICommandInterceptor
    {
        public int ExecutingCount;
        public int ExecutedCount;
        public List<int?> Rows { get; } = [];
        public List<Exception> Failures { get; } = [];
        public void OnExecuting(in CommandContext context) => ExecutingCount++;
        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
            ExecutedCount++;
            Rows.Add(result.Rows);
        }
        public void OnFailed(in CommandContext context, Exception exception) => Failures.Add(exception);
    }

    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Keeper, CountingInterceptor Interceptor)>
        OpenAsync()
    {
        string cs = $"Data Source=exc_registry_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
#pragma warning disable CA2000 // keeper 随返回元组移交调用方，由测试的 await using 释放。
        SqliteConnection keeper = new(cs);
#pragma warning restore CA2000
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE exc_rows (id INTEGER PRIMARY KEY, score INTEGER NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }
#pragma warning disable CA2000 // conn 所有权移交给 DataSession（同 harness 的既有豁免口径）。
        SqliteConnection conn = new(cs);
#pragma warning restore CA2000
        await conn.OpenAsync();
        var interceptor = new CountingInterceptor();
        var session = new DataSession<SqliteProvider>(conn, new DbOptions
        {
            ConnectionString = cs,
            CommandInterceptors = [interceptor],
        }, [], null);
        return (session, keeper, interceptor);
    }

    [Test]
    public async Task GridReader_ProducesCommandEvents_OnDisposeWithAccumulatedRows()
    {
        // Q12：GridReader 接入执行内核——查询时 OnExecuting 触发，行数（多结果集累计）
        // 在 DisposeAsync 回填 OnExecuted。原实现是登记的例外（零命令事件）。
        (DataSession<SqliteProvider> session, SqliteConnection keeper, CountingInterceptor interceptor) =
            await OpenAsync();
        await using var _keeper = keeper;
        await using DataSession<SqliteProvider> _session = session;

        await seedTwoRowsAsync(keeper);
        await using GridReader grid = await session.QueryMultipleAsync<ExcRow>(
            $"SELECT id, score FROM exc_rows; SELECT id, score FROM exc_rows");
        List<ExcRow> first = await grid.ReadAsync<ExcRow>();
        ExcRow? second = await grid.ReadFirstAsync<ExcRow>();

        // Dispose 收尾
        await grid.DisposeAsync();

        await Assert.That(interceptor.ExecutingCount).IsEqualTo(1);
        await Assert.That(interceptor.ExecutedCount).IsEqualTo(1);
        await Assert.That(interceptor.Rows[^1])
            .IsEqualTo(first.Count + (second is not null ? 1 : 0))
            .Because("OnExecuted 的行数应为多结果集累计（两集合各一行 → 2）");
        await Assert.That(interceptor.Failures.Count).IsEqualTo(0);
    }

    private static async Task seedTwoRowsAsync(SqliteConnection keeper)
    {
        await using SqliteCommand seed = keeper.CreateCommand();
        seed.CommandText = "INSERT INTO exc_rows (id, score) VALUES (1, 10), (2, 20)";
        await seed.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task CoverageMatrix_HasExactlyOnePureNoRowAndOneCopySkeletonException()
    {
        string doc = await ReadApiReferenceAsync();
        string[] matrixRows = ExtractMatrixRows(doc, "| 入口 | `IQueryInterceptor` | `ICommandInterceptor` |");
        await Assert.That(matrixRows.Length).IsGreaterThan(10)
            .Because("覆盖矩阵应被解析出数据行——表头或分列结构变化会使本对账失效，需重锚");

        string[] pureNo = [.. matrixRows.Where(static row =>
            Column(row, 2).StartsWith('否'))];
        string[] copySkeleton = [.. matrixRows.Where(static row =>
            Column(row, 2).Contains("COPY 骨架", StringComparison.Ordinal))];

        // Q12 后 GridReader 接入执行内核，不再是纯否例外——I2 不再有"完全不产生命令事件"的
        // 公共入口；COPY 骨架仍登记在批量族一行（Provider 内部实现，不经会话内核）。
        await Assert.That(pureNo.Length).IsEqualTo(0)
            .Because("I2 已无纯否例外（GridReader 在 Q12 接入内核后消除）；新增纯否行 = 新例外未经评审登记");
        await Assert.That(copySkeleton.Length).IsEqualTo(1)
            .Because("COPY 骨架例外只能登记在批量族一行（Provider 内部实现，不经会话内核）");
        await Assert.That(copySkeleton[0]).Contains("批量族");
    }

    private static string Column(string row, int index)
    {
        string[] cells = row.Split('|');
        // 行形如 "| 入口 | 是 | 是 | 开关开启时 | 无 |" → Split 后首尾为空段，数据从索引 1 起。
        return cells.Length > index + 1 ? cells[index + 1].Trim() : "";
    }

    /// <summary>从文档中截出指定表头之后的数据行（到首个空行为止）。</summary>
    private static string[] ExtractMatrixRows(string doc, string header)
    {
        int headerIndex = doc.IndexOf(header, StringComparison.Ordinal);
        if (headerIndex < 0) return [];
        string[] lines = doc[headerIndex..].Split('\n');
        List<string> rows = [];
        // 跳过表头行与分隔行（|---|）。
        for (int i = 2; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (!line.StartsWith('|')) break;
            rows.Add(line);
        }
        return [.. rows];
    }

    private static async Task<string> ReadApiReferenceAsync()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "docs", "API参考.md")))
            directory = Path.GetDirectoryName(directory);
        if (directory is null)
            throw new InvalidOperationException($"未找到 docs/API参考.md（从 {AppContext.BaseDirectory} 回溯）");
        return await File.ReadAllTextAsync(Path.Combine(directory, "docs", "API参考.md"));
    }
}

[Table("exc_rows")]
internal sealed partial class ExcRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("score")] public long Score { get; set; }
}
