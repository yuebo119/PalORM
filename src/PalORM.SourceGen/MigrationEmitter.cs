using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using DeleteAction = PalORM.SourceGenDeleteAction;

namespace PalORM.SourceGen;

/// <summary>迁移 DDL 代码生成器——为 [Table] 类生成 CREATE TABLE/INDEX/FOREIGN KEY 语句。</summary>
internal static class MigrationEmitter
{
    internal static string Generate(TableModel model)
    {
        var sb = new StringBuilder();
        GeneratedFilePreamble.Append(sb, $"internal static class Migration_{model.GeneratedTypeSuffix}");

        // 评审 2026-09-02 第二批（ADR-J）：legacy 单方言 CreateTable 常量已删除——三方言 DDL
        // 是唯一真源（MigrateAsync 只执行 CreateTableSqlByDialect，ITM-569 拒绝 legacy 回退）。
        string sqlite = BuildCreateTable(model, SqlGenerationDialect.Sqlite);
        string postgreSql = BuildCreateTable(model, SqlGenerationDialect.PostgreSql);
        string mySql = BuildCreateTable(model, SqlGenerationDialect.MySql);
        sb.AppendLine($"    internal const string CreateTableSqlite = {ToCSharpLiteral(sqlite)};");
        sb.AppendLine($"    internal const string CreateTablePostgreSql = {ToCSharpLiteral(postgreSql)};");
        sb.AppendLine($"    internal const string CreateTableMySql = {ToCSharpLiteral(mySql)};");

        // 索引 DDL（ADR-B）：三方言各一组，MigrateAsync 按 Provider 方言执行。
        // FK 约束自本版起随 CREATE TABLE 内联生成（ADR-B 补充实施，挂起解除）——三方言
        // 表级 FOREIGN KEY 子句同构；已建表的增量补齐仍留迁移系统整体设计（与"已建表
        // 不加列"同口径，MigrateAsync 是幂等新建哲学）。
        sb.AppendLine();
        AppendIndexArray(sb, model, "CreateIndexesSqlite", SqlGenerationDialect.Sqlite);
        AppendIndexArray(sb, model, "CreateIndexesPostgreSql", SqlGenerationDialect.PostgreSql);
        AppendIndexArray(sb, model, "CreateIndexesMySql", SqlGenerationDialect.MySql);

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendIndexArray(
        StringBuilder sb, TableModel model, string fieldName, SqlGenerationDialect dialect)
    {
        if (model.Indexes.AsSpan().Length == 0)
        {
            sb.AppendLine($"    internal static readonly string[] {fieldName} = global::System.Array.Empty<string>();");
            return;
        }
        sb.AppendLine($"    internal static readonly string[] {fieldName} =");
        sb.AppendLine("    [");
        foreach (IndexModel index in model.Indexes.AsSpan())
            sb.AppendLine($"        {ToCSharpLiteral(BuildCreateIndex(model, index, dialect))},");
        sb.AppendLine("    ];");
    }

    internal static string BuildCreateIndex(
        TableModel model, IndexModel index, SqlGenerationDialect dialect)
    {
        string unique = index.Unique ? "UNIQUE " : "";
        // MySQL 不支持 CREATE INDEX IF NOT EXISTS——幂等由运行时 IsDuplicateSchemaObject 兜底
        string ifNotExists = dialect == SqlGenerationDialect.MySql ? "" : "IF NOT EXISTS ";
        string columns = string.Join(", ", index.Columns.AsSpan().ToArray()
            .Select(column => SqlGeneration.QuoteIdentifier(column, dialect)));
        return $"CREATE {unique}INDEX {ifNotExists}" +
            $"{SqlGeneration.QuoteIdentifier(index.Name, dialect)} ON " +
            $"{SqlGeneration.QuoteIdentifier(model.TableName, dialect)} ({columns})";
    }

    internal static string ToCSharpLiteral(string value)
        => SymbolDisplay.FormatLiteral(value, quote: true);

    // 评审 2026-09-02 第二批（ADR-J）：legacy 无方言 BuildCreateTable(model) 重载已删除——
    // 其产物（SQLite 风格双引号单方言 DDL）此前填充注册表 CreateTableSql，运行时自 ITM-569
    // 起拒绝执行，纯属死载荷；方言重载（dialect 参数必填）是唯一真源，快照测试锁定其形态。

    internal static string BuildCreateTable(
        TableModel model,
        SqlGenerationDialect dialect)
    {
        List<string> columns = [];
        foreach (ColumnModel column in model.Columns.AsSpan())
        {
            string name = SqlGeneration.QuoteIdentifier(column.ColumnName, dialect);
            string dbType = GetDbType(column, dialect, IsIndexed(model, column));
            string generated = column.ComputedExpression is null
                ? ""
                : $" GENERATED ALWAYS AS ({column.ComputedExpression}) STORED";
            // NOT NULL 语义源与 RowFactory 的 IsDBNull 守卫合一（ITM-312）：
            // 非可空注解列（IsNullable=false）物化时不做 DBNull 检查，DDL 必须同步 NOT NULL，
            // 否则外部写入 NULL 后读取直接抛异常。
            // R12 修复：PK 列也显式 NOT NULL。
            string nullable = column.IsRequired || !column.IsNullable || column.IsPrimaryKey
                ? " NOT NULL" : "";
            // [Timestamp] 列被排除出 INSERT——NOT NULL 无 DEFAULT 时每次插入必失败（ITM-402）。
            // MySQL 分秒精度列要求 DEFAULT 表达式精度一致（DATETIME(6) 需 CURRENT_TIMESTAMP(6)）。
            // ITM-519：DEFAULT CURRENT_TIMESTAMP 仅对 DateTime/DateTimeOffset 合法——
            // TimeOnly/DateOnly 上 MySQL 会拒绝该 DEFAULT，非时间戳类型一律不加。
            string defaultClause = GetDefaultClause(column, dialect, dbType);
            string primaryKey = GetPrimaryKeyClause(column, dialect);
            columns.Add($"    {name} {dbType}{generated}{primaryKey}{nullable}{defaultClause}");
        }

        string tableName = SqlGeneration.QuoteIdentifier(model.TableName, dialect);
        string foreignKeys = BuildForeignKeyClauses(model, dialect);
        string fkSuffix = foreignKeys.Length == 0 ? "" : $",\n{foreignKeys}";
        return $"CREATE TABLE IF NOT EXISTS {tableName} (\n" +
            $"{string.Join(",\n", columns)}{fkSuffix}\n)";
    }

    /// <summary>表级 FOREIGN KEY 子句（ADR-B 补充实施）——三方言同构形态：
    /// <c>FOREIGN KEY ("col") REFERENCES "reftable" ("refcol") ON DELETE &lt;action&gt;</c>。
    /// <para>列名取该属性的 [Column] 映射名（ITM-512 家族同口径：错列引用在源头消除）；
    /// 引用表/列名已经 PALORM043 控制字符扫描与 PALORM003 存在性校验。ON DELETE 默认
    /// NO ACTION（G16：级联删除必须显式启用），CASCADE/SET NULL/RESTRICT 由用户显式
    /// 声明（PALORM004 对未声明 OnDelete 发警告，缺省值即 NO ACTION）。SQLite 侧强制执行需连接级
    /// <c>PRAGMA foreign_keys=ON</c>（引擎默认 OFF），由文档与测试载明。</para></summary>
    private static string BuildForeignKeyClauses(TableModel model, SqlGenerationDialect dialect)
    {
        if (model.ForeignKeys.AsSpan().Length == 0) return "";
        List<string> clauses = [];
        foreach (ForeignKeyModel fk in model.ForeignKeys.AsSpan())
        {
            // 属性名 → [Column] 映射列名；匹配不到跳过该 FK（防御式，与 PALORM020
            // 空列跳过同形态——正常解析流不可能命中，FK 本就从属性收集）
            string? columnName = model.Columns.AsSpan().ToArray()
                .FirstOrDefault(c => c.PropertyName == fk.PropertyName)?.ColumnName
                ?? fk.PropertyName;
            string onDelete = fk.OnDelete switch
            {
                (int)DeleteAction.NoAction => "NO ACTION",
                (int)DeleteAction.Cascade => "CASCADE",
                (int)DeleteAction.SetNull => "SET NULL",
                (int)DeleteAction.Restrict => "RESTRICT",
                _ => "NO ACTION",
            };
            clauses.Add(
                $"    FOREIGN KEY ({SqlGeneration.QuoteIdentifier(columnName, dialect)}) " +
                $"REFERENCES {SqlGeneration.QuoteIdentifier(fk.ReferencedTable, dialect)} " +
                $"({SqlGeneration.QuoteIdentifier(fk.ReferencedColumn, dialect)}) ON DELETE {onDelete}");
        }
        return string.Join(",\n", clauses);
    }

    private static string GetPrimaryKeyClause(
        ColumnModel column,
        SqlGenerationDialect dialect)
    {
        if (!column.IsPrimaryKey) return "";
        if (!column.IsAutoIncrement) return " PRIMARY KEY";

        return dialect switch
        {
            // P1-2（2026-11-26）：AUTOINCREMENT 默认不再发射——官方文档称该关键字 "imposes extra
            // CPU, memory, disk space, and disk I/O overhead and should be avoided if not strictly
            // needed"，本仓实测 20 万行顺序插入慢 43%（202.1 对 141.2 ms）。不带时新行 ROWID 取
            // 当前表内最大值加一；若物理删除了最大 ROWID 的行，新值可能复用且不再严格升序。
            // 需要「不复用 / 单调」语义的表显式标注 [Key(PreventIdReuse = true)]。
            SqlGenerationDialect.Sqlite => column.PreventIdReuse
                ? " PRIMARY KEY AUTOINCREMENT"
                : " PRIMARY KEY",
            SqlGenerationDialect.PostgreSql => " GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY",
            SqlGenerationDialect.MySql => " AUTO_INCREMENT PRIMARY KEY",
            _ => throw new ArgumentOutOfRangeException(nameof(dialect))
        };
    }

    /// <summary>[Timestamp] 列的 CLR 类型是否为可承载 CURRENT_TIMESTAMP 的时间戳类型（ITM-519）。
    /// 仅 DateTime/DateTimeOffset 在三方言下均接受 DEFAULT CURRENT_TIMESTAMP；
    /// TimeOnly/DateOnly 等在 MySQL 上会产出非法 DDL，故这些类型不生成该 DEFAULT。</summary>
    private static bool IsTemporalTimestampType(ColumnModel column)
        => column.ProviderClrTypeName is
            "global::System.DateTime" or "global::System.DateTimeOffset";

    /// <summary>列 DEFAULT 子句——两个来源互斥（TableModel 生成期 PALORM047 拦截共存）：
    /// <para><b>[DefaultValue] 表达式</b>（R2，v6.0）——原样直通三方言 DDL，不做方言翻译
    /// （[Computed] ITM-541 同契约，跨方言合法性由调用方负责）；</para>
    /// <para><b>[Timestamp] 时间戳列的 DEFAULT CURRENT_TIMESTAMP</b>（ITM-402/519）——
    /// MySQL 分秒精度列（dbType 以 "(6)" 结尾）要求 DEFAULT 表达式精度一致。</para></summary>
    private static string GetDefaultClause(ColumnModel column, SqlGenerationDialect dialect, string dbType)
    {
        if (column.DefaultValueExpression is not null)
            return $" DEFAULT {column.DefaultValueExpression}";
        if (!column.IsTimestamp || !IsTemporalTimestampType(column))
            return "";

        if (dialect == SqlGenerationDialect.MySql && dbType.EndsWith("(6)", StringComparison.Ordinal))
            return " DEFAULT CURRENT_TIMESTAMP(6)";

        return " DEFAULT CURRENT_TIMESTAMP";
    }

    /// <summary>列是否被任何 [Index]/[Unique] 索引引用——决定 MySQL 下 string 列型。</summary>
    private static bool IsIndexed(TableModel model, ColumnModel column)
    {
        foreach (IndexModel index in model.Indexes.AsSpan())
        {
            foreach (string indexColumn in index.Columns.AsSpan())
            {
                // ITM-791(r21) 口径登记：OrdinalIgnoreCase 匹配（r11.5-D4 与 PALORM020 对齐）——
                // 决定 MySQL VARCHAR(255) 改写。DDL 侧（BuildCreateIndex）保留索引列原始大小写：
                // PG 引号列名大小写敏感，[Index] 与 [Column] 大小写异形时 DDL 会引用错列——该
                // 形态应由 PALORM020（knownColumns 匹配）在编译期拦截，此处不做二次大小写改写。
                if (string.Equals(indexColumn, column.ColumnName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static string GetDbType(
        ColumnModel column,
        SqlGenerationDialect dialect,
        bool isIndexed = false)
    {
        if (column.IsAutoIncrement && dialect == SqlGenerationDialect.Sqlite)
            return "INTEGER";

        // R3（v6.0）：显式架构参数细化——优先级 TypeName 直通 > decimal Precision/Scale >
        // string/char Length > 默认映射。显式声明覆盖 MySQL 索引/主键列的 VARCHAR(255) 约定
        //（用户意图优先）；无参数时走原链（与历史 DDL 逐位一致，零漂移）。
        if (column.TypeName is not null)
            return column.TypeName;
        if ((column.Precision is not null || column.Scale is not null)
            && column.ProviderClrTypeName is "decimal" or "global::System.Decimal")
        {
            // M3（2026-12-15）：与分析器 PALORM051 共用同一默认补全函数（单一真源）。
            (int precision, int scale) = ColumnSchemaDefaults.ResolveDecimal(column.Precision, column.Scale);
            return $"DECIMAL({precision},{scale})";
        }
        if (column.Length is int length
            && column.ProviderClrTypeName is "string" or "global::System.String"
                or "char" or "global::System.Char")
        {
            // PG/MySQL 约束生效；SQLite 类型亲和性下长度为声明性（写入 DDL 引擎不截断）
            return $"VARCHAR({length})";
        }

        string typeName = column.ProviderClrTypeName;
        return GetNumericDbType(typeName, dialect)
            ?? GetTemporalDbType(typeName, dialect)
            ?? GetBinaryDbType(typeName, dialect, column, isIndexed)
            ?? GetMiscDbType(typeName, dialect, column, isIndexed)
            ?? ResolveFallbackDbType(column, dialect, isIndexed);
    }

    /// <summary>数值类型映射——BIGINT/INTEGER/SMALLINT/BOOLEAN/DECIMAL/DOUBLE/REAL。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S3776:CognitiveComplexity",
        Justification = "数值类型映射的 7 个 if-is 模式匹配 + double 方言分支是必然——"
            + "拆分到 switch 表达式或字典会丢失可读性（每类型需附方言分支）。")]
    private static string? GetNumericDbType(string typeName, SqlGenerationDialect dialect)
    {
        if (typeName is "long" or "global::System.Int64") return "BIGINT";
        if (typeName is "int" or "global::System.Int32") return "INTEGER";
        if (typeName is "short" or "global::System.Int16" or
            "byte" or "global::System.Byte") return "SMALLINT";
        if (typeName is "bool" or "global::System.Boolean") return "BOOLEAN";
        // 裸 DECIMAL 在 MySQL 即 DECIMAL(10,0)——小数静默截断；三方言统一显式精度
        if (typeName is "decimal" or "global::System.Decimal") return "DECIMAL(18,6)";
        if (typeName is "double" or "global::System.Double")
            return dialect == SqlGenerationDialect.PostgreSql ? "DOUBLE PRECISION" : "DOUBLE";
        if (typeName is "float" or "global::System.Single") return "REAL";
        return null;
    }

    /// <summary>时间类型映射——DATE/TIME/DATETIME/TIMESTAMP/TIMESTAMPTZ。</summary>
    private static string? GetTemporalDbType(string typeName, SqlGenerationDialect dialect)
    {
        if (typeName is "global::System.DateOnly") return "DATE";
        if (typeName is "global::System.TimeOnly")
            return dialect == SqlGenerationDialect.MySql ? "TIME(6)" : "TIME";
        if (typeName is "global::System.DateTime")
            return dialect switch
            {
                // PG 的 TIMESTAMP 是 timestamp without time zone，而参数侧 DbType.DateTime 被
                // Npgsql 映射成 timestamptz：列与参数类型不匹配时，"读回再写回"会抛
                // ArgumentException（Kind=Unspecified 写入 timestamptz 被驱动拒绝）。
                // 统一到 timestamptz：DateTime 在 PG 上表示 UTC 时刻（Npgsql 官方立场）。
                SqlGenerationDialect.PostgreSql => "TIMESTAMPTZ",
                SqlGenerationDialect.MySql => "DATETIME(6)",
                _ => "TIMESTAMP"
            };
        if (typeName is "global::System.DateTimeOffset")
            return dialect switch
            {
                SqlGenerationDialect.Sqlite => "TEXT",
                SqlGenerationDialect.PostgreSql => "TIMESTAMPTZ",
                SqlGenerationDialect.MySql => "DATETIME(6)",
                _ => throw new ArgumentOutOfRangeException(nameof(dialect))
            };
        return null;
    }

    /// <summary>二进制类型（byte[] 一维数组）映射——BYTEA/BLOB/LONGBLOB。
    /// TEXT 兜底对二进制不可用（ITM-661(r4) 实测登记：PG TEXT 拒 0x00 字节、
    /// MySQL strict mode 报 1366 Incorrect string value）。MySQL 主键/索引列走
    /// VARBINARY(255)——BLOB 建索引必须前缀长度（错误 1170，ITM-566 同型约束）；
    /// 数据列取 LONGBLOB（4GB 上限，避免 MEDIUMBLOB 16MB 静默截断面，对齐 Pomelo 惯例）。</summary>
    private static string? GetBinaryDbType(
        string typeName, SqlGenerationDialect dialect, ColumnModel column, bool isIndexed)
    {
        if (typeName is not "byte[]" and not "global::System.Byte[]")
            return null;
        return dialect switch
        {
            SqlGenerationDialect.PostgreSql => "BYTEA",
            SqlGenerationDialect.Sqlite => "BLOB",
            SqlGenerationDialect.MySql => column.IsPrimaryKey || isIndexed
                ? "VARBINARY(255)"
                : "LONGBLOB",
            _ => throw new ArgumentOutOfRangeException(nameof(dialect))
        };
    }

    /// <summary>其他已知类型（Guid/char/string）映射。
    /// ITM-566/201：MySQL 对 TEXT/BLOB 建索引必须指定前缀长度（错误 1170，不被 1061 幂等兜底吞）——
    /// 主键列与被索引列一律 VARCHAR(255)；char 同 string 处理（ITM-566 统一）。</summary>
    private static string? GetMiscDbType(
        string typeName, SqlGenerationDialect dialect, ColumnModel column, bool isIndexed)
    {
        if (typeName is "global::System.Guid")
            return dialect switch
            {
                SqlGenerationDialect.Sqlite => "TEXT",
                SqlGenerationDialect.PostgreSql => "UUID",
                SqlGenerationDialect.MySql => "CHAR(36)",
                _ => throw new ArgumentOutOfRangeException(nameof(dialect))
            };

        bool needsVarchar = typeName is "char" or "global::System.Char"
            or "string" or "global::System.String";
        if (!needsVarchar) return null;

        // F13（2026-12-04，P1-09）：MySQL 索引/主键字符串列——显式 [Column(Length)] 优先，
        // 缺省才落 VARCHAR(255)（分析器 PALORM058 对缺省形态发提示，消除"隐式 255"的静默假设）。
        if (dialect == SqlGenerationDialect.MySql && (column.IsPrimaryKey || isIndexed))
            return column.Length is > 0 and var length ? $"VARCHAR({length})" : "VARCHAR(255)";
        return "TEXT";
    }

    /// <summary>兜底（enum/未识别类型）——MySQL + 索引/主键的 TEXT 列同样受 1170 约束。</summary>
    private static string ResolveFallbackDbType(
        ColumnModel column, SqlGenerationDialect dialect, bool isIndexed)
    {
        if (dialect == SqlGenerationDialect.MySql
            && (column.IsPrimaryKey || isIndexed)
            && column.DbTypeName == "TEXT")
            return "VARCHAR(255)";
        return column.DbTypeName;
    }
}
