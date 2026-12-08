namespace PalORM.SourceGen.Tests;

/// <summary>矩阵驱动的词法器标准测试（方案 §4.2/§4.3/§4.7）。
/// <para>三个断言面：合法用例零误报；非法用例命中检查码且行列正确；矩阵覆盖完整
/// （每方言特性至少 3 条合法、每个 L1-L8 至少 3 条非法）。覆盖守卫自带判别力自检，
/// 合成缺口必须报红。新增检查项或方言时，补用例与 RequiredLegalCells 即可。</para></summary>
public sealed class SqlLexicalMatrixTests
{
    [Test]
    public async Task LegalCases_HaveZeroFalsePositives()
    {
        var failures = new List<string>();
        foreach (SqlLexicalCase testCase in SqlLexicalMatrixCases.Cases.Where(static c => c.Legal))
        {
            var issues = SqlLexicalValidator.Validate(testCase.Sql, testCase.Provider, lineMap: null).ToArray();
            if (issues.Length > 0)
                failures.Add($"{testCase.Id}: {Describe(issues)}");
        }
        await Assert.That(string.Join(" | ", failures)).IsEmpty();
    }

    [Test]
    public async Task InvalidCases_HitExpectedCodeAtLineAndColumn()
    {
        var failures = new List<string>();
        foreach (SqlLexicalCase testCase in SqlLexicalMatrixCases.Cases.Where(static c => !c.Legal))
        {
            var matches = SqlLexicalValidator.Validate(testCase.Sql, testCase.Provider, lineMap: null)
                .ToArray()
                .Where(issue => issue.Code == testCase.ExpectedCode)
                .ToArray();
            if (matches.Length == 0)
            {
                failures.Add($"{testCase.Id}: 未命中 {testCase.ExpectedCode}");
                continue;
            }
            if (matches[0].SourceLine != testCase.ExpectedLine
                || matches[0].SourceColumn != testCase.ExpectedColumn)
            {
                failures.Add(
                    $"{testCase.Id}: 位置 {matches[0].SourceLine}:{matches[0].SourceColumn}"
                    + $" ≠ 期望 {testCase.ExpectedLine}:{testCase.ExpectedColumn}");
            }
        }
        await Assert.That(string.Join(" | ", failures)).IsEmpty();
    }

    [Test]
    public async Task MatrixCoverage_EachRequiredCellHasThreeLegalCases()
    {
        var missing = FindMissingCoverage(
            SqlLexicalMatrixCases.Cases, SqlLexicalMatrixCases.RequiredLegalCells, minimum: 3);
        await Assert.That(string.Join("；", missing)).IsEmpty();
    }

    [Test]
    public async Task InvalidCoverage_EachCheckCodeHasThreeCases()
    {
        var failures = new List<string>();
        foreach (string code in SqlLexicalMatrixCases.RequiredInvalidCodes)
        {
            int count = SqlLexicalMatrixCases.Cases.Count(c => !c.Legal && c.ExpectedCode == code);
            if (count < 3) failures.Add($"{code}: {count} < 3");
        }
        await Assert.That(string.Join("；", failures)).IsEmpty();
    }

    [Test]
    public async Task Catalog_IdsAreUniqueAndDialectsAreConsistent()
    {
        var failures = new List<string>();
        var duplicates = SqlLexicalMatrixCases.Cases
            .GroupBy(static c => c.Id, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => $"ID 重复: {group.Key}");
        failures.AddRange(duplicates);
        var inconsistent = SqlLexicalMatrixCases.Cases
            .Where(static c => c.Provider != (c.Dialect == "ansi" ? null : c.Dialect))
            .Select(static c =>
                $"{c.Id}: Provider {c.Provider ?? "null"} 与方言 {c.Dialect} 不一致");
        failures.AddRange(inconsistent);
        await Assert.That(string.Join(" | ", failures)).IsEmpty();
    }

    [Test]
    public async Task CoverageGuard_ReportsSyntheticGap()
    {
        // 判别力自检：把一个必填格人为缩到 2 条，守卫必须报出缺口。
        var synthetic = SqlLexicalMatrixCases.Cases
            .Where(static c => c.Legal && c.Dialect == "pg" && c.Feature == "sq-backslash")
            .Take(2)
            .ToArray();
        var missing = FindMissingCoverage(synthetic, [("pg", "sq-backslash")], minimum: 3);
        await Assert.That(missing.Count).IsEqualTo(1);
        await Assert.That(missing[0]).Contains("2 < 3");
    }

    private static List<string> FindMissingCoverage(
        IEnumerable<SqlLexicalCase> cases,
        IReadOnlyList<(string Dialect, string Feature)> required,
        int minimum)
    {
        var missing = new List<string>();
        foreach ((string dialect, string feature) in required)
        {
            int count = cases.Count(c => c.Legal && c.Dialect == dialect && c.Feature == feature);
            if (count < minimum)
                missing.Add($"{dialect}/{feature}: {count} < {minimum}");
        }
        return missing;
    }

    private static string Describe(IEnumerable<SqlLexicalValidator.SqlIssue> issues)
        => string.Join("; ", issues.Select(issue =>
            $"{issue.Code}@{issue.SourceLine}:{issue.SourceColumn} {issue.Message}"));
}
