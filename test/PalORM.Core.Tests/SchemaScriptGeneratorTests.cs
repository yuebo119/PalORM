using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>M1-06（7.8.0）：<see cref="SchemaScriptGenerator{TProvider}"/> 产出差异脚本且不执行——
/// 表缺失产出建表+索引；表存在产出加列、加索引、加唯一约束的 ALTER/CREATE 文本；一致时为空。</summary>
public sealed class SchemaScriptGeneratorTests
{
    private static async Task<DataSession<SqliteProvider>> CreateAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=ssg_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
        });

    private static async Task ExecuteScriptsAsync(DataSession<SqliteProvider> db, IReadOnlyList<string> scripts)
    {
        foreach (string sql in scripts)
            await db.ExecuteAsync(FormattableStringFactory.Create(sql));
    }

    [Test]
    public async Task MissingTable_ProducesCreateTableAndIndexScripts_WithoutExecuting()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);

        IReadOnlyList<string> scripts = await generator.GenerateAsync<SsgItem>();

        await Assert.That(scripts.Count).IsGreaterThanOrEqualTo(2);
        await Assert.That(scripts[0]).Contains("CREATE TABLE");
        await Assert.That(string.Join("\n", scripts)).Contains("CREATE INDEX");
        await Assert.That(string.Join("\n", scripts)).Contains("CREATE UNIQUE INDEX");
        // 只产出文本：库内表仍不存在（再次生成脚本数不变，证明未执行）。
        await Assert.That((await generator.GenerateAsync<SsgItem>()).Count).IsEqualTo(scripts.Count);
    }

    [Test]
    public async Task ExistingOutdatedTable_ProducesAddColumnAndMissingIndexes_WithoutExecuting()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE ssg_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, code TEXT NOT NULL)");
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);

        IReadOnlyList<string> scripts = await generator.GenerateAsync<SsgItem>();

        await Assert.That(scripts.Count).IsEqualTo(3);
        await Assert.That(scripts[0]).Contains("ALTER TABLE");
        await Assert.That(scripts[0]).Contains("ADD COLUMN");
        await Assert.That(scripts[0]).Contains("\"age\"");
        await Assert.That(string.Join("\n", scripts)).Contains("\"idx_ssg_name\"");
        await Assert.That(string.Join("\n", scripts)).Contains("CREATE UNIQUE INDEX");
        // 未执行：age 列仍不在库内。
        await Assert.That(string.Join("\n", await db.ValidateSchemaAsync<SsgItem>())).Contains("age");
    }

    [Test]
    public async Task UpToDateSchema_ProducesEmptyScripts()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);
        IReadOnlyList<string> bootstrap = await generator.GenerateAsync<SsgItem>();
        await ExecuteScriptsAsync(db, bootstrap);

        IReadOnlyList<string> drift = await generator.GenerateAsync<SsgItem>();

        await Assert.That(drift).IsEmpty();
    }

    [Test]
    public async Task GenerateAll_IncludesRegisteredEntitiesOnlyInDrift()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        var generator = new SchemaScriptGenerator<SqliteProvider>(db);

        IReadOnlyList<string> all = await generator.GenerateAsync();

        await Assert.That(all.Count).IsGreaterThan(0);
        await Assert.That(string.Join("\n", all)).Contains("ssg_items");
    }
}

[Table("ssg_items")]
[Index("idx_ssg_name", "name")]
internal sealed partial class SsgItem
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("code")]
    [Unique]
    public string Code { get; set; } = string.Empty;

    [Column("age")]
    public int? Age { get; set; }
}
