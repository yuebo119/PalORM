using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace PalORM.Scaffold;

/// <summary>SQLite schema 提供者——通过 sqlite_master + PRAGMA table_info 获取表结构。
/// <para>SQLite 是弱类型——PRAGMA table_info 返回的 type 列是"声明类型"（如 INTEGER/TEXT），
/// 非真实存储类型。由 <see cref="TypeMapper.MapSqlite"/> 按亲和性映射。</para>
/// <para><b>AUTOINCREMENT</b>：PRAGMA 不暴露该标记，从 sqlite_master.sql 文本判定
/// （关键字大小写不敏感；一张表最多一个 AUTOINCREMENT 列，故按表级 + PK 列匹配足够精确）。</para></summary>
internal sealed class SqliteSchemaProvider : ISchemaProvider
{
    public SchemaDialect Dialect => SchemaDialect.Sqlite;

    public async Task<IReadOnlyList<SchemaTable>> GetTablesAsync(
        DbConnection connection, CancellationToken ct = default)
    {
        // 表名 + 建表 DDL 一次取回：DDL 用于判定 AUTOINCREMENT（PRAGMA table_info 无此列）
        using DbCommand tablesCmd = connection.CreateCommand();
        tablesCmd.CommandText =
            "SELECT name, COALESCE(sql, '') FROM sqlite_master "
            + "WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using DbDataReader tablesReader = await tablesCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var tableNames = new List<(string Name, bool HasAutoIncrement)>();
        while (await tablesReader.ReadAsync(ct).ConfigureAwait(false))
        {
            string name = tablesReader.GetString(0);
            string ddl = tablesReader.GetString(1);
            tableNames.Add((name, ddl.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase)));
        }
        await tablesReader.DisposeAsync().ConfigureAwait(false);

        var tables = new List<SchemaTable>(tableNames.Count);
        foreach ((string tableName, bool hasAutoIncrement) in tableNames)
        {
            var columns = new List<SchemaColumn>();
            using DbCommand colCmd = connection.CreateCommand();
            // PRAGMA 参数化不可靠（部分 SQLite 版本不支持参数），用引号包裹标识符。
            // 表名来自 sqlite_master，不含注入风险（数据库自身结构）。
        // S2077 报备（M1-5）：PRAGMA 参数化不可靠（部分 SQLite 版本），表名来自
        // sqlite_master 且经引号翻倍转义——工具进程内读取自身库结构，无注入面
#pragma warning disable S2077
            colCmd.CommandText = $"PRAGMA table_info(\"{tableName.Replace("\"", "\"\"", StringComparison.Ordinal)}\")";
#pragma warning restore S2077
            using DbDataReader colReader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

            while (await colReader.ReadAsync(ct).ConfigureAwait(false))
            {
                // PRAGMA table_info 列序：cid, name, type, notnull, dflt_value, pk
                string colName = colReader.GetString(1);
                string dbType = await colReader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? "" : colReader.GetString(2);
                bool notNull = colReader.GetInt64(3) != 0;
                int pk = colReader.GetInt32(5);  // pk=0 非主键；>0 主键序号
                bool isNullable = !notNull;

                // SQLite 自增：INTEGER PRIMARY KEY 未赋值时由 ROWID 分配（无论是否 AUTOINCREMENT）。
                // PRAGMA 不暴露 autoincrement 标记，表级 DDL 关键字 + INTEGER PK 组合是精确判据。
                bool isIntegerPk = pk > 0
                    && string.Equals(dbType, "INTEGER", StringComparison.OrdinalIgnoreCase);
                bool isAutoIncrement = isIntegerPk;
                // AUTOINCREMENT 语义 = ROWID 永不复用（对应 PreventIdReuse）
                bool preventIdReuse = isIntegerPk && hasAutoIncrement;

                columns.Add(new SchemaColumn(
                    colName, dbType, pk > 0, isAutoIncrement, isNullable, preventIdReuse));
            }
            await colReader.DisposeAsync().ConfigureAwait(false);

            tables.Add(new SchemaTable(tableName, columns));
        }
        return tables;
    }
}
