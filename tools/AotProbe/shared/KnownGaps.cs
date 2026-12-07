namespace PalORM.AotProbe;

/// <summary>已知缺口登记册（只注记、不改档——裁决 2026-10-28，测量与沟通分离）。
/// 报告据此把失败分为"已知缺口"与"新发现"；登记条目全部来自本矩阵或先行审计的实证，
/// 升级重测时若缺口消失须同步删除条目。</summary>
internal static class KnownGaps
{
    internal sealed record Gap(string Lib, string Probe, string Summary);

    internal static readonly Gap[] All =
    [
        new("sqlite-net", "P0InsertAutoPk",
            "库固有：SQLite NUMERIC 亲和力下 decimal 走 REAL 浮点存储，读回精度损坏（JIT 同败，非 AOT 特有）"),
        new("sqlite-net", "P0UpdateDelete", "同 P0InsertAutoPk：decimal 精度损坏（库固有）"),
        new("sqlsugar", "P0InsertAutoPk", "库固有：decimal 经 double 存储精度损坏（JIT 同败，非 AOT 特有）"),
        new("sqlsugar", "P0UpdateDelete", "同 P0InsertAutoPk：decimal 精度损坏（库固有）"),
        new("servicestack-ormlite", "P0InsertAutoPk", "库固有：decimal 经 REAL 存储精度损坏（JIT 同败，非 AOT 特有）"),
        new("servicestack-ormlite", "P0UpdateDelete", "同 P0InsertAutoPk：decimal 精度损坏（库固有）"),
        new("efcore", "*",
            "EF Core 11.0.0 实测（2026-12-07）：编译模型编排已通（dotnet-ef 11 + 先 restore），"
            + "JIT+EF_COMPILED 形态探针全过；但 AOT 二进制运行时仍报 "
            + "\"Model building is not supported when publishing with NativeAOT. Use a compiled model\"——"
            + "生成的 ApDbContextModel 静态构造经 System.Threading.Thread(maxStackSize) 初始化模型实例，"
            + "AOT 下该实例未就绪（Instance 为 null 时 UseModel 静默回退默认 ModelSource）。"
            + "归因待查：Thread 静态构造在 ILC 下的行为或 EF 11 的 RuntimeModel 初始化契约变化"),
        new("dapper-aot", "*",
            "元组查询 Query&lt;(string,long)&gt; 回退不安全路径（DAP012，2026-10-28 手工审计实证；"
            + "本矩阵聚合探针走名映射 DTO 形态避开，故不体现为失败）"),
        new("repodb", "*",
            "属性名与列名必须精确同形（Name≠name 即『Must add values for parameters』）；"
            + "显式主键表须 BIGINT 而非 INTEGER PRIMARY KEY（rowid 别名会被判 identity 丢显式值）——"
            + "两条均最小复现定案 2026-10-28"),
    ];

    internal static string? Match(string lib, string probe) =>
        All.FirstOrDefault(g => g.Lib == lib && (g.Probe == "*" || g.Probe == probe))?.Summary;
}
