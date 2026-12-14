using System.Data.Common;

namespace PalORM.Core.Tests;

/// <summary>B06（2026-12-14）：`CrudBindings` 主构造的八个委托成员去可空后，测试夹具用本工厂
/// 构造最小非空聚合（不需要真实绑定的注册表/缓存用例）。</summary>
internal static class CrudBindingsTestFactory
{
    internal static CrudBindings CreateEmpty(
        Action<DbCommand, object, int>? bindInsert = null,
        Action<DbCommand, object>? bindUpsert = null,
        Action<DbCommand, object>? bindUpdate = null,
        object? rowFactory = null)
        => new(
            bindInsert ?? (static (_, _, _) => { }),
            static (_, _, _) => { },
            bindUpsert ?? (static (_, _) => { }),
            bindUpdate ?? (static (_, _) => { }),
            rowFactory ?? new object(),
            static (_, _, _) => { },
            insertReturningKeyOnly: false,
            insertNoReturning: false,
            bindUpsertValues: static (_, _, _) => { },
            copyWriteRow: null,
            initInsertParameters: static (_, _) => { },
            buildDeleteKeyArray: null,
            fillUpdateColumnArrays: null,
            updateColumnArrayElementTypes: null,
            createUpdateColumnArrays: null,
            fillUpsertColumnArrays: null,
            upsertColumnArrayElementTypes: null,
            createUpsertColumnArrays: null,
            initUpsertParameters: static (_, _) => { },
            initUpdateParameters: static (_, _) => { },
            convertDeleteKey: null,
            bindUpdateColumn: static (_, _, _) => { },
            bindUpdateWhere: static (_, _, _) => { },
            isIdentityLongKey: false,
            isIdentityPrimaryKey: false);
}
