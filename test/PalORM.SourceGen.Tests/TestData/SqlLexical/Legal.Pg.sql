-- PostgreSQL: E'' strings use backslash escapes; dollar quotes; nested block comments.
SELECT E'it\'s' AS a, E'back\\slash' AS b, 'plain''quote' AS c;
SELECT $$dollar quoted 'body'$$ AS d, $tag$body with $$ inside$tag$ AS e;
/* outer /* nested */ still comment */ SELECT 1 AS f;
SELECT data ->> 'key' AS g, payload @> '{"a":1}'::jsonb AS h, payload @? '$.a' AS i, version() AS j;
SELECT "Mixed Case" FROM "Weird Table";
SELECT @p0, @p1, @p2 FROM t WHERE a = @p0;
-- operators @> / @? / @@ must not be treated as placeholders
SELECT a @@ to_tsquery('x'), b @? '$.b', c @> 1;
