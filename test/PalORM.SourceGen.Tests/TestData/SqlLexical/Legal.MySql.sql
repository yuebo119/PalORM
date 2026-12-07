-- MySQL: backslash escapes by default, backtick identifiers, # comments, -- needs whitespace.
SELECT 'it\'s' AS a, 'back\\slash' AS b, "a""b" AS c;
SELECT `col`, `other` FROM `tbl`;
# full-line hash comment with 'quote' and "double quote"
SELECT 1; # trailing hash comment
SELECT 2; -- trailing dash comment
SELECT 3;
SELECT @user_var, @@version, @p0;
SELECT 'at-in-string @1' AS d;
