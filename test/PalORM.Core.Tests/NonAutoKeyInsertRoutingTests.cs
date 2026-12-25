using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.MySql;

namespace PalORM.Core.Tests;

/// <summary>F07（2026-12-25）：MySQL 非自增主键实体（含 [Timestamp]/[IgnoreOnInsert]/[Converter] 等
/// 非插入列）此前误选 <c>INSERT ...; SELECT LAST_INSERT_ID()</c>——对非自增 INSERT 返回 0 或
/// 会话残留旧表自增值。运行时路由改以 <c>info.SetId</c>（自增键回填委托）为唯一判据后恒走纯
/// INSERT 并校验 1 行。本测以 MySQL 方言会话跑在 SQLite 连接上（SQLite 无 LAST_INSERT_ID 函数，
/// 旧路由必炸），并断言实际发出的 SQL 不含 LAST_INSERT_ID。</summary>
public sealed class NonAutoKeyInsertRoutingTests
{
    private sealed class SqlCaptureInterceptor : ICommandInterceptor
    {
        public readonly List<string> Sqls = [];

        public void OnExecuting(in CommandContext context) => Sqls.Add(context.Sql);

        public void OnExecuted(in CommandContext context, in CommandResult result) { }

        public void OnFailed(in CommandContext context, Exception exception) { }
    }

    [Test]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "conn 所有权随构造移交 session，由 session.DisposeAsync 释放；keeper 由 await using 释放。")]
    public async Task InsertAsync_NonAutoKeyWithTimestamp_DoesNotSelectInsertWithLastInsertId()
    {
        string cs = $"Data Source=f07_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        await using (DbCommand setup = keeper.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE f07_manual_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL, created_at TEXT NULL)";
            await setup.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        var interceptor = new SqlCaptureInterceptor();
        await using var session = new DataSession<MySqlProvider>(
            conn,
            new DbOptions
            {
                ConnectionString = cs,
                CommandInterceptors = [interceptor],
                MaxRetries = 0,
            }, [], null);

        F07ManualRow inserted = await session.InsertAsync(new F07ManualRow { Id = 42, Name = "x" });

        await Assert.That(inserted.Id).IsEqualTo(42);
        await Assert.That(interceptor.Sqls.Count).IsEqualTo(1);
        await Assert.That(interceptor.Sqls[0]).Contains("INSERT INTO");
        await Assert.That(interceptor.Sqls[0].Contains("LAST_INSERT_ID", StringComparison.OrdinalIgnoreCase)).IsFalse()
            .Because("F07：非自增主键实体必须走纯 INSERT，不得拼 SELECT LAST_INSERT_ID()");
        long count = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM f07_manual_rows WHERE id = 42");
        await Assert.That(count).IsEqualTo(1L);
    }
}

[Table("f07_manual_rows")]
internal sealed partial class F07ManualRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }

    [Column("name")] public string Name { get; set; } = "";

    [Timestamp] [Column("created_at")] public DateTime? CreatedAt { get; set; }
}
