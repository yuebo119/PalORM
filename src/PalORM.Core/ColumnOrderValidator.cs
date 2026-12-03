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
