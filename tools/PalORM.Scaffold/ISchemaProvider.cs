using System.Data.Common;

namespace PalORM.Scaffold;

/// <summary>数据库 schema 元数据提供者——为 <see cref="EntityGenerator"/> 屏蔽三方言差异。
/// <para>各 Provider 实现：SqliteSchemaProvider / PostgreSqlSchemaProvider / MySqlSchemaProvider。
/// 通过 <see cref="SchemaDialect"/> 区分类型映射策略。</para></summary>
internal interface ISchemaProvider
{
    /// <summary>Provider 对应的方言（影响类型映射）。</summary>
    SchemaDialect Dialect { get; }

    /// <summary>获取所有用户表（排除系统表）。
    /// <para>SQLite: sqlite_master；PG/MySQL: information_schema.tables。</para></summary>
    Task<IReadOnlyList<SchemaTable>> GetTablesAsync(DbConnection connection, CancellationToken ct = default);
}

/// <summary>Scaffold 支持的方言。</summary>
internal enum SchemaDialect
{
    Sqlite,
    PostgreSql,
    MySql
}

/// <summary>表元数据——表名 + 列清单 + 所属 schema（PG 专用，其余方言为 null）。</summary>
/// <param name="Name">表名（生成物的类名来源）。</param>
/// <param name="Columns">列清单（按 ordinal_position 排序）。</param>
/// <param name="Schema">PG 的 table_schema；非 public schema 的生成物需要调用方提示
/// PalORM 表名注解不支持 schema 限定（<c>[Table("public.users")]</c> 会被当作含点的单标识符）。</param>
internal sealed record SchemaTable(string Name, IReadOnlyList<SchemaColumn> Columns, string? Schema = null);

/// <summary>列元数据——足够生成 C# 属性 + PalORM 注解。
/// <para><b>DbType</b>: 原始数据库类型名（SQLite 弱类型 'INTEGER'/'TEXT'；PG 'bigint'/'varchar'/'_int4'；
/// MySQL 取 COLUMN_TYPE 形如 'bigint(20) unsigned'/'varchar(255)'）。
/// 由 <see cref="TypeMapper"/> 按 <see cref="SchemaDialect"/> 映射到 C# 类型。</para></summary>
/// <param name="Name">数据库列名（原名，用于 [Column] 与列名比较）。</param>
/// <param name="DbType">数据库声明类型（见类型说明）。</param>
/// <param name="IsPrimaryKey">是否主键列（复合主键的每一列均为 true）。</param>
/// <param name="IsAutoIncrement">是否由数据库生成（PG identity/serial、MySQL auto_increment、SQLite INTEGER PK）。</param>
/// <param name="IsNullable">是否可空（可空非主键列生成 ? 后缀）。</param>
/// <param name="PreventIdReuse">SQLite 建表语句含 AUTOINCREMENT（ROWID 不复用）。
/// 仅 SQLite 有效；生成物据此输出 <c>[Key(AutoIncrement = true, PreventIdReuse = true)]</c>。</param>
internal sealed record SchemaColumn(
    string Name,
    string DbType,
    bool IsPrimaryKey,
    bool IsAutoIncrement,
    bool IsNullable,
    bool PreventIdReuse = false);
