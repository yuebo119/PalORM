using System.Buffers;
using System.Runtime.CompilerServices;

namespace PalORM;

/// <summary>栈分配字符串构建器——BuildSql 用, 替代 StringBuilder 消除堆分配。
/// <para><b>设计</b>: ref struct(仅栈上存在)。调用点以 stackalloc 提供初始缓冲（256-512B），
/// 超出时 Grow 切换到 ArrayPool 兜底（ITM-322：声明与调用点实现一致，勿改回 int 构造）。</para>
/// <para><b>为什么不用 StringBuilder</b>: StringBuilder 始终在堆上分配→高 QPS 场景 Gen0 GC 压力。
/// 小查询(≤512B)零分配, 大查询用 ArrayPool 减少 GC。</para>
/// <para><b>终态契约</b>（ITM-640 登记）：<see cref="ToString"/> 隐式 Dispose——调用后对象进入
/// 不可用态（缓冲已归还池且置 default，_pos 不清零）：构建过内容后重用 Append/ToString 会对
/// 空 span 按 _pos 越界切片抛 <see cref="ArgumentOutOfRangeException"/>（仅从未写入时可无害重用）。
/// 异常路径未 Dispose 时租借数组由 GC 回收（无正确性危害，仅池流失）。调用方遵循
/// build-then-tostring 单段使用即可。</para></summary>
internal ref struct ValueStringBuilder
{
    private char[]? _pooled;
    private Span<char> _buffer;
    private int _pos;

    public ValueStringBuilder(Span<char> initial)
    {
        _pooled = null;
        _buffer = initial;
        _pos = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(char c)
    {
        if (_pos >= _buffer.Length) Grow();
        _buffer[_pos++] = c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(scoped ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return;
        int required = _pos + s.Length;
        if (required > _buffer.Length)
            Grow(Math.Max(_buffer.Length < 1024 * 1024 ? _buffer.Length * 2 : _buffer.Length + (_buffer.Length >> 1), required));
        s.CopyTo(_buffer.Slice(_pos));
        _pos += s.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(string? s)
    {
        if (s is null) return;
        int required = _pos + s.Length;
        if (required > _buffer.Length)
            // L2（2026-12-03）：超过 4096 后仍保持至少 2 倍增长（防 >1MB SQL 退化为 O(N²)），
            // 仅在超过 1MB 时改为按 1.5 倍步进控制峰值内存。
            Grow(Math.Max(_buffer.Length < 1024 * 1024 ? _buffer.Length * 2 : _buffer.Length + (_buffer.Length >> 1), required));
        s.AsSpan().CopyTo(_buffer.Slice(_pos));
        _pos += s.Length;
    }

    /// <summary>追加非负整数的十进制数字——@p{N} 占位符等热路径免去 int→string 的中间分配。
    /// <para>ITM-912（r24）：负数经 (uint) 转换变补码巨数产出错误数字串——当前全仓调用点
    /// 均为非负（占位符编号），防御性显式拒绝优于静默错值。</para></summary>
    public void Append(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if ((uint)value < 10)
        {
            Append((char)('0' + value));
            return;
        }
        Span<char> digits = stackalloc char[10];
        int count = 0;
        uint remaining = (uint)value;
        while (remaining > 0)
        {
            digits[count++] = (char)('0' + (remaining % 10));
            remaining /= 10;
        }
        if (_pos + count > _buffer.Length) Grow(_pos + count);
        for (int i = count - 1; i >= 0; i--)
            _buffer[_pos++] = digits[i];
    }

    private void Grow(int? min = null)
    {
        int newSize = Math.Max(min ?? _buffer.Length * 2, 256);
        char[] newPooled = ArrayPool<char>.Shared.Rent(newSize);
        _buffer.Slice(0, _pos).CopyTo(newPooled);
        if (_pooled is not null) ArrayPool<char>.Shared.Return(_pooled);
        _pooled = newPooled;
        _buffer = newPooled;
    }

    /// <summary>去除尾随空格——括组闭合前对齐（"cond ) " 而非 "cond  )"）。</summary>
    public void TrimEnd()
    {
        while (_pos > 0 && _buffer[_pos - 1] == ' ') _pos--;
    }

    public override string ToString()
    {
        string result = _buffer.Slice(0, _pos).ToString();
        Dispose();
        return result;
    }

    public void Dispose()
    {
        if (_pooled is not null)
        {
            ArrayPool<char>.Shared.Return(_pooled);
            _pooled = null;
        }
        _buffer = default;
    }
}
