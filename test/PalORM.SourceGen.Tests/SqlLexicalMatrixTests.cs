namespace PalORM.SourceGen.Tests;

/// <summary>矩阵驱动的词法器标准测试（方案 §4.2/§4.3/§4.7）。
/// <para>四个断言面：合法用例零误报；非法用例只命中声明码且行列正确；矩阵覆盖完整
/// （每方言特性至少 3 条合法、每个 L1-L8 至少 3 条非法）；目录与必填清单双向登记
/// （无孤儿用例、无重复清单项）。覆盖守卫自带正反两向判别力自检。</para></summary>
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
                failures.Add($"{testCase.Id}: {issues.Describe()}");
        }
        await Assert.That(string.Join(" | ", failures)).IsEmpty();
    }

    [Test]
    public async Task InvalidCases_HitExpectedCodeOnlyAtExpectedPosition()
    {
        var failures = new List<string>();
        foreach (SqlLexicalCase testCase in SqlLexicalMatrixCases.Cases.Where(static c => !c.Legal))
        {
            var issues = SqlLexicalValidator.Validate(testCase.Sql, testCase.Provider, lineMap: null).ToArray();
            var unexpected = issues.Where(issue => issue.Code != testCase.ExpectedCode).ToArray();
            if (unexpected.Length > 0)
            {
                failures.Add(
                    $"{testCase.Id}: 除 {testCase.ExpectedCode} 外还报出 "
                    + string.Join(",", unexpected.Select(static i => i.Code).Distinct(StringComparer.Ordinal)));
            }

            var matches = issues.Where(issue => issue.Code == testCase.ExpectedCode).ToArray();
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
    public async Task Catalog_IsBidirectionallyRegisteredAndConsistent()
    {
        var failures = new List<string>();
        var requiredCells = new HashSet<(string Dialect, string Feature)>(
            SqlLexicalMatrixCases.RequiredLegalCells);
        CheckRequiredLists(failures, requiredCells);
        foreach (SqlLexicalCase testCase in SqlLexicalMatrixCases.Cases)
            failures.AddRange(CheckCatalogCase(testCase, requiredCells));
        failures.AddRange(FindDuplicateIds());
        await Assert.That(string.Join(" | ", failures)).IsEmpty();
    }

    [Test]
    public async Task RequiredInvalidCodes_EqualValidatorSourceCodes()
    {
        // 反向对账：清单之外新增 L9 检查项而未登记时，覆盖守卫不会报缺（没人要求 L9）；
        // 源码码字面量集合是单一事实源，清单必须与之完全相等。
        string file = Path.Combine(TestRepo.Root(), "src", "PalORM.SourceGen", "SqlLexicalValidator.cs");
        string code = DiagnosticCoverage.StripComments(await File.ReadAllTextAsync(file));
        string[] declared = [.. System.Text.RegularExpressions.Regex
            .Matches(code, "\"(L[0-9]{1,2})\"")
            .Select(static match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)];
        string[] listed = [.. SqlLexicalMatrixCases.RequiredInvalidCodes.OrderBy(static value => value, StringComparer.Ordinal)];

        await Assert.That(string.Join(",", declared)).IsEqualTo(string.Join(",", listed))
            .Because("新增/删除 L 检查项必须同步 RequiredInvalidCodes 与矩阵用例");
    }

    [Test]
    public async Task CoverageGuard_ReportsSyntheticGapAndPassesSyntheticFull()
    {
        // 判别力自检：合成两条必须报缺，合成三条必须通过。不依赖真实目录规模，
        // 避免目录增长/裁剪让自检退化为恒真。
        (string Dialect, string Feature)[] cell = [("pg", "sq-backslash")];
        SqlLexicalCase[] two =
        [
            new("synthetic.1", "pg", "pg", "sq-backslash", "SELECT 1"),
            new("synthetic.2", "pg", "pg", "sq-backslash", "SELECT 2"),
        ];
        var missing = FindMissingCoverage(two, cell, minimum: 3);
        await Assert.That(missing.Count).IsEqualTo(1);
        await Assert.That(missing[0]).Contains("2 < 3");

        SqlLexicalCase[] three = [.. two, new SqlLexicalCase("synthetic.3", "pg", "pg", "sq-backslash", "SELECT 3")];
        await Assert.That(FindMissingCoverage(three, cell, minimum: 3).Count).IsEqualTo(0);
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

    private static void CheckRequiredLists(
        List<string> failures, HashSet<(string Dialect, string Feature)> requiredCells)
    {
        if (requiredCells.Count != SqlLexicalMatrixCases.RequiredLegalCells.Length)
            failures.Add("RequiredLegalCells 存在重复格");
        if (SqlLexicalMatrixCases.RequiredInvalidCodes.Distinct(StringComparer.Ordinal).Count()
            != SqlLexicalMatrixCases.RequiredInvalidCodes.Length)
        {
            failures.Add("RequiredInvalidCodes 存在重复码");
        }
    }

    private static List<string> CheckCatalogCase(
        SqlLexicalCase testCase, HashSet<(string Dialect, string Feature)> requiredCells)
    {
        var failures = new List<string>();
        if (!KnownDialects.Contains(testCase.Dialect, StringComparer.Ordinal))
            failures.Add($"{testCase.Id}: 未知方言 '{testCase.Dialect}'");
        if (string.IsNullOrWhiteSpace(testCase.Id) || string.IsNullOrWhiteSpace(testCase.Feature))
            failures.Add($"{testCase.Id}: Id/Feature 不能为空");
        if (testCase.Provider != (testCase.Dialect == "ansi" ? null : testCase.Dialect))
            failures.Add($"{testCase.Id}: Provider {testCase.Provider ?? "null"} 与方言 {testCase.Dialect} 不一致");

        if (testCase.Legal)
        {
            if (!requiredCells.Contains((testCase.Dialect, testCase.Feature)))
                failures.Add($"{testCase.Id}: 合法用例的 (方言,特性) 未在 RequiredLegalCells 登记（孤儿用例）");
            return failures;
        }

        if (string.IsNullOrEmpty(testCase.ExpectedCode)
            || !SqlLexicalMatrixCases.RequiredInvalidCodes.Contains(testCase.ExpectedCode, StringComparer.Ordinal))
        {
            failures.Add($"{testCase.Id}: 非法用例的检查码 '{testCase.ExpectedCode}' 未在 RequiredInvalidCodes 登记");
        }
        if (testCase.ExpectedLine < 0 || testCase.ExpectedColumn < 0)
            failures.Add($"{testCase.Id}: 期望行列不能为负");
        return failures;
    }

    private static IEnumerable<string> FindDuplicateIds()
        => SqlLexicalMatrixCases.Cases
            .GroupBy(static c => c.Id, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => $"ID 重复: {group.Key}");

    private static readonly string[] KnownDialects = ["pg", "mysql", "sqlite", "ansi"];
}
