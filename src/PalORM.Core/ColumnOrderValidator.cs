using System.Data.Common;

namespace PalORM;

/// <summary>调用方原生 SQL/存储过程 + ordinal 映射路径的列序校验（ADR-A）。
/// QueryAsync 族、GridReader、StoredProcBuilder 共用——同型列错位会静默交换数据，
/// 三条路径必须一致防御（ITM-202）。</summary>
internal static class ColumnOrderValidator
{
    /// <summary>校验结果列序 = 实体声明列序。结果列数少于实体列数时同样明确失败
    /// （ITM-211：RowFactory 会对缺失列抛 IndexOutOfRange，此处提前给出可诊断的消息）；
    /// 多余列不校验（调用方可 SELECT 附加列，RowFactory 只读前 N 列）。</summary>
    internal static void Validate<T>(DbDataReader reader, bool enabled)
    {
        if (!enabled) return;
        IReadOnlyList<string>? expected = ExpectedColumns<T>.Get();
        if (expected is null)
            return;
        if (reader.FieldCount < expected.Count)
        {
            throw new InvalidOperationException(
                $"Query returned {reader.FieldCount} columns but entity '{typeof(T).Name}' declares " +
                $"{expected.Count} mapped columns; ordinal materialization would fail. " +
                "Select all mapped columns in declaration order, or set " +
                "DbOptions.ValidateQueryColumnOrder = false and handle partial projection yourself.");
        }
        for (int i = 0; i < expected.Count; i++)
        {
            string actual = reader.GetName(i);
            if (!string.Equals(actual, expected[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Query column order mismatch for '{typeof(T).Name}': result column {i} is '{actual}' " +
                    $"but entity declaration order expects '{expected[i]}'. Ordinal mapping would silently " +
                    "misassign data. List columns explicitly in entity declaration order, or set " +
                    "DbOptions.ValidateQueryColumnOrder = false if you use aliases and guarantee order yourself.");
            }
        }
    }

    /// <summary>A-05（7.9.0）：按列名模式使用——返回 T 的预期列名快照（未注册/null 表示无预期）。</summary>
    internal static IReadOnlyList<string>? ExpectedColumnsFor<T>() => ExpectedColumns<T>.Get();

    /// <summary>A-05（7.9.0）：按名解析结果列下标数组。<paramref name="expected"/> 每个列名须在结果集中
    /// 恰好命中一列（<c>OrdinalIgnoreCase</c>）；缺失列或重名列抛 <see cref="InvalidOperationException"/>，
    /// 多余列忽略。</summary>
    internal static int[] ResolveColumnIndexes<T>(DbDataReader reader, IReadOnlyList<string> expected)
    {
        int fieldCount = reader.FieldCount;
        int expectedCount = expected.Count;
        var indexes = new int[expectedCount];

        // 同序等宽结果集是最常见的按名查询：逐列比较一次即可确认无错位，
        // 且列数相等时多余列不可能在尾部引入重名，无需再扫全表。
        if (fieldCount == expectedCount && TryFillIdentity(reader, expected, indexes))
            return indexes;

        // 宽表或列数较多时使用实体代际缓存的名字索引：每个实际列只取一次名、一次查找，
        // 预期 O(E+F)；小结果集保留紧凑线性比较，避免为两列表引入字典查找。
        if (expectedCount > 8 || fieldCount > 32)
        {
            Dictionary<string, int>? nameIndex = ExpectedColumns<T>.GetNameIndex(expected);
            if (nameIndex is not null)
                return ResolveByIndexMap<T>(reader, expected, indexes, nameIndex);
        }
        return ResolveByLinearScan<T>(reader, expected, indexes);
    }

    private static bool TryFillIdentity(
        DbDataReader reader, IReadOnlyList<string> expected, int[] indexes)
    {
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(reader.GetName(i), expected[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        for (int i = 0; i < indexes.Length; i++)
            indexes[i] = i;
        return true;
    }

    private static int[] ResolveByLinearScan<T>(
        DbDataReader reader, IReadOnlyList<string> expected, int[] indexes)
    {
        int fieldCount = reader.FieldCount;
        for (int i = 0; i < expected.Count; i++)
        {
            string wanted = expected[i];
            int found = -1;
            for (int j = 0; j < fieldCount; j++)
            {
                if (!string.Equals(reader.GetName(j), wanted, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (found < 0)
                {
                    found = j;
                    continue;
                }
                return ResolveWithDiagnostics<T>(reader, expected);
            }
            if (found < 0)
                return ResolveWithDiagnostics<T>(reader, expected);
            indexes[i] = found;
        }
        return indexes;
    }

    private static int[] ResolveByIndexMap<T>(
        DbDataReader reader, IReadOnlyList<string> expected, int[] indexes, Dictionary<string, int> nameIndex)
    {
        Array.Fill(indexes, -1);
        int fieldCount = reader.FieldCount;
        for (int j = 0; j < fieldCount; j++)
        {
            if (!nameIndex.TryGetValue(reader.GetName(j), out int expectedIndex))
                continue;
            indexes[expectedIndex] = indexes[expectedIndex] == -1 ? j : -2;
        }
        for (int i = 0; i < indexes.Length; i++)
        {
            if (indexes[i] < 0)
                return ResolveWithDiagnostics<T>(reader, expected);
        }
        return indexes;
    }

    /// <summary>失败路径：仅在已确认缺失或重名时收集完整诊断文本，成功路径不创建错误对象。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "失败诊断路径在同一遍内收集缺失与重名位置；拆分不改变热路径，且诊断需完整扫描。")]
    private static int[] ResolveWithDiagnostics<T>(DbDataReader reader, IReadOnlyList<string> expected)
    {
        int fieldCount = reader.FieldCount;
        string[] actual = new string[fieldCount];
        for (int j = 0; j < fieldCount; j++)
            actual[j] = reader.GetName(j);
        List<string> missing = [];
        List<string> ambiguous = [];
        for (int i = 0; i < expected.Count; i++)
        {
            string wanted = expected[i];
            int found = -1;
            var positions = new System.Text.StringBuilder();
            for (int j = 0; j < actual.Length; j++)
            {
                if (!string.Equals(actual[j], wanted, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (found < 0)
                {
                    found = j;
                    continue;
                }
                if (positions.Length > 0) positions.Append(", ");
                positions.Append(j.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (found < 0)
            {
                missing.Add(wanted);
                continue;
            }
            if (positions.Length > 0)
                ambiguous.Add($"'{wanted}' at result column positions {positions}");
        }
        ThrowIfUnresolved<T>(missing, ambiguous);
        return [];
    }

    private static void ThrowIfUnresolved<T>(List<string> missing, List<string> ambiguous)
    {
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Name-based column mapping for '{typeof(T).Name}' failed: the result set is missing mapped " +
                $"column(s) {string.Join(", ", missing)}. Select all mapped columns (aliases must match the " +
                "mapped column names, case-insensitive), or set DbOptions.MapQueryColumnsByName = false.");
        }
        if (ambiguous.Count > 0)
        {
            throw new InvalidOperationException(
                $"Name-based column mapping for '{typeof(T).Name}' failed: mapped column(s) match multiple " +
                $"result columns ({string.Join("; ", ambiguous)}). Alias duplicate result columns so each " +
                "mapped column matches exactly one result column.");
        }
    }

    /// <summary>PERF-2.6（2026-11-05）：每 (Provider, T) 的预期列名快照缓存——原实现每次校验
    /// 一次 <c>PalORM_Runtime.ColumnNames</c> FrozenDictionary 查找。列集是注册期产物
    ///（单调不可变），代际一致即命中。
    /// <para><b>ITM-543</b>：ColumnNames 缺键时静默返回是安全的——所有调用点（DataSession/
    /// GridReader/StoredProcBuilder）均先经 RowFactories 守卫，未注册类型在取 RowFactory 时
    /// 已明确失败；而源生成器对已注册实体同时产出 RowFactory 与 ColumnNames，故"有
    /// RowFactory 却无 ColumnNames"不可达。</para></summary>
    private static class ExpectedColumns<T>
    {
        // DIG-A1（2026-11-24）：与 EntityInfoCache.Per<T> 同型——列序快照与代际合并为单个
        // volatile 不可变引用，消除「旧列序配新代际」的撕裂读。
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
            Justification = "静态槽按 T 分片正是本缓存的目的（每实体一份），非跨泛型实例共享事故。")]
        private static volatile ColumnsEntry? _current;

        private sealed record ColumnsEntry(IReadOnlyList<string>? Columns, int Generation);

        private sealed record NameIndexEntry(IReadOnlyList<string> Columns, Dictionary<string, int>? Index);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
            Justification = "静态槽按 T 分片正是本缓存的目的（每实体一份名称索引），非跨泛型实例共享事故。")]
        private static volatile NameIndexEntry? _nameIndex;

        internal static Dictionary<string, int>? GetNameIndex(IReadOnlyList<string> expected)
        {
            NameIndexEntry? entry = _nameIndex;
            if (entry is not null && ReferenceEquals(entry.Columns, expected))
                return entry.Index;
            Dictionary<string, int>? map = new(expected.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < expected.Count; i++)
            {
                if (!map.TryAdd(expected[i], i))
                {
                    map = null;
                    break;
                }
            }
            // 以不可变列名列表引用为代际标识：注册代际切换会换列表引用，自动重建；
            // 调用方传入自有列表时同样按引用复用，避免每次解析重扫预期列建表。
            _nameIndex = new NameIndexEntry(expected, map);
            return map;
        }

        internal static IReadOnlyList<string>? Get()
        {
            // OPT-1（2026-12-03）：优先复用 EntityInfoCache.FactoryPer<T> 统一槽，避免重复维护独立泛型静态槽
            if (EntityInfoCache.TryGetExpectedColumns<T>(out IReadOnlyList<string>? fromUnified))
                return fromUnified;
            int generation = PalORM_Runtime.RegistryGeneration;
            ColumnsEntry? entry = _current;
            if (entry is not null && entry.Generation == generation)
                return entry.Columns;
            var columns = PalORM_Runtime.ColumnNames.TryGetValue(typeof(T), out IReadOnlyList<string>? found)
                ? found
                : null;
            // S-05：写入前重读代际，避免把旧列集贴上新代际后永久命中
            if (PalORM_Runtime.RegistryGeneration == generation)
                _current = new ColumnsEntry(columns, generation);
            return columns;
        }
    }
}
