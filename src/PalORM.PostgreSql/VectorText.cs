using System.Buffers;
using System.Globalization;

namespace PalORM.PostgreSql;

/// <summary>pgvector 向量文本的生成与校验（ADR 向量门结论 B 分支：全文本边界 Raw 路线的
/// 配套设施，实现规格见 <c>docs/向量搜索Raw配方.md</c>）。
/// <para><b>设计定位</b>：pgvector 列经 <c>[Column(TypeName = "vector(n)")]</c> 之外的 Raw
/// 路线管理时，向量以 pgvector 文本字面量（<c>"[0.1,0.2,0.3]"</c>）经显式 <c>::vector</c>
/// cast 写入（PG 对 string→用户类型的自动 cast 是 explicit-only，裸 text 参数必败——
/// PG `CREATE CAST` 文档）。本类型把"维度不匹配/非法格式运行期才在数据库报错"前移到
/// 赋值行；InvariantCulture 恒定小数点，防区域设置产出逗号小数污染字面量。</para>
/// <para><b>读侧</b>：向量列必须以 <c>::text</c> 转出（Npgsql 无 vector 映射且
/// <c>EnableUnmappedTypes</c> 与 AOT 不兼容），回读的文本可用 <see cref="TryParse"/> 解析。</para></summary>
public static class VectorText
{
    /// <summary>把向量值格式化为 pgvector 文本字面量（<c>"[v1,v2,...]"</c>）。
    /// 维度与 <paramref name="expectedDim"/> 不符即抛（列定义 vector(n) 的 n 在调用点可知，
    /// 错误前移到生成行而非数据库端）。</summary>
    /// <param name="values">向量分量。</param>
    /// <param name="expectedDim">目标列的声明维度（vector(n) 的 n）。</param>
    public static string Of(ReadOnlySpan<float> values, int expectedDim)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedDim);
        if (values.Length != expectedDim)
            throw new ArgumentException(
                $"向量维度 {values.Length} 与列声明 vector({expectedDim}) 不符。", nameof(values));

        // C12（2026-10-01 全 API 逐项轮）：消除每分量 ToString 中间串（1536 维原约 1538 个
        // 分配）——ArrayPool 字符缓冲一次成型 + 精确长度 new string。float "R" 最长 15 字符
        // （-1.2345678E-12 形态），按 16/分量预算（含逗号余量）。
        char[] buffer = ArrayPool<char>.Shared.Rent(2 + (values.Length * 16));
        try
        {
            Span<char> span = buffer;
            int pos = 0;
            span[pos++] = '[';
            for (int i = 0; i < values.Length; i++)
            {
                // H22（2026-12-03）：pgvector 拒绝 NaN / Infinity，前置拦截避免送库报错或污染文本
                if (!float.IsFinite(values[i]))
                    throw new ArgumentException(
                        $"向量分量 [{i}] 不是有限数值（{values[i]}），pgvector 不支持 NaN 或 Infinity。", nameof(values));
                if (i > 0) span[pos++] = ',';
                if (!values[i].TryFormat(span[pos..], out int written, "R", CultureInfo.InvariantCulture))
                    throw new InvalidOperationException(
                        "float.TryFormat failed within the reserved span buffer (unreachable for float 'R').");
                pos += written;
            }
            span[pos++] = ']';
            return new string(buffer, 0, pos);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>解析 pgvector 文本字面量为 float 数组（<c>::text</c> 回读列的配套解析）。
    /// 非法格式（缺括号/非数值/空分量）返回 <c>false</c>，维度不匹配同理——由调用方决定
    /// 抛错或降级。
    /// <para>C12（2026-10-01 全 API 逐项轮）：span 扫描替代 <c>Split(',')</c>——原实现
    /// 1 个子串 + string[] + 每分量 1 个子串（1536 维约 1538 个字符串分配）；现除最终
    /// float[] 外零分配。分段与空分量语义与 Split 版逐位一致（空段 TryParse 失败）。</para></summary>
    public static bool TryParse(string text, int expectedDim, out float[] values)
    {
        values = [];
        ArgumentNullException.ThrowIfNull(text);
        // H22：最小长度前置校验（expectedDim 个至少 1 字符数字 + expectedDim-1 个逗号 + 2 个括号）
        // V03（2026-12-10）：乘法改 long——expectedDim 接近 int.MaxValue 时 expectedDim * 2 溢出为负，
        // 长度校验失真后落到 new float[expectedDim] 的 OOM（应返回 false）。
        if (expectedDim <= 0 || text.Length < ((long)expectedDim * 2) + 1 || text[0] != '[' || text[^1] != ']')
            return false;

        ReadOnlySpan<char> body = text.AsSpan(1, text.Length - 2);
        var result = new float[expectedDim];
        int index = 0;
        int segmentStart = 0;
        for (int i = 0; i <= body.Length; i++)
        {
            if (i < body.Length && body[i] != ',') continue;
            if (index >= expectedDim)
                return false;
            if (!float.TryParse(body[segmentStart..i], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                || !float.IsFinite(parsed))
                return false;
            result[index] = parsed;
            index++;
            segmentStart = i + 1;
        }
        if (index != expectedDim)
            return false;
        values = result;
        return true;
    }
}
