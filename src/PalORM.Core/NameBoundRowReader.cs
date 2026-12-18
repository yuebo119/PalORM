using System.Data.Common;

namespace PalORM;

/// <summary>A-05（7.9.0）：按列名行物化包装——每个查询一个轻量实例，首行首次调用时解析一次
/// 下标数组（空结果集不调用工厂，故不解析）。解析结果为 <c>0..N-1</c> 时直接复用既有
/// ordinal 工厂（零额外读取），否则用 name-bound 工厂按下标数组读取；缺列/重名在解析点抛
/// <see cref="InvalidOperationException"/>。</summary>
internal static class NameBoundRowReader<T>
{
    internal static Func<DbDataReader, T> Wrap(Func<DbDataReader, T> ordinalFactory)
        => new LazyByNameFactory(ordinalFactory).Read;

    private sealed class LazyByNameFactory(Func<DbDataReader, T> ordinalFactory)
    {
        private Func<DbDataReader, T>? _resolved;

        internal T Read(DbDataReader reader)
        {
            Func<DbDataReader, T> resolved = _resolved ??= Resolve(reader);
            return resolved(reader);
        }

        private Func<DbDataReader, T> Resolve(DbDataReader reader)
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
    }
}
