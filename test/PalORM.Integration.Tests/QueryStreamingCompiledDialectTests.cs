using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>T04（2026-12-12 测试盲区 4）：<c>QueryAsyncEnumerable</c> 与编译查询此前只在 SQLite
/// 上有用例——两个入口在 PG/MySQL 三方言上各验证一次原生执行与物化（独立表避免与
/// <c>orders</c> 等共享表的数据竞争）。</summary>
public sealed class QueryStreamingCompiledDialectTests
{
    [Test]
    public async Task Sqlite_StreamingAndCompiled_ReturnInsertedRow()
    {
        await using var db = await TestDb.SqliteAsync();
        await VerifyAsync(db);
    }

    [Test]
    public async Task PostgreSql_StreamingAndCompiled_ReturnInsertedRow()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await VerifyAsync(db);
    }

    [Test]
    public async Task MySql_StreamingAndCompiled_ReturnInsertedRow()
    {
        await using var db = await TestDb.MySqlAsync();
        await VerifyAsync(db);
    }

    private static async Task VerifyAsync<TProvider>(DataSession<TProvider> db)
        where TProvider : IDbProvider
    {
        await db.MigrateAsync();
        // 只清本用例专用表，不碰其它类的共享表
        await db.ExecuteAsync($"DELETE FROM t04_stream_compiled_probe");
        await db.InsertAsync(new T04StreamCompiledProbe { Status = "T04" });

        int streamed = 0;
        await foreach (T04StreamCompiledProbe _ in db.QueryAsyncEnumerable<T04StreamCompiledProbe>(
            $"SELECT * FROM t04_stream_compiled_probe"))
        {
            streamed++;
        }
        await Assert.That(streamed).IsEqualTo(1)
            .Because("QueryAsyncEnumerable 在三方言上均逐行物化");

        using var plan = db.Compile<T04StreamCompiledProbe>(
            "SELECT * FROM t04_stream_compiled_probe");
        List<T04StreamCompiledProbe> rows = await plan.ExecuteAsync();
        await Assert.That(rows.Count).IsEqualTo(1)
            .Because("编译查询在三方言上均返回完整行");
        await Assert.That(rows[0].Status).IsEqualTo("T04");
    }
}

[Table("t04_stream_compiled_probe")]
internal sealed partial class T04StreamCompiledProbe
{
    [Key] public long Id { get; set; }

    [Column("status")]
    public string Status { get; set; } = string.Empty;
}
