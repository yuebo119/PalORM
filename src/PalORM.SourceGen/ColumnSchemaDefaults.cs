namespace PalORM.SourceGen;

/// <summary>M3（2026-12-15）：[Column] decimal 精度/小数位的单一定义点——分析器（PALORM051）
/// 与建表发射器（MigrationEmitter）共用同一"实际精度与小数位数"纯函数，避免两处各自补默认值
/// 导致"只给 Precision=4 时生成 DECIMAL(4,6) 却编译通过"的分裂。
/// <para>既有约定：0 视为未设置（TableModel 已归一；此处同样兼容直接调用）。
/// 显式 TypeName 优先级仍在发射侧（TypeName 直通 > Precision/Scale > 默认映射）。</para></summary>
internal static class ColumnSchemaDefaults
{
    internal const int DefaultDecimalPrecision = 18;
    internal const int DefaultDecimalScale = 6;

    /// <summary>解析实际 DDL 精度与小数位（0 视为未设置）。</summary>
    internal static (int Precision, int Scale) ResolveDecimal(int? precision, int? scale)
    {
        int? normalizedPrecision = precision is null or 0 ? null : precision;
        int? normalizedScale = scale is null or 0 ? null : scale;
        return (normalizedPrecision ?? DefaultDecimalPrecision, normalizedScale ?? DefaultDecimalScale);
    }

    /// <summary>PALORM051 判据：Scale 大于实际生效的 Precision（含只给一方时的默认补全）。</summary>
    internal static bool ScaleExceedsPrecision(int? precision, int? scale)
    {
        if (precision is null or 0 && scale is null or 0)
            return false;
        (int effectivePrecision, int effectiveScale) = ResolveDecimal(precision, scale);
        return effectiveScale > effectivePrecision;
    }
}
