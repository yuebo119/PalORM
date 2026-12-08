namespace PalORM.SourceGen.Tests;

/// <summary>SQL 词法器矩阵用例（方案 §4.2/§4.3）。每条记录是一个可独立判定的样本：
/// 合法样本要求零误报；非法样本给出检查码与原始行列，防止"报了但位置错"。
/// <para>Dialect 用于矩阵覆盖统计（ansi 表示未指定 Provider），Provider 是传给词法器
/// 的实际方言参数。新增检查项或方言特性时，同时补 RequiredLegalCells 与用例，
/// 覆盖自检会机械拦住缺格。</para></summary>
internal sealed record SqlLexicalCase(
    string Id,
    string Dialect,
    string? Provider,
    string Feature,
    string Sql,
    string? ExpectedCode = null,
    int ExpectedLine = 0,
    int ExpectedColumn = 0)
{
    public bool Legal => ExpectedCode is null;
}

/// <summary>矩阵用例目录：合法样本按 (方言, 特性) 每格至少 3 条；非法样本每个 L1-L8
/// 至少 3 条。数量下限由 SqlLexicalMatrixTests 的覆盖自检机械校验。</summary>
internal static class SqlLexicalMatrixCases
{
    internal static readonly IReadOnlyList<SqlLexicalCase> Cases =
    [
        // ── PostgreSQL ──
        Case("pg.sq-backslash.1", "pg", "sq-backslash", """SELECT E'it\'s';"""),
        Case("pg.sq-backslash.2", "pg", "sq-backslash", """SELECT E'a\\b';"""),
        Case("pg.sq-backslash.3", "pg", "sq-backslash", """SELECT E'tab\tnl\n';"""),
        Case("pg.sq-doubled.1", "pg", "sq-doubled", """SELECT 'it''s';"""),
        Case("pg.sq-doubled.2", "pg", "sq-doubled", """SELECT '';"""),
        Case("pg.sq-doubled.3", "pg", "sq-doubled", """SELECT 'a''b''c';"""),
        Case("pg.dq-identifier.1", "pg", "dq-identifier", """SELECT "Mixed Case" FROM "Table Name";"""),
        Case("pg.dq-identifier.2", "pg", "dq-identifier", """SELECT "a""b" FROM t;"""),
        Case("pg.dq-identifier.3", "pg", "dq-identifier", """SELECT "col" FROM t;"""),
        Case("pg.block-comment.1", "pg", "block-comment", """/* lead */ SELECT 1;"""),
        Case("pg.block-comment.2", "pg", "block-comment", """SELECT 1 /* tail */;"""),
        Case("pg.block-comment.3", "pg", "block-comment", "/* multi\nline */ SELECT 2;"),
        Case("pg.nested-block.1", "pg", "nested-block", """/* a /* b */ c */ SELECT 1;"""),
        Case("pg.nested-block.2", "pg", "nested-block", """/* /* /* deep */ */ */ SELECT 2;"""),
        Case("pg.nested-block.3", "pg", "nested-block", """SELECT 1 /* a /* b */ c */;"""),
        Case("pg.dollar-quote.1", "pg", "dollar-quote", """SELECT $$body$$;"""),
        Case("pg.dollar-quote.2", "pg", "dollar-quote", """SELECT $tag$body$tag$;"""),
        Case("pg.dollar-quote.3", "pg", "dollar-quote", """SELECT $Tag1$ inner $tag$ outer $Tag1$;"""),
        Case("pg.dash-comment.1", "pg", "dash-comment", "-- comment\nSELECT 1;"),
        Case("pg.dash-comment.2", "pg", "dash-comment", "-- -- any dashes on pg\nSELECT 1;"),
        Case("pg.dash-comment.3", "pg", "dash-comment", "SELECT 1; -- tail\nSELECT 2;"),
        Case("pg.json-operator.1", "pg", "json-operator", """SELECT data ->> 'k' FROM t;"""),
        Case("pg.json-operator.2", "pg", "json-operator", """SELECT payload @> '{"a":1}'::jsonb FROM t;"""),
        Case("pg.json-operator.3", "pg", "json-operator", """SELECT a @@ to_tsquery('x'), b @? '$.b' FROM t;"""),
        Case("pg.placeholder.1", "pg", "placeholder", """SELECT @p0, @p1;"""),
        Case("pg.placeholder.2", "pg", "placeholder", """SELECT @param_name FROM t WHERE a = @p0;"""),
        Case("pg.placeholder.3", "pg", "placeholder", """SELECT @_x;"""),
        // PG 的 @ 也是前缀运算符（真实 PG 18.6 实测 @5 / @(-5) / @"col" 可执行）。
        Case("pg.abs-operator.1", "pg", "abs-operator", """SELECT @5;"""),
        Case("pg.abs-operator.2", "pg", "abs-operator", """SELECT @(-5);"""),
        Case("pg.abs-operator.3", "pg", "abs-operator", """SELECT @"col" FROM t;"""),

        // ── MySQL ──
        Case("mysql.sq-backslash.1", "mysql", "sq-backslash", """SELECT 'it\'s';"""),
        Case("mysql.sq-backslash.2", "mysql", "sq-backslash", """SELECT 'a\\b';"""),
        Case("mysql.sq-backslash.3", "mysql", "sq-backslash", """SELECT 'x\ny';"""),
        Case("mysql.sq-doubled.1", "mysql", "sq-doubled", """SELECT 'it''s';"""),
        Case("mysql.sq-doubled.2", "mysql", "sq-doubled", """SELECT '';"""),
        Case("mysql.sq-doubled.3", "mysql", "sq-doubled", """SELECT 'a''b''c';"""),
        Case("mysql.dq-string.1", "mysql", "dq-string", """SELECT "plain";"""),
        Case("mysql.dq-string.2", "mysql", "dq-string", """SELECT "";"""),
        Case("mysql.dq-string.3", "mysql", "dq-string", """SELECT "a""b";"""),
        Case("mysql.dq-backslash.1", "mysql", "dq-backslash", """SELECT "a\"b";"""),
        Case("mysql.dq-backslash.2", "mysql", "dq-backslash", """SELECT "back\\slash";"""),
        Case("mysql.dq-backslash.3", "mysql", "dq-backslash", """SELECT "x\ty";"""),
        Case("mysql.backtick.1", "mysql", "backtick", """SELECT `a` FROM `t`;"""),
        Case("mysql.backtick.2", "mysql", "backtick", """SELECT `a``b` FROM t;"""),
        Case("mysql.backtick.3", "mysql", "backtick", """SELECT `col`;"""),
        Case("mysql.hash-comment.1", "mysql", "hash-comment", "# comment\nSELECT 1;"),
        Case("mysql.hash-comment.2", "mysql", "hash-comment", "SELECT 1; # tail\nSELECT 2;"),
        Case("mysql.hash-comment.3", "mysql", "hash-comment", "SELECT 1; # it's \"quoted\"\nSELECT 2;"),
        Case("mysql.dash-comment.1", "mysql", "dash-comment", "-- comment\nSELECT 1;"),
        Case("mysql.dash-comment.2", "mysql", "dash-comment", "SELECT 1; -- tail\nSELECT 2;"),
        Case("mysql.dash-comment.3", "mysql", "dash-comment", "SELECT 1; --\tcomment\nSELECT 2;"),
        Case("mysql.placeholder.1", "mysql", "placeholder", """SELECT @p0, @p1;"""),
        Case("mysql.placeholder.2", "mysql", "placeholder", """SELECT @param_name FROM t;"""),
        Case("mysql.placeholder.3", "mysql", "placeholder", """SELECT @_x;"""),
        Case("mysql.user-variable.1", "mysql", "user-variable", """SELECT @user_var;"""),
        Case("mysql.user-variable.2", "mysql", "user-variable", """SELECT @'my-var', @"my-var", @`my-var`;"""),
        Case("mysql.user-variable.3", "mysql", "user-variable", """SELECT @@version;"""),

        // ── SQLite ──
        Case("sqlite.sq-doubled.1", "sqlite", "sq-doubled", """SELECT 'it''s';"""),
        Case("sqlite.sq-doubled.2", "sqlite", "sq-doubled", """SELECT '';"""),
        Case("sqlite.sq-doubled.3", "sqlite", "sq-doubled", """SELECT 'a''b''c';"""),
        Case("sqlite.dq-identifier.1", "sqlite", "dq-identifier", """SELECT "Mixed Case" FROM t;"""),
        Case("sqlite.dq-identifier.2", "sqlite", "dq-identifier", """SELECT "a""b";"""),
        Case("sqlite.dq-identifier.3", "sqlite", "dq-identifier", """SELECT "col";"""),
        Case("sqlite.backtick.1", "sqlite", "backtick", """SELECT `a`;"""),
        Case("sqlite.backtick.2", "sqlite", "backtick", """SELECT `a_b`;"""),
        Case("sqlite.backtick.3", "sqlite", "backtick", """SELECT `col` FROM `t`;"""),
        Case("sqlite.dash-comment.1", "sqlite", "dash-comment", "-- comment\nSELECT 1;"),
        Case("sqlite.dash-comment.2", "sqlite", "dash-comment", "--x no space required\nSELECT 1;"),
        Case("sqlite.dash-comment.3", "sqlite", "dash-comment", "SELECT 1; -- tail\nSELECT 2;"),
        Case("sqlite.placeholder.1", "sqlite", "placeholder", """SELECT @p0, @p1;"""),
        Case("sqlite.placeholder.2", "sqlite", "placeholder", """SELECT @param_name;"""),
        Case("sqlite.placeholder.3", "sqlite", "placeholder", """SELECT @_x;"""),

        // ── ANSI / 未指定 Provider ──
        Case("ansi.sq-doubled.1", "ansi", "sq-doubled", """SELECT 'it''s';"""),
        Case("ansi.sq-doubled.2", "ansi", "sq-doubled", """SELECT '';"""),
        Case("ansi.sq-doubled.3", "ansi", "sq-doubled", """SELECT 'a''b''c';"""),
        Case("ansi.dq-delimiter.1", "ansi", "dq-delimiter", """SELECT "a""b";"""),
        Case("ansi.dq-delimiter.2", "ansi", "dq-delimiter", """SELECT "x";"""),
        Case("ansi.dq-delimiter.3", "ansi", "dq-delimiter", """SELECT "col" FROM t;"""),
        Case("ansi.dash-comment.1", "ansi", "dash-comment", "--x any dashes\nSELECT 1;"),
        Case("ansi.dash-comment.2", "ansi", "dash-comment", "-- comment\nSELECT 1;"),
        Case("ansi.dash-comment.3", "ansi", "dash-comment", "SELECT 1; -- tail\nSELECT 2;"),
        Case("ansi.placeholder.1", "ansi", "placeholder", """SELECT @p0, @p1;"""),
        Case("ansi.placeholder.2", "ansi", "placeholder", """SELECT @param_name;"""),
        Case("ansi.placeholder.3", "ansi", "placeholder", """SELECT @_x;"""),

        // ── 非法样本：每个检查项至少 3 条 ──
        Invalid("invalid.L1.1", "ansi", null, "block-comment", "SELECT 1 /* open", "L1", 0, 9),
        Invalid("invalid.L1.2", "pg", "pg", "block-comment", "/* a\nb", "L1", 0, 0),
        Invalid("invalid.L1.3", "mysql", "mysql", "block-comment", "SELECT /* x", "L1", 0, 7),
        Invalid("invalid.L2.1", "ansi", null, "sq-doubled", "SELECT 'open", "L2", 0, 7),
        Invalid("invalid.L2.2", "ansi", null, "sq-doubled", "SELECT 'a\nb", "L2", 0, 7),
        Invalid("invalid.L2.3", "pg", "pg", "sq-backslash", "SELECT E'open", "L2", 0, 8),
        Invalid("invalid.L3.1", "ansi", null, "dq-delimiter", "SELECT \"open", "L3", 0, 7),
        Invalid("invalid.L3.2", "ansi", null, "dq-delimiter", "SELECT \"a\nb", "L3", 0, 7),
        Invalid("invalid.L3.3", "ansi", null, "dq-delimiter", "SELECT \"a\"\"b", "L3", 0, 7),
        Invalid("invalid.L4.1", "mysql", "mysql", "backtick", "SELECT `open", "L4", 0, 7),
        Invalid("invalid.L4.2", "sqlite", "sqlite", "backtick", "SELECT `a\nb", "L4", 0, 7),
        Invalid("invalid.L4.3", "mysql", "mysql", "backtick", "SELECT `a``b", "L4", 0, 7),
        Invalid("invalid.L5.1", "ansi", null, "paren", "SELECT (1", "L5", 0, 7),
        Invalid("invalid.L5.2", "ansi", null, "paren", "SELECT 1)", "L5", 0, 8),
        Invalid("invalid.L5.3", "ansi", null, "paren", "SELECT ((1)", "L5", 0, 7),
        Invalid("invalid.L6.1", "pg", "pg", "dollar-quote", "SELECT $$open", "L6", 0, 7),
        Invalid("invalid.L6.2", "pg", "pg", "dollar-quote", "SELECT $tag$open", "L6", 0, 7),
        Invalid("invalid.L6.3", "pg", "pg", "dollar-quote", "SELECT $a$x$b$", "L6", 0, 7),
        Invalid("invalid.L7.1", "ansi", null, "control-char", "SELECT\v 1", "L7", 0, 6),
        Invalid("invalid.L7.2", "ansi", null, "control-char", "SELECT 1\u0001", "L7", 0, 8),
        Invalid("invalid.L7.3", "ansi", null, "control-char", "SELECT\u0085", "L7", 0, 6),
        Invalid("invalid.L8.1", "ansi", null, "placeholder", "SELECT @1", "L8", 0, 7),
        Invalid("invalid.L8.2", "ansi", null, "placeholder", "SELECT @", "L8", 0, 7),
        Invalid("invalid.L8.3", "ansi", null, "placeholder", "SELECT @$x", "L8", 0, 7),
        Invalid("invalid.L8.4", "mysql", "mysql", "placeholder", "SELECT @1", "L8", 0, 7),
        Invalid("invalid.L8.5", "sqlite", "sqlite", "placeholder", "SELECT @1", "L8", 0, 7),
    ];

    /// <summary>矩阵必填格（方言, 特性）：每格至少 3 条合法样本。</summary>
    internal static readonly (string Dialect, string Feature)[] RequiredLegalCells =
    [
        ("pg", "sq-backslash"), ("pg", "sq-doubled"), ("pg", "dq-identifier"),
        ("pg", "block-comment"), ("pg", "nested-block"), ("pg", "dollar-quote"),
        ("pg", "dash-comment"), ("pg", "json-operator"), ("pg", "placeholder"),
        ("pg", "abs-operator"),
        ("mysql", "sq-backslash"), ("mysql", "sq-doubled"), ("mysql", "dq-string"),
        ("mysql", "dq-backslash"), ("mysql", "backtick"), ("mysql", "hash-comment"),
        ("mysql", "dash-comment"), ("mysql", "placeholder"), ("mysql", "user-variable"),
        ("sqlite", "sq-doubled"), ("sqlite", "dq-identifier"), ("sqlite", "backtick"),
        ("sqlite", "dash-comment"), ("sqlite", "placeholder"),
        ("ansi", "sq-doubled"), ("ansi", "dq-delimiter"), ("ansi", "dash-comment"),
        ("ansi", "placeholder"),
    ];

    internal static readonly string[] RequiredInvalidCodes = ["L1", "L2", "L3", "L4", "L5", "L6", "L7", "L8"];

    private static SqlLexicalCase Case(string id, string dialect, string feature, string sql)
        => new(id, dialect, dialect == "ansi" ? null : dialect, feature, sql);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability",
        "S107:MethodsShouldNotHaveTooManyParameters",
        Justification = "用例目录构造器：参数即表格列（id/方言/Provider/特性/SQL/码/行/列），"
            + "拆成对象反而让 80+ 条数据行不可读。")]
    private static SqlLexicalCase Invalid(
        string id, string dialect, string? provider, string feature, string sql,
        string code, int line, int column)
        => new(id, dialect, provider, feature, sql, code, line, column);
}
