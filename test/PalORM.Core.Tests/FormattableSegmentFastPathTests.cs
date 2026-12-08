namespace PalORM.Core.Tests;

/// <summary>P-04（2026-12-04）锁定测试：<c>FormattableSqlFormatter.Format</c> 的段级快路径边界。
/// <para>P-04 在引号外把连续的非特殊字面段整段 <c>Append(ReadOnlySpan)</c> 跳过，替代逐字符
/// <c>Append(char)</c>。正确性前提是 <c>IsFormatSpecial</c> 覆盖状态机全部分支起始字符
/// （注释 <c>-</c>/MySQL <c>#</c>、块注释 <c>/</c>、转义与占位 <c>{</c> <c>}</c>、引号
/// <c>'</c> <c>"</c>、保留名 <c>@</c>），使被批量跳过的字符在状态机里恒走"原样落盘"。</para>
/// <para>本类测两个段级边界：① 超长普通段跨 ValueStringBuilder 栈缓冲增长；② 普通段与特殊
/// 字符交替时的 <c>runEnd</c> 切分。是<b>行为契约</b>测试——快路径存在或回退逐字符实现，
/// 输出都应逐位相同。</para></summary>
public sealed class FormattableSegmentFastPathTests
{
    [Test]
    public async Task LongPlainSegment_AcrossBufferGrowth_PassesThroughAndParameterizesTail()
    {
        // 600 字符普通段（超过 256 栈缓冲，触发 VSB 增长）+ 尾部占位符
        string prefix = new string('x', 600) + " AND id = {0}";
        string formatted = FormattableSqlFormatter.Format(prefix, 0, 1);
        await Assert.That(formatted).IsEqualTo(new string('x', 600) + " AND id = @p0");
    }

    [Test]
    public async Task PurePlainSegment_NoSpecialChars_Verbatim()
    {
        // 全普通字符（无 { } ' " - / @ #）→ 整段快路径，原样输出
        const string sql = "SELECT a, b, c FROM t WHERE x = 1";
        string formatted = FormattableSqlFormatter.Format(sql, 0, 0);
        await Assert.That(formatted).IsEqualTo(sql);
    }

    [Test]
    public async Task AlternatingPlainAndSpecial_BoundariesSplitCorrectly()
    {
        // 普通段 p / 转义 {{ }} / 普通 q / 引号串 's' / 普通 t / 占位 {0} / 普通 u
        // 段级扫描须在这些特殊字符处正确断段并回状态机，整体输出逐位正确
        string formatted = FormattableSqlFormatter.Format("p{{q}}r's't{0}u", 0, 1);
        await Assert.That(formatted).IsEqualTo("p{q}r's't@p0u");
    }

    [Test]
    public async Task PlainSegmentEndingAtCommentMarker_SplitsBeforeComment()
    {
        // 普通段紧邻行注释起始 --（'-' 属特殊字符）：段级扫描须在 '-' 处停下，
        // 让随后的注释状态机生效，注释内 @p9 不被当作保留名拦截
        string formatted = FormattableSqlFormatter.Format(
            "SELECT 1 -- @p9 is data\nAND id = {0}", 0, 1, SqlDialect.Sqlite);
        await Assert.That(formatted).IsEqualTo("SELECT 1 -- @p9 is data\nAND id = @p0");
    }
}
