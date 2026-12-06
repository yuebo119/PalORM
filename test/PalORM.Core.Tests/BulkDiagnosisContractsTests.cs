using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>ADR-P v2 行级冲突诊断的参数校验与 SQLite 成功路径补测（2026-12-06，T1-diff 缺口轮）。
/// 真库三方言场景由 Integration 的 BulkUpdateConflictDiagnosisTests 覆盖；此处锁定 Core 侧
/// 的入口守卫（空集合/长度不等/键类型白名单/单主键/并发令牌/含 null 键）与两形态判定。</summary>
public sealed class BulkDiagnosisContractsTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSessionAsync()
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = $"Data Source=diag_{Guid.NewGuid():N};Mode=Memory",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });

    [Test]
    public async Task NullKeys_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, int>(
                null!, [1L]))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task NullVersions_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, int>(
                [1], null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task LengthMismatch_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, int>(
                [1, 2], [1L]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task EmptyKeys_ReturnsEmpty_WithoutQuerying()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        IReadOnlyList<BulkUpdateConflict<int>> conflicts =
            await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, int>([], []);

        await Assert.That(conflicts.Count).IsEqualTo(0);
    }

    [Test]
    public async Task UnsupportedKeyType_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, Guid>(
                [Guid.NewGuid()], [1L]))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task MissingConcurrencyColumn_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagPlainRow, int>(
                [1], [1L]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NullKeyInCollection_Throws()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();

        await Assert.That(async () => await session.DiagnoseBulkUpdateConflictsAsync<DiagStringKeyRow, string>(
                ["a", null!], [1L, 1L]))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task MissingAndVersionMismatch_AreReported()
    {
        await using DataSession<SqliteProvider> session = await CreateSessionAsync();
        await session.ExecuteAsync($"CREATE TABLE diag_versioned (id INTEGER PRIMARY KEY, version INTEGER NOT NULL)");
        await session.ExecuteAsync($"INSERT INTO diag_versioned (id, version) VALUES ({1}, {5L})");

        IReadOnlyList<BulkUpdateConflict<int>> conflicts =
            await session.DiagnoseBulkUpdateConflictsAsync<DiagVersionedRow, int>(
                [1, 2], [999L, 1L]);

        await Assert.That(conflicts.Count).IsEqualTo(2);
        await Assert.That(conflicts[0].Kind).IsEqualTo(BulkUpdateConflictKind.VersionMismatch);
        await Assert.That(conflicts[0].Key).IsEqualTo(1);
        await Assert.That(conflicts[0].CurrentVersion).IsEqualTo(5L);
        await Assert.That(conflicts[1].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
        await Assert.That(conflicts[1].Key).IsEqualTo(2);
    }
}

[Table("diag_versioned")]
internal sealed partial class DiagVersionedRow
{
    [Key] public int Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("version")]
    [ConcurrencyCheck]
    public long Version { get; set; }
}

[Table("diag_plain")]
internal sealed partial class DiagPlainRow
{
    [Key] public int Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("diag_string_key")]
internal sealed partial class DiagStringKeyRow
{
    [Key(AutoIncrement = false)] public string Id { get; set; } = "";
    [Column("name")] public string Name { get; set; } = "";
    [Column("version")]
    [ConcurrencyCheck]
    public long Version { get; set; }
}
