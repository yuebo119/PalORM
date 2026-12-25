namespace PalORM;

/// <summary>刀1（2026-10-13 二轮全量重读）：实体合并元数据（<see cref="EntityRuntimeInfo"/>）的
/// 每类型单例缓存载体——把热路径（From&lt;T&gt;/GetByKey/GetAll/Count/聚合/Query）每次操作的
/// FrozenDictionary 查找收敛为零（注册后命中静态字段）。
/// <para><b>为什么可以缓存</b>：类型级注册表条目单调不可变——Register 对重复类型抛异常，
/// 已注册实体的元数据在进程内恒定（ITM-758 对 live 读安全性的同一论证）；缓存只在注册表
/// 查找<b>成功后</b>写入，未注册类型的失败路径不缓存（注册后首查入缓）。</para>
/// <para><b>为什么独立文件/非泛型宿主</b>：缓存键是实体类型 T 本身（与 TProvider 无关——
/// 注册表全局共享），载体若嵌在 DataSession&lt;TProvider&gt; 内会按 (TProvider, T) 分片出
/// N 份冗余副本（S2743 的本意场景）；写入经静态 <see cref="Store{T}"/>（S2696：静态字段
/// 不由实例方法直写）。</para></summary>
internal static class EntityInfoCache
{
    /// <summary>OPT-1（2026-12-03）：统一强类型实体槽——合并 EntityRuntimeInfo、强类型
    /// Func&lt;DbDataReader, T&gt;（消除热路径 castclass）、属性→列映射与预期列序数组，
    /// 单次 volatile 读即可同时服务 CRUD / From&lt;T&gt; / MemberResolver / ColumnOrderValidator。</summary>
    internal sealed class TypedEntityEntry<T>(
        EntityRuntimeInfo info,
        System.Func<System.Data.Common.DbDataReader, T>? rowFactory,
        IReadOnlyDictionary<string, string>? propertyToColumn,
        int generation)
    {
        public readonly EntityRuntimeInfo Info = info;
        public readonly System.Func<System.Data.Common.DbDataReader, T>? RowFactory = rowFactory;
        public readonly IReadOnlyDictionary<string, string>? PropertyToColumn = propertyToColumn;
        public readonly int Generation = generation;
    }

    /// <summary>每实体类型 T 的缓存槽。可变静态字段是缓存语义本体（S2223 抑制）；
    /// 按 T 分片正是缓存的目的而非事故（S2743 抑制）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
        Justification = "静态字段按 T 分片正是本缓存的目的（每实体类型一份），非跨泛型实例共享事故。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
        Justification = "可变静态字段是惰性缓存的语义本体；写入只在注册表查找成功后发生一次（单调不可变前提）。")]
    internal static class Per<T> where T : class
    {
        // E8-02（2026-11-24）+ OPT-1（2026-12-03）：元数据、强类型行工厂、属性列映射与代际合并为单个 volatile 引用
        public static volatile TypedEntityEntry<T>? Current;
    }

    /// <summary>读缓存：代际与当前注册表一致才命中（测试/热重载恢复后旧条目自动失效）。</summary>
    internal static EntityRuntimeInfo? Get<T>() where T : class
        => Per<T>.Current is { } entry && entry.Generation == PalORM_Runtime.RegistryGeneration
            ? entry.Info
            : null;

    /// <summary>OPT-1：读取统一强类型实体槽（命中零 castclass、零额外字典查表）。</summary>
    internal static TypedEntityEntry<T>? GetTyped<T>() where T : class
        => Per<T>.Current is { } entry && entry.Generation == PalORM_Runtime.RegistryGeneration
            ? entry
            : null;

    /// <summary>静态写入入口（S2696：实例方法不直写静态字段）——仅在注册表查找成功后调用。
    /// 代际随写入记录，注册表恢复后旧条目不会被读回。</summary>
    internal static TypedEntityEntry<T> Store<T>(EntityRuntimeInfo info) where T : class
    {
        int gen = PalORM_Runtime.RegistryGeneration;
        PalORM_Runtime.PropertyToColumn.TryGetValue(typeof(T), out var propMap);
        var entry = new TypedEntityEntry<T>(
            info,
            info.RowFactory as System.Func<System.Data.Common.DbDataReader, T>,
            propMap,
            gen);
        Per<T>.Current = entry;
        return entry;
    }

    /// <summary>每类型强类型行工厂与预期列序合并槽（直查族 + 结构体投影 + ColumnOrderValidator 专用）。
    /// 消除原先 FactoryPer&lt;T&gt; 与 ColumnOrderValidator.ExpectedColumns&lt;T&gt; 两份分散 volatile 槽及 castclass。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2326",
        Justification = "T 不出现在字段类型中是刻意的：分片键是 T 的闭合类型本身。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2743",
        Justification = "静态字段按 T 分片正是本缓存的目的，非跨泛型实例共享事故。")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "S2223",
        Justification = "可变静态字段是惰性缓存的语义本体；写入只在注册表查找成功后发生一次。")]
    internal static class FactoryPer<T>
    {
        public static volatile FactoryEntry? Current;

        internal sealed class FactoryEntry(
            System.Func<System.Data.Common.DbDataReader, T> factory,
            IReadOnlyList<string>? expectedColumns,
            int generation)
        {
            public readonly System.Func<System.Data.Common.DbDataReader, T> Factory = factory;
            public readonly IReadOnlyList<string>? ExpectedColumns = expectedColumns;
            public readonly int Generation = generation;
        }
    }

    /// <summary>读强类型行工厂缓存（零 castclass）：代际一致才命中。</summary>
    internal static System.Func<System.Data.Common.DbDataReader, T>? GetFactoryTyped<T>()
        => FactoryPer<T>.Current is { } entry
            && entry.Generation == PalORM_Runtime.RegistryGeneration
            ? entry.Factory
            : null;

    /// <summary>读行工厂缓存（兼容旧调用点）：代际一致才命中。</summary>
    internal static object? GetFactory<T>() => GetFactoryTyped<T>();

    /// <summary>OPT-1：从统一槽直接读预期列序（ColumnOrderValidator 共用，省一次独立泛型静态槽）。</summary>
    internal static bool TryGetExpectedColumns<T>(out IReadOnlyList<string>? columns)
    {
        if (FactoryPer<T>.Current is { } entry && entry.Generation == PalORM_Runtime.RegistryGeneration)
        {
            columns = entry.ExpectedColumns;
            return true;
        }
        columns = null;
        return false;
    }

    /// <summary>F10/P01-4（2026-12-25）：属性→列映射的唯一读取点——优先统一槽
    /// <see cref="Per{T}.Current"/>（From&lt;T&gt;/CRUD 入口 Store 时一次发布，与代际原子），
    /// 槽空时（测试手工构造 builder 未经过 From&lt;T&gt;）回退当前注册表读一次。
    /// 原实现另有 MemberResolver.ColumnMapPer 第三份缓存与 FactoryPer.PropertyToColumn 副本，
    /// 三处冗余已收敛到本方法。</summary>
    internal static bool TryGetPropertyToColumn<T>(out IReadOnlyDictionary<string, string>? mapping)
        where T : class
    {
        if (Per<T>.Current is { } entry && entry.Generation == PalORM_Runtime.RegistryGeneration
            && entry.PropertyToColumn is not null)
        {
            mapping = entry.PropertyToColumn;
            return true;
        }
        if (PalORM_Runtime.PropertyToColumn.TryGetValue(typeof(T), out var loaded))
        {
            mapping = loaded;
            return true;
        }
        mapping = null;
        return false;
    }

    /// <summary>行工厂缓存写入（同时固化预期列序）。</summary>
    internal static System.Func<System.Data.Common.DbDataReader, T> StoreFactory<T>(object factory)
    {
        int gen = PalORM_Runtime.RegistryGeneration;
        var typed = (System.Func<System.Data.Common.DbDataReader, T>)factory;
        PalORM_Runtime.ColumnNames.TryGetValue(typeof(T), out IReadOnlyList<string>? cols);
        FactoryPer<T>.Current = new FactoryPer<T>.FactoryEntry(typed, cols, gen);
        return typed;
    }
}
