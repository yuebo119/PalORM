using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>C11（2026-12-12 全量重读审计缺陷 15）：回填读循环的命令种类由调用方传入。
/// <para>本方法同时服务 <see cref="DataSession{TProvider}.BulkInsertReturningAsync{T}"/>
///（应为 <see cref="CommandKind.BulkInsert"/>）与 BulkMerge 的默认键段（应为
/// <see cref="CommandKind.BulkMerge"/>）；修复前硬编码 BulkMerge，BulkInsertReturning 的
/// 拦截器事件标注错位。本用例锁定前者的种类。</para></summary>
public sealed class BulkInsertReturningCommandKindTests
{
    [Test]
    public async Task BulkInsertReturning_ReportsBulkInsertKind()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions { ConnectionString = "Data Source=:memory:" });
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS bir_kind_probe (Id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
        var recorder = new KindRecordingInterceptor();
        db.AddCommandInterceptor(recorder);

        long inserted = await db.BulkInsertReturningAsync(
            [new BirKindProbe { Name = "a" }, new BirKindProbe { Name = "b" }]);

        await Assert.That(inserted).IsEqualTo(2L);
        await Assert.That(recorder.Kinds.Contains(CommandKind.BulkInsert)).IsTrue();
        await Assert.That(recorder.Kinds.Contains(CommandKind.BulkMerge)).IsFalse();
    }

    private sealed class KindRecordingInterceptor : ICommandInterceptor
    {
        public List<CommandKind> Kinds { get; } = [];

        public void OnExecuting(in CommandContext context) => Kinds.Add(context.Kind);

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
        }

        public void OnFailed(in CommandContext context, Exception exception)
        {
        }
    }
}

[Table("bir_kind_probe")]
internal sealed partial class BirKindProbe
{
    [Key]
    public long Id { get; set; }
    [Column("name")]
    public string Name { get; set; } = "";
}
