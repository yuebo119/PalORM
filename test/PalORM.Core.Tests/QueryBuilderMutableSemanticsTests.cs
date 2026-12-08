using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-4（2026-12-05 A/B 实测定案）：QueryBuilder 可变 struct 语义锁定。
/// <para><b>定案依据</b>：不可变副本方案构建路径实测回退 22.5%（门槛 10%），端到端无可测差异，
/// 转「明确可变」——链式方法修改接收者并返回 this。本组三条测试钉死语义：
/// ① 变量接收者上的单独调用实际生效；② 显式复制（var fork = root）后各自调用互不污染；
/// ③ var fork = root.Where(x) 同时修改 root（反直觉部分，文档如实声明）。</para>
/// <para>PALORM059 判据已同步收窄：只对临时接收者（方法返回值/new/条件/属性）报警。</para></summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
    Justification = "连接生命周期移交 DataSession；keeper 由测试释放（与其他测试同口径）。")]
public sealed class QueryBuilderMutableSemanticsTests
{
    private static async Task<(DataSession<SqliteProvider> Session, SqliteConnection Keeper)> OpenAsync()
    {
        string cs = $"Data Source=mutable_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        SqliteConnection keeper = new(cs);
        await keeper.OpenAsync();
        await using (SqliteCommand init = keeper.CreateCommand())
        {
            init.CommandText = "CREATE TABLE mutable_rows (id INTEGER PRIMARY KEY, name TEXT NOT NULL);";
            await init.ExecuteNonQueryAsync();
        }
        SqliteConnection conn = new(cs);
        await conn.OpenAsync();
        return (new DataSession<SqliteProvider>(conn, new DbOptions { ConnectionString = cs }, [], null), keeper);
    }

    [Test]
    public async Task VariableReceiver_SingleStatement_ActuallyAppliesClause()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        QueryBuilder<MutableRow> builder = session.From<MutableRow>();

        // 单独成句的调用（不接收返回值）——变量接收者按 ref 传递，实际生效。
        builder.Where($"id > {0L}");
        QueryBuilder<MutableRow> returned = builder.Where($"name = {"x"}");

        await Assert.That(builder.ToSql()).Contains("id >");
        await Assert.That(returned.ToSql()).Contains("name =");
    }

    [Test]
    public async Task ExplicitCopy_BranchesDoNotPolluteEachOther()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        QueryBuilder<MutableRow> root = session.From<MutableRow>();
        QueryBuilder<MutableRow> fork = root;

        fork = fork.Where($"id > {0L}");
        fork = fork.Take(5);

        await Assert.That(root.ToSql()).DoesNotContain("id >");
        await Assert.That(root.ToSql()).DoesNotContain("LIMIT");
        await Assert.That(fork.ToSql()).Contains("id >");
        await Assert.That(fork.ToSql()).Contains("LIMIT");
    }

    [Test]
    public async Task ChainedFromOrigin_MutatesOriginToo()
    {
        (DataSession<SqliteProvider> session, SqliteConnection keeper) = await OpenAsync();
        await using var _keeper = keeper;
        QueryBuilder<MutableRow> root = session.From<MutableRow>();

        // 反直觉部分：调用发生在 root 上（值类型方法按 ref 传接收者），root 与返回值都含该条件。
        QueryBuilder<MutableRow> branch = root.Where($"id > {0L}");

        await Assert.That(root.ToSql()).Contains("id >");
        await Assert.That(branch.ToSql()).Contains("id >");
    }
}

[Table("mutable_rows")]
internal sealed partial class MutableRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
