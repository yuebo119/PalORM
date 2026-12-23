using System.Data.Common;

namespace PalORM;

/// <summary>A-05（7.9.0）：按列名行物化的单结果集解析器。每个 reader 在首行首次调用时解析一次
/// 下标数组；解析结果为 0..N-1 时复用既有 ordinal 工厂，否则用 name-bound 工厂按下标数组读取。
/// <para>包装器必须按单次 reader 创建，不得跨重试/执行/池租期缓存：同一 SQL 在视图或连接变化后
/// 可能返回不同列序。空结果不调用工厂，因此不会解析列名。</para></summary>
internal static class NameBoundRowReader<T>
{
    internal static Func<DbDataReader, T> Wrap(Func<DbDataReader, T> ordinalFactory)
        => new LazyByNameFactory(ordinalFactory).Read;

    internal static Func<DbDataReader, T> Resolve(
        DbDataReader reader, Func<DbDataReader, T> ordinalFactory)
    {
        IReadOnlyList<string>? expected = ColumnOrderValidator.ExpectedColumnsFor<T>();
        if (expected is null)
            return ordinalFactory;
        int[] indexes = ColumnOrderValidator.ResolveColumnIndexes<T>(reader, expected);
        bool identity = true;
        for (int i = 0; i < indexes.Length; i++)
        {
            if (indexes[i] != i)
            {
                identity = false;
                break;
            }
        }
        if (identity)
            return ordinalFactory;
        if (!PalORM_Runtime.NameBoundRowFactories.TryGetValue(typeof(T), out object? raw)
            || raw is not Func<DbDataReader, int[], T> byName)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' has no name-bound row factory registered; rebuild the model " +
                "assembly with a matching PalORM.SourceGen version, or set DbOptions.MapQueryColumnsByName = false.");
        }
        return r => byName(r, indexes);
    }

    private sealed class LazyByNameFactory(Func<DbDataReader, T> ordinalFactory)
    {
        private Func<DbDataReader, T>? _resolved;

        internal T Read(DbDataReader reader)
        {
            Func<DbDataReader, T> resolved = _resolved ??= Resolve(reader, ordinalFactory);
            return resolved(reader);
        }
    }
}
