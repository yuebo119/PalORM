using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace PalORM;

/// <summary>F-02（2026-12-20 全量审计）：连接串改写结果的结构化计划。
/// <para><b>为什么不是完整改写串</b>：旧缓存的值为改写后的完整连接串，含明文密码等凭据；
/// 两个 Provider 各以 256 条上限持有，属于长期驻留的敏感副本。本类型把改写结果拆成两态：</para>
/// <list type="bullet">
/// <item><description>原始串不含敏感键时（<see cref="PlainConnectionString"/> 非 null）：直接持有
/// 改写后的完整串——无凭据，保持旧命中路径的零解析性能。</description></item>
/// <item><description>原始串含敏感键时：只保存非敏感键值对（<see cref="Settings"/>）与敏感键名
/// （<see cref="SensitiveKeys"/>，不含值）；创建连接时从调用方传入的原始连接串提取凭据值
/// 并重新组合。缓存对象不持有任何明文凭据。</description></item>
/// </list>
/// <para><b>值对象不可变</b>：数组只在构造时写入，构造后只读暴露。</para></summary>
internal sealed class ConnectionRewritePlan
{
    private ConnectionRewritePlan(
        string? plainConnectionString,
        KeyValuePair<string, object?>[]? settings,
        string[]? sensitiveKeys)
    {
        PlainConnectionString = plainConnectionString;
        Settings = settings;
        SensitiveKeys = sensitiveKeys;
    }

    /// <summary>无敏感键时的完整改写连接串（不含凭据）；含敏感键时为 null。</summary>
    public string? PlainConnectionString { get; }

    /// <summary>非敏感键的最终键值对（含改写设置的键）；无敏感键时为 null。</summary>
    public KeyValuePair<string, object?>[]? Settings { get; }

    /// <summary>被剥离的敏感键规范名（值不保存）；无敏感键时为 null。</summary>
    public string[]? SensitiveKeys { get; }

    /// <summary>原始连接串不含敏感键：缓存完整改写串。</summary>
    public static ConnectionRewritePlan ForCredentialFree(string rewrittenConnectionString)
        => new(rewrittenConnectionString, null, null);

    /// <summary>原始连接串含敏感键：只缓存非敏感设置与敏感键名。</summary>
    public static ConnectionRewritePlan ForRedacted(
        KeyValuePair<string, object?>[] settings, string[] sensitiveKeys)
        => new(null, settings, sensitiveKeys);
}

/// <summary>F-01/F-02：改写计划缓存——按完整 <see cref="ConnectionRewriteKey"/> 键控、有界容量
///（满员清空自愈，与旧缓存同纪律）。静态实例由 Provider 持有（直接 <c>CreateAsync</c> 路径）；
/// <see cref="DbOptionsRewritePlanCache"/> 可把实例绑定到显式会话池/工厂的配置副本上（T04）。</summary>
internal sealed class ConnectionRewritePlanCache
{
    /// <summary>缓存容量上限（与旧实现一致：多租户连接串变体数封顶）。</summary>
    internal const int Capacity = 256;

    private readonly ConcurrentDictionary<ConnectionRewriteKey, ConnectionRewritePlan> _plans = new();

    /// <summary>命中查询（无锁快路径）。</summary>
    public bool TryGet(ConnectionRewriteKey key, out ConnectionRewritePlan plan)
    {
        if (_plans.TryGetValue(key, out ConnectionRewritePlan? found))
        {
            plan = found;
            return true;
        }
        plan = null!;
        return false;
    }

    /// <summary>写入计划；满员时整表清空（纯函数结果可重建，重建成本远低于冻结）。</summary>
    public void Add(ConnectionRewriteKey key, ConnectionRewritePlan plan)
    {
        if (_plans.Count >= Capacity)
            _plans.Clear();
        _plans.TryAdd(key, plan);
    }

    /// <summary>当前条目数（测试与诊断观测点）。</summary>
    public int Count => _plans.Count;

    /// <summary>当前条目快照（测试扫描敏感字面量用）。</summary>
    public ConnectionRewritePlan[] SnapshotForTests() => [.. _plans.Values];
}

/// <summary>T04（2026-12-20 全量审计）：配置档案与 <see cref="DbOptions"/> 生命周期的绑定。
/// <para><b>为什么用弱表</b>：不改变 <see cref="DbOptions"/> 的公共面与 record 相等语义；
/// 缓存随配置实例存活，弱键在配置被回收后自动消失——不再由 Provider 进程级静态字典承接
/// 全部租户的配置生命周期。<c>with</c> 产生的新实例天然不在表中（不复用旧档案）。</para>
/// <para>会话池创建时以 <c>options with { }</c> 建立池专属副本并绑定独立缓存，池释放后
/// 缓存随配置副本一起可回收；直接 <c>CreateAsync</c> 路径仍使用 Provider 静态缓存。</para></summary>
internal static class DbOptionsRewritePlanCache
{
    private static readonly ConditionalWeakTable<DbOptions, ConnectionRewritePlanCache> Caches = new();

    /// <summary>取配置实例绑定的档案缓存；未绑定返回 null（调用方退回 Provider 静态缓存）。</summary>
    public static ConnectionRewritePlanCache? TryGet(DbOptions options)
        => Caches.TryGetValue(options, out ConnectionRewritePlanCache? cache) ? cache : null;

    /// <summary>为配置实例绑定新的档案缓存（池创建时调用）。</summary>
    public static void Attach(DbOptions options, ConnectionRewritePlanCache cache)
        => Caches.AddOrUpdate(options, cache);

    /// <summary>把旧配置实例的档案缓存延续给同连接配置的新实例（会话内 WithTimeout/WithRetry
    /// 仅改超时/重试，不改连接串与调优旋钮）。旧实例未绑定或新实例已绑定时不操作。</summary>
    public static void Propagate(DbOptions previous, DbOptions next)
    {
        if (!Caches.TryGetValue(previous, out ConnectionRewritePlanCache? cache)) return;
        Caches.AddOrUpdate(next, cache);
    }
}

/// <summary>F-02：从原始连接串中按连接串词法提取敏感键的值（不保存、不缓存）。
/// <para><b>为什么不用 provider 的 ConnectionStringBuilder 解析</b>：命中缓存路径上再解析一次
/// 连接串会吃掉改写缓存消除解析成本的收益。这里做轻量词法扫描：按 <c>;</c> 分段、识别引号
/// 包裹值与双写引号转义、键名比较忽略空白与大小写（MySqlConnector/Npgsql 的规范键名带空格，
/// 如 <c>SSL Cert</c>，原始串常写 <c>SslCert</c>）。扫描不到时由 Provider 回退到 builder 解析
/// （罕见路径，正确性优先）。</para></summary>
internal static class ConnectionStringSecretScanner
{
    /// <summary>提取敏感键值。返回的字典键为 <paramref name="canonicalKeys"/> 中的规范名
    ///（<see cref="StringComparer.OrdinalIgnoreCase"/>）；<paramref name="aliases"/> 为
    /// 规范名 → 额外别名（如 Password → Pwd）。</summary>
    public static Dictionary<string, string> Extract(
        string connectionString,
        IReadOnlyList<string> canonicalKeys,
        IReadOnlyDictionary<string, string[]> aliases)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        while (index < connectionString.Length)
        {
            SkipSeparators(connectionString, ref index);
            if (index >= connectionString.Length) break;
            if (!TryReadKey(connectionString, ref index, out ReadOnlySpan<char> rawKey)) continue;
            string value = ReadValue(connectionString, ref index);
            string? canonical = MatchCanonical(rawKey, canonicalKeys, aliases);
            if (canonical is not null)
                found[canonical] = value;
        }
        return found;
    }

    private static void SkipSeparators(string connectionString, ref int index)
    {
        while (index < connectionString.Length
            && (connectionString[index] == ';' || char.IsWhiteSpace(connectionString[index])))
        {
            index++;
        }
    }

    private static bool TryReadKey(string connectionString, ref int index, out ReadOnlySpan<char> key)
    {
        int keyStart = index;
        while (index < connectionString.Length
            && connectionString[index] != '=' && connectionString[index] != ';')
        {
            index++;
        }
        if (index >= connectionString.Length || connectionString[index] == ';')
        {
            // 没有 '=' 的段：跳过（调用方循环会把分号当分隔符继续）
            key = default;
            return false;
        }
        key = connectionString.AsSpan(keyStart, index - keyStart).Trim();
        index++; // skip '='
        return true;
    }

    private static string ReadValue(string connectionString, ref int index)
    {
        if (index < connectionString.Length
            && (connectionString[index] == '"' || connectionString[index] == '\''))
        {
            return ReadQuotedValue(connectionString, ref index);
        }
        int valueStart = index;
        while (index < connectionString.Length && connectionString[index] != ';')
            index++;
        return connectionString.AsSpan(valueStart, index - valueStart).Trim().ToString();
    }

    private static string ReadQuotedValue(string connectionString, ref int index)
    {
        char quote = connectionString[index];
        index++;
        var builder = new System.Text.StringBuilder();
        int chunkStart = index;
        while (index < connectionString.Length)
        {
            if (connectionString[index] != quote)
            {
                index++;
                continue;
            }
            builder.Append(connectionString, chunkStart, index - chunkStart);
            index++;
            if (index < connectionString.Length && connectionString[index] == quote)
            {
                // 双写引号转义（"" / ''）
                builder.Append(quote);
                index++;
                chunkStart = index;
                continue;
            }
            // 闭合引号：跳过到下一个分号
            while (index < connectionString.Length && connectionString[index] != ';')
                index++;
            return builder.ToString();
        }
        // 未闭合引号：保守取到串尾（builder 本身也会报错，不在这里猜）
        builder.Append(connectionString, chunkStart, connectionString.Length - chunkStart);
        return builder.ToString();
    }

    private static string? MatchCanonical(
        ReadOnlySpan<char> rawKey,
        IReadOnlyList<string> canonicalKeys,
        IReadOnlyDictionary<string, string[]> aliases)
    {
        foreach (string canonical in canonicalKeys)
        {
            if (KeyEquals(rawKey, canonical)) return canonical;
        }
        foreach (KeyValuePair<string, string[]> pair in aliases)
        {
            foreach (string alias in pair.Value)
            {
                if (KeyEquals(rawKey, alias)) return pair.Key;
            }
        }
        return null;
    }

    /// <summary>键名比较：忽略空白与大小写（<c>SslCert</c> 与 <c>SSL Cert</c> 等价）。</summary>
    private static bool KeyEquals(ReadOnlySpan<char> left, string right)
    {
        int li = 0;
        int ri = 0;
        while (true)
        {
            while (li < left.Length && char.IsWhiteSpace(left[li])) li++;
            while (ri < right.Length && char.IsWhiteSpace(right[ri])) ri++;
            if (li >= left.Length || ri >= right.Length)
                return li >= left.Length && ri >= right.Length;
            if (char.ToUpperInvariant(left[li]) != char.ToUpperInvariant(right[ri]))
                return false;
            li++;
            ri++;
        }
    }
}
