using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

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
        string[]? sensitiveKeys,
        string? template,
        string[]? sensitivePlaceholders)
    {
        PlainConnectionString = plainConnectionString;
        Settings = settings;
        SensitiveKeys = sensitiveKeys;
        Template = template;
        SensitivePlaceholders = sensitivePlaceholders;
    }

    /// <summary>无敏感键时的完整改写连接串（不含凭据）；含敏感键时为 null。</summary>
    public string? PlainConnectionString { get; }

    /// <summary>非敏感键的最终键值对（含改写设置的键）；无敏感键时为 null。</summary>
    public KeyValuePair<string, object?>[]? Settings { get; }

    /// <summary>被剥离的敏感键规范名（值不保存）；无敏感键时为 null。</summary>
    public string[]? SensitiveKeys { get; }

    /// <summary>T23：不含敏感值、仅含占位符的最终连接串模板；无敏感键时为 null。</summary>
    public string? Template { get; }

    /// <summary>与 <see cref="SensitiveKeys"/> 同序的占位符（仅随机标记，不含凭据）。</summary>
    public string[]? SensitivePlaceholders { get; }

    /// <summary>原始连接串不含敏感键：缓存完整改写串。</summary>
    public static ConnectionRewritePlan ForCredentialFree(string rewrittenConnectionString)
        => new(rewrittenConnectionString, null, null, null, null);

    /// <summary>原始连接串含敏感键：只缓存非敏感设置、敏感键名与无凭据模板。</summary>
    public static ConnectionRewritePlan ForRedacted(
        KeyValuePair<string, object?>[] settings,
        string[] sensitiveKeys,
        string? template = null,
        string[]? sensitivePlaceholders = null)
        => new(null, settings, sensitiveKeys, template, sensitivePlaceholders);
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

/// <summary>T23：无凭据连接串模板——改写一次后把敏感值替换为随机占位符驻留；
/// 命中时只从本次原始串提取简单无引号值并回填，引号/转义/别名等边界输入回退驱动解析。</summary>
internal static class ConnectionRewriteTemplate
{
    internal static (string Template, string[] Placeholders) Build(
        DbConnectionStringBuilder builder, string[] sensitiveKeys)
    {
        var placeholders = new string[sensitiveKeys.Length];
        string token = "__palorm_secret_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + "_";
        for (int i = 0; i < sensitiveKeys.Length; i++)
        {
            string placeholder = token + i.ToString(CultureInfo.InvariantCulture) + "__";
            placeholders[i] = placeholder;
            builder[sensitiveKeys[i]] = placeholder;
        }
        return (builder.ConnectionString, placeholders);
    }

    internal static bool TryMaterialize(
        string template,
        string[] sensitiveKeys,
        string[] placeholders,
        string originalConnectionString,
        out string materialized)
    {
        materialized = string.Empty;
        if (sensitiveKeys.Length != placeholders.Length
            || !TryExtractSimpleValues(originalConnectionString, sensitiveKeys, out string[] values))
        {
            return false;
        }
        string result = template;
        for (int i = 0; i < placeholders.Length; i++)
        {
            if (!result.Contains(placeholders[i], StringComparison.Ordinal))
                return false;
            result = result.Replace(placeholders[i], values[i], StringComparison.Ordinal);
        }
        materialized = result;
        return true;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S3776:CognitiveComplexity",
        Justification = "边界输入快速判定：单遍扫描连接串并拒绝引号/转义/空白/重复键，拒绝即回退驱动解析。")]
    private static bool TryExtractSimpleValues(
        string connectionString, string[] sensitiveKeys, out string[] values)
    {
        values = new string[sensitiveKeys.Length];
        if (connectionString.Length == 0)
            return false;
        for (int i = 0; i < connectionString.Length; i++)
        {
            char ch = connectionString[i];
            if (ch == '"' || ch == 39 || ch == 92 || ch < 32)
                return false;
        }

        int found = 0;
        int position = 0;
        while (position < connectionString.Length)
        {
            int separator = connectionString.IndexOf(';', position);
            int end = separator >= 0 ? separator : connectionString.Length;
            if (end == position)
                return false;
            ReadOnlySpan<char> segment = connectionString.AsSpan(position, end - position);
            int equals = segment.IndexOf('=');
            if (equals <= 0)
                return false;
            ReadOnlySpan<char> key = segment[..equals].Trim();
            ReadOnlySpan<char> value = segment[(equals + 1)..].Trim();
            if (key.IsEmpty || value.IsEmpty)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch <= ' ' || ch == '"' || ch == 39 || ch == 92 || ch == ';')
                    return false;
            }
            for (int i = 0; i < sensitiveKeys.Length; i++)
            {
                if (!key.Equals(sensitiveKeys[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (values[i] is not null)
                    return false;
                values[i] = value.ToString();
                found++;
                break;
            }
            position = separator < 0 ? connectionString.Length : separator + 1;
        }
        return found == sensitiveKeys.Length;
    }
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
