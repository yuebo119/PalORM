-- ANSI/strictest profile (no provider): doubled-quote escapes, any -- line comment.
SELECT 'it''s fine' AS a, 'a''b''c' AS b, '' AS c;
SELECT "weird identifier" AS d, "with ""quotes""" AS e FROM sample;
-- line comment with an apostrophe: don't panic
SELECT 1 AS f; /* block comment with "quote" and 'apostrophe' */
SELECT 2 /* inline */ + 3 AS g;
SELECT (1 + (2 * 3)) AS h;
SELECT @p0 + @p1 AS i, @param_name AS j;
SELECT 'json' AS k; -- @p0 inside a comment is not a placeholder
SELECT '@1' AS l, '@' AS m; /* '@$' inside a string is not a placeholder */
