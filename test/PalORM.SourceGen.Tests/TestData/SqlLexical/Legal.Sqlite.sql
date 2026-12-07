-- SQLite: doubled quotes, backtick identifiers accepted, -- any position, no dollar quotes.
SELECT 'it''s', "double ""quoted"" identifier", `backtick_name` FROM `tbl`;
-- comment with 'quote' and "dq"
SELECT 1 /* block
comment */ + 2;
SELECT @p0, @param;
SELECT '$tag$ is not a dollar quote here' AS a;
