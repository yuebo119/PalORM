namespace PalORM;

/// <summary>主键集合的入口 null 守卫——多处批量读/删入口共用，保证异常类型
/// （<see cref="ArgumentNullException"/>）、参数名（keys）、消息文本与首个命中 index
/// 完全一致。调用方是否先用 !typeof(TKey).IsValueType 短路保持现场原状（值类型键
/// 不可能为 null，短路省一次 O(N) 遍历）。</summary>
internal static class KeyCollectionGuard
{
    internal static void ThrowIfContainsNull<TKey>(IReadOnlyList<TKey> keys)
    {
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is null)
                throw new ArgumentNullException(nameof(keys), $"Key collection contains null at index {i}.");
        }
    }
}
