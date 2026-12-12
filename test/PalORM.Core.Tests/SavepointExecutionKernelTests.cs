using System.Data.Common;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>C09（2026-12-12 全量重读审计缺陷 9）：保存点与回滚到保存点经统一执行内核。
/// <para>可观测面：内核按 <see cref="CommandKind.Ddl"/> + <c>isInternal</c> 构造命令上下文——
/// 默认不进用户拦截器，打开 <see cref="DbOptions.InterceptInternalCommands"/> 时可见。
/// 修复前两条命令绕过内核直接执行，拦截器完全收不到事件（断连时也不置位判死标记）。</para></summary>
public sealed class SavepointExecutionKernelTests
{
    [Test]
    public async Task SavepointAndRollback_GoThroughExecutionKernel()
    {
        await using DataSession<SqliteProvider> db = await DataSession<SqliteProvider>.CreateAsync(
            new DbOptions
            {
                ConnectionString = "Data Source=:memory:",
                InterceptInternalCommands = true,
            });
        await db.ExecuteAsync(
            $"CREATE TABLE IF NOT EXISTS sp_kernel_probe (Id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        var recorder = new SqlRecordingInterceptor();
        db.AddCommandInterceptor(recorder);

        await using DbTransaction tran = await db.BeginTransactionAsync();
        await db.SavepointAsync(tran, "sp_kernel");
        await db.RollbackToAsync(tran, "sp_kernel");
        await tran.CommitAsync();

        await Assert.That(recorder.Kinds.Any(static k => k == CommandKind.Ddl)).IsTrue();
        // 标识符经 Provider 引用（SQLite 为 "sp_kernel"），断言按片段拆分
        await Assert.That(recorder.Sql.Any(static s =>
            s.Contains("SAVEPOINT", StringComparison.Ordinal)
            && s.Contains("sp_kernel", StringComparison.Ordinal))).IsTrue();
        await Assert.That(recorder.Sql.Any(static s =>
            s.Contains("ROLLBACK TO SAVEPOINT", StringComparison.Ordinal)
            && s.Contains("sp_kernel", StringComparison.Ordinal))).IsTrue();
    }

    private sealed class SqlRecordingInterceptor : ICommandInterceptor
    {
        public List<CommandKind> Kinds { get; } = [];
        public List<string> Sql { get; } = [];

        public void OnExecuting(in CommandContext context)
        {
            Kinds.Add(context.Kind);
            Sql.Add(context.Sql);
        }

        public void OnExecuted(in CommandContext context, in CommandResult result)
        {
        }

        public void OnFailed(in CommandContext context, Exception exception)
        {
        }
    }
}
