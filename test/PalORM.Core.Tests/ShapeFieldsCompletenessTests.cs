namespace PalORM.Core.Tests;

/// <summary>T11（2026-12-20 全量审计）：<see cref="SqlShapeCache.ShapeFields"/> 完整性防线。
/// <para>① 属性清单对账：ShapeFields 新增字段时必须同步本用例的变异清单（漏加即红，
/// 阻止"新字段不在键/核对里"的静默串用）；② 同桶变异验证：12 个字段逐个改为不同值后，
/// 在同一哈希桶内 <c>SqlShapeCache.FindMatch</c> 必须拒绝命中——证明每个字段都参与
/// 全量核对，而不只是哈希。</para></summary>
[NotInParallel("SqlShapeCache")]
public sealed class ShapeFieldsCompletenessTests
{
    private static readonly string[] ExpectedFields =
    [
        "AggregateSpec", "BuildKind", "CteName", "DefaultFilterFlags", "Dialect",
        "EntityType", "HasSkip", "HasTake", "ParameterCount", "SplitQuery",
        "TableName", "TakeLiteral",
    ];

    private static readonly SqlShapeCache.ShapeFields BaseFields = new(
        SqlDialect.Sqlite, SplitQuery: false, HasTake: false, HasSkip: false,
        TableName: "shape_fields_probe", CteName: null, TakeLiteral: 0,
        EntityType: typeof(int), ParameterCount: 1, BuildKind: 0,
        AggregateSpec: null, DefaultFilterFlags: 0);

    [Test]
    public async Task ShapeFields_PropertyLedger_MatchesExpectedFields()
    {
        string[] actual = [.. typeof(SqlShapeCache.ShapeFields)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(static property => property.Name)
            .Order(StringComparer.Ordinal)];

        await Assert.That(actual.SequenceEqual(ExpectedFields, StringComparer.Ordinal)).IsTrue()
            .Because("ShapeFields 新增字段必须同步完整性清单与变异验证，否则缓存键可能漏字段（T11）");
    }

    [Test]
    public async Task ShapeFields_EveryFieldIsPartOfCacheKey_WithinSameBucket()
    {
        SqlShapeCache.Clear();
        try
        {
            const int sharedHash = 4242;
            SqlShapeCache.Add(sharedHash, [], BaseFields, "BASE_SQL");

            (string Name, SqlShapeCache.ShapeFields Mutated)[] mutations =
            [
                ("Dialect", BaseFields with { Dialect = SqlDialect.PostgreSql }),
                ("SplitQuery", BaseFields with { SplitQuery = true }),
                ("HasTake", BaseFields with { HasTake = true }),
                ("HasSkip", BaseFields with { HasSkip = true }),
                ("TableName", BaseFields with { TableName = "other_table" }),
                ("CteName", BaseFields with { CteName = "cte_x" }),
                ("TakeLiteral", BaseFields with { TakeLiteral = 2 }),
                ("EntityType", BaseFields with { EntityType = typeof(string) }),
                ("ParameterCount", BaseFields with { ParameterCount = 2 }),
                ("BuildKind", BaseFields with { BuildKind = 1 }),
                ("AggregateSpec", BaseFields with { AggregateSpec = "SUM:Amount" }),
                ("DefaultFilterFlags", BaseFields with { DefaultFilterFlags = 1 }),
            ];

            await Assert.That(mutations.Length).IsEqualTo(ExpectedFields.Length)
                .Because("每个 ShapeFields 字段都必须有对应的变异验证");

            string? baseHit = SqlShapeCache.FindMatch(sharedHash, [], BaseFields);
            await Assert.That(baseHit).IsEqualTo("BASE_SQL");

            foreach ((string name, SqlShapeCache.ShapeFields mutated) in mutations)
            {
                await Assert.That(BaseFields.Equals(mutated)).IsFalse()
                    .Because($"{name} 变化必须使形状字段不等");
                string? hit = SqlShapeCache.FindMatch(sharedHash, [], mutated);
                await Assert.That(hit).IsNull()
                    .Because($"{name} 必须参与同桶全量核对（缺失会被误命中为 BASE_SQL）");
            }
        }
        finally
        {
            SqlShapeCache.Clear();
        }
    }
}
