using System.Text;

namespace PalORM.SourceGen;

/// <summary>Converter 单例字段的统一定义点——RowFactory 与 CommandFactory 共用。
/// 字段必须是 static readonly 且声明在 Read/Bind 之前：static lambda 引用这些字段，
/// 声明顺序保证首次调用前完成静态初始化。converter 是 stateless 类型，每行每列
/// 重复 new 只会制造无意义的 Gen0 分配。</summary>
internal static class ConverterSingletonFieldEmitter
{
    /// <summary>为每个 [Converter] 列生成 static readonly 字段，返回生成的字段数
    /// （调用方据此决定是否补一个空行）。</summary>
    internal static int EmitConverterSingletonFields(TableModel model, StringBuilder sb)
    {
        int converterCount = 0;
        foreach (var col in model.Columns)
        {
            if (col.ConverterTypeName is null) continue;
            // M4.7：隐式实现（public FromProvider/ToProvider）时用具体类型声明字段——去虚化并可内联；
            // 显式接口实现保持接口字段，生成代码不会因方法不可见而编译失败。
            string converterFieldType = col.ConverterConcreteCall
                ? col.ConverterTypeName
                : $"global::PalORM.IValueConverter<{col.ClrTypeName}, {col.ProviderClrTypeName}>";
            sb.AppendLine($"    private static readonly {converterFieldType} _conv_{col.PropertyName} = new {col.ConverterTypeName}();");
            converterCount++;
        }
        return converterCount;
    }
}
