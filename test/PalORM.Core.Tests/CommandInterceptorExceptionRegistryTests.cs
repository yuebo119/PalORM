using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>I2「命令拦截全路径」的两条例外（2026-12-06 补机械载体）。
/// <para><b>契约</b>：<see cref="ICommandInterceptor"/> 对任何公共执行入口至少产生一次
/// <c>OnExecuting</c>。例外只有两个，且必须登记在覆盖矩阵：Provider 内部 COPY 骨架
///（不经会话内核，<c>architecture-guard</c> 白名单）与 <c>GridReader</c> 流式结果集
///（无单一物化行数）。新增例外需要评审并写入矩阵。</para>
/// <para><b>本测试的三条判据</b>：① GridReader 路径的实际行为与登记一致（零事件）；
/// ② 覆盖矩阵里纯「否」的行恰好一条（GridReader）；③ 「COPY 骨架除外」恰好出现在一条
/// 批量族行上。任一漂移都说明例外清单被改动却未同步评审记录。</para></summary>
public sealed class CommandInterceptorExceptionRegistryTests
{
    private sealed class CountingInterceptor : ICommandInterceptor
    {
        public int ExecutingCount;
        public int ExecutedCount;
        public void OnExecuting(in CommandContext context) => ExecutingCount++;
        public void OnExecuted(in CommandContext context, in CommandResult result) => ExecutedCount++;
        public void OnFailed(in CommandContext context, Exception exception) { }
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
    public async Task GridReader_ProducesNoCommandEvents_AsRegistered()
    {
        // 例外①的行为面：QueryMultipleAsync 走裸 reader（session 传 null），零命令事件。
        // 若未来把它接进内核，本断言会红——届时须同步删矩阵的例外登记。
        (DataSession<SqliteProvider> session, SqliteConnection keeper, CountingInterceptor interceptor) =
            await OpenAsync();
        await using var _keeper = keeper;
        await using DataSession<SqliteProvider> _session = session;

        await using GridReader grid = await session.QueryMultipleAsync<ExcRow>(
            $"SELECT id, score FROM exc_rows; SELECT id, score FROM exc_rows");
        _ = await grid.ReadAsync<ExcRow>();
        _ = await grid.ReadFirstAsync<ExcRow>();

        await Assert.That(interceptor.ExecutingCount).IsEqualTo(0)
            .Because("GridReader 是登记的例外（无单一物化行数）；接入内核后须删掉 API 参考矩阵的例外行");
        await Assert.That(interceptor.ExecutedCount).IsEqualTo(0);
    }

    [Test]
    public async Task CoverageMatrix_HasExactlyOnePureNoRowAndOneCopySkeletonException()
    {
        string doc = await ReadApiReferenceAsync();
        string[] matrixRows = ExtractMatrixRows(doc, "| 入口 | `IQueryInterceptor` | `ICommandInterceptor` |");
        await Assert.That(matrixRows.Length).IsGreaterThan(10)
            .Because("覆盖矩阵应被解析出数据行——表头或分列结构变化会使本对账失效，需重锚");

        string[] pureNo = [.. matrixRows.Where(static row =>
            Column(row, 2).StartsWith('否', StringComparison.Ordinal))];
        string[] copySkeleton = [.. matrixRows.Where(static row =>
            Column(row, 2).Contains("COPY 骨架", StringComparison.Ordinal))];

        await Assert.That(pureNo.Length).IsEqualTo(1)
            .Because("I2 只允许两条例外：GridReader（纯否）与 Provider COPY 骨架（批量族内的部分例外）；"
                + "新增纯否行 = 新例外未经评审登记");
        await Assert.That(pureNo[0]).Contains("GridReader");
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
            if (!line.StartsWith('|', StringComparison.Ordinal)) break;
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
