using System.Buffers;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PalORM;

/// <summary>结果集物化为 <see cref="List{T}"/> 的统一读取内核（2026-10-02）。
/// <para>前 <c>initialCapacity</c> 行直写 List；行数超出后转入 <see cref="ArrayPool{T}"/> 缓冲倍增，
/// 读完按实际行数一次性分配精确容量。原形态 <c>new List&lt;T&gt;(16)</c> 倍增扩容：2 万行累计分配
/// 16→32768 共 524KB 数组，其中 131KB、262KB 两块进 LOH（PerfHub 宽表 2 万行分配差 97% 由此解释）；
/// 本形态最终只分配 count×8 字节一次，1 万行 80KB 低于 LOH 阈值。</para>
/// <para>行数不超过 <c>initialCapacity</c> 的查询（单行/分页/小结果集）与原形态逐位相同，不碰池。</para></summary>
internal static class ResultListReader
{
    /// <summary>首次溢出时租用的缓冲下限（元素数）。</summary>
    private const int MinOverflowBufferLength = 64;

    /// <summary>读完 <paramref name="reader"/> 的全部行并物化为列表（容量恰为行数，或不超过初始容量时为初始容量）。</summary>
    /// <param name="reader">已执行、位于首行之前的读取器。</param>
    /// <param name="factory">逐行物化委托。</param>
    /// <param name="initialCapacity">直写 List 的初始容量；行数不超过它时不进池化路径。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="onFirstRow">仅在存在首行时、物化首行之前调用一次（直查族的首行列序校验）。</param>
    /// <param name="syncRead">逐行走同步 <see cref="System.Data.Common.DbDataReader.Read"/>——仅由
    /// <see cref="DbOptions.UseSynchronousRowRead"/> + Provider 能力同时成立时启用。实测 MySQL
    /// 全表物化同步读约 998 ns/行 vs 异步 1846~2043 ns/行（5 轮 × 20 次中位），代价是流式行
    /// 未缓冲时会阻塞线程；PostgreSQL 两者持平，不启用。</param>
    /// <param name="lazyEmptyAllocation">P4（2026-12-15）：空结果不预分配背衬数组（返回 Capacity=0
    /// 的空列表）——多键读等稀疏场景先确认首行再分配。默认 false 保持既有容量契约。</param>
    internal static ValueTask<List<T>> ReadAllAsync<T>(
        DbDataReader reader, Func<DbDataReader, T> factory, int initialCapacity,
        CancellationToken ct, Action<DbDataReader>? onFirstRow = null, bool syncRead = false,
        bool lazyEmptyAllocation = false)
        => syncRead
            ? new ValueTask<List<T>>(ReadAllSync(reader, factory, initialCapacity, onFirstRow, ct, lazyEmptyAllocation))
            : ReadAllAsyncCore(reader, factory, initialCapacity, onFirstRow, ct, lazyEmptyAllocation);

    /// <summary>OPT-4（2026-12-03）：纯同步读取内核——syncRead == true 时直接返回结果，
    /// 彻底消除异步状态机与每行局部函数 ValueTask&lt;bool&gt; 包装开销。</summary>
    private static List<T> ReadAllSync<T>(
        DbDataReader reader, Func<DbDataReader, T> factory, int initialCapacity,
        Action<DbDataReader>? onFirstRow, CancellationToken ct, bool lazyEmptyAllocation = false)
    {
        initialCapacity = Math.Max(1, initialCapacity);
        ct.ThrowIfCancellationRequested();
        // P4：先确认首行存在再分配背衬数组；空结果按开关返回零容量空列表。
        if (!reader.Read())
            return lazyEmptyAllocation ? new List<T>() : new List<T>(initialCapacity);
        var list = new List<T>(initialCapacity);
        onFirstRow?.Invoke(reader);
        list.Add(factory(reader));
        while (list.Count < initialCapacity)
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.Read())
                return list;
            list.Add(factory(reader));
        }

        ct.ThrowIfCancellationRequested();
        if (!reader.Read())
            return list;

        T[] buffer = ArrayPool<T>.Shared.Rent(Math.Max(initialCapacity * 4, MinOverflowBufferLength));
        int count = 0;
        try
        {
            list.CopyTo(buffer);
            count = list.Count;
            buffer[count++] = factory(reader);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!reader.Read())
                    break;
                if (count == buffer.Length)
                    buffer = GrowOverflowBuffer(buffer, count);
                buffer[count++] = factory(reader);
            }

            CopyOverflowIntoList(list, buffer, count);
            return list;
        }
        finally
        {
            ReturnOverflowBuffer(buffer, count);
        }
    }

    private static async ValueTask<List<T>> ReadAllAsyncCore<T>(
        DbDataReader reader, Func<DbDataReader, T> factory, int initialCapacity,
        Action<DbDataReader>? onFirstRow, CancellationToken ct, bool lazyEmptyAllocation = false)
    {
        initialCapacity = Math.Max(1, initialCapacity);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return lazyEmptyAllocation ? new List<T>() : new List<T>(initialCapacity);
        var list = new List<T>(initialCapacity);
        onFirstRow?.Invoke(reader);
        list.Add(factory(reader));
        while (list.Count < initialCapacity)
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return list;
            list.Add(factory(reader));
        }

        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return list;

        T[] buffer = ArrayPool<T>.Shared.Rent(Math.Max(initialCapacity * 4, MinOverflowBufferLength));
        int count = 0;
        try
        {
            list.CopyTo(buffer);
            count = list.Count;
            buffer[count++] = factory(reader);
            while (true)
            {
                // P05（2026-12-25）：溢出循环入口补显式取消检查——与同步版 ReadAllSync
                //（:46,:74）的取消时机对齐，先于下一次 ReadAsync 投递（拒绝读取器吞掉取消）。
                ct.ThrowIfCancellationRequested();
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    break;
                if (count == buffer.Length)
                    buffer = GrowOverflowBuffer(buffer, count);
                buffer[count++] = factory(reader);
            }

            CopyOverflowIntoList(list, buffer, count);
            return list;
        }
        finally
        {
            ReturnOverflowBuffer(buffer, count);
        }
    }

    private static T[] GrowOverflowBuffer<T>(T[] buffer, int count)
    {
        T[] larger = ArrayPool<T>.Shared.Rent(buffer.Length * 2);
        Array.Copy(buffer, larger, count);
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(buffer, 0, count);
        ArrayPool<T>.Shared.Return(buffer);
        return larger;
    }

    private static void CopyOverflowIntoList<T>(List<T> list, T[] buffer, int count)
    {
        list.Clear();
        list.Capacity = count;
        CollectionsMarshal.SetCount(list, count);
        buffer.AsSpan(0, count).CopyTo(CollectionsMarshal.AsSpan(list));
    }

    private static void ReturnOverflowBuffer<T>(T[] buffer, int count)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(buffer, 0, count);
        ArrayPool<T>.Shared.Return(buffer);
    }
}
