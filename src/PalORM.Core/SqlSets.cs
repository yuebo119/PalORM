namespace PalORM;

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>编译期生成的单方言 CRUD SQL 集。</para>
/// <para><b>哪些字段有值取决于方言族（v5.6 起）</b>：运行时按
/// <c>TProvider.SupportsReturningClause</c> 分发——PostgreSQL/SQLite 读
/// <see cref="InsertReturning"/> 与 <see cref="UpsertReturning"/>，MySQL 读
/// <see cref="InsertWithLastInsertId"/> 与 <see cref="UpsertMySql"/>。
/// 生成器**只发射本族会被读的载荷**，另一族字段为 <c>""</c>（实测此举省下注册文件 27% 的字符，
/// SQL 载荷的 49%）——跨族字段本就不可达，故这不影响任何运行路径。</para>
/// <para>读这两个族之外的字段请先确认方言：拿到 <c>""</c> 表示"该字段与本方言无关"，
/// 而不是"SQL 生成失败"。<see cref="Update"/>/<see cref="Delete"/> 两族皆有值。</para></summary>
/// <param name="Insert">纯 INSERT 语句（无读返回）。PL-3 起由 <c>InsertNoReturning</c> 实体消费
/// （显式主键 + 全列恒等，生成器静态判定）；其余实体运行时走
/// <see cref="InsertReturning"/> 或 <see cref="InsertWithLastInsertId"/>。B06 前的生成器模型程序集为 <c>""</c>。</param>
/// <param name="Update">按主键 UPDATE 语句。两族皆有值。</param>
/// <param name="Delete">按主键 DELETE 语句。两族皆有值。</param>
/// <param name="InsertReturning">带主键回填的 INSERT 语句（RETURNING）。仅 PostgreSQL/SQLite 有值。</param>
/// <param name="UpsertReturning">UPSERT + RETURNING 的切段描述（ON CONFLICT ... DO UPDATE/NOTHING + RETURNING）。
/// 仅 PostgreSQL/SQLite 有值；守卫形态由 <see cref="UpsertSqlTemplate.Build"/> 现场拼装（G01）。</param>
/// <param name="UpsertMySql">MySQL UPSERT 的切段描述（ON DUPLICATE KEY UPDATE）。仅 MySQL 有值。</param>
/// <param name="InsertWithLastInsertId">MySQL INSERT + SELECT LAST_INSERT_ID()。仅 MySQL 有值。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct CommandSqlSet(
    string Insert,
    string Update,
    string Delete,
    string InsertReturning,
    UpsertSqlParts UpsertReturning,
    UpsertSqlParts UpsertMySql,
    string InsertWithLastInsertId);

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para><b>G01（2026-12-14）</b>：UPSERT 语句的结构化描述。生成器不再发射「守卫的 2^k 种完整变体」
/// （2026-12-04 方案 F23 的 ×4 体积问题），也不让运行时从整串 SQL 反推结构（正则与
/// <c>LastIndexOf(" RETURNING")</c> 文本手术）。发射的是拼装原料：</para>
/// <list type="bullet">
/// <item><see cref="Head"/>：到赋值列表前为止的文本，含冲突动作开头
/// （<c>… ON CONFLICT (pk) DO UPDATE SET </c> / <c>… DO NOTHING</c> / <c>… ON DUPLICATE KEY UPDATE </c>）。</item>
/// <item><see cref="AssignmentColumns"/>：每个可更新列的引号包裹引用（<c>"col"</c> / <c>`col`</c>）。
/// 表达式部分（<c>excluded.</c> / <c>VALUES(…)</c> / <c>LAST_INSERT_ID(…)</c>）由运行时模板补，
/// 故同一列名在生成物中只出现一次。</item>
/// <item><see cref="Tail"/>：PG/SQLite 的 <c>" RETURNING …"</c>；MySQL 空串。</item>
/// <item><see cref="LastAssignmentIsLastInsertId"/>：仅 MySQL 有意义——末项表达式为
/// <c>LAST_INSERT_ID(pk)</c> 而非 <c>VALUES(pk)</c>（自增主键 UPSERT 的回填形态）。</item>
/// </list>
/// <para><b>守卫位</b>是 <see cref="AssignmentColumns"/> 非空：DO NOTHING 不更新任何行，守卫没有
/// 作用对象（原运行时靠 <c>EndsWith("DO NOTHING")</c> 文本判定，已删除）。</para></summary>
/// <param name="Head">冲突动作开头之前的全部文本（含动作关键字与尾随空格）。</param>
/// <param name="AssignmentColumns">可更新列的引号包裹引用；空数组 = DO NOTHING 形态。</param>
/// <param name="Tail">RETURNING 子句（含前导空格）或空串。</param>
/// <param name="LastAssignmentIsLastInsertId">末项是否使用 LAST_INSERT_ID 表达式（仅 MySQL 读取）。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct UpsertSqlParts(
    string Head,
    string[] AssignmentColumns,
    string Tail,
    bool LastAssignmentIsLastInsertId);

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>编译期生成的三数据库方言 CRUD SQL。</para></summary>
/// <param name="Sqlite">SQLite 方言 SQL 集。</param>
/// <param name="PostgreSql">PostgreSQL 方言 SQL 集。</param>
/// <param name="MySql">MySQL 方言 SQL 集。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct CommandSqlByDialect(
    CommandSqlSet Sqlite,
    CommandSqlSet PostgreSql,
    CommandSqlSet MySql)
{
    /// <summary>按 Provider 方言选择对应 SQL。
    /// <para><b>GEN-008（2026-09-23）</b>：该方言未被 <c>PalORMTargetDialects</c> 声明时生成器发射
    /// <c>default</c>（全空 CommandSqlSet，<see cref="CommandSqlSet.Update"/> 为 null）——此处响亮
    /// 失败而非返回空 SQL（空 SQL 会在驱动侧报"语法错误"，把配置问题伪装成 SQL 问题）。</para></summary>
    public CommandSqlSet Get(SqlDialect dialect)
    {
        CommandSqlSet set = dialect switch
        {
            SqlDialect.Sqlite => Sqlite,
            SqlDialect.PostgreSql => PostgreSql,
            SqlDialect.MySql => MySql,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null)
        };
        return set.Update is null
            ? throw new InvalidOperationException(
                $"Dialect '{dialect}' CRUD SQL was not generated for this assembly. Add it to the "
                + "PalORMTargetDialects MSBuild property (postgresql,mysql,sqlite) and rebuild.")
            : set;
    }
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>编译期生成的三数据库方言建表 DDL。</para></summary>
/// <param name="Sqlite">SQLite 方言 CREATE TABLE。</param>
/// <param name="PostgreSql">PostgreSQL 方言 CREATE TABLE。</param>
/// <param name="MySql">MySQL 方言 CREATE TABLE。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct CreateTableSqlSet(
    string Sqlite,
    string PostgreSql,
    string MySql)
{
    /// <summary>按 Provider 方言选择对应 DDL。</summary>
    public string Get(SqlDialect dialect)
        => dialect switch
        {
            SqlDialect.Sqlite => Sqlite,
            SqlDialect.PostgreSql => PostgreSql,
            SqlDialect.MySql => MySql,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null)
        };
}

/// <summary>Internal contract: not a public API. Shared between the source generator and the runtime; do not depend on it.
/// <para>编译期生成的三数据库方言索引 DDL（ADR-B：[Index]/[Unique] 注解产物）。</para></summary>
/// <param name="Sqlite">SQLite 方言 CREATE INDEX 语句组。</param>
/// <param name="PostgreSql">PostgreSQL 方言 CREATE INDEX 语句组。</param>
/// <param name="MySql">MySQL 方言 CREATE INDEX 语句组。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct CreateIndexSqlSet(
    IReadOnlyList<string> Sqlite,
    IReadOnlyList<string> PostgreSql,
    IReadOnlyList<string> MySql)
{
    /// <summary>按 Provider 方言选择对应索引 DDL 组。</summary>
    public IReadOnlyList<string> Get(SqlDialect dialect)
        => dialect switch
        {
            SqlDialect.Sqlite => Sqlite,
            SqlDialect.PostgreSql => PostgreSql,
            SqlDialect.MySql => MySql,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null)
        };
}

/// <summary>UPSERT 的单一拼装模板（G01）：<see cref="UpsertSqlParts"/> 提供原料，本类给出
/// 唯一的表达式模板与唯一的守卫模板。单行 UPSERT 与批量 UPSERT 共用本函数——批量路径
/// 传入的描述以冲突子句开头（无 INSERT 前缀），拼装逻辑逐字相同。</summary>
internal static class UpsertSqlTemplate
{
    /// <summary>拼装 UPSERT 语句。守卫谓词为 null 时产出无守卫形态。
    /// <para><b>表达式模板</b>：PG/SQLite 一律 <c>col = excluded.col</c>；MySQL 一律
    /// <c>col = VALUES(col)</c>，末项在 <see cref="UpsertSqlParts.LastAssignmentIsLastInsertId"/>
    /// 为真时改用 <c>LAST_INSERT_ID(col)</c>。</para>
    /// <para><b>守卫模板</b>：PG/SQLite 在 RETURNING 前插 <c>WHERE 谓词</c>（冲突不命中 = 0 行受影响）；
    /// MySQL 无 WHERE，把每项包 <c>IF(谓词, 表达式, col)</c>——IF 短路，谓词不成立时
    /// VALUES/LAST_INSERT_ID 分支不求值，行为同为静默跳过。赋值项为空（DO NOTHING）时不插
    /// WHERE：不更新任何行，守卫没有作用对象（原运行时的 <c>EndsWith("DO NOTHING")</c> 判定
    /// 由结构位取代）。</para></summary>
    internal static string Build(in UpsertSqlParts parts, SqlDialect dialect, string? guardPredicate)
    {
        string[] columns = parts.AssignmentColumns ?? [];
        bool mySql = dialect == SqlDialect.MySql;
        // 容量预估：无守卫时每项 = 列名 2 次 + 模板文本；守卫 MySQL 多一份谓词与项包装。
        var sql = new System.Text.StringBuilder(
            (parts.Head?.Length ?? 0) + (parts.Tail?.Length ?? 0) + 32
            + columns.Length * (mySql ? 40 + (guardPredicate?.Length ?? 0) : 24));
        sql.Append(parts.Head);
        for (int i = 0; i < columns.Length; i++)
        {
            if (i > 0)
                sql.Append(", ");
            string column = columns[i];
            if (!mySql)
            {
                sql.Append(column).Append(" = excluded.").Append(column);
                continue;
            }
            bool lastInsertId = parts.LastAssignmentIsLastInsertId && i == columns.Length - 1;
            sql.Append(column).Append(" = ");
            if (guardPredicate is not null)
                sql.Append("IF(").Append(guardPredicate).Append(", ");
            sql.Append(lastInsertId ? "LAST_INSERT_ID(" : "VALUES(").Append(column).Append(')');
            if (guardPredicate is not null)
                sql.Append(", ").Append(column).Append(')');
        }
        if (guardPredicate is not null && !mySql && columns.Length > 0)
            sql.Append(" WHERE ").Append(guardPredicate);
        sql.Append(parts.Tail);
        return sql.ToString();
    }
}
