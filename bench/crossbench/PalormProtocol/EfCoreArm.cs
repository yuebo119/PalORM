using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PalORM.PerfHub;

/// <summary>EF Core 臂（清单条目 efcore，EF Core 11.0.0 线）。
/// <para>形态决策：
/// <list type="bullet">
/// <item><b>DbContext 生命周期</b>：每操作单元一个 DbContext（EF 的官方用法——
/// "short-lived context"），options 构建一次臂内复用（模型/服务提供者缓存跨 context 生效，
/// 模型构建成本只付一次，测的是稳态）。</item>
/// <item><b>读路径</b>：AsNoTracking（EF 官方只读最佳实践）。</item>
/// <item><b>批量</b>：EF 无原生 bulk API——BulkInsert = AddRange + SaveChanges（自动批处理，
/// 官方路径）；BulkUpdate = UpdateRange + SaveChanges（逐行值官方唯一路径）；
/// BulkDelete = ExecuteDeleteAsync（EF7+ 集合式，官方路径）。</item>
/// <item><b>UpsertBatch</b>：EF Core 无 upsert API，用官方「查已有行 → 改属性/Add →
/// SaveChanges」路径（2026-11-01 审计起，替换原 ExecuteSqlRaw 手写 SQL 通道）。</item>
/// <item><b>MySQL provider</b>：无 EF11 稳定版——Oracle 官方 MySql.EntityFrameworkCore 停在 10.0.12
/// （EF10 编译，EF11 上 MissingMethodException），Pomelo 停在 EF9 线。MySQL 档本臂不构造，
/// 覆盖账本记 N/A（见 SqlAudit.BuildArms 的方言过滤）。</item>
/// <item><b>枚举列</b>：HasConversion&lt;string&gt; 官方形态；EnumInserts 为事务内
/// AddRange + SaveChanges（EF 的批量写原生形态，单 SaveChanges 自动批处理）。</item>
/// </list></para></summary>
internal sealed class EfCoreImpl(DialectInfo dialect) : IPerfImplementation
{
    private readonly Dialect _d = dialect.Dialect;
    private readonly DbContextOptions<BenchDbContext> _options = BuildOptions(dialect);

    public string Name => "EfCore";

    private static DbContextOptions<BenchDbContext> BuildOptions(DialectInfo dialect)
    {
        string cs = Connections.Resolve(dialect);
        var builder = new DbContextOptionsBuilder<BenchDbContext>();
        _ = dialect.Dialect switch
        {
            // D9（2026-12-07 用户裁决）：EF 保持自己的标准连接模式（每操作一个 DbContext、
            // 连接池按需打开），连接性能参数用官方 DbConnectionInterceptor 在每次物理连接
            // 打开时对齐到与 ADO/PalORM 同款的 SQLite PRAGMA。
            Dialect.Sqlite => builder.UseSqlite(cs).AddInterceptors(new SqlitePragmaInterceptor()),
            // MySQL 档本臂不参与（BuildArms 方言过滤）：Oracle provider 停在 EF10、Pomelo 停在 EF9，
            // 均无 EF Core 11 稳定版。
            Dialect.MySql => throw new NotSupportedException(
                "MySql.EntityFrameworkCore 无 EF Core 11 稳定版（Oracle 停留在 10.0.12），MySQL 档 EfCore 臂不参与横评。"),
            Dialect.PostgreSql => builder.UseNpgsql(cs),
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect.Dialect, null)
        };

        // SQL 文本审计（--sql-audit）：EF 没有命令级钩子，官方可观测面是 LogTo。
        // EF Core 10 的 LogTo 只提供 Action<string> 形态（三参数消息重载已移除），
        // 用事件过滤只留 CommandExecuted（20101）；消息解析见 ExtractCommandText。
        if (SqlAuditCapture.Enabled)
        {
            builder.LogTo(
                message => SqlAuditCapture.Add(ExtractCommandText(message), "EfCore"),
                new[] { (Microsoft.Extensions.Logging.EventId)RelationalEventId.CommandExecuted },
                Microsoft.Extensions.Logging.LogLevel.Information);
        }

        return builder.Options;
    }

    /// <summary>SQLite 连接级 PRAGMA 注入（D9 裁决 2026-12-07）。EF 每次操作新建 DbContext，
    /// 连接由 ADO.NET 池按需打开且无公开的逐连接配置入口——官方唯一可靠钩子是
    /// <see cref="DbConnectionInterceptor"/>：物理连接每次打开时执行同款 PRAGMA，
    /// 与 ADO/Dapper/PalORM 臂的连接参数对齐（文件级 WAL 之外的 cache_size / mmap_size /
    /// synchronous / temp_store 都是连接级设置，不注入则 EF 臂按驱动默认值跑）。</summary>
    private sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            Program.ApplySqlitePragma(connection);
            base.ConnectionOpened(connection, eventData);
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await Program.ApplySqlitePragmaAsync(connection, cancellationToken).ConfigureAwait(false);
            await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>从 EF 的 CommandExecuted 日志条目里取 SQL 文本。
    /// <para><b>实测格式</b>（EF Core 10 + `LogTo(Action&lt;string&gt;)`）：回调拿到的是整条格式化日志——
    /// 首行是 <c>info: &lt;时间戳&gt; RelationalEventId.CommandExecuted[20101] (…)</c>，第二行是
    /// <c>Executed DbCommand (…ms) [Parameters=…]</c>，第三行起才是 SQL。故先定位第二行再取其后文本。</para></summary>
    private static string? ExtractCommandText(string? message)
    {
        if (message is null)
        {
            return null;
        }

        int marker = message.IndexOf("Executed DbCommand", StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        int newline = message.IndexOf('\n', marker);
        return newline < 0 ? null : message[(newline + 1)..].Trim();
    }

    internal sealed class BenchDbContext(DbContextOptions<BenchDbContext> options) : DbContext(options)
    {
        public DbSet<S1Row> S1 => Set<S1Row>();
        public DbSet<EnumRow> Enums => Set<EnumRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<S1Row>(e =>
            {
                e.ToTable("perf_s1");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<EnumRow>(e =>
            {
                e.ToTable("perf_enum");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.Status).HasConversion<string>();
            });
        }
    }

    private BenchDbContext New() => new(_options);

    public Task SetupAsync(DbConnection conn, int rows, CancellationToken ct) => Task.CompletedTask;

    /// <summary>单键直查——AsNoTracking + FirstOrDefaultAsync（官方只读路径；FindAsync 走本地缓存，
    /// 不适合无追踪基准）。
    /// <para><b>2026-11-02 修</b>：原用 <c>FirstAsync</c>，缺行时抛
    /// <c>InvalidOperationException: Sequence contains no elements</c>，违反
    /// <see cref="IPerfImplementation.GetByKeyAsync"/> 的「缺行返回 null」契约。此前读守卫只查
    /// 存在的键，接口行为从未被覆盖；写效果断言（删键后确认不可读）首次触发即暴露。</para></summary>
    public async Task<S1Row?> GetByKeyAsync(DbConnection conn, long id, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        return await db.S1.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
    }

    public Task<int> PooledGetByKeyAsync(DbConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
        => throw new NotSupportedException("PooledGetByKey 不在本次子集内");

    public Task<int> GetByKeySessionAsync(DbConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
        => throw new NotSupportedException("GetByKeySession 不在本次子集内");

    public async Task<List<S1Row>> QueryAllAsync(DbConnection conn, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        return await db.S1.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    }

    public Task<long> StreamAllAsync(DbConnection conn, Func<S1Row, ValueTask> onRow, CancellationToken ct)
        => throw new NotSupportedException("StreamAll 不在本次子集内");

    public async Task InsertAsync(DbConnection conn, S1Row row, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        _ = db.S1.Add(row);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>批量插入——AddRange + SaveChanges（EF 自动批处理，官方唯一路径；
    /// EF 无 COPY/LOAD DATA 类 bulk API）。</summary>
    public async Task<long> BulkInsertAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        db.S1.AddRange(rows);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }

    public async Task<int> UpdateAsync(DbConnection conn, S1Row row, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        _ = db.S1.Update(row);
        return await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>批量更新——UpdateRange + SaveChanges：逐行值的官方唯一路径
    /// （ExecuteUpdate 是集合式单 SET 表达式，不适用逐行异值）。</summary>
    public async Task<long> BulkUpdateAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        db.S1.UpdateRange(rows);
        return await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>批量删除——ExecuteDeleteAsync（EF7+ 集合式，1000/批 IN 分块，
    /// 批宽与 BulkSql.BatchRows 对齐）。</summary>
    public async Task<long> BulkDeleteAsync(DbConnection conn, IReadOnlyList<object> keys, CancellationToken ct)
    {
        long total = 0;
        const int batch = BulkSql.BatchRows;
        for (int start = 0; start < keys.Count; start += batch)
        {
            int end = Math.Min(start + batch, keys.Count);
            long[] ids = new long[end - start];
            for (int i = start; i < end; i++)
            {
                ids[i - start] = Convert.ToInt64(keys[i], System.Globalization.CultureInfo.InvariantCulture);
            }

            await using BenchDbContext db = New();
            total += await db.S1.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        return total;
    }

    public string BuildGetByKeySql(DbConnection conn, long id)
        => "EF Core LINQ 翻译（AsNoTracking().First(Id == key)）";

    public string BuildComplexQuerySql(DbConnection conn)
        => "EF Core LINQ 翻译（Where/OrderBy/Take 组合）";

    public async Task<List<S1Row>> KeysetPageAsync(DbConnection conn, long lastId, int pageSize, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        return await db.S1.AsNoTracking()
            .Where(x => x.Id > lastId)
            .OrderBy(x => x.Id)
            .Take(pageSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<List<S1Row>> WhereInAsync(DbConnection conn, long[] ids, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        return await db.S1.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<long> CountAsync(DbConnection conn, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        return await db.S1.AsNoTracking().LongCountAsync(ct).ConfigureAwait(false);
    }

    /// <summary>批量 UPSERT——EF Core 没有 upsert API（无 Merge/OnConflict 对应物），
    /// 官方唯一路径是「查出已存在行 → 改属性 → 新行 Add → SaveChanges」。
    /// <para><b>2026-11-01 审计按「只用 ORM API」原则替换</b>：原实现走
    /// <c>Database.ExecuteSqlRawAsync</c> + BulkSql 手写多值 UPSERT，等于用 ADO 通道测 EF，
    /// 与本项目「测 ORM 不是测 SQL」的宗旨冲突，也与其余组（FreeSql/RepoDb/SqlSugar/PalORM
    /// 均用各自 API）不可比。代价是这一项对 EF 天然包含一次 SELECT 往返（换成 API 形态的
    /// 必然成本），报告说明列已注明。</para></summary>
    public async Task<long> UpsertBatchAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        long[] ids = [.. rows.Select(r => r.Id)];
        await using BenchDbContext db = New();
        Dictionary<long, S1Row> existing = (await db.S1
                .Where(x => ids.Contains(x.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(x => x.Id);

        int affected = 0;
        foreach (S1Row row in rows)
        {
            if (existing.TryGetValue(row.Id, out S1Row? tracked))
            {
                tracked.Name = row.Name;
                tracked.Qty = row.Qty;
                tracked.Price = row.Price;
                tracked.Marker = row.Marker;
                affected++;
            }
            else
            {
                _ = db.S1.Add(row);
                affected++;
            }
        }

        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return affected;
    }

    public Task<long> InsertReturningIdAsync(DbConnection conn, string name, int qty, CancellationToken ct)
        => throw new NotSupportedException("InsertReturningId 不在本次子集内");

    public Task<int> WideQueryAllAsync(DbConnection conn, CancellationToken ct)
        => throw new NotSupportedException("WideQueryAll 不在本次子集内");

    public Task<(int Parents, int Children)> IncludeJoinAsync(DbConnection conn, int parentCount, CancellationToken ct)
        => throw new NotSupportedException("IncludeJoin 不在本次子集内");

    public async Task TxSingleInsertAsync(DbConnection conn, S1Row row, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        _ = db.S1.Add(row);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public Task TxTenInsertsAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
        => throw new NotSupportedException("TxTenInserts 不在本次子集内");

    /// <summary>事务内 100 条——AddRange + 单 SaveChanges（EF 批量写原生形态：一个
    /// SaveChanges 把 100 条 INSERT 自动批处理，这是 EF 用户在事务内写 N 行的官方写法）。</summary>
    public async Task TxHundredInsertsAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows.Count, 11, nameof(rows));
        await using BenchDbContext db = New();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.S1.AddRange(rows);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task TxBulkInsertAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.S1.AddRange(rows);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task TxRollbackAsync(DbConnection conn, IReadOnlyList<S1Row> rows, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.S1.UpdateRange(rows);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.RollbackAsync(ct).ConfigureAwait(false);
    }

    public Task<long> TenantCountAsync(DbConnection conn, CancellationToken ct)
        => throw new NotSupportedException("租户族不在本次子集内");

    public Task<long> TenantCountWhereAsync(DbConnection conn, int rows, CancellationToken ct)
        => throw new NotSupportedException("租户族不在本次子集内");

    public Task<List<BenchTenantPost>> TenantGetAllAsync(DbConnection conn, CancellationToken ct)
        => throw new NotSupportedException("租户族不在本次子集内");

    public Task<List<BenchTenantPost>> OwnedJsonQueryAsync(DbConnection conn, CancellationToken ct)
        => throw new NotSupportedException("OwnedJson 不在本次子集内");

    public Task<int> SessionBatchInsertsAsync(DbConnection conn, int offset, CancellationToken ct)
        => throw new NotSupportedException("SessionBatch 不在本次子集内");

    /// <summary>枚举列事务内插入——HasConversion&lt;string&gt; + AddRange + 单 SaveChanges
    /// （EF 批量写原生形态）。</summary>
    public async Task EnumInsertsAsync(DbConnection conn, IReadOnlyList<EnumRow> rows, CancellationToken ct)
    {
        await using BenchDbContext db = New();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx =
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.Enums.AddRange(rows);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public Task<List<S1Row>> GetAllAsync(DbConnection conn, CancellationToken ct) => QueryAllAsync(conn, ct);
}
