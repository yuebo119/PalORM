using System.Text.Json;

namespace PalORM.Bench.Shared;

/// <summary>CrossBench 交叉批的读取层（<c>bench/crossbench/results/crossbench-*.json</c>）。
/// <para><b>为什么共享</b>：PerfCli（crossbench 子命令 / 统一报告横评节）与 PerfGate
/// （8+1 组横评表）都要"最近完整批"判别与测量装载——复制成两份会让完整批判据各自漂移。</para>
/// <para><b>完整批判别</b>：9 组（ADO 基准 + 8 库）× 三方言 × 两档 = 54 个
/// (Dialect,Rows,Implementation) 三元组（2026-11-02 起：移除 LiteDB / Marten / NHibernate，
/// 性能对比只保留 SQL 关系型库）；子集批（--arms/--dialects/--fast）不作为统一报告与横评表
/// 的数据源。文件按名倒序（时间戳命名）取第一个满足覆盖面的批；解析失败（半写文件）按不存在
/// 跳过继续找更早的批。</para>
/// <para><b>解析形态</b>：crossbench JSON 是裸测量数组（无信封信封 schema），字段名与 PerfHub
/// history 同构（Dialect/Implementation/Operation/Rows/MedianNs/AllocatedBytesPerOp/ErrorRatio）。
/// 用 JsonDocument 手工取值而非反射反序列化——AOT 全链路纪律（P0 #3）。</para></summary>
internal static class CrossBenchBatch
{
    /// <summary>每个 (方言, 档) 对的最低实现数（9 组中的已知 N/A 允许缺 1 组）。
    /// <para>2026-12-07 修复：原判据"三元组数 ≥ 54"硬编码完整面，未扣除已知 N/A——
    /// EF Core 11 无 MySQL 稳定 provider（SqlAudit.BuildArms 跳过并记 N/A）使新批恒为 52，
    /// 于是 CI 新批永不被采纳、报告回落到旧批（CrossBench 首跑实测）。改为结构判据：
    /// 三方言 × 两档齐全且每对至少 8 个实现（完整时 9 个，EF Core/MySQL 缺时为 8 个）。</para></summary>
    private const int MinImplementationsPerDialectTier = 8;

    /// <summary>最近的完整 CrossBench 批文件路径；目录缺失或无完整批返回 null。</summary>
    public static string? LatestFullBatchPath(string crossBenchResultsDir)
    {
        if (!Directory.Exists(crossBenchResultsDir))
        {
            return null;
        }

        foreach (string file in Directory.EnumerateFiles(crossBenchResultsDir, "crossbench-*.json")
                     .OrderDescending(StringComparer.Ordinal))
        {
            List<CrossBenchMeasurement>? items = LoadOrNull(file);
            if (items is not null && IsFullBatch(items))
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>装载一批测量并按 (Dialect,Operation,Rows,Implementation) 聚合：交叉批每操作
    /// 两遍反序（臂序相位消除协议，不可减为单遍），冻结模板的口径 = 两遍 Average（MedianNs 与
    /// 分配都是）；ErrorRatio 同取均值。半写/坏文件返回 null（调用方决定跳过或报错）。</summary>
    public static List<CrossBenchMeasurement>? LoadAggregated(string path)
    {
        List<CrossBenchMeasurement>? raw = LoadOrNull(path);
        if (raw is null)
        {
            return null;
        }

        return
        [
            .. raw
                .GroupBy(m => (m.Dialect, m.Implementation, m.Operation, m.Rows))
                .Select(g => new CrossBenchMeasurement(
                    Dialect: g.Key.Dialect,
                    Implementation: g.Key.Implementation,
                    Operation: g.Key.Operation,
                    Rows: g.Key.Rows,
                    MedianUs: g.Average(m => m.MedianUs),
                    AllocBytes: g.Average(m => m.AllocBytes),
                    ErrorRatio: g.Average(m => m.ErrorRatio))),
        ];
    }

    /// <summary>装载一批测量（原始两遍，未聚合）；半写/坏文件返回 null（调用方决定跳过或报错）。
    /// <para><b>两种批次形态</b>（2026-12-07 起）：新批为信封
    /// <c>{ "meta": {...}, "measurements": [...] }</c>，旧批为裸测量数组——保持向后兼容，
    /// 旧批次仍可被统一报告与冻结模板读取。</para></summary>
    public static List<CrossBenchMeasurement>? LoadOrNull(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement measurements;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                measurements = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && doc.RootElement.TryGetProperty("measurements", out JsonElement inner))
            {
                measurements = inner;
            }
            else
            {
                measurements = default;
            }

            if (measurements.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var items = new List<CrossBenchMeasurement>();
            foreach (JsonElement m in measurements.EnumerateArray())
            {
                items.Add(new CrossBenchMeasurement(
                    Dialect: m.GetProperty("Dialect").GetString() ?? "",
                    Implementation: m.GetProperty("Implementation").GetString() ?? "",
                    Operation: m.GetProperty("Operation").GetString() ?? "",
                    Rows: m.GetProperty("Rows").GetInt32(),
                    MedianUs: m.GetProperty("MedianNs").GetDouble() / 1000.0,
                    AllocBytes: m.TryGetProperty("AllocatedBytesPerOp", out JsonElement a) ? a.GetDouble() : 0,
                    ErrorRatio: m.TryGetProperty("ErrorRatio", out JsonElement e) ? e.GetDouble() : 0));
            }

            return items;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>完整批判别：三方言与两档齐全，且每个 (方言, 档) 对至少 8 个实现。
    /// 子集批（--arms/--dialects/--fast）会在方言、档或每对实现数上掉出该判据。</summary>
    private static bool IsFullBatch(List<CrossBenchMeasurement> items)
    {
        HashSet<string> dialects = [.. items.Select(static m => m.Dialect)];
        HashSet<int> tiers = [.. items.Select(static m => m.Rows)];
        if (dialects.Count < 3 || tiers.Count < 2)
        {
            return false;
        }

        foreach (string dialect in dialects)
        {
            foreach (int tier in tiers)
            {
                // 每个 (方言,档,实现) 三元组含多操作，故按实现去重计数
                int distinct = items
                    .Where(m => string.Equals(m.Dialect, dialect, StringComparison.Ordinal) && m.Rows == tier)
                    .Select(static m => m.Implementation)
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                if (distinct < MinImplementationsPerDialectTier)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>批次元数据（仅新信封批有；旧裸数组批返回 null）。
    /// <para><b>用途</b>：批次可追溯性与 README 版本声明的机械核对（D19）——
    /// commit / SDK / runtime / 关键包版本随测量一起落盘，不再依赖文件名加人工记忆。</para></summary>
    public static CrossBenchBatchMeta? LoadMeta(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("meta", out JsonElement meta))
            {
                return null;
            }

            Dictionary<string, string>? packages = null;
            if (meta.TryGetProperty("packages", out JsonElement p) && p.ValueKind == JsonValueKind.Object)
            {
                packages = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty prop in p.EnumerateObject())
                {
                    packages[prop.Name] = prop.Value.GetString() ?? "";
                }
            }

            return new CrossBenchBatchMeta(
                Str(meta, "generatedAt"), Str(meta, "commit"), Str(meta, "sdk"),
                Str(meta, "runtime"), Str(meta, "os"), Str(meta, "configuration"), packages);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>单条交叉测量（单位已归一：MedianNs → MedianUs）。</summary>
    internal sealed record CrossBenchMeasurement(
        string Dialect, string Implementation, string Operation, int Rows,
        double MedianUs, double AllocBytes, double ErrorRatio);

    /// <summary>批次元数据（字段与 crossbench 写信封的 meta 段一一对应）。</summary>
    internal sealed record CrossBenchBatchMeta(
        string? GeneratedAt, string? Commit, string? Sdk, string? Runtime,
        string? Os, string? Configuration, IReadOnlyDictionary<string, string>? Packages);
}
