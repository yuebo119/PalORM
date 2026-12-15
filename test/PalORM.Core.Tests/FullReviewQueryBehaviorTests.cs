using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>2026-12-15 全量代码复核：R1/R2/M1/Q1-Q4/K1/K2/D2/P1-P4 的 SQLite 行为回归。</summary>
public sealed class FullReviewQueryBehaviorTests
{
    private static async Task<DataSession<SqliteProvider>> CreateAsync(
        bool validateColumnOrder = true)
        => await DataSession<SqliteProvider>.CreateAsync(new DbOptions
        {
            ConnectionString = "Data Source=:memory:;Pooling=False",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
            RetryBackoff = _ => TimeSpan.Zero,
            ValidateQueryColumnOrder = validateColumnOrder,
        });

    private static async Task<DataSession<SqliteProvider>> CreateWithQueryItemsAsync()
    {
        DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"INSERT INTO fr_query_items(id,grp,name) VALUES(1,1,'a'),(2,1,'b'),(3,1,'c'),(4,2,'d')");
        return db;
    }

    private static readonly int[] s_converterCodes = [5];

    // ── R1：列序校验覆盖 Compile / Pipeline ───────────────────────────

    [Test]
    public async Task ColumnOrderValidation_AppliesToDirectCompileAndPipeline()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            _ = await db.QueryAsync<FrQueryItem>($"SELECT grp,id,name FROM fr_query_items WHERE id=4"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            _ = await db.QueryStructsAsync<FrPair>($"SELECT grp,id FROM fr_query_items WHERE id=4"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using CompiledQuery<FrQueryItem, SqliteProvider> plan =
                db.Compile<FrQueryItem>("SELECT grp,id,name FROM fr_query_items WHERE id=4");
            _ = await plan.ExecuteAsync();
        });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using QueryPipeline<SqliteProvider> pipe = db.CreatePipeline();
            PipelineStructQuery<FrPair, SqliteProvider> handle =
                pipe.QueryStructs<FrPair>($"SELECT grp,id FROM fr_query_items WHERE id=4");
            await pipe.ExecuteAsync();
            _ = handle.Value;
        });

        // 管道第二个结果集错序也必须失败
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using QueryPipeline<SqliteProvider> pipe = db.CreatePipeline();
            _ = pipe.QueryStructs<FrPair>($"SELECT id,grp FROM fr_query_items WHERE id=4");
            _ = pipe.QueryStructs<FrPair>($"SELECT grp,id FROM fr_query_items WHERE id=4");
            await pipe.ExecuteAsync();
        });

        // 空结果不触发首行检查
        List<FrQueryItem> none = await db.QueryAsync<FrQueryItem>(
            $"SELECT id,grp,name FROM fr_query_items WHERE id=999");
        await Assert.That(none.Count).IsEqualTo(0);

        // 显式关闭校验：别名/换序可执行
        await using DataSession<SqliteProvider> relaxed = await CreateAsync(validateColumnOrder: false);
        await relaxed.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        await relaxed.ExecuteAsync($"INSERT INTO fr_query_items(id,grp,name) VALUES(4,2,'d')");
        List<FrQueryItem> aliased = await relaxed.QueryAsync<FrQueryItem>(
            $"SELECT grp AS g, id AS i, name AS n FROM fr_query_items WHERE id=4");
        await Assert.That(aliased.Count).IsEqualTo(1);
        using CompiledQuery<FrQueryItem, SqliteProvider> relaxedPlan =
            relaxed.Compile<FrQueryItem>("SELECT grp,id,name FROM fr_query_items WHERE id=4");
        List<FrQueryItem> swapped = await relaxedPlan.ExecuteAsync();
        await Assert.That(swapped.Single().Id).IsEqualTo(2L);
        await Assert.That(swapped.Single().Grp).IsEqualTo(4);
    }

    // ── R2：读取命令完成通知唯一终态 ─────────────────────────────────

    [Test]
    public async Task CommandCompletion_HasSingleTerminalNotification()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();
        var recorder = new FrCommandEvents();
        db.AddCommandInterceptor(recorder);

        _ = await db.QueryFirstAsync<FrQueryItem>($"SELECT id,grp,name FROM fr_query_items ORDER BY id");
        await Assert.That(recorder.Take()).IsEqualTo("1/1/0");

        _ = await db.QuerySingleAsync<FrQueryItem>($"SELECT id,grp,name FROM fr_query_items WHERE id=4");
        await Assert.That(recorder.Take()).IsEqualTo("1/1/0");

        await using (IAsyncEnumerator<FrQueryItem> enumerator = db.QueryAsyncEnumerable<FrQueryItem>(
            $"SELECT id,grp,name FROM fr_query_items ORDER BY id").GetAsyncEnumerator())
        {
            await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        }
        await Assert.That(recorder.Take()).IsEqualTo("1/1/0");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            _ = await db.QueryAsync<FrQueryItem>($"SELECT grp,id,name FROM fr_query_items WHERE id=4"));
        await Assert.That(recorder.Take()).IsEqualTo("1/0/1");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using GridReader grid = await db.QueryMultipleAsync<FrQueryItem>(
                $"SELECT grp,id,name FROM fr_query_items WHERE id=4");
            _ = await grid.ReadAsync<FrQueryItem>();
        });
        await Assert.That(recorder.Take()).IsEqualTo("1/0/1");

        await using (GridReader grid = await db.QueryMultipleAsync<FrQueryItem>(
            $"SELECT id,grp,name FROM fr_query_items WHERE id=4"))
        {
            _ = await grid.ReadAsync<FrQueryItem>();
        }
        await Assert.That(recorder.Take()).IsEqualTo("1/1/0");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using IAsyncEnumerator<FrQueryItem> enumerator = db.QueryAsyncEnumerable<FrQueryItem>(
                $"SELECT grp,id,name FROM fr_query_items WHERE id=4").GetAsyncEnumerator();
            await enumerator.MoveNextAsync();
        });
        await Assert.That(recorder.Take()).IsEqualTo("1/0/1");
    }

    // ── M1：成员型查询枚举/转换器持久化映射 ─────────────────────────

    [Test]
    public async Task MemberQueries_ApplyEnumPersistenceMapping()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_stage_orders(id INTEGER PRIMARY KEY AUTOINCREMENT, state TEXT NOT NULL, opt_state TEXT NULL)");
        var order = new FrStageOrder { State = FrStage.Blue };
        await db.InsertAsync(order);
        await Assert.That(await db.ScalarAsync<string>($"SELECT state FROM fr_stage_orders"))
            .IsEqualTo("Blue");

        await Assert.That(await db.From<FrStageOrder>()
            .WhereIn(x => x.State, new[] { FrStage.Blue }).CountAsync()).IsEqualTo(1L);
        await Assert.That(await db.From<FrStageOrder>()
            .WhereIn("State", new[] { FrStage.Blue }).CountAsync()).IsEqualTo(1L);
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            _ = await db.From<FrStageOrder>().MaxAsync(x => x.State));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            _ = await db.From<FrStageOrder>().MinAsync(x => x.State));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.From<FrStageOrder>().WhereIn(x => x.State, new[] { (FrStage)999 }).CountAsync());

        int updated = await db.From<FrStageOrder>()
            .Set(x => x.State, FrStage.Red).Where($"id={order.Id}").ExecuteUpdateAsync();
        await Assert.That(updated).IsEqualTo(1);
        await Assert.That(await db.ScalarAsync<string>($"SELECT state FROM fr_stage_orders"))
            .IsEqualTo("Red");
        FrStageOrder read = (await db.GetAsync<FrStageOrder>(order.Id))!;
        await Assert.That(read.State).IsEqualTo(FrStage.Red);

        // nullable 枚举：null 写入保持 NULL，非 null 值按存储文本读取
        var nullable = new FrStageOrder { State = FrStage.Blue, OptState = null };
        await db.InsertAsync(nullable);
        await Assert.That((await db.From<FrStageOrder>().Where($"id={nullable.Id}").ToListAsync()).Count)
            .IsEqualTo(1);
        FrStageOrder readNullable = (await db.GetAsync<FrStageOrder>(nullable.Id))!;
        await Assert.That(readNullable.OptState).IsNull();

        await db.From<FrStageOrder>().Set(x => x.OptState, (FrStage?)FrStage.Red)
            .Where($"id={nullable.Id}").ExecuteUpdateAsync();
        await Assert.That(await db.ScalarAsync<string>($"SELECT opt_state FROM fr_stage_orders WHERE id={nullable.Id}"))
            .IsEqualTo("Red");
    }

    [Test]
    public async Task MemberQueries_ApplyNumericEnumAndConverterMapping()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_num_enum_items(id INTEGER PRIMARY KEY AUTOINCREMENT, state INTEGER NOT NULL)");
        FrNumEnumItem red = new() { State = FrStage.Red };
        FrNumEnumItem blue = new() { State = FrStage.Blue };
        await db.InsertAsync(red);
        await db.InsertAsync(blue);
        await Assert.That(await db.ScalarAsync<long>($"SELECT state FROM fr_num_enum_items WHERE id={blue.Id}"))
            .IsEqualTo(2L);
        await Assert.That(await db.From<FrNumEnumItem>()
            .WhereIn(x => x.State, new[] { FrStage.Red }).CountAsync()).IsEqualTo(1L);
        await Assert.That(await db.From<FrNumEnumItem>().MaxAsync(x => x.State)).IsEqualTo(FrStage.Blue);
        await Assert.That(await db.From<FrNumEnumItem>().MinAsync(x => x.State)).IsEqualTo(FrStage.Red);
        await db.From<FrNumEnumItem>().Set(x => x.State, FrStage.Blue)
            .Where($"id={red.Id}").ExecuteUpdateAsync();
        await Assert.That((await db.GetAsync<FrNumEnumItem>(red.Id))!.State).IsEqualTo(FrStage.Blue);

        await db.ExecuteAsync(
            $"CREATE TABLE fr_converter_items(id INTEGER PRIMARY KEY AUTOINCREMENT, code TEXT NOT NULL)");
        var converted = new FrConverterItem { Code = 5 };
        await db.InsertAsync(converted);
        await Assert.That(await db.ScalarAsync<string>($"SELECT code FROM fr_converter_items"))
            .IsEqualTo("N5");
        await Assert.That(await db.From<FrConverterItem>()
            .WhereIn(x => x.Code, s_converterCodes).CountAsync()).IsEqualTo(1L);
        await Assert.That(await db.From<FrConverterItem>().MaxAsync(x => x.Code)).IsEqualTo(5);
        await db.From<FrConverterItem>().Set(x => x.Code, 7)
            .Where($"id={converted.Id}").ExecuteUpdateAsync();
        await Assert.That(await db.ScalarAsync<string>($"SELECT code FROM fr_converter_items"))
            .IsEqualTo("N7");
        await Assert.That((await db.GetAsync<FrConverterItem>(converted.Id))!.Code).IsEqualTo(7);
    }

    // ── Q1/Q2/Q3/Q4 ────────────────────────────────────────────────

    [Test]
    public async Task CompoundKeysetPaging_DoesNotLoseRowsWhenDuplicateGroupSplits()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();

        var first = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id, cursor: null, descending: false);
        List<FrQueryItem> firstRows = first.Rows;
        var second = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id,
            cursor: (firstRows[^1].Grp, firstRows[^1].Id), descending: false);

        await Assert.That(first.Total).IsEqualTo(4L);
        await Assert.That(string.Join(",", firstRows.Concat(second.Rows).Select(x => x.Id).Order()))
            .IsEqualTo("1,2,3,4");

        var descFirst = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id, cursor: null, descending: true);
        var descSecond = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id,
            cursor: (descFirst.Rows[^1].Grp, descFirst.Rows[^1].Id), descending: true);
        await Assert.That(string.Join(",", descFirst.Rows.Concat(descSecond.Rows).Select(x => x.Id)))
            .IsEqualTo("4,3,2,1");
    }

    [Test]
    public async Task CompoundKeysetPaging_SeparatesCursorPresenceFromZeroValue()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"INSERT INTO fr_query_items(id,grp,name) VALUES(1,0,'a'),(2,0,'b'),(3,1,'c')");

        var page1 = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id, cursor: null, descending: false);
        await Assert.That(string.Join(",", page1.Rows.Select(x => x.Id))).IsEqualTo("1,2");
        var page2 = await db.From<FrQueryItem>().ToPageAsync(
            2, x => x.Grp, x => x.Id, cursor: (0, 2), descending: false);
        await Assert.That(string.Join(",", page2.Rows.Select(x => x.Id))).IsEqualTo("3");
    }

    [Test]
    public async Task CompoundKeysetPaging_RejectsNullableOrderOrNonKeyTieBreaker()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            _ = await db.From<FrNullableGrp>().ToPageAsync(
                2, x => x.Grp, x => x.Id, cursor: null, descending: false));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            _ = await db.From<FrQueryItem>().ToPageAsync(
                2, x => x.Grp, x => x.Name, cursor: null, descending: false));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            _ = await db.From<FrQueryItem>().ToPageAsync(
                0, x => x.Grp, x => x.Id, cursor: null, descending: false));
    }

    [Test]
    public async Task MultipleHaving_IsParenthesized()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();
        List<FrQueryItem> rows = await db.From<FrQueryItem>()
            .GroupBy(x => x.Id)
            .Having($"id={1} OR id={2}")
            .Having($"id={2}")
            .ToListAsync();
        await Assert.That(string.Join(",", rows.Select(x => x.Id))).IsEqualTo("2");
    }

    [Test]
    public async Task TerminalTakeContract_IsConsistent()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            _ = await db.From<FrQueryItem>().Take(1).CountAsync());

        FrQueryItem single = await db.From<FrQueryItem>().OrderBy(x => x.Id).Take(1).SingleAsync();
        await Assert.That(single.Id).IsEqualTo(1L);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            _ = await db.From<FrQueryItem>().OrderBy(x => x.Id).Take(2).SingleAsync());

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            using QueryPipeline<SqliteProvider> pipe = db.CreatePipeline();
            _ = pipe.Count(db.From<FrQueryItem>().Take(1));
            await pipe.ExecuteAsync();
        });
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            using QueryPipeline<SqliteProvider> pipe = db.CreatePipeline();
            _ = pipe.Count(db.From<FrQueryItem>().Skip(1));
            await pipe.ExecuteAsync();
        });
    }

    [Test]
    public async Task Pipeline_RejectsForeignSessionBuilder_AndContinuesAcceptingValidItems()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"INSERT INTO fr_query_items(id,grp,name) VALUES(1,1,'a'),(2,1,'b'),(3,1,'c'),(4,2,'d')");

        await using DataSession<SqliteProvider> other = await CreateAsync();
        await other.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");

        using QueryPipeline<SqliteProvider> pipe = db.CreatePipeline();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            QueryPipeline<SqliteProvider> invalid = db.CreatePipeline();
            _ = invalid.Query(other.From<FrQueryItem>());
            await Task.CompletedTask;
        });
        PipelineQuery<FrQueryItem, SqliteProvider> valid = pipe.Query(db.From<FrQueryItem>());
        await pipe.ExecuteAsync();
        await Assert.That(valid.Value.Count).IsEqualTo(4);
        _ = pipe;
    }

    [Test]
    public async Task PooledPipeline_RejectsBuilderFromPreviousRental()
    {
        await using DataSessionPool<SqliteProvider> pool = DataSessionPool<SqliteProvider>.Create(new DbOptions
        {
            ConnectionString = $"Data Source=fr_pool_{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            MaxRetries = 0,
            CircuitBreakerThreshold = 0,
        });
        DataSession<SqliteProvider> firstRental = await pool.RentAsync();
        await firstRental.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        QueryBuilder<FrQueryItem> staleBuilder = firstRental.From<FrQueryItem>();
        await firstRental.DisposeAsync();

        DataSession<SqliteProvider> secondRental = await pool.RentAsync();
        using QueryPipeline<SqliteProvider> pipe = secondRental.CreatePipeline();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            _ = pipe.Query(staleBuilder);
            await Task.CompletedTask;
        });
        await secondRental.DisposeAsync();
    }

    // ── P2：无总数续页 ──────────────────────────────────────────────

    [Test]
    public async Task KeysetPageWithoutTotal_ReturnsExactPagesAndHasMore()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();
        var page1 = await db.From<FrQueryItem>().ToKeysetPageAsync(
            2, x => x.Grp, x => x.Id, cursor: null, descending: false);
        var page2 = await db.From<FrQueryItem>().ToKeysetPageAsync(
            2, x => x.Grp, x => x.Id,
            (page1.Rows[^1].Grp, page1.Rows[^1].Id), descending: false);
        var page3 = await db.From<FrQueryItem>().ToKeysetPageAsync(
            2, x => x.Grp, x => x.Id,
            (page2.Rows[^1].Grp, page2.Rows[^1].Id), descending: false);

        await Assert.That(page1.HasMore).IsTrue();
        await Assert.That(page2.HasMore).IsFalse();
        await Assert.That(string.Join(",", page1.Rows.Concat(page2.Rows).Select(x => x.Id)))
            .IsEqualTo("1,2,3,4");
        await Assert.That(page3.Rows.Count).IsEqualTo(0);
        await Assert.That(page3.HasMore).IsFalse();

        var empty = await db.From<FrQueryItem>().ToKeysetPageAsync(
            2, x => x.Grp, x => x.Id, (2, 4), descending: false);
        await Assert.That(empty.Rows.Count).IsEqualTo(0);
        await Assert.That(empty.HasMore).IsFalse();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            _ = await db.From<FrQueryItem>().ToKeysetPageAsync(
                0, x => x.Grp, x => x.Id, cursor: null, descending: false));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            _ = await db.From<FrQueryItem>().ToKeysetPageAsync(
                int.MaxValue, x => x.Grp, x => x.Id, cursor: null, descending: false));
    }

    // ── K1/K2/D2/P1/P3/P4 ──────────────────────────────────────────

    [Test]
    public async Task GetByKeyMany_DuplicateKeysHaveSetSemanticsAcrossBatchBoundary()
    {
        await using DataSession<SqliteProvider> db = await CreateWithQueryItemsAsync();
        List<FrQueryItem> at20000 = await db.GetByKeyManyAsync<FrQueryItem, long>(
            Enumerable.Repeat(4L, 20000).ToArray());
        List<FrQueryItem> at20001 = await db.GetByKeyManyAsync<FrQueryItem, long>(
            Enumerable.Repeat(4L, 20001).ToArray());
        List<FrQueryItem> boxed = await db.GetByKeyManyAsync<FrQueryItem>(
            Enumerable.Repeat((object)4L, 20001).ToArray());
        await Assert.That(at20000.Count).IsEqualTo(1);
        await Assert.That(at20001.Count).IsEqualTo(1);
        await Assert.That(boxed.Count).IsEqualTo(1);
    }

    [Test]
    public async Task BulkDiagnosis_MatchesDatabaseCollationByInputPosition()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_nocase_keys(id TEXT COLLATE NOCASE PRIMARY KEY, name TEXT NOT NULL, version INTEGER NOT NULL)");
        await db.ExecuteAsync($"INSERT INTO fr_nocase_keys(id,name,version) VALUES('AbC','row',7)");

        IReadOnlyList<BulkUpdateConflict<string>> conflicts =
            await db.DiagnoseBulkUpdateConflictsAsync<FrNoCaseKey, string>(
                ["AbC", "abc", "abc"], [7L, 7L, 5L]);
        await Assert.That(conflicts.Count).IsEqualTo(1);
        await Assert.That(conflicts[0].Key).IsEqualTo("abc");
        await Assert.That(conflicts[0].Kind).IsEqualTo(BulkUpdateConflictKind.VersionMismatch);
        await Assert.That(conflicts[0].CurrentVersion).IsEqualTo(7L);

        IReadOnlyList<BulkUpdateConflict<string>> allMatch =
            await db.DiagnoseBulkUpdateConflictsAsync<FrNoCaseKey, string>(
                ["AbC", "abc", "ABC"], [7L, 7L, 7L]);
        await Assert.That(allMatch.Count).IsEqualTo(0);

        IReadOnlyList<BulkUpdateConflict<string>> missing =
            await db.DiagnoseBulkUpdateConflictsAsync<FrNoCaseKey, string>(
                ["zzz"], [1L]);
        await Assert.That(missing.Count).IsEqualTo(1);
        await Assert.That(missing[0].Kind).IsEqualTo(BulkUpdateConflictKind.Missing);
    }

    [Test]
    public async Task SqliteBulkMerge_DuplicateKeysLastWins()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        FrQueryItem[] rows =
        [
            new FrQueryItem { Id = 10, Grp = 1, Name = "one" },
            new FrQueryItem { Id = 10, Grp = 1, Name = "two" },
        ];

        long affected = await db.BulkMergeAsync(rows);

        await Assert.That(affected).IsEqualTo(2L);
        await Assert.That((await db.GetAsync<FrQueryItem>(10L))!.Name).IsEqualTo("two");
    }

    [Test]
    public async Task PipelineTakeCapacity_FollowsTakeBoundNotHistoryHint()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        await db.ExecuteAsync($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<4096)
            INSERT INTO fr_query_items(id,grp,name) SELECT i,2,'v' FROM n
            """);
        List<FrQueryItem> all = await db.GetAllAsync<FrQueryItem>();
        await Assert.That(all.Count).IsEqualTo(4096);

        using (QueryPipeline<SqliteProvider> pipe = db.CreatePipeline())
        {
            PipelineQuery<FrQueryItem, SqliteProvider>[] handles = Enumerable.Range(0, 32)
                .Select(_ => pipe.Query(db.From<FrQueryItem>().Take(1)))
                .ToArray();
            await pipe.ExecuteAsync();
            await Assert.That(handles.Sum(h => h.Value.Count)).IsEqualTo(32);
            await Assert.That(handles.Sum(h => h.Value.Capacity)).IsEqualTo(32);
        }

        List<FrQueryItem> direct = await db.From<FrQueryItem>().Take(1).ToListAsync();
        await Assert.That(direct.Capacity).IsEqualTo(1);
        // 有界 Take 结果不反馈进无界容量提示：全表查询仍按历史 4096 预分配
        List<FrQueryItem> unbounded = await db.From<FrQueryItem>().ToListAsync();
        await Assert.That(unbounded.Capacity).IsEqualTo(4096);
    }

    [Test]
    public async Task MixedBulkMerge_PreservesResultsAndStableCommandShape()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY AUTOINCREMENT, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        var recorder = new FrCommandEvents();
        db.AddCommandInterceptor(recorder);

        FrQueryItem[] mixed = Enumerable.Range(1, 24).Select(i =>
            new FrQueryItem { Id = i % 2 == 0 ? i : 0, Grp = 3, Name = "mixed" + i }).ToArray();
        long mixedRows = await db.BulkMergeAsync(mixed);
        int mixedCommands = recorder.TakeCommandCount();
        await Assert.That(mixedRows).IsEqualTo(24L);
        await Assert.That(mixed.All(x => x.Id != 0)).IsTrue();

        recorder.Reset();
        FrQueryItem[] grouped = Enumerable.Range(1, 24).Select(i =>
            new FrQueryItem { Id = i % 2 == 0 ? i : 0, Grp = 3, Name = "grouped" + i })
            .OrderBy(x => x.Id).ToArray();
        long groupedRows = await db.BulkMergeAsync(grouped);
        int groupedCommands = recorder.TakeCommandCount();
        await Assert.That(groupedRows).IsEqualTo(24L);
        // P3 第一步不改变命令数（交错 24 / 连续 13）；输入集合内容保持
        await Assert.That(mixedCommands).IsEqualTo(24);
        await Assert.That(groupedCommands).IsEqualTo(13);
        await Assert.That(string.Join(",", grouped.Select(x => x.Name).OrderBy(n => n, StringComparer.Ordinal)))
            .IsEqualTo(string.Join(",", Enumerable.Range(1, 24).Select(i => "grouped" + i).OrderBy(n => n, StringComparer.Ordinal)));
        await Assert.That(grouped.Where(x => x.Id > 24).ToList().Count).IsEqualTo(12);
        await Assert.That(string.Join(",", Enumerable.Range(1, 12).Select(i => i * 2)
                .Where(id => grouped.Any(x => x.Id == id)))).IsEqualTo("2,4,6,8,10,12,14,16,18,20,22,24");
    }

    [Test]
    public async Task GetByKeyMany_EmptyResultDoesNotPreallocateBackingArray()
    {
        await using DataSession<SqliteProvider> db = await CreateAsync();
        await db.ExecuteAsync($"CREATE TABLE fr_guid_tokens(id TEXT PRIMARY KEY, name TEXT NOT NULL)");
        await db.ExecuteAsync(
            $"CREATE TABLE fr_query_items(id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, name TEXT NOT NULL)");
        Guid[] guids = Enumerable.Range(0, 12000)
            .Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        List<FrGuidToken> emptyGuid = await db.GetByKeyManyAsync<FrGuidToken, Guid>(guids);
        await Assert.That(emptyGuid.Count).IsEqualTo(0);
        await Assert.That(emptyGuid.Capacity).IsEqualTo(0);

        long[] missingLongs = Enumerable.Range(100000, 12000).Select(i => (long)i).ToArray();
        List<FrQueryItem> emptyLong = await db.GetByKeyManyAsync<FrQueryItem, long>(missingLongs);
        await Assert.That(emptyLong.Count).IsEqualTo(0);
        await Assert.That(emptyLong.Capacity).IsEqualTo(0);
    }

    private sealed class FrCommandEvents : ICommandInterceptor
    {
        private int _start;
        private int _done;
        private int _fail;

        public void OnExecuting(in CommandContext context) => _start++;
        public void OnExecuted(in CommandContext context, in CommandResult result) => _done++;
        public void OnFailed(in CommandContext context, Exception exception) => _fail++;

        public string Take()
        {
            string value = $"{_start}/{_done}/{_fail}";
            _start = _done = _fail = 0;
            return value;
        }

        public int TakeCommandCount()
        {
            int count = _start;
            _start = _done = _fail = 0;
            return count;
        }

        public void Reset() => _start = _done = _fail = 0;
    }
}

[Table("fr_query_items")]
public sealed partial class FrQueryItem
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("grp")] public int Grp { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Projection]
public readonly struct FrPair : IEquatable<FrPair>
{
    [Column("id")] public long Id { get; init; }
    [Column("grp")] public int Grp { get; init; }

    public bool Equals(FrPair other) => Id == other.Id && Grp == other.Grp;
    public override bool Equals(object? obj) => obj is FrPair other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Id, Grp);
    public static bool operator ==(FrPair left, FrPair right) => left.Equals(right);
    public static bool operator !=(FrPair left, FrPair right) => !left.Equals(right);
}

[Table("fr_nullable_grp")]
public sealed partial class FrNullableGrp
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("grp")] public int? Grp { get; set; }
}

public enum FrStage
{
    None = 0,
    Red = 1,
    Blue = 2,
}

[Table("fr_stage_orders")]
public sealed partial class FrStageOrder
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("state", StoreAs = StoreAs.AsString)] public FrStage State { get; set; }
    [Column("opt_state", StoreAs = StoreAs.AsString)] public FrStage? OptState { get; set; }
}

[Table("fr_num_enum_items")]
public sealed partial class FrNumEnumItem
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("state", StoreAs = StoreAs.AsInt32)] public FrStage State { get; set; }
}

internal sealed class FrPrefixConverter : IValueConverter<int, string>
{
    public string ToProvider(int value) => "N" + value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public int FromProvider(string value) => int.Parse(
        value.TrimStart('N'), System.Globalization.CultureInfo.InvariantCulture);
}

[Table("fr_converter_items")]
public sealed partial class FrConverterItem
{
    [Key, Column("id")] public long Id { get; set; }
    [Column("code")]
    [Converter(typeof(FrPrefixConverter))]
    public int Code { get; set; }
}

[Table("fr_guid_tokens")]
public sealed partial class FrGuidToken
{
    [Key(AutoIncrement = false), Column("id")] public Guid Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}

[Table("fr_nocase_keys")]
public sealed partial class FrNoCaseKey
{
    [Key(AutoIncrement = false), Column("id")] public string Id { get; set; } = "";
    [Column("name")] public string Name { get; set; } = "";
    [ConcurrencyCheck, Column("version")] public long Version { get; set; }
}
