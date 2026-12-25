using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>P1-1（2026-12-14）：SQL 槽代际广播必须覆盖 <c>SqlSlots&lt;T&gt;</c> 的全部 23 个
/// SQL 文本槽（F10 2026-12-25：GetByKey 4 槽并入）。<c>DataSessionCache.ClearForTesting</c> 后重注册同名不同列集的实体时，未清的
/// 槽会复用按旧列集构建的语句（生产不可达，测试隔离必须成立）。</summary>
[NotInParallel("SqlSlotsGeneration")]
[SuppressMessage("Major Code Smell", "S3011",
    Justification = "槽载体是 private 泛型嵌套类型，InternalsVisibleTo 覆盖不到；反射是验证代际广播的唯一手段。")]
internal sealed class SqlSlotsGenerationTests
{
    /// <summary>SQL 文本槽清单（与 <c>SqlSlots&lt;T&gt;.SlotClearers</c> 一一对应）。</summary>
    private static readonly string[] SlotFieldNames =
    [
        "GetAll", "GetByKey", "SoftDeleteUpdate", "RestoreUpdate", "AnyBase", "AnyBareLimit", "AnyComposed",
        "UpdateWithFilters", "DeleteWithTenant", "SoftDeleteFilter", "TenantFilter", "CountBase",
        "CountComposed", "AggregateSuffix", "AggregateFilteredSuffix", "CommandSqls",
        "GetByKeyManyJsonEach", "GetByKeyManyArray", "GetByKeyManyJsonTable",
        "InsertReturningQuotedColumns", "UpsertGuarded", "UpsertGuardedShape", "QuotedTableName",
    ];

    /// <summary><c>SqlSlots&lt;T&gt;</c> 内非 SQL 文本槽的静态字段（能力位/形态开关/代际/清单本身）。</summary>
    private static readonly string[] NonSlotFields =
    [
        "SlotClearers", "SqlSlotGeneration", "DeleteArraySupported", "UpdateArraySupported",
        "UpsertArraySupported", "ForceJsonEachInForm", "ForceJsonTableInForm",
    ];

    [Test]
    public async Task Ensure_AfterGenerationChange_ClearsAllSqlSlots()
    {
        Type slotsType = SlotsType();
        FieldInfo[] fields = slotsType.GetFields(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        string[] actualSlotNames = fields
            .Where(f => !NonSlotFields.Contains(f.Name))
            .Select(f => f.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        string[] expectedSlotNames = SlotFieldNames
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        await Assert.That(actualSlotNames.SequenceEqual(expectedSlotNames)).IsTrue()
            .Because("新增/删除 SQL 槽族必须同步登记清单与 SlotClearers，否则代际广播会漏");

        MethodInfo ensure = slotsType.GetMethod(
            "EnsureSqlSlotsGeneration",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        _ = ensure.Invoke(null, null);   // 对齐当前代际

        foreach (string name in SlotFieldNames)
            FillDummy(Slot(slotsType, name));

        // 制造代际漂移：不推进全局版本（避免影响并行用例），把记录的代际改成必不相等的值。
        Slot(slotsType, "SqlSlotGeneration").SetValue(null, int.MinValue);
        _ = ensure.Invoke(null, null);

        string[] stale = SlotFieldNames
            .Where(name => !IsCleared(Slot(slotsType, name).GetValue(null)))
            .ToArray();

        await Assert.That(string.Join(", ", stale)).IsEmpty()
            .Because("代际切换后全部 23 个 SQL 文本槽必须清空");
    }

    [Test]
    public async Task SlotClearers_CoverEverySqlSlot()
    {
        Type slotsType = SlotsType();
        Array clearers = (Array)slotsType
            .GetField("SlotClearers", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        await Assert.That(clearers.Length).IsEqualTo(SlotFieldNames.Length)
            .Because("槽清单单一真源：每项清一个 SQL 槽，数量必须等于槽族数");
    }

    private static Type SlotsType()
        => typeof(DataSession<SqliteProvider>)
            .GetNestedType("SqlSlots`1", BindingFlags.NonPublic)!
            .MakeGenericType(typeof(SqliteProvider), typeof(SlotsGenEntity));

    private static FieldInfo Slot(Type slotsType, string name)
        => slotsType.GetField(
            name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>把槽字段填成非 null（数组槽是 readonly 字段，只能原地填元素）。</summary>
    private static void FillDummy(FieldInfo field)
    {
        Type fieldType = field.FieldType;
        if (fieldType == typeof(string))
        {
            field.SetValue(null, "stale");
            return;
        }
        if (fieldType.IsArray)
        {
            Type elementType = fieldType.GetElementType()!;
            Array array = (Array)field.GetValue(null)!;
            object? element = elementType == typeof(string)
                ? "stale"
                : RuntimeHelpers.GetUninitializedObject(elementType);
            for (int i = 0; i < array.Length; i++)
                array.SetValue(element, i);
            return;
        }
        Type? underlying = Nullable.GetUnderlyingType(fieldType);
        field.SetValue(null, underlying is not null
            ? Activator.CreateInstance(underlying)!
            : RuntimeHelpers.GetUninitializedObject(fieldType));
    }

    private static bool IsCleared(object? value)
    {
        if (value is null)
            return true;
        if (value is not Array array)
            return false;
        foreach (object? item in array)
        {
            if (item is not null)
                return false;
        }
        return true;
    }

    /// <summary>仅作 <c>SqlSlots&lt;T&gt;</c> 的闭合类型参数（反射 MakeGenericType），不会直接实例化。</summary>
    [SuppressMessage("Performance", "CA1812",
        Justification = "只作泛型闭合类型参数使用，反射构造，无直接实例化点。")]
    private sealed class SlotsGenEntity
    {
    }
}
