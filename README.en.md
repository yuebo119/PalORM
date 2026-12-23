<div align="center">

# PalORM

**A .NET 10 micro-ORM for Native AOT: entity CRUD generated at compile time, zero reflection at runtime**

*An AOT-native, compile-time-verifiable micro-ORM with SQL you control*

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/PalORM.Core)](https://www.nuget.org/packages/PalORM.Core)
[![CI](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

[![Native AOT](https://img.shields.io/badge/Native_AOT-3_dialects_verified-512BD4)](docs/AOT部署指南.md)
[![Diagnostics](https://img.shields.io/badge/Compile--time_diagnostics-58_rules-512BD4)](docs/API参考.md)
[![Dialects](https://img.shields.io/badge/Dialects-PostgreSQL_·_MySQL_·_SQLite-512BD4)](#database-compatibility)

[简体中文](README.md) | English

</div>

A Roslyn source generator produces the SQL, parameter binding, object mapping, and migration DDL for entity CRUD at compile time — zero reflection, zero IL Emit at runtime. Chainable queries build SQL at runtime from their shape (still parameterized, still reflection-free). PostgreSQL / MySQL / SQLite across three dialects, with enterprise features out of the box: multi-tenancy, optimistic locking, soft delete, auditing, advisory locks, versioned migrations, and transaction outcome classification.

> Detailed docs (in Chinese) live under [docs/](docs/) — [API reference](docs/API参考.md), [architecture](docs/架构设计.md), [AOT deployment guide](docs/AOT部署指南.md), [benchmark methodology](docs/性能基准规范.md).

---

Deep docs: [Best practices](docs/最佳实践.md) · [Feature panorama](docs/功能特性.md) · [API reference](docs/API参考.md) · [Configuration reference](docs/配置参考.md) · [AOT deployment guide](docs/AOT部署指南.md) · [Architecture](docs/架构设计.md) · [Benchmark methodology](docs/性能基准规范.md) · [Coding standards](docs/编码规范.md) · [Release SOP](docs/发布规范.md) · [Upgrade guide](docs/升级指南.md) · [ADRs](docs/adr/) · [Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md)

---

## ✨ Features

- **Compile-time generation**: A Roslyn source generator emits RowFactory, CommandFactory, and three-dialect Migration DDL for every `[Table]` entity, plus materializers for `[Projection]` DTOs (class projections without a public parameterless ctor materialize through a matching constructor), with zero runtime reflection and zero IL Emit.
- **Compile-time safety net**: 58 Roslyn diagnostics cover missing keys, nullable tenant columns bypassing isolation, zero-value optimistic-lock baselines, loop N+1 queries, and structurally invalid SQL in `[SqlFile]`/`Compile` literals. Missing keys and nullable tenant columns are `Error` and block by default; N+1 and the optimistic-lock baseline are `Warning` (this project turns on `TreatWarningsAsErrors`, so they block here too). All but two (the generator-skip case has no location; the degraded-checks info only points at the file) jump to the declaration site or to the offending `.sql` line (PALORM061/062).
- **Full-pipeline Native AOT**: Publish verification and native execution pass on SQLite, PostgreSQL, and MySQL, and consumers need no TrimmerRootAssembly.
- **Floor-level performance**: Single-row CRUD matches hand-written ADO.NET, bulk writes automatically take the fastest per-dialect path (PG Binary COPY, MySQL LOAD DATA, SQLite row-prepared batches and json_each bulk delete), and a session pool is built in for request-per-session web services.
- **Enterprise cross-cutting**: Multi-tenant column isolation, optimistic locking, soft delete, audit interception, read/write splitting, advisory locks, and resilient retry (retry/backoff/timeout/overall deadline) work out of the box.
- **SQL assets managed at compile time**: `[SqlFile]` embeds and validates .sql files, `[SqlTemplate]` turns interpolated SQL into constants, and AutoTagging (`PalORMAutoTagging=true` opt-in) injects "file:line member" locating comments automatically.
- **Native SQL enhancements**: `MapQueryColumnsByName` maps result sets by column name (opt-in); `SqlIn.Values` / `SqlAny.Of` expand IN lists and PG array parameters; `SqlParam.WithDbType` / `WithProviderType` set per-parameter type hints; `StoredProcBuilder` supports InputOutput parameters and output completion callbacks.
- **Operations and observability**: Health checks, a cross-dialect unified exception family, and OpenTelemetry tracing and metrics are built in.
- **Dialect-specific capabilities**: PostgreSQL gets UNNEST, advisory locks, LISTEN/NOTIFY, a pgvector text-boundary recipe (`VectorText` + `::vector` cast), and JSONB path queries; MySQL gets local_infile degradation and UPDATE JOIN; SQLite gets driver-level AES-256 encryption at rest and automatic PRAGMA tuning.
- **Schema and seeding**: `MigrateAsync` runs three-dialect idempotent DDL in foreign-key topological order and holds a database-level named lock during DDL and drift detection by default (PG advisory lock / MySQL `GET_LOCK`; skipped on SQLite, so concurrent migrations serialize); it refuses to run when the `__PalORM_Migrations` version table is present (use `MigrationRunner` instead); `SeedAsync` seeds idempotently inside a transaction, and `ValidateSchemaAsync` reports missing columns against entity declarations.
- **Versioned migration toolchain**: `MigrationRunner<TProvider>` reads scripts embedded at compile time via `[SqlFile("Migrations/…")]` (version from the filename, down scripts as `{version}.down.sql`) and maintains the `__PalORM_Migrations` version table (version/name/checksum/applied_at): up applies versions in ascending order, down rolls back in descending order, and both reuse the migration lock. Checksums are fixed at emit time and verified at runtime; tampering or a missing down script is rejected with the version reported; missing or unparseable migration declarations report `PALORM061` at build time without emitting a partial manifest. `SchemaScriptGenerator<TProvider>` emits three-dialect DDL text for create table / add column / create index / unique index without executing it. `MigrateAsync` and `MigrationRunner` are mutually exclusive on the same database.
- **Transaction result outcomes**: `WithTransactionResult<T>` returns `TransactionResult<T>` (`Value`/`Outcome`/`Error`) with `TransactionOutcome` four states `Committed` / `CallbackFailed` / `CommitFailed` / `RolledBack` to distinguish callback, commit, and rollback failures (a rollback failure after either callback or commit failure maps to `RolledBack`, with server state unknown); existing `WithTransaction` semantics are unchanged.
- **Zero-dependency core**: PalORM.Core has no third-party runtime dependencies; code uses only the BCL, ADO.NET abstractions, and the logging abstraction in the shared framework. Build time adds only SonarAnalyzer (`PrivateAssets=all`, absent from consumer dependencies; SourceLink is built into the .NET 10 SDK with no explicit package reference).

## 🆚 Comparison with mainstream ORMs

> Versions (verified 2026-12-24): PalORM 7.9.0 · Dapper 2.1.100 + Dapper.AOT 1.1.0 · EF Core 10.0.15 · RepoDb 1.17.1.

| Feature | **PalORM** | Dapper | EF Core | RepoDb |
|------|:---:|:---:|:---:|:---:|
| **AOT & generation timing** | ✓ entity CRUD SQL / binding / mapping / DDL fully source-generated at compile time; chainable queries build SQL at runtime; zero reflection at runtime | △ hand-written SQL; optional Dapper.AOT (interceptor-based generation) | △ runtime expression trees + model building; AOT needs Compiled Model + precompiled queries | △ runtime reflection + compiled expressions, AOT relies on trimming annotations |
| **Compile-time diagnostics** | ✓ 58 rules (53 analyzers + 5 generators), jumps to declarations or .sql lines | ❌ fails at runtime | △ migration checks (design time) | ❌ fails at runtime |
| **SQL injection surface** | △ query family uses `FormattableString`; `Compile<T>(string sql)`, `Raw(string)`, and `UnsafeWindowOver` are explicit bare-string entry points | △ `string` + anonymous-object params (reflection-bound) | △ LINQ parameterized, `FromSqlRaw` keeps a bare-string shape | △ values flow into runtime expression trees |
| **Query authoring model** | ✓ chained builder (SQL visible) + `FormattableString` | △ hand-written SQL | ✓ strongly-typed LINQ translation | △ QueryBuilder |
| **Per-dialect bulk strategies** | ✓ COPY / BulkCopy / row-prepared / `= ANY`; key sets batched by dialect parameter limits (`WhereIn` splits above 500 values) | ❌ hand-written multi-value SQL and IN strings | △ varies by provider | △ bulk extension packages cover 17 providers, no auto-batching |
| **Single-statement multi-row UPDATE** | ✓ FROM VALUES / JOIN VALUES ROW / CASE WHEN | ❌ | ❌ `ExecuteUpdate` is single-value per WHERE | ❌ |
| **Bulk UPSERT** | ✓ `BulkMergeAsync` (conflict updates tenant-scoped) | ❌ hand-written | ❌ raw SQL required | △ `Merge` in the core package |
| **Optimistic locking** | ✓ `[ConcurrencyCheck]`; bulk uses versioned single statements | ❌ hand-written | ✓ `RowVersion` automatic | ❌ hand-written |
| **Soft delete** | ✓ `[SoftDelete]` automatic filtering (bulk delete becomes UPDATE) | ❌ | ✓ global filters | ❌ |
| **Multi-tenant isolation** | ✓ `[TenantAware]` compile-time isolation + cross-tenant write guards | ❌ | △ manual implementation | ❌ |
| **Schema migration** | ✓ `MigrateAsync` (FK order + migration lock) + `MigrationRunner` (versioned up/down, checksum) | ❌ no migration system | ✓ Migrations (most complete) | ❌ |
| **JSON columns** | ✓ `[OwnedJson]` source-generated; PG `WhereJson` path queries | △ PropertyHandler (AOT needs `JsonTypeInfo`) | ✓ EF7+ mapping + path queries | △ PropertyHandler, no path queries |
| **Navigation assembly** | △ `Include` emits JOINs without assembly (group by parent yourself) | △ hand-written multi-mapping | ✓ full assembly + change tracking | ❌ |
| **Change tracking / UoW** | ❌ stateless design (zero tracking overhead) | ❌ | ✓ ChangeTracker | ❌ |
| **Streaming** | ✓ `QueryAsyncEnumerable` / `ForEachAsync` (O(1) memory) | △ hand-written CommandBehavior | ✓ `AsAsyncEnumerable` | ❌ |
| **Breadth & dependencies** | three dialects deeply tuned; zero third-party runtime deps in the core; single target `net10.0`; Apache-2.0 | any ADO.NET; multi-target (netstandard2.0 / net8.0 / net10.0 / net461); Apache-2.0 | provider matrix; many packages, heavy deps; `net10.0`; MIT | 22 provider packages; core multi-target; Apache-2.0 |

### Raw-string entry points and safe usage

Three entry points accept caller-provided SQL text (`Compile<T>(string sql)`, `Raw(string)`,
`UnsafeWindowOver(string func, string over)`). They do not escape or parameterize it; `Raw` and
`UnsafeWindowOver` only reject control characters. Quote and keyword balance is outside that defense.

| Scenario | Unsafe | Safe |
|----------|--------|------|
| Sort column | concatenate a user-supplied string | map an enum to a fixed column name |
| Table name | concatenate a string | validate against a whitelist dictionary |
| Window function | concatenate `func` and `over` | accept predefined constants only |
| Filter values | interpolate into SQL text | parameterize with `@p0` (`Where` / `FormattableString`) |

Structural mistakes in `Compile<T>` and `[SqlFile]` are reported at build time by PALORM061/063
(unclosed quotes, parentheses, malformed placeholders); set `PalORMSqlChecks=off` to disable those checks.

### AOT implementation approaches (PalORM / Dapper.AOT / RepoDb / EF Core / FreeSql)

What matters for AOT is how each library replaces runtime reflection: **compile-time source generation** (PalORM, Dapper.AOT), **expression interpretation + trimming annotations** (RepoDb), **runtime building with optional pre-generation** (EF Core), **runtime reflection with no adaptation** (FreeSql).

| Dimension&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp; | PalORM 7.9.0                                                                                                                                           | Dapper.AOT 1.1.0                                                                                                                                                                                                                                                             | RepoDb 1.17.1&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;                                         | EF Core 10.0.15&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;                                                                       | FreeSql 3.5.312                                                                                                                                                                              |
|-----------------------------------------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Implementation approach** | Entity CRUD generated at compile time, chainable queries built at runtime; zero runtime reflection | Source generation + interceptors replacing call sites | Runtime expression trees, interpreted under AOT | Runtime expression-tree compilation + model building | Runtime reflection, no AOT adaptation |
| **AOT support level** | ✅ **Full**: three-dialect publish passes, zero IL warnings, 5-platform CI matrix | 🟦 **High**: core APIs generated, explicit opt-in | 🟨 **Medium**: regular entities and LINQ work | 🟧 **Low**: Compiled Model + precompiled queries, experimental | 🟥 **None**: zero annotations, no AOT CI, 7 of 9 default-publish projects fail |
| **Defects & failure modes** | Most unsupported shapes are diagnosed at compile time; `BulkUpdateSetBasedAsync` + `[ConcurrencyCheck]` is only a warning, and `WhereJson` off PostgreSQL or `ForUpdate`/`ForShare` on SQLite throw `NotSupportedException` at runtime | Uncovered APIs fall back to reflection (unsafe); Contrib and non-generic `typeof` unsupported; misconfigured interceptors silently skip | dynamic / Expando annotated unsafe; SQLite smoke only; interpreted execution slower | Precompiled queries and model must be hand-written and maintained; capability is a JIT subset | Needs TrimmerRootAssembly roots; 212 IL warnings with analyzers on; crashes at runtime (trimmed constructors) |
| **Performance under AOT** | AOT has no tiered compilation or dynamic PGO, so steady-state throughput differs from JIT by deployment form; compare only same-form ratios | Bypasses reflection; officially AOT-safe | Per-query overhead above JIT | Depends on precompilation, no commitment | Interpreted degradation + one-time metadata build |
| **Integration constraints** | `[Table]` / `[Projection]` annotations + public parameterless or matching ctor; generator ships with the package | Zero rewrite; explicit opt-in; declarative type handlers | Works out of the box; avoid dynamic APIs under AOT | Precompiled queries + Compiled Model required | TrimmerRootAssembly + per-feature native smoke tests |
| **Escape hatch & boundaries** | `FormattableString` / `[SqlFile]` are the AOT-safe outlets; no dynamic entities, no full LINQ translation | Uncovered calls must be rewritten; minor behavioral differences allowed | No safe outlet; wide API surface under JIT, 22 providers | No escape-hatch promise; most complete JIT feature set | No escape hatch; broadest surface, AOT is the user's responsibility |

> Scale (under AOT): ✅ Full · 🟦 High (with defects) · 🟨 Medium · 🟧 Low · 🟥 None

## 📊 Performance

> **Test environment**: AMD Ryzen 9 8945HX · Windows 10 22H2 · .NET 10.0.15 (measured on the `net10.0` single-target build) · SQLite temp-file database (WAL + 2 MB cache + mmap, default since 7.2.0) · PostgreSQL 18.6 / MySQL 8.4.11 local containers.
>
> **Data source**: 9 groups measured in the same batch, 2026-12-14, batch `crossbench-20261214-144036.json` (1566 measurements, two reverse-order passes); the PalORM column uses the 7.7.0-dev code baseline (the cross-bench batch has not been re-run on 7.8.0). PerfHub self-regression for 7.8.0 is tracked in the latest complete batch `history-20261217-184450.json` (2026-12-17, 560 measurements across three dialects). The groups are PalORM / Dapper / Dapper.AOT / linq2db / EF Core / SqlSugar / FreeSql / RepoDb plus hand-written ADO.NET SQL as the baseline, each written in its ecosystem idiomatic form. Historical full report: [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md).

### Overview

9 groups × three dialects × two tiers (2000 / 20000) × 17 operations (transactions on the smallest tier only) = **87 cells**, each operation averaged over two reverse-order passes. All ratios use hand-written ADO.NET SQL from the same batch as the 1.00 baseline; below 1 means faster.

| Group | Wins /87 | Median latency ratio | Median memory ratio |
|---|---:|---:|---:|
| ADO | — | 1.00 | 1.00 |
| PalORM | 28 | 1.01 | 1.00 |
| Dapper.AOT | 6 | 1.05 | 1.17 |
| RepoDb | 1 | 1.15 | 1.47 |
| EF Core | 8 | 3.15 | 10.07 |
| Dapper | 2 | 1.12 | 1.67 |
| FreeSql | 0 | 1.47 | 2.08 |
| linq2db | 4 | 1.15 | 2.12 |
| SqlSugar | 1 | 1.50 | 3.46 |

- **PalORM**: wins 28/87 (32%), median latency ratio **1.01** (full range 0.47 ~ 1.28), median memory ratio **1.00**; worst cell SQLite/Count/2000 at 1.28x.
- **Largest outliers**: SqlSugar UpsertBatch (SQLite 124.8x, 118.7x) and EF Core UpsertBatch (SQLite 59.4x, the per-operation DbContext shape).

### Operation comparison (latency [ratio] and memory [relative to baseline]; colors follow the six percentage bands via MathJax)

> 🏆 = fastest latency · 💾 = lowest memory (ADO baseline included)

#### SQLite (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;7.5&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 🏆&nbsp;6.5&nbsp;µs<br>$\color{#65a30d}{0.88}$<br>2.4KB<br>$\color{#ea580c}{1.13}$ | 7.0&nbsp;µs<br>0.95<br>2.1KB<br>1.00 | 14.3&nbsp;µs<br>1.93<br>4.5KB<br>**2.14** | 166.9&nbsp;µs<br>**22.40**<br>53.0KB<br>**25.07** | 9.6&nbsp;µs<br>1.29<br>2.8KB<br>1.34 | 36.4&nbsp;µs<br>**4.88**<br>10.3KB<br>**4.84** | 18.4&nbsp;µs<br>**2.48**<br>6.6KB<br>**3.12** | 88.8&nbsp;µs<br>**11.93**<br>30.4KB<br>**14.38** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;6.6&nbsp;µs<br>1.00<br>2.1KB<br>1.00 | 6.8&nbsp;µs<br>$\color{#d97706}{1.04}$<br>2.4KB<br>$\color{#ea580c}{1.13}$ | 8.0&nbsp;µs<br>1.21<br>2.1KB<br>1.00 | 8.9&nbsp;µs<br>1.35<br>4.5KB<br>**2.10** | 103.8&nbsp;µs<br>**15.73**<br>52.7KB<br>**24.81** | 7.6&nbsp;µs<br>1.15<br>2.8KB<br>1.33 | 33.8&nbsp;µs<br>**5.12**<br>10.4KB<br>**4.91** | 16.9&nbsp;µs<br>**2.56**<br>6.6KB<br>**3.10** | 83.0&nbsp;µs<br>**12.57**<br>30.3KB<br>**14.23** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.05&nbsp;ms<br>1.00<br>309KB<br>1.00 | 🏆&nbsp;💾&nbsp;1.01&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.21&nbsp;ms<br>1.15<br>356KB<br>1.15 | 1.23&nbsp;ms<br>1.17<br>372KB<br>1.21 | 1.48&nbsp;ms<br>1.41<br>732KB<br>**2.37** | 1.46&nbsp;ms<br>1.39<br>513KB<br>1.66 | 1.48&nbsp;ms<br>1.41<br>314KB<br>1.02 | 1.46&nbsp;ms<br>1.39<br>311KB<br>1.01 | 3.23&nbsp;ms<br>**3.07**<br>580KB<br>1.88 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 10.27&nbsp;ms<br>1.00<br>3341KB<br>1.00 | 🏆&nbsp;💾&nbsp;10.03&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2984KB<br>$\color{#65a30d}{0.89}$ | 11.56&nbsp;ms<br>1.13<br>3814KB<br>1.14 | 11.86&nbsp;ms<br>1.15<br>3971KB<br>1.19 | 13.96&nbsp;ms<br>1.36<br>7149KB<br>**2.14** | 14.44&nbsp;ms<br>1.41<br>5385KB<br>1.61 | 13.98&nbsp;ms<br>1.36<br>3355KB<br>1.00 | 14.00&nbsp;ms<br>1.36<br>3353KB<br>1.00 | 31.28&nbsp;ms<br>**3.05**<br>5914KB<br>1.77 |
| QueryAll | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.04&nbsp;ms<br>1.00<br>308KB<br>1.00 | 🏆&nbsp;💾&nbsp;1.01&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>293KB<br>$\color{#2563eb}{0.95}$ | 1.19&nbsp;ms<br>1.14<br>356KB<br>1.15 | 1.23&nbsp;ms<br>1.18<br>372KB<br>1.21 | 1.45&nbsp;ms<br>1.40<br>732KB<br>**2.37** | 1.45&nbsp;ms<br>1.39<br>513KB<br>1.66 | 1.47&nbsp;ms<br>1.41<br>314KB<br>1.02 | 1.45&nbsp;ms<br>1.39<br>311KB<br>1.01 | 3.26&nbsp;ms<br>**3.13**<br>580KB<br>1.88 |
| QueryAll | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 10.20&nbsp;ms<br>1.00<br>3341KB<br>1.00 | 🏆&nbsp;💾&nbsp;10.05&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2985KB<br>$\color{#65a30d}{0.89}$ | 11.80&nbsp;ms<br>1.16<br>3814KB<br>1.14 | 11.92&nbsp;ms<br>1.17<br>3972KB<br>1.19 | 13.87&nbsp;ms<br>1.36<br>7149KB<br>**2.14** | 14.68&nbsp;ms<br>1.44<br>5387KB<br>1.61 | 14.24&nbsp;ms<br>1.40<br>3357KB<br>1.00 | 14.25&nbsp;ms<br>1.40<br>3353KB<br>1.00 | 31.96&nbsp;ms<br>**3.14**<br>5915KB<br>1.77 |
| Insert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;18.1&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 18.5&nbsp;µs<br>$\color{#d97706}{1.02}$<br>2.9KB<br>$\color{#d97706}{1.03}$ | 💾&nbsp;19.1&nbsp;µs<br>1.05<br>2.8KB<br>1.00 | 21.3&nbsp;µs<br>1.17<br>3.1KB<br>1.07 | 159.1&nbsp;µs<br>**8.76**<br>56.2KB<br>**19.76** | 20.0&nbsp;µs<br>1.10<br>3.6KB<br>1.25 | 32.5&nbsp;µs<br>1.79<br>5.8KB<br>**2.03** | 25.2&nbsp;µs<br>1.39<br>13.8KB<br>**4.84** | 57.0&nbsp;µs<br>**3.14**<br>12.2KB<br>**4.29** |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;18.1&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 18.1&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.9KB<br>$\color{#d97706}{1.03}$ | 💾&nbsp;18.3&nbsp;µs<br>1.01<br>2.8KB<br>1.00 | 20.2&nbsp;µs<br>1.12<br>3.0KB<br>1.06 | 109.4&nbsp;µs<br>**6.06**<br>56.0KB<br>**19.70** | 19.1&nbsp;µs<br>1.06<br>3.6KB<br>1.28 | 31.8&nbsp;µs<br>1.76<br>5.8KB<br>**2.04** | 21.9&nbsp;µs<br>1.21<br>13.7KB<br>**4.82** | 61.2&nbsp;µs<br>**3.39**<br>12.2KB<br>**4.30** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;7.5&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 7.7&nbsp;µs<br>$\color{#d97706}{1.03}$<br>2.9KB<br>$\color{#ea580c}{1.15}$ | 8.1&nbsp;µs<br>1.09<br>2.8KB<br>1.11 | 10.7&nbsp;µs<br>1.43<br>4.1KB<br>1.63 | 106.8&nbsp;µs<br>**14.34**<br>56.3KB<br>**22.37** | 8.5&nbsp;µs<br>1.14<br>3.3KB<br>1.30 | 21.1&nbsp;µs<br>**2.83**<br>7.5KB<br>**2.97** | 11.5&nbsp;µs<br>1.54<br>13.2KB<br>**5.26** | 46.2&nbsp;µs<br>**6.20**<br>14.8KB<br>**5.90** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;8.5&nbsp;µs<br>1.00<br>2.5KB<br>1.00 | 🏆&nbsp;8.3&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>2.9KB<br>$\color{#ea580c}{1.15}$ | 8.8&nbsp;µs<br>1.04<br>2.8KB<br>1.11 | 9.6&nbsp;µs<br>1.12<br>4.0KB<br>1.61 | 108.8&nbsp;µs<br>**12.81**<br>56.3KB<br>**22.33** | 8.3&nbsp;µs<br>0.98<br>3.3KB<br>1.30 | 22.8&nbsp;µs<br>**2.68**<br>7.5KB<br>**2.98** | 12.9&nbsp;µs<br>1.52<br>13.2KB<br>**5.25** | 55.7&nbsp;µs<br>**6.55**<br>14.9KB<br>**5.90** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.74&nbsp;ms<br>1.00<br>1758KB<br>1.00 | 🏆&nbsp;2.73&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1759KB<br>$\color{#6b7280}{1.00}$ | 4.57&nbsp;ms<br>1.67<br>4353KB<br>**2.48** | 17.96&nbsp;ms<br>**6.55**<br>2709KB<br>1.54 | 21.92&nbsp;ms<br>**8.00**<br>17792KB<br>**10.12** | 4.61&nbsp;ms<br>1.68<br>4354KB<br>**2.48** | 10.94&nbsp;ms<br>**3.99**<br>6819KB<br>**3.88** | 💾&nbsp;3.02&nbsp;ms<br>1.10<br>1283KB<br>0.73 | 6.54&nbsp;ms<br>**2.39**<br>4508KB<br>**2.56** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;28.31&nbsp;ms<br>1.00<br>17565KB<br>1.00 | 29.07&nbsp;ms<br>$\color{#d97706}{1.03}$<br>17562KB<br>$\color{#6b7280}{1.00}$ | 47.33&nbsp;ms<br>1.67<br>43537KB<br>**2.48** | 166.71&nbsp;ms<br>**5.89**<br>26726KB<br>1.52 | 261.65&nbsp;ms<br>**9.24**<br>177010KB<br>**10.08** | 47.95&nbsp;ms<br>1.69<br>43534KB<br>**2.48** | 123.61&nbsp;ms<br>**4.37**<br>69399KB<br>**3.95** | 💾&nbsp;31.37&nbsp;ms<br>1.11<br>11156KB<br>0.64 | 83.83&nbsp;ms<br>**2.96**<br>45956KB<br>**2.62** |
| BulkUpdate | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.43&nbsp;ms<br>1.00<br>1735KB<br>1.00 | 2.62&nbsp;ms<br>$\color{#d97706}{1.08}$<br>1736KB<br>$\color{#6b7280}{1.00}$ | 9.30&nbsp;ms<br>**3.82**<br>5643KB<br>**3.25** | 7.54&nbsp;ms<br>**3.10**<br>5309KB<br>**3.06** | 27.56&nbsp;ms<br>**11.32**<br>18480KB<br>**10.65** | 9.38&nbsp;ms<br>**3.85**<br>6503KB<br>**3.75** | 14.50&nbsp;ms<br>**5.96**<br>7407KB<br>**4.27** | 16.23&nbsp;ms<br>**6.66**<br>26427KB<br>**15.23** | 5.97&nbsp;ms<br>**2.45**<br>4502KB<br>**2.59** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.58&nbsp;ms<br>1.00<br>17400KB<br>1.00 | 26.76&nbsp;ms<br>$\color{#d97706}{1.05}$<br>17404KB<br>$\color{#6b7280}{1.00}$ | 93.17&nbsp;ms<br>**3.64**<br>56482KB<br>**3.25** | 73.99&nbsp;ms<br>**2.89**<br>53101KB<br>**3.05** | 324.85&nbsp;ms<br>**12.70**<br>184043KB<br>**10.58** | 93.33&nbsp;ms<br>**3.65**<br>65076KB<br>**3.74** | 141.19&nbsp;ms<br>**5.52**<br>77171KB<br>**4.44** | 144.64&nbsp;ms<br>**5.66**<br>264280KB<br>**15.19** | 83.56&nbsp;ms<br>**3.27**<br>45859KB<br>**2.64** |
| BulkDelete | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;829.0&nbsp;µs<br>1.00<br>197KB<br>1.00 | 💾&nbsp;833.3&nbsp;µs<br>$\color{#d97706}{1.01}$<br>105KB<br>$\color{#16a34a}{0.53}$ | 23.77&nbsp;ms<br>**28.68**<br>1604KB<br>**8.13** | 21.25&nbsp;ms<br>**25.63**<br>3088KB<br>**15.65** | 9.88&nbsp;ms<br>**11.92**<br>2523KB<br>**12.79** | 24.02&nbsp;ms<br>**28.97**<br>1605KB<br>**8.14** | 1.67&nbsp;ms<br>**2.02**<br>569KB<br>**2.88** | 1.42&nbsp;ms<br>1.72<br>260KB<br>1.32 | 1.30&nbsp;ms<br>1.56<br>350KB<br>1.78 |
| BulkDelete | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;8.29&nbsp;ms<br>1.00<br>2074KB<br>1.00 | 💾&nbsp;8.35&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1096KB<br>$\color{#16a34a}{0.53}$ | 225.70&nbsp;ms<br>**27.24**<br>15989KB<br>**7.71** | 207.88&nbsp;ms<br>**25.09**<br>30458KB<br>**14.68** | 96.88&nbsp;ms<br>**11.69**<br>25202KB<br>**12.15** | 227.62&nbsp;ms<br>**27.47**<br>15998KB<br>**7.71** | 18.40&nbsp;ms<br>**2.22**<br>6096KB<br>**2.94** | 13.57&nbsp;ms<br>1.64<br>2707KB<br>1.30 | 13.89&nbsp;ms<br>1.68<br>4285KB<br>**2.07** |
| UpsertBatch | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.53&nbsp;ms<br>1.00<br>1736KB<br>1.00 | 2.67&nbsp;ms<br>$\color{#d97706}{1.06}$<br>1738KB<br>$\color{#6b7280}{1.00}$ | 114.01&nbsp;ms<br>**45.10**<br>8172KB<br>**4.71** | 19.55&nbsp;ms<br>**7.73**<br>11904KB<br>**6.86** | 20.18&nbsp;ms<br>**7.98**<br>5507KB<br>**3.17** | 4.34&nbsp;ms<br>1.72<br>4334KB<br>**2.50** | 3.98&nbsp;ms<br>1.57<br>2635KB<br>1.52 | 17.68&nbsp;ms<br>**6.99**<br>33713KB<br>**19.42** | 315.54&nbsp;ms<br>**124.83**<br>225587KB<br>**129.95** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.87&nbsp;ms<br>1.00<br>17401KB<br>1.00 | 28.32&nbsp;ms<br>$\color{#ea580c}{1.09}$<br>17409KB<br>$\color{#6b7280}{1.00}$ | 1.09&nbsp;s<br>**41.99**<br>81572KB<br>**4.69** | 181.50&nbsp;ms<br>**7.02**<br>119069KB<br>**6.84** | 1.54&nbsp;s<br>**59.36**<br>58221KB<br>**3.35** | 45.04&nbsp;ms<br>1.74<br>43393KB<br>**2.49** | 51.46&nbsp;ms<br>1.99<br>27239KB<br>1.57 | 172.66&nbsp;ms<br>**6.67**<br>337171KB<br>**19.38** | 3.07&nbsp;s<br>**118.67**<br>2368.5MB<br>**139.38** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;57.2&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 62.7&nbsp;µs<br>$\color{#ea580c}{1.10}$<br>18.5KB<br>$\color{#d97706}{1.03}$ | 69.2&nbsp;µs<br>1.21<br>20.8KB<br>1.16 | 70.3&nbsp;µs<br>1.23<br>25.1KB<br>1.40 | 199.6&nbsp;µs<br>**3.49**<br>90.6KB<br>**5.04** | 82.0&nbsp;µs<br>1.43<br>29.3KB<br>1.63 | 111.5&nbsp;µs<br>1.95<br>28.1KB<br>1.56 | 88.4&nbsp;µs<br>1.55<br>23.4KB<br>1.30 | 244.6&nbsp;µs<br>**4.28**<br>63.7KB<br>**3.55** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;54.1&nbsp;µs<br>1.00<br>18.0KB<br>1.00 | 58.5&nbsp;µs<br>$\color{#d97706}{1.08}$<br>18.5KB<br>$\color{#d97706}{1.03}$ | 66.7&nbsp;µs<br>1.23<br>20.8KB<br>1.16 | 67.2&nbsp;µs<br>1.24<br>25.1KB<br>1.40 | 182.2&nbsp;µs<br>**3.37**<br>90.6KB<br>**5.05** | 78.3&nbsp;µs<br>1.45<br>29.3KB<br>1.63 | 107.8&nbsp;µs<br>1.99<br>28.0KB<br>1.56 | 85.0&nbsp;µs<br>1.57<br>23.4KB<br>1.30 | 234.7&nbsp;µs<br>**4.34**<br>63.7KB<br>**3.54** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 135.7&nbsp;µs<br>1.00<br>47.4KB<br>1.00 | 🏆&nbsp;💾&nbsp;75.9&nbsp;µs<br>$\color{#16a34a}{0.56}$<br>17.6KB<br>$\color{#16a34a}{0.37}$ | 261.1&nbsp;µs<br>1.93<br>101KB<br>**2.13** | 272.9&nbsp;µs<br>**2.01**<br>91.7KB<br>1.94 | 318.2&nbsp;µs<br>**2.35**<br>207KB<br>**4.37** | 255.2&nbsp;µs<br>1.88<br>101KB<br>**2.14** | 173.6&nbsp;µs<br>1.28<br>45.3KB<br>0.96 | 151.2&nbsp;µs<br>1.11<br>36.9KB<br>0.78 | 361.1&nbsp;µs<br>**2.66**<br>110KB<br>**2.33** |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 128.8&nbsp;µs<br>1.00<br>48.0KB<br>1.00 | 🏆&nbsp;💾&nbsp;75.2&nbsp;µs<br>$\color{#16a34a}{0.58}$<br>18.9KB<br>$\color{#16a34a}{0.39}$ | 245.1&nbsp;µs<br>1.90<br>102KB<br>**2.12** | 257.9&nbsp;µs<br>**2.00**<br>92.3KB<br>1.92 | 306.4&nbsp;µs<br>**2.38**<br>208KB<br>**4.33** | 243.0&nbsp;µs<br>1.89<br>102KB<br>**2.13** | 167.6&nbsp;µs<br>1.30<br>49.4KB<br>1.03 | 145.7&nbsp;µs<br>1.13<br>38.2KB<br>0.80 | 349.1&nbsp;µs<br>**2.71**<br>113KB<br>**2.35** |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;4.5&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 5.3&nbsp;µs<br>$\color{#ea580c}{1.18}$<br>2.1KB<br>$\color{#dc2626}{2.05}$ | 5.0&nbsp;µs<br>1.09<br>1.1KB<br>1.11 | 5.3&nbsp;µs<br>1.16<br>1.3KB<br>1.33 | 80.4&nbsp;µs<br>**17.67**<br>50.0KB<br>**49.79** | 4.9&nbsp;µs<br>1.08<br>1.1KB<br>1.07 | 33.6&nbsp;µs<br>**7.38**<br>5.9KB<br>**5.87** | 7.5&nbsp;µs<br>1.65<br>2.5KB<br>**2.48** | 62.0&nbsp;µs<br>**13.64**<br>25.7KB<br>**25.61** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;9.2&nbsp;µs<br>1.00<br>1.0KB<br>1.00 | 9.8&nbsp;µs<br>$\color{#d97706}{1.06}$<br>2.1KB<br>$\color{#dc2626}{2.03}$ | 🏆&nbsp;8.1&nbsp;µs<br>0.88<br>1.1KB<br>1.10 | 9.7&nbsp;µs<br>1.05<br>1.3KB<br>1.32 | 84.5&nbsp;µs<br>**9.14**<br>50.0KB<br>**49.19** | 9.4&nbsp;µs<br>1.02<br>1.1KB<br>1.07 | 233.2&nbsp;µs<br>**25.22**<br>6.5KB<br>**6.34** | 11.3&nbsp;µs<br>1.22<br>2.5KB<br>**2.46** | 262.9&nbsp;µs<br>**28.42**<br>26.3KB<br>**25.81** |

#### MySQL (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;205.5&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 208.5&nbsp;µs<br>$\color{#d97706}{1.01}$<br>5.7KB<br>$\color{#dc2626}{1.30}$ | 210.8&nbsp;µs<br>1.03<br>5.2KB<br>1.18 | 220.7&nbsp;µs<br>1.07<br>8.4KB<br>1.92 | 739.9&nbsp;µs<br>**3.60**<br>94.8KB<br>**21.69** | 205.6&nbsp;µs<br>1.00<br>5.8KB<br>1.32 | 437.2&nbsp;µs<br>**2.13**<br>16.3KB<br>**3.73** | 232.1&nbsp;µs<br>1.13<br>9.3KB<br>**2.13** | 296.9&nbsp;µs<br>1.44<br>32.9KB<br>**7.53** |
| GetByKey | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;221.6&nbsp;µs<br>1.00<br>4.4KB<br>1.00 | 🏆&nbsp;219.6&nbsp;µs<br>$\color{#d97706}{0.99}$<br>5.7KB<br>$\color{#dc2626}{1.29}$ | 225.0&nbsp;µs<br>1.02<br>5.2KB<br>1.18 | 240.3&nbsp;µs<br>1.08<br>8.5KB<br>1.91 | 790.8&nbsp;µs<br>**3.57**<br>95.1KB<br>**21.50** | 226.1&nbsp;µs<br>1.02<br>5.8KB<br>1.31 | 486.5&nbsp;µs<br>**2.20**<br>16.7KB<br>**3.77** | 238.8&nbsp;µs<br>1.08<br>9.3KB<br>**2.11** | 317.9&nbsp;µs<br>1.44<br>33.0KB<br>**7.46** |
| GetAllAsync | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.12&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.16&nbsp;ms<br>$\color{#d97706}{1.03}$<br>227KB<br>$\color{#2563eb}{0.94}$ | 1.15&nbsp;ms<br>1.03<br>243KB<br>1.01 | 1.17&nbsp;ms<br>1.05<br>245KB<br>1.01 | 3.36&nbsp;ms<br>**3.00**<br>4503KB<br>**18.61** | 1.20&nbsp;ms<br>1.07<br>447KB<br>1.85 | 1.43&nbsp;ms<br>1.28<br>251KB<br>1.04 | 1.14&nbsp;ms<br>1.02<br>244KB<br>1.01 | 1.45&nbsp;ms<br>1.30<br>259KB<br>1.07 |
| GetAllAsync | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 10.44&nbsp;ms<br>1.00<br>2582KB<br>1.00 | 💾&nbsp;10.21&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2227KB<br>$\color{#65a30d}{0.86}$ | 10.17&nbsp;ms<br>0.97<br>2582KB<br>1.00 | 10.50&nbsp;ms<br>1.01<br>2585KB<br>1.00 | 38.91&nbsp;ms<br>**3.73**<br>47391KB<br>**18.36** | 11.65&nbsp;ms<br>1.12<br>4619KB<br>1.79 | 11.73&nbsp;ms<br>1.12<br>2595KB<br>1.01 | 🏆&nbsp;8.68&nbsp;ms<br>0.83<br>2580KB<br>1.00 | 13.31&nbsp;ms<br>1.28<br>2606KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.11&nbsp;ms<br>1.00<br>242KB<br>1.00 | 💾&nbsp;1.16&nbsp;ms<br>$\color{#d97706}{1.04}$<br>230KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.04<br>243KB<br>1.01 | 1.18&nbsp;ms<br>1.06<br>245KB<br>1.01 | 3.50&nbsp;ms<br>**3.15**<br>4503KB<br>**18.61** | 1.19&nbsp;ms<br>1.07<br>447KB<br>1.85 | 1.45&nbsp;ms<br>1.30<br>251KB<br>1.04 | 1.16&nbsp;ms<br>1.04<br>245KB<br>1.01 | 1.48&nbsp;ms<br>1.33<br>259KB<br>1.07 |
| QueryAll | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 10.35&nbsp;ms<br>1.00<br>2582KB<br>1.00 | 💾&nbsp;10.24&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2229KB<br>$\color{#65a30d}{0.86}$ | 9.97&nbsp;ms<br>0.96<br>2582KB<br>1.00 | 10.67&nbsp;ms<br>1.03<br>2586KB<br>1.00 | 38.27&nbsp;ms<br>**3.70**<br>47391KB<br>**18.35** | 11.49&nbsp;ms<br>1.11<br>4618KB<br>1.79 | 11.75&nbsp;ms<br>1.14<br>2595KB<br>1.00 | 🏆&nbsp;8.59&nbsp;ms<br>0.83<br>2579KB<br>1.00 | 13.48&nbsp;ms<br>1.30<br>2607KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;ADO | 💾&nbsp;4.40&nbsp;ms<br>1.00<br>17.4KB<br>1.00 | 4.29&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>18.0KB<br>$\color{#d97706}{1.04}$ | 3.77&nbsp;ms<br>0.86<br>17.8KB<br>1.02 | 4.09&nbsp;ms<br>0.93<br>17.4KB<br>1.00 | 5.55&nbsp;ms<br>1.26<br>121KB<br>**6.96** | 4.18&nbsp;ms<br>0.95<br>18.7KB<br>1.08 | 4.50&nbsp;ms<br>1.02<br>23.0KB<br>1.32 | 3.78&nbsp;ms<br>0.86<br>27.0KB<br>1.55 | 🏆&nbsp;3.77&nbsp;ms<br>0.86<br>26.0KB<br>1.49 |
| Insert | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 4.10&nbsp;ms<br>1.00<br>16.9KB<br>1.00 | 4.09&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>17.6KB<br>$\color{#d97706}{1.04}$ | 🏆&nbsp;💾&nbsp;4.03&nbsp;ms<br>0.98<br>16.1KB<br>0.95 | 4.19&nbsp;ms<br>1.02<br>17.5KB<br>1.03 | 5.85&nbsp;ms<br>1.43<br>123KB<br>**7.27** | 4.24&nbsp;ms<br>1.04<br>17.4KB<br>1.03 | 4.54&nbsp;ms<br>1.11<br>23.2KB<br>1.37 | 4.16&nbsp;ms<br>1.01<br>28.1KB<br>1.66 | 4.35&nbsp;ms<br>1.06<br>28.4KB<br>1.68 |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;203.8&nbsp;µs<br>1.00<br>5.1KB<br>1.00 | 213.2&nbsp;µs<br>$\color{#d97706}{1.05}$<br>5.9KB<br>$\color{#ea580c}{1.14}$ | 💾&nbsp;215.8&nbsp;µs<br>1.06<br>4.7KB<br>0.92 | 231.1&nbsp;µs<br>1.13<br>7.5KB<br>1.46 | 772.8&nbsp;µs<br>**3.79**<br>93.2KB<br>**18.11** | 212.3&nbsp;µs<br>1.04<br>5.1KB<br>0.99 | 442.7&nbsp;µs<br>**2.17**<br>13.2KB<br>**2.56** | 244.9&nbsp;µs<br>1.20<br>17.5KB<br>**3.40** | 272.6&nbsp;µs<br>1.34<br>17.9KB<br>**3.47** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;214.6&nbsp;µs<br>1.00<br>5.2KB<br>1.00 | 217.1&nbsp;µs<br>$\color{#d97706}{1.01}$<br>5.9KB<br>$\color{#ea580c}{1.13}$ | 💾&nbsp;223.9&nbsp;µs<br>1.04<br>4.7KB<br>0.91 | 237.8&nbsp;µs<br>1.11<br>7.5KB<br>1.45 | 795.5&nbsp;µs<br>**3.71**<br>93.3KB<br>**18.01** | 223.1&nbsp;µs<br>1.04<br>5.2KB<br>0.99 | 473.1&nbsp;µs<br>**2.20**<br>13.2KB<br>**2.56** | 254.9&nbsp;µs<br>1.19<br>17.5KB<br>**3.38** | 279.1&nbsp;µs<br>1.30<br>17.9KB<br>**3.46** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;RepoDb | 🏆&nbsp;11.63&nbsp;ms<br>1.00<br>476KB<br>1.00 | 11.96&nbsp;ms<br>$\color{#d97706}{1.03}$<br>482KB<br>$\color{#d97706}{1.01}$ | 43.98&nbsp;ms<br>**3.78**<br>6940KB<br>**14.58** | 💾&nbsp;11.67&nbsp;ms<br>1.00<br>476KB<br>1.00 | 189.23&nbsp;ms<br>**16.27**<br>20875KB<br>**43.85** | 36.10&nbsp;ms<br>**3.10**<br>6835KB<br>**14.36** | 18.13&nbsp;ms<br>1.56<br>3480KB<br>**7.31** | 34.55&nbsp;ms<br>**2.97**<br>1269KB<br>**2.67** | 17.53&nbsp;ms<br>1.51<br>2465KB<br>**5.18** |
| BulkInsert | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;61.15&nbsp;ms<br>1.00<br>4511KB<br>1.00 | 61.19&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>4516KB<br>$\color{#6b7280}{1.00}$ | 265.59&nbsp;ms<br>**4.34**<br>68038KB<br>**15.08** | 🏆&nbsp;60.83&nbsp;ms<br>0.99<br>4525KB<br>1.00 | 655.95&nbsp;ms<br>**10.73**<br>204283KB<br>**45.29** | 257.12&nbsp;ms<br>**4.20**<br>67999KB<br>**15.08** | 127.31&nbsp;ms<br>**2.08**<br>35662KB<br>**7.91** | 218.44&nbsp;ms<br>**3.57**<br>10402KB<br>**2.31** | 110.00&nbsp;ms<br>1.80<br>24922KB<br>**5.53** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 10.34&nbsp;ms<br>1.00<br>4690KB<br>1.00 | 🏆&nbsp;9.19&nbsp;ms<br>$\color{#65a30d}{0.89}$<br>3743KB<br>$\color{#65a30d}{0.80}$ | 11.83&nbsp;ms<br>1.14<br>6611KB<br>1.41 | 💾&nbsp;274.09&nbsp;ms<br>**26.52**<br>1462KB<br>**0.31** | 130.32&nbsp;ms<br>**12.61**<br>36248KB<br>**7.73** | 11.94&nbsp;ms<br>1.15<br>6609KB<br>1.41 | 10.22&nbsp;ms<br>0.99<br>2222KB<br>**0.47** | 9.95&nbsp;ms<br>0.96<br>4582KB<br>0.98 | 12.29&nbsp;ms<br>1.19<br>2352KB<br>0.50 |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 100.52&nbsp;ms<br>1.00<br>14997KB<br>1.00 | 🏆&nbsp;93.19&nbsp;ms<br>$\color{#2563eb}{0.93}$<br>14029KB<br>$\color{#2563eb}{0.94}$ | 156.23&nbsp;ms<br>1.55<br>66107KB<br>**4.41** | 💾&nbsp;400.18&nbsp;ms<br>**3.98**<br>5387KB<br>**0.36** | 1.39&nbsp;s<br>**13.84**<br>361644KB<br>**24.11** | 158.48&nbsp;ms<br>1.58<br>66121KB<br>**4.41** | 105.28&nbsp;ms<br>1.05<br>23309KB<br>1.55 | 110.24&nbsp;ms<br>1.10<br>45824KB<br>**3.06** | 118.76&nbsp;ms<br>1.18<br>24459KB<br>1.63 |
| BulkDelete | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;PalORM | 12.62&nbsp;ms<br>1.00<br>884KB<br>1.00 | 💾&nbsp;14.68&nbsp;ms<br>$\color{#ea580c}{1.16}$<br>137KB<br>$\color{#16a34a}{0.15}$ | 12.86&nbsp;ms<br>1.02<br>1384KB<br>1.56 | 27.99&nbsp;ms<br>**2.22**<br>19756KB<br>**22.34** | 24.56&nbsp;ms<br>1.95<br>3790KB<br>**4.29** | 12.76&nbsp;ms<br>1.01<br>1381KB<br>1.56 | 18.76&nbsp;ms<br>1.49<br>612KB<br>0.69 | 12.27&nbsp;ms<br>0.97<br>284KB<br>**0.32** | 🏆&nbsp;11.40&nbsp;ms<br>0.90<br>372KB<br>**0.42** |
| BulkDelete | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;75.14&nbsp;ms<br>1.00<br>8644KB<br>1.00 | 💾&nbsp;80.77&nbsp;ms<br>$\color{#d97706}{1.07}$<br>1250KB<br>$\color{#16a34a}{0.14}$ | 78.72&nbsp;ms<br>1.05<br>13569KB<br>1.57 | 240.32&nbsp;ms<br>**3.20**<br>199895KB<br>**23.13** | 248.98&nbsp;ms<br>**3.31**<br>37856KB<br>**4.38** | 78.23&nbsp;ms<br>1.04<br>13563KB<br>1.57 | 185.75&nbsp;ms<br>**2.47**<br>6079KB<br>0.70 | 78.99&nbsp;ms<br>1.05<br>2772KB<br>**0.32** | 172.36&nbsp;ms<br>**2.29**<br>4417KB<br>0.51 |
| UpsertBatch | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 8.30&nbsp;ms<br>1.00<br>2966KB<br>1.00 | 🏆&nbsp;8.13&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>2504KB<br>$\color{#65a30d}{0.84}$ | 10.71&nbsp;ms<br>1.29<br>6778KB<br>**2.29** | 💾&nbsp;155.93&nbsp;ms<br>**18.78**<br>902KB<br>**0.30** | 16.11&nbsp;ms<br>1.94<br>10424KB<br>**3.51** | 10.99&nbsp;ms<br>1.32<br>6778KB<br>**2.29** | 9.53&nbsp;ms<br>1.15<br>2631KB<br>0.89 | 9.28&nbsp;ms<br>1.12<br>4751KB<br>1.60 | 334.10&nbsp;ms<br>**40.23**<br>225051KB<br>**75.88** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;RepoDb | 🏆&nbsp;80.74&nbsp;ms<br>1.00<br>13173KB<br>1.00 | 87.43&nbsp;ms<br>$\color{#d97706}{1.08}$<br>12735KB<br>$\color{#2563eb}{0.97}$ | 153.20&nbsp;ms<br>1.90<br>67766KB<br>**5.14** | 💾&nbsp;400.95&nbsp;ms<br>**4.97**<br>5401KB<br>**0.41** | 197.24&nbsp;ms<br>**2.44**<br>105904KB<br>**8.04** | 152.34&nbsp;ms<br>1.89<br>67755KB<br>**5.14** | 143.95&nbsp;ms<br>1.78<br>27227KB<br>**2.07** | 111.61&nbsp;ms<br>1.38<br>47509KB<br>**3.61** | 3.38&nbsp;s<br>**41.85**<br>2362.0MB<br>**183.60** |
| KeysetPage | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;273.0&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 278.1&nbsp;µs<br>$\color{#d97706}{1.02}$<br>20.7KB<br>$\color{#ea580c}{1.23}$ | 🏆&nbsp;258.9&nbsp;µs<br>0.95<br>17.8KB<br>1.06 | 282.9&nbsp;µs<br>1.04<br>22.5KB<br>1.33 | 874.1&nbsp;µs<br>**3.20**<br>318KB<br>**18.89** | 267.9&nbsp;µs<br>0.98<br>28.5KB<br>1.69 | 490.4&nbsp;µs<br>1.80<br>30.5KB<br>1.81 | 297.1&nbsp;µs<br>1.09<br>22.7KB<br>1.34 | 377.1&nbsp;µs<br>1.38<br>50.4KB<br>**2.99** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;272.2&nbsp;µs<br>1.00<br>16.8KB<br>1.00 | 312.7&nbsp;µs<br>$\color{#ea580c}{1.15}$<br>20.8KB<br>$\color{#ea580c}{1.23}$ | 330.9&nbsp;µs<br>1.22<br>18.0KB<br>1.07 | 331.1&nbsp;µs<br>1.22<br>22.6KB<br>1.34 | 994.1&nbsp;µs<br>**3.65**<br>318KB<br>**18.91** | 283.9&nbsp;µs<br>1.04<br>28.5KB<br>1.69 | 571.4&nbsp;µs<br>**2.10**<br>30.9KB<br>1.83 | 348.4&nbsp;µs<br>1.28<br>22.8KB<br>1.36 | 420.6&nbsp;µs<br>1.54<br>50.6KB<br>**3.00** |
| WhereIn | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;344.0&nbsp;µs<br>1.00<br>58.0KB<br>1.00 | 💾&nbsp;362.2&nbsp;µs<br>$\color{#d97706}{1.05}$<br>18.6KB<br>$\color{#16a34a}{0.32}$ | 393.6&nbsp;µs<br>1.14<br>90.5KB<br>1.56 | 489.8&nbsp;µs<br>1.42<br>102KB<br>1.76 | 1.23&nbsp;ms<br>**3.56**<br>491KB<br>**8.46** | 397.6&nbsp;µs<br>1.16<br>91.0KB<br>1.57 | 580.0&nbsp;µs<br>1.69<br>47.9KB<br>0.82 | 397.4&nbsp;µs<br>1.16<br>36.4KB<br>0.63 | 526.0&nbsp;µs<br>1.53<br>96.8KB<br>1.67 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 418.2&nbsp;µs<br>1.00<br>58.3KB<br>1.00 | 🏆&nbsp;💾&nbsp;379.3&nbsp;µs<br>$\color{#2563eb}{0.91}$<br>18.8KB<br>$\color{#16a34a}{0.32}$ | 404.9&nbsp;µs<br>0.97<br>90.5KB<br>1.55 | 513.4&nbsp;µs<br>1.23<br>102KB<br>1.75 | 1.29&nbsp;ms<br>**3.09**<br>506KB<br>**8.68** | 447.2&nbsp;µs<br>1.07<br>91.1KB<br>1.56 | 621.9&nbsp;µs<br>1.49<br>51.4KB<br>0.88 | 422.8&nbsp;µs<br>1.01<br>37.1KB<br>0.64 | 571.5&nbsp;µs<br>1.37<br>98.8KB<br>1.70 |
| Count | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;568.8&nbsp;µs<br>1.00<br>4.0KB<br>1.00 | 571.2&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>5.9KB<br>$\color{#dc2626}{1.47}$ | 🏆&nbsp;559.8&nbsp;µs<br>0.98<br>4.2KB<br>1.05 | 562.9&nbsp;µs<br>0.99<br>4.6KB<br>1.16 | 1.09&nbsp;ms<br>1.91<br>81.8KB<br>**20.42** | 572.0&nbsp;µs<br>1.01<br>4.1KB<br>1.03 | 776.2&nbsp;µs<br>1.36<br>12.2KB<br>**3.05** | 586.1&nbsp;µs<br>1.03<br>4.2KB<br>1.04 | 600.2&nbsp;µs<br>1.06<br>28.1KB<br>**7.03** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;ADO | 💾&nbsp;789.9&nbsp;µs<br>1.00<br>4.6KB<br>1.00 | 837.5&nbsp;µs<br>$\color{#d97706}{1.06}$<br>6.6KB<br>$\color{#dc2626}{1.44}$ | 834.8&nbsp;µs<br>1.06<br>5.0KB<br>1.09 | 811.8&nbsp;µs<br>1.03<br>5.4KB<br>1.16 | 1.32&nbsp;ms<br>1.67<br>82.4KB<br>**17.87** | 789.3&nbsp;µs<br>1.00<br>4.8KB<br>1.03 | 1.08&nbsp;ms<br>1.37<br>13.1KB<br>**2.85** | 🏆&nbsp;789.1&nbsp;µs<br>1.00<br>4.7KB<br>1.02 | 903.9&nbsp;µs<br>1.14<br>29.0KB<br>**6.29** |

#### PostgreSQL (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 229.9&nbsp;µs<br>1.00<br>2.9KB<br>1.00 | 213.3&nbsp;µs<br>$\color{#2563eb}{0.93}$<br>4.1KB<br>$\color{#dc2626}{1.44}$ | 🏆&nbsp;💾&nbsp;211.3&nbsp;µs<br>0.92<br>2.5KB<br>0.89 | 229.7&nbsp;µs<br>1.00<br>5.7KB<br>1.98 | 344.3&nbsp;µs<br>1.50<br>43.9KB<br>**15.29** | 225.0&nbsp;µs<br>0.98<br>3.2KB<br>1.10 | 305.1&nbsp;µs<br>1.33<br>11.7KB<br>**4.09** | 246.2&nbsp;µs<br>1.07<br>7.9KB<br>**2.76** | 332.9&nbsp;µs<br>1.45<br>31.4KB<br>**10.94** |
| GetByKey | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 214.9&nbsp;µs<br>1.00<br>2.8KB<br>1.00 | 220.8&nbsp;µs<br>$\color{#d97706}{1.03}$<br>4.2KB<br>$\color{#dc2626}{1.47}$ | 🏆&nbsp;💾&nbsp;214.4&nbsp;µs<br>1.00<br>2.6KB<br>0.90 | 230.0&nbsp;µs<br>1.07<br>5.7KB<br>**2.01** | 348.8&nbsp;µs<br>1.62<br>43.9KB<br>**15.50** | 223.8&nbsp;µs<br>1.04<br>3.1KB<br>1.11 | 297.9&nbsp;µs<br>1.39<br>11.7KB<br>**4.15** | 249.4&nbsp;µs<br>1.16<br>7.9KB<br>**2.80** | 328.4&nbsp;µs<br>1.53<br>31.4KB<br>**11.09** |
| GetAllAsync | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 726.0&nbsp;µs<br>1.00<br>240KB<br>1.00 | 💾&nbsp;740.1&nbsp;µs<br>$\color{#d97706}{1.02}$<br>225KB<br>$\color{#2563eb}{0.94}$ | 🏆&nbsp;715.4&nbsp;µs<br>0.99<br>239KB<br>1.00 | 734.8&nbsp;µs<br>1.01<br>241KB<br>1.01 | 961.4&nbsp;µs<br>1.32<br>652KB<br>**2.72** | 770.6&nbsp;µs<br>1.06<br>442KB<br>1.85 | 819.1&nbsp;µs<br>1.13<br>245KB<br>1.02 | 796.9&nbsp;µs<br>1.10<br>242KB<br>1.01 | 950.4&nbsp;µs<br>1.31<br>255KB<br>1.06 |
| GetAllAsync | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 5.73&nbsp;ms<br>1.00<br>2570KB<br>1.00 | 💾&nbsp;5.70&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2220KB<br>$\color{#65a30d}{0.86}$ | 5.71&nbsp;ms<br>1.00<br>2564KB<br>1.00 | 🏆&nbsp;5.58&nbsp;ms<br>0.97<br>2570KB<br>1.00 | 7.54&nbsp;ms<br>1.31<br>6358KB<br>**2.47** | 5.87&nbsp;ms<br>1.02<br>4597KB<br>1.79 | 5.81&nbsp;ms<br>1.01<br>2570KB<br>1.00 | 6.14&nbsp;ms<br>1.07<br>2567KB<br>1.00 | 7.40&nbsp;ms<br>1.29<br>2582KB<br>1.00 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;699.1&nbsp;µs<br>1.00<br>240KB<br>1.00 | 💾&nbsp;755.7&nbsp;µs<br>$\color{#d97706}{1.08}$<br>228KB<br>$\color{#2563eb}{0.95}$ | 752.6&nbsp;µs<br>1.08<br>239KB<br>1.00 | 747.2&nbsp;µs<br>1.07<br>241KB<br>1.01 | 947.1&nbsp;µs<br>1.35<br>652KB<br>**2.72** | 727.4&nbsp;µs<br>1.04<br>442KB<br>1.85 | 794.7&nbsp;µs<br>1.14<br>245KB<br>1.02 | 754.6&nbsp;µs<br>1.08<br>241KB<br>1.01 | 914.5&nbsp;µs<br>1.31<br>254KB<br>1.06 |
| QueryAll | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 5.67&nbsp;ms<br>1.00<br>2570KB<br>1.00 | 💾&nbsp;5.67&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>2218KB<br>$\color{#65a30d}{0.86}$ | 🏆&nbsp;5.53&nbsp;ms<br>0.98<br>2563KB<br>1.00 | 5.84&nbsp;ms<br>1.03<br>2571KB<br>1.00 | 7.47&nbsp;ms<br>1.32<br>6357KB<br>**2.47** | 6.13&nbsp;ms<br>1.08<br>4597KB<br>1.79 | 5.75&nbsp;ms<br>1.01<br>2570KB<br>1.00 | 5.88&nbsp;ms<br>1.04<br>2566KB<br>1.00 | 7.28&nbsp;ms<br>1.28<br>2582KB<br>1.00 |
| Insert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.41&nbsp;ms<br>1.00<br>7.4KB<br>1.00 | 1.35&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>7.8KB<br>$\color{#d97706}{1.06}$ | 🏆&nbsp;💾&nbsp;1.32&nbsp;ms<br>0.94<br>6.4KB<br>0.87 | 1.44&nbsp;ms<br>1.02<br>7.7KB<br>1.04 | 1.54&nbsp;ms<br>1.09<br>51.9KB<br>**7.05** | 1.42&nbsp;ms<br>1.01<br>7.1KB<br>0.97 | 1.39&nbsp;ms<br>0.99<br>10.5KB<br>1.43 | 1.41&nbsp;ms<br>1.00<br>18.7KB<br>**2.54** | 1.48&nbsp;ms<br>1.05<br>18.6KB<br>**2.53** |
| Insert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 1.42&nbsp;ms<br>1.00<br>7.5KB<br>1.00 | 🏆&nbsp;1.37&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>7.9KB<br>$\color{#d97706}{1.05}$ | 💾&nbsp;1.38&nbsp;ms<br>0.97<br>6.4KB<br>0.86 | 1.43&nbsp;ms<br>1.01<br>7.6KB<br>1.02 | 1.52&nbsp;ms<br>1.07<br>51.8KB<br>**6.92** | 1.37&nbsp;ms<br>0.97<br>7.0KB<br>0.94 | 1.43&nbsp;ms<br>1.01<br>10.6KB<br>1.42 | 1.43&nbsp;ms<br>1.01<br>18.7KB<br>**2.50** | 1.47&nbsp;ms<br>1.04<br>18.6KB<br>**2.48** |
| Update | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;Dapper.AOT | 1.48&nbsp;ms<br>1.00<br>7.5KB<br>1.00 | 1.46&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>8.0KB<br>$\color{#d97706}{1.07}$ | 💾&nbsp;1.45&nbsp;ms<br>0.98<br>6.5KB<br>0.87 | 1.45&nbsp;ms<br>0.98<br>9.3KB<br>1.24 | 1.52&nbsp;ms<br>1.03<br>51.8KB<br>**6.91** | 🏆&nbsp;1.41&nbsp;ms<br>0.95<br>6.8KB<br>0.91 | 1.54&nbsp;ms<br>1.04<br>12.8KB<br>1.71 | 1.47&nbsp;ms<br>0.99<br>18.5KB<br>**2.46** | 1.46&nbsp;ms<br>0.99<br>21.0KB<br>**2.81** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.38&nbsp;ms<br>1.00<br>7.2KB<br>1.00 | 1.46&nbsp;ms<br>$\color{#d97706}{1.06}$<br>8.0KB<br>$\color{#ea580c}{1.11}$ | 💾&nbsp;1.46&nbsp;ms<br>1.06<br>6.6KB<br>0.92 | 1.40&nbsp;ms<br>1.01<br>9.3KB<br>1.29 | 1.59&nbsp;ms<br>1.15<br>52.1KB<br>**7.24** | 1.43&nbsp;ms<br>1.03<br>6.9KB<br>0.96 | 1.51&nbsp;ms<br>1.10<br>13.0KB<br>1.80 | 1.45&nbsp;ms<br>1.05<br>18.5KB<br>**2.57** | 1.50&nbsp;ms<br>1.09<br>21.1KB<br>**2.94** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;5.08&nbsp;ms<br>1.00<br>339KB<br>1.00 | 5.39&nbsp;ms<br>$\color{#d97706}{1.06}$<br>342KB<br>$\color{#d97706}{1.01}$ | 17.76&nbsp;ms<br>**3.50**<br>6849KB<br>**20.21** | 6.15&nbsp;ms<br>1.21<br>845KB<br>**2.49** | 48.43&nbsp;ms<br>**9.53**<br>16233KB<br>**47.89** | 17.93&nbsp;ms<br>**3.53**<br>6851KB<br>**20.21** | 15.75&nbsp;ms<br>**3.10**<br>4116KB<br>**12.14** | 12.62&nbsp;ms<br>**2.48**<br>1171KB<br>**3.45** | 29.18&nbsp;ms<br>**5.74**<br>7703KB<br>**22.73** |
| BulkInsert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 118.82&nbsp;ms<br>1.00<br>3449KB<br>1.00 | 🏆&nbsp;💾&nbsp;23.09&nbsp;ms<br>$\color{#16a34a}{0.19}$<br>3344KB<br>$\color{#2563eb}{0.97}$ | 211.31&nbsp;ms<br>1.78<br>68470KB<br>**19.85** | 29.09&nbsp;ms<br>**0.24**<br>8205KB<br>**2.38** | 470.23&nbsp;ms<br>**3.96**<br>156864KB<br>**45.48** | 210.66&nbsp;ms<br>1.77<br>68647KB<br>**19.90** | 132.46&nbsp;ms<br>1.11<br>42214KB<br>**12.24** | 132.03&nbsp;ms<br>1.11<br>10268KB<br>**2.98** | 309.03&nbsp;ms<br>**2.60**<br>78261KB<br>**22.69** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;5.93&nbsp;ms<br>1.00<br>420KB<br>1.00 | 🏆&nbsp;5.77&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>423KB<br>$\color{#d97706}{1.01}$ | 17.58&nbsp;ms<br>**2.96**<br>6690KB<br>**15.93** | 56.94&nbsp;ms<br>**9.60**<br>3880KB<br>**9.24** | 65.86&nbsp;ms<br>**11.11**<br>16425KB<br>**39.11** | 17.71&nbsp;ms<br>**2.99**<br>6690KB<br>**15.93** | 15.82&nbsp;ms<br>**2.67**<br>2860KB<br>**6.81** | 18.24&nbsp;ms<br>**3.08**<br>5289KB<br>**12.59** | 41.99&nbsp;ms<br>**7.08**<br>12390KB<br>**29.50** |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 174.03&nbsp;ms<br>1.00<br>4411KB<br>1.00 | 🏆&nbsp;💾&nbsp;166.49&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>4373KB<br>$\color{#d97706}{0.99}$ | 334.24&nbsp;ms<br>1.92<br>67145KB<br>**15.22** | 657.32&nbsp;ms<br>**3.78**<br>38979KB<br>**8.84** | 695.72&nbsp;ms<br>**4.00**<br>158954KB<br>**36.03** | 329.08&nbsp;ms<br>1.89<br>67158KB<br>**15.22** | 246.16&nbsp;ms<br>1.41<br>29967KB<br>**6.79** | 290.25&nbsp;ms<br>1.67<br>53330KB<br>**12.09** | 541.73&nbsp;ms<br>**3.11**<br>126787KB<br>**28.74** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 4.03&nbsp;ms<br>1.00<br>785KB<br>1.00 | 🏆&nbsp;💾&nbsp;2.54&nbsp;ms<br>$\color{#16a34a}{0.63}$<br>89.9KB<br>$\color{#16a34a}{0.11}$ | 4.24&nbsp;ms<br>1.05<br>1339KB<br>1.70 | 20.58&nbsp;ms<br>**5.10**<br>19625KB<br>**24.99** | 4.23&nbsp;ms<br>1.05<br>177KB<br>**0.23** | 4.26&nbsp;ms<br>1.06<br>1339KB<br>1.70 | 5.84&nbsp;ms<br>1.45<br>570KB<br>0.73 | 4.86&nbsp;ms<br>1.20<br>258KB<br>**0.33** | 4.04&nbsp;ms<br>1.00<br>346KB<br>**0.44** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 27.47&nbsp;ms<br>1.00<br>7797KB<br>1.00 | 🏆&nbsp;💾&nbsp;12.36&nbsp;ms<br>$\color{#16a34a}{0.45}$<br>819KB<br>$\color{#16a34a}{0.10}$ | 33.57&nbsp;ms<br>1.22<br>13347KB<br>1.71 | 194.55&nbsp;ms<br>**7.08**<br>198510KB<br>**25.46** | 42.66&nbsp;ms<br>1.55<br>1757KB<br>**0.23** | 29.29&nbsp;ms<br>1.07<br>13341KB<br>1.71 | 65.41&nbsp;ms<br>**2.38**<br>6103KB<br>0.78 | 36.37&nbsp;ms<br>1.32<br>2637KB<br>**0.34** | 29.53&nbsp;ms<br>1.08<br>4450KB<br>0.57 |
| UpsertBatch | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 17.82&nbsp;ms<br>1.00<br>2784KB<br>1.00 | 💾&nbsp;9.11&nbsp;ms<br>$\color{#16a34a}{0.51}$<br>434KB<br>$\color{#16a34a}{0.16}$ | 22.20&nbsp;ms<br>1.25<br>6866KB<br>**2.47** | 28.86&nbsp;ms<br>1.62<br>5918KB<br>**2.13** | 🏆&nbsp;3.31&nbsp;ms<br>**0.19**<br>3041KB<br>1.09 | 23.34&nbsp;ms<br>1.31<br>6867KB<br>**2.47** | 19.70&nbsp;ms<br>1.11<br>2883KB<br>1.04 | 20.07&nbsp;ms<br>1.13<br>5303KB<br>1.90 | 347.18&nbsp;ms<br>**19.49**<br>225020KB<br>**80.82** |
| UpsertBatch | 20,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 160.10&nbsp;ms<br>1.00<br>11888KB<br>1.00 | 💾&nbsp;105.50&nbsp;ms<br>$\color{#16a34a}{0.66}$<br>4279KB<br>$\color{#16a34a}{0.36}$ | 238.48&nbsp;ms<br>1.49<br>68567KB<br>**5.77** | 266.94&nbsp;ms<br>1.67<br>58771KB<br>**4.94** | 🏆&nbsp;52.96&nbsp;ms<br>**0.33**<br>29752KB<br>**2.50** | 254.12&nbsp;ms<br>1.59<br>68590KB<br>**5.77** | 171.94&nbsp;ms<br>1.07<br>29853KB<br>**2.51** | 205.74&nbsp;ms<br>1.29<br>53188KB<br>**4.47** | 3.56&nbsp;s<br>**22.22**<br>2363.4MB<br>**203.58** |
| KeysetPage | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 295.2&nbsp;µs<br>1.00<br>15.4KB<br>1.00 | 285.7&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>19.3KB<br>$\color{#ea580c}{1.25}$ | 🏆&nbsp;💾&nbsp;269.5&nbsp;µs<br>0.91<br>15.3KB<br>1.00 | 295.6&nbsp;µs<br>1.00<br>19.8KB<br>1.29 | 429.6&nbsp;µs<br>1.45<br>78.5KB<br>**5.10** | 295.2&nbsp;µs<br>1.00<br>26.0KB<br>1.69 | 377.9&nbsp;µs<br>1.28<br>26.1KB<br>1.69 | 307.8&nbsp;µs<br>1.04<br>21.3KB<br>1.38 | 407.4&nbsp;µs<br>1.38<br>49.0KB<br>**3.18** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;250.8&nbsp;µs<br>1.00<br>15.3KB<br>1.00 | 270.3&nbsp;µs<br>$\color{#d97706}{1.08}$<br>19.3KB<br>$\color{#ea580c}{1.26}$ | 261.3&nbsp;µs<br>1.04<br>15.3KB<br>1.00 | 273.9&nbsp;µs<br>1.09<br>19.7KB<br>1.29 | 422.9&nbsp;µs<br>1.69<br>78.5KB<br>**5.14** | 269.8&nbsp;µs<br>1.08<br>25.9KB<br>1.70 | 372.1&nbsp;µs<br>1.48<br>26.0KB<br>1.71 | 303.1&nbsp;µs<br>1.21<br>21.3KB<br>1.40 | 402.4&nbsp;µs<br>1.60<br>49.0KB<br>**3.21** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 387.2&nbsp;µs<br>1.00<br>52.7KB<br>1.00 | 🏆&nbsp;💾&nbsp;330.9&nbsp;µs<br>$\color{#65a30d}{0.85}$<br>16.1KB<br>$\color{#16a34a}{0.30}$ | 412.4&nbsp;µs<br>1.06<br>87.1KB<br>1.65 | 506.5&nbsp;µs<br>1.31<br>94.7KB<br>1.80 | 470.6&nbsp;µs<br>1.22<br>76.9KB<br>1.46 | 405.6&nbsp;µs<br>1.05<br>87.6KB<br>1.66 | 525.5&nbsp;µs<br>1.36<br>43.5KB<br>0.82 | 478.9&nbsp;µs<br>1.24<br>35.6KB<br>0.67 | 606.6&nbsp;µs<br>1.57<br>94.9KB<br>1.80 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 420.5&nbsp;µs<br>1.00<br>52.8KB<br>1.00 | 🏆&nbsp;💾&nbsp;339.0&nbsp;µs<br>$\color{#65a30d}{0.81}$<br>16.1KB<br>$\color{#16a34a}{0.30}$ | 423.5&nbsp;µs<br>1.01<br>87.1KB<br>1.65 | 532.5&nbsp;µs<br>1.27<br>94.7KB<br>1.79 | 493.1&nbsp;µs<br>1.17<br>77.0KB<br>1.46 | 424.9&nbsp;µs<br>1.01<br>87.6KB<br>1.66 | 523.0&nbsp;µs<br>1.24<br>46.9KB<br>0.89 | 493.6&nbsp;µs<br>1.17<br>36.2KB<br>0.69 | 626.5&nbsp;µs<br>1.49<br>96.9KB<br>1.83 |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;258.1&nbsp;µs<br>1.00<br>1.7KB<br>1.00 | 296.6&nbsp;µs<br>$\color{#ea580c}{1.15}$<br>3.6KB<br>$\color{#dc2626}{2.07}$ | 260.1&nbsp;µs<br>1.01<br>1.9KB<br>1.10 | 289.8&nbsp;µs<br>1.12<br>2.6KB<br>1.53 | 380.2&nbsp;µs<br>1.47<br>41.0KB<br>**23.68** | 266.6&nbsp;µs<br>1.03<br>1.9KB<br>1.09 | 510.1&nbsp;µs<br>1.98<br>7.8KB<br>**4.54** | 277.9&nbsp;µs<br>1.08<br>2.7KB<br>1.55 | 347.4&nbsp;µs<br>1.35<br>26.4KB<br>**15.23** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;ADO | 💾&nbsp;740.3&nbsp;µs<br>1.00<br>3.1KB<br>1.00 | 724.9&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>4.8KB<br>$\color{#dc2626}{1.54}$ | 720.5&nbsp;µs<br>0.97<br>3.2KB<br>1.03 | 718.9&nbsp;µs<br>0.97<br>3.8KB<br>1.23 | 829.1&nbsp;µs<br>1.12<br>42.2KB<br>**13.57** | 723.0&nbsp;µs<br>0.98<br>3.2KB<br>1.02 | 818.0&nbsp;µs<br>1.10<br>8.8KB<br>**2.82** | 🏆&nbsp;713.8&nbsp;µs<br>0.96<br>3.9KB<br>1.26 | 835.0&nbsp;µs<br>1.13<br>27.7KB<br>**8.91** |

### Transaction comparison (2000 tier only)

#### SQLite

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;20.0&nbsp;µs<br>1.00<br>4.0KB<br>1.00 | 20.7&nbsp;µs<br>$\color{#d97706}{1.03}$<br>4.5KB<br>$\color{#ea580c}{1.13}$ | 20.1&nbsp;µs<br>1.00<br>4.1KB<br>1.01 | 23.2&nbsp;µs<br>1.16<br>4.2KB<br>1.05 | 128.7&nbsp;µs<br>**6.43**<br>59.5KB<br>**14.79** | 21.1&nbsp;µs<br>1.06<br>4.7KB<br>1.18 | 35.1&nbsp;µs<br>1.76<br>7.1KB<br>1.76 | 25.4&nbsp;µs<br>1.27<br>15.2KB<br>**3.78** | 89.7&nbsp;µs<br>**4.49**<br>13.7KB<br>**3.41** |
| TxHundredInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;191.8&nbsp;µs<br>1.00<br>137KB<br>1.00 | 💾&nbsp;198.5&nbsp;µs<br>$\color{#d97706}{1.04}$<br>93.2KB<br>$\color{#16a34a}{0.68}$ | 457.6&nbsp;µs<br>**2.39**<br>280KB<br>**2.05** | 597.0&nbsp;µs<br>**3.11**<br>297KB<br>**2.17** | 939.3&nbsp;µs<br>**4.90**<br>936KB<br>**6.84** | 257.3&nbsp;µs<br>1.34<br>220KB<br>1.61 | 1.58&nbsp;ms<br>**8.26**<br>550KB<br>**4.02** | 757.7&nbsp;µs<br>**3.95**<br>1361KB<br>**9.95** | 3.80&nbsp;ms<br>**19.81**<br>1215KB<br>**8.89** |
| TxBulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 2.69&nbsp;ms<br>1.00<br>1758KB<br>1.00 | 🏆&nbsp;2.65&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>1759KB<br>$\color{#6b7280}{1.00}$ | 4.41&nbsp;ms<br>1.64<br>4353KB<br>**2.48** | 17.53&nbsp;ms<br>**6.52**<br>2707KB<br>1.54 | 20.21&nbsp;ms<br>**7.52**<br>17772KB<br>**10.11** | 4.49&nbsp;ms<br>1.67<br>4354KB<br>**2.48** | 8.20&nbsp;ms<br>**3.05**<br>3734KB<br>**2.12** | 💾&nbsp;2.97&nbsp;ms<br>1.11<br>1285KB<br>0.73 | 7.51&nbsp;ms<br>**2.79**<br>5626KB<br>**3.20** |
| TxRollback | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;591.0&nbsp;µs<br>1.00<br>435KB<br>1.00 | 749.5&nbsp;µs<br>$\color{#ea580c}{1.27}$<br>438KB<br>$\color{#d97706}{1.01}$ | 2.24&nbsp;ms<br>**3.79**<br>1410KB<br>**3.24** | 2.81&nbsp;ms<br>**4.75**<br>2010KB<br>**4.62** | 5.62&nbsp;ms<br>**9.51**<br>4628KB<br>**10.65** | 2.27&nbsp;ms<br>**3.84**<br>1625KB<br>**3.74** | 8.19&nbsp;ms<br>**13.86**<br>3592KB<br>**8.26** | 3.73&nbsp;ms<br>**6.32**<br>6606KB<br>**15.20** | 21.96&nbsp;ms<br>**37.16**<br>7385KB<br>**16.99** |
| EnumInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;135.4&nbsp;µs<br>1.00<br>59.1KB<br>1.00 | 159.7&nbsp;µs<br>$\color{#ea580c}{1.18}$<br>59.6KB<br>$\color{#d97706}{1.01}$ | 341.1&nbsp;µs<br>**2.52**<br>190KB<br>**3.21** | 502.5&nbsp;µs<br>**3.71**<br>233KB<br>**3.95** | 766.7&nbsp;µs<br>**5.66**<br>764KB<br>**12.92** | 366.6&nbsp;µs<br>**2.71**<br>223KB<br>**3.77** | 1.30&nbsp;ms<br>**9.63**<br>503KB<br>**8.51** | 571.9&nbsp;µs<br>**4.22**<br>1053KB<br>**17.82** | 3.10&nbsp;ms<br>**22.89**<br>953KB<br>**16.13** |

#### MySQL

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;Dapper.AOT | 4.43&nbsp;ms<br>1.00<br>20.8KB<br>1.00 | 4.40&nbsp;ms<br>$\color{#d97706}{0.99}$<br>22.2KB<br>$\color{#d97706}{1.07}$ | 💾&nbsp;4.40&nbsp;ms<br>0.99<br>20.2KB<br>0.97 | 🏆&nbsp;4.28&nbsp;ms<br>0.97<br>21.5KB<br>1.04 | 5.75&nbsp;ms<br>1.30<br>134KB<br>**6.47** | 4.29&nbsp;ms<br>0.97<br>20.5KB<br>0.99 | 4.53&nbsp;ms<br>1.02<br>26.6KB<br>1.28 | 4.50&nbsp;ms<br>1.02<br>32.5KB<br>1.56 | 4.56&nbsp;ms<br>1.03<br>32.7KB<br>1.58 |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 27.18&nbsp;ms<br>1.00<br>352KB<br>1.00 | 💾&nbsp;26.96&nbsp;ms<br>$\color{#d97706}{0.99}$<br>330KB<br>$\color{#2563eb}{0.94}$ | 27.83&nbsp;ms<br>1.02<br>470KB<br>1.33 | 28.99&nbsp;ms<br>1.07<br>617KB<br>1.75 | 🏆&nbsp;10.44&nbsp;ms<br>**0.38**<br>1135KB<br>**3.22** | 27.97&nbsp;ms<br>1.03<br>363KB<br>1.03 | 30.69&nbsp;ms<br>1.13<br>812KB<br>**2.31** | 30.92&nbsp;ms<br>1.14<br>1608KB<br>**4.56** | 32.13&nbsp;ms<br>1.18<br>1515KB<br>**4.30** |
| TxBulkInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;RepoDb | 11.59&nbsp;ms<br>1.00<br>480KB<br>1.00 | 11.29&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>490KB<br>$\color{#d97706}{1.02}$ | 20.73&nbsp;ms<br>1.79<br>6811KB<br>**14.18** | 🏆&nbsp;💾&nbsp;11.26&nbsp;ms<br>0.97<br>478KB<br>0.99 | 92.26&nbsp;ms<br>**7.96**<br>20621KB<br>**42.94** | 18.27&nbsp;ms<br>1.58<br>6805KB<br>**14.17** | 20.21&nbsp;ms<br>1.74<br>3669KB<br>**7.64** | 14.22&nbsp;ms<br>1.23<br>1187KB<br>**2.47** | 35.85&nbsp;ms<br>**3.09**<br>7057KB<br>**14.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;106.07&nbsp;ms<br>1.00<br>1313KB<br>1.00 | 100.08&nbsp;ms<br>$\color{#2563eb}{0.94}$<br>1607KB<br>$\color{#ea580c}{1.22}$ | 109.30&nbsp;ms<br>1.03<br>2270KB<br>1.73 | 119.16&nbsp;ms<br>1.12<br>3691KB<br>**2.81** | 🏆&nbsp;36.18&nbsp;ms<br>**0.34**<br>9093KB<br>**6.92** | 110.94&nbsp;ms<br>1.05<br>2495KB<br>1.90 | 128.96&nbsp;ms<br>1.22<br>4987KB<br>**3.80** | 121.01&nbsp;ms<br>1.14<br>8664KB<br>**6.60** | 141.22&nbsp;ms<br>1.33<br>8853KB<br>**6.74** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;26.07&nbsp;ms<br>1.00<br>263KB<br>1.00 | 27.03&nbsp;ms<br>$\color{#d97706}{1.04}$<br>312KB<br>$\color{#ea580c}{1.18}$ | 28.21&nbsp;ms<br>1.08<br>405KB<br>1.54 | 27.95&nbsp;ms<br>1.07<br>525KB<br>1.99 | 🏆&nbsp;9.36&nbsp;ms<br>**0.36**<br>848KB<br>**3.22** | 26.80&nbsp;ms<br>1.03<br>426KB<br>1.62 | 30.19&nbsp;ms<br>1.16<br>765KB<br>**2.91** | 31.07&nbsp;ms<br>1.19<br>1347KB<br>**5.11** | 33.77&nbsp;ms<br>1.30<br>1230KB<br>**4.67** |

#### PostgreSQL

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.53&nbsp;ms<br>1.00<br>8.3KB<br>1.00 | 1.56&nbsp;ms<br>$\color{#d97706}{1.02}$<br>9.6KB<br>$\color{#ea580c}{1.16}$ | 💾&nbsp;1.55&nbsp;ms<br>1.02<br>7.4KB<br>0.90 | 1.60&nbsp;ms<br>1.05<br>8.6KB<br>1.04 | 2.03&nbsp;ms<br>1.33<br>57.1KB<br>**6.91** | 1.54&nbsp;ms<br>1.01<br>7.9KB<br>0.96 | 1.62&nbsp;ms<br>1.06<br>11.8KB<br>1.43 | 1.58&nbsp;ms<br>1.03<br>20.4KB<br>**2.47** | 1.64&nbsp;ms<br>1.07<br>19.7KB<br>**2.38** |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 24.37&nbsp;ms<br>1.00<br>316KB<br>1.00 | 💾&nbsp;23.54&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>240KB<br>$\color{#65a30d}{0.76}$ | 22.93&nbsp;ms<br>0.94<br>315KB<br>1.00 | 25.48&nbsp;ms<br>1.05<br>434KB<br>1.37 | 🏆&nbsp;3.81&nbsp;ms<br>**0.16**<br>879KB<br>**2.78** | 23.29&nbsp;ms<br>0.96<br>282KB<br>0.89 | 26.58&nbsp;ms<br>1.09<br>687KB<br>**2.18** | 26.08&nbsp;ms<br>1.07<br>1537KB<br>**4.87** | 29.58&nbsp;ms<br>1.21<br>1522KB<br>**4.82** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;5.19&nbsp;ms<br>1.00<br>340KB<br>1.00 | 5.26&nbsp;ms<br>$\color{#d97706}{1.01}$<br>341KB<br>$\color{#6b7280}{1.00}$ | 17.42&nbsp;ms<br>**3.35**<br>6849KB<br>**20.16** | 6.19&nbsp;ms<br>1.19<br>845KB<br>**2.49** | 47.21&nbsp;ms<br>**9.09**<br>16236KB<br>**47.79** | 17.94&nbsp;ms<br>**3.45**<br>6849KB<br>**20.16** | 23.05&nbsp;ms<br>**4.44**<br>3663KB<br>**10.78** | 11.77&nbsp;ms<br>**2.27**<br>1172KB<br>**3.45** | 28.16&nbsp;ms<br>**5.42**<br>7704KB<br>**22.68** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;114.54&nbsp;ms<br>1.00<br>920KB<br>1.00 | 127.14&nbsp;ms<br>$\color{#ea580c}{1.11}$<br>1263KB<br>$\color{#dc2626}{1.37}$ | 124.99&nbsp;ms<br>1.09<br>1549KB<br>1.68 | 127.14&nbsp;ms<br>1.11<br>2956KB<br>**3.21** | 🏆&nbsp;15.39&nbsp;ms<br>**0.13**<br>4244KB<br>**4.62** | 122.72&nbsp;ms<br>1.07<br>1758KB<br>1.91 | 140.29&nbsp;ms<br>1.22<br>4462KB<br>**4.85** | 139.60&nbsp;ms<br>1.22<br>7541KB<br>**8.20** | 155.67&nbsp;ms<br>1.36<br>8848KB<br>**9.62** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;22.85&nbsp;ms<br>1.00<br>163KB<br>1.00 | 22.98&nbsp;ms<br>$\color{#d97706}{1.01}$<br>212KB<br>$\color{#dc2626}{1.29}$ | 23.27&nbsp;ms<br>1.02<br>260KB<br>1.59 | 24.77&nbsp;ms<br>1.08<br>353KB<br>**2.16** | 🏆&nbsp;3.42&nbsp;ms<br>**0.15**<br>665KB<br>**4.07** | 22.91&nbsp;ms<br>1.00<br>278KB<br>1.70 | 26.50&nbsp;ms<br>1.16<br>643KB<br>**3.93** | 25.81&nbsp;ms<br>1.13<br>1248KB<br>**7.64** | 27.76&nbsp;ms<br>1.22<br>1164KB<br>**7.12** |

### Reproduce

```bash
# full cross-bench batch (~40 min, needs local PG / MySQL containers)
dotnet run --project tools/PalORM.PerfCli -c Release -- full
# cross-bench only
dotnet run --project tools/PalORM.PerfCli -c Release -- crossbench
```

Notes: all 9 groups come from a single batch, so ratios are only comparable within that batch; absolute times are not comparable across machines. The full 87-row detail (all 17 operations, two tiers, three dialects, with latency and memory percentages) is in [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md). PalORM self-regression (micro-benchmarks, concurrency, memory curves, stability) is measured separately by the PerfHub fixture, see [bench/perfhub/README.md](bench/perfhub/README.md).

## 🚀 Quick Start

> `.NET 10` (every package targets `net10.0` only) + SDK version pinned by `global.json` (currently `10.0.401`); the IDE must support Roslyn source generators. Native AOT publish additionally needs about 4 GB of memory (ILC compile time, not runtime).

```xml
<PackageReference Include="PalORM.PostgreSql" Version="7.9.0" />   <!-- or PalORM.MySql / PalORM.Sqlite -->
<PackageReference Include="PalORM.SourceGen" Version="7.9.0" PrivateAssets="all" />
```

The provider package brings `PalORM.Core` and the driver; the source generator must be referenced separately (`PalORM.SourceGen` with `PrivateAssets="all"` so it does not flow downstream). The steps below cover the core path; full patterns and decision tables in [Best practices](docs/最佳实践.md).

### Define an entity

```csharp
using PalORM;

[Table("users")]
public partial class User
{
    [Key] public long Id { get; set; }
    [Column("email")] public string Email { get; set; } = "";
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
```

> A NULL column never yields null into a non-nullable property. With nullable reference types enabled and the property declared non-nullable, the value is read directly and the driver throws (the exception type varies by driver, e.g. `SqlNullValueException` or `InvalidCastException`); on an entity with `#nullable disable` the generated reader throws `InvalidOperationException` naming the column and property. Declare nullable (`string?`) for columns that may hold NULL.

### Create a session

```csharp
using PalORM.PostgreSql;

await using var db = await DataSession<PostgreSqlProvider>.CreateAsync(new DbOptions
{
    ConnectionString = "Host=localhost;Username=user;Password=xxx;Database=mydb"
});
```

Reuse one `db` per scope (the third same-shape operation promotes a command reuse slot); `PreWarmAsync(options, count: 10)` warms the pool at startup.

For per-request sessions (web/API), prefer `DataSessionPool`: the session, connection, and command reuse slots survive across requests, and transient state is reset on return. In the local SQLite benchmark (PerfHub batch 2026-12-06), pooled single-key reads are about 46% lower latency (6.7 → 3.6 µs) and 61% lower allocation (2.3 → 0.9 KB) than creating a session per operation.

```csharp
var pool = DataSessionPool<PostgreSqlProvider>.Create(options, maxIdleSize: 16);

await using var db = await pool.RentAsync();   // DisposeAsync returns it to the pool; when the pool is full or disposed it degrades to a real release and closes the physical connection
```

### Migrate, version, and seed

```csharp
await db.MigrateAsync();                                                                    // three-dialect DDL, idempotent; FK order
await db.SeedAsync([new User { Id = 1, Email = "admin@example.com", CreatedAt = DateTime.UtcNow }]);   // idempotent upsert
List<string> missing = await db.ValidateSchemaAsync<User>();                                // diff the database against the entity
```

`MigrateAsync` is the entity-wide idempotent create path; use `MigrationRunner<TProvider>` when you need a reversible version history. The two are mutually exclusive on the same database (`MigrateAsync` throws a clear error when `__PalORM_Migrations` is present). Put scripts under the `Migrations/` prefix and the source generator collects the migration manifest automatically and fixes the SHA-256 checksum at emit time:

```csharp
public static partial class DbMigrations
{
    [SqlFile("Migrations/0001_init.sql")]
    public static partial string Up0001();

    [SqlFile("Migrations/0001_init.down.sql")]
    public static partial string Down0001();
}

var runner = new MigrationRunner<PostgreSqlProvider>(db);
IReadOnlyList<string> applied = await runner.MigrateUpAsync();          // all pending versions, ascending
applied = await runner.MigrateDownAsync("0001_init");                   // roll back to target ("" or no-arg rolls back all)
IReadOnlyList<string> alter = await new SchemaScriptGenerator<PostgreSqlProvider>(db)
    .GenerateAsync<User>();                                             // emits CREATE TABLE / ADD COLUMN / index text only; does not execute
```

The filename is the version (`0001_init.sql` → `0001_init`; down is `0001_init.down.sql`). Re-running is a no-op; a tampered checksum for an applied version or a missing down script is rejected with the version reported; down only guarantees structural rollback, not data rollback.

### CRUD

```csharp
var user  = await db.InsertAsync(new User { Email = "alice@example.com", CreatedAt = DateTime.UtcNow });  // identity backfilled
var alice = await db.GetAsync<User>(user.Id);                                                             // single-key lookup
var all   = await db.From<User>().Where($"email LIKE {"%@example.com%"}").ToListAsync();

alice.Email = "new@example.com";
await db.UpdateAsync(alice);            // optimistic-lock entities verify the version; conflicts throw ConcurrencyConflictException
await db.SaveAsync(alice);              // default key inserts, non-default key does a single-row UPSERT ([ConcurrencyCheck] entities throw NotSupportedException)
await db.DeleteAsync<User>(alice.Id);   // soft-delete entities become an UPDATE
```

**Use `GetAsync` for single-key lookups**: ~880 B per operation less and 25~30% faster than the equivalent `From<T>().Where(Id==x).FirstOrDefaultAsync()`.

### Transaction outcomes

`WithTransactionResult<T>` separates callback, commit, and rollback failures into four outcomes instead of inferring the commit phase from the exception type:

```csharp
TransactionResult<long> result = await db.WithTransactionResult(async ct =>
{
    User saved = await db.InsertAsync(new User { Email = "bob@example.com", CreatedAt = DateTime.UtcNow }, ct);
    return saved.Id;
});

switch (result.Outcome)
{
    case TransactionOutcome.Committed:       // result.Value is the callback value; Error is null
        break;
    case TransactionOutcome.CallbackFailed:  // callback threw and the transaction rolled back; Error is the callback exception
        break;
    case TransactionOutcome.CommitFailed:    // commit failed; rollback succeeded or the server already ended the transaction
        break;
    case TransactionOutcome.RolledBack:      // rollback failed after callback or commit failure; server state unknown, verify manually
        break;
}
```

Caller cancellation still throws `OperationCanceledException`; a local backfill failure after commit keeps the `PalORM.CommittedWithPostCommitFailure` marker and throws rather than folding into the four outcomes.

### Compiled queries (repeated shapes)

```csharp
using var plan = db.Compile<User>(
    """SELECT "Id", "email" FROM "users" WHERE "Id" = @p0""", "@p0");
var user = (await plan.ExecuteAsync([userId]))[0];
```

A plan fixes the SQL text and parameter template to a session-scoped object; repeated executions only write values and reuse the command. In the local SQLite BDN benchmark (2026-10-31), a single-row query is 22.6% faster and allocates 29.8% less than the optimized fluent path. SQL is executed verbatim, default filters do not apply; runtime parameter types must stay stable, and the plan must be disposed before the session.

### Bulk operations

```csharp
await db.BulkInsertAsync(users);                 // PG Binary COPY / MySQL BulkCopy or multi-value INSERT / SQLite row-prepared (no key backfill)
await db.BulkUpdateAsync(users);                 // optimistic-lock entities: versioned single statement (PG UNNEST / MySQL JOIN VALUES ROW; the fallback uses DbBatch on PG/MySQL, row-by-row on SQLite)
await db.BulkUpdateSetBasedAsync(users);         // single multi-row SET (PG prefers UNNEST arrays, FROM VALUES is the fallback; MySQL 8.0.19+ JOIN VALUES ROW, older CASE WHEN)
await db.BulkDeleteAsync<User, long>(keyList);   // PG = ANY / SQLite json_each / MySQL JSON_TABLE (IN batching on older engines)
await db.BulkMergeAsync(users);                  // multi-row UPSERT
```

`BulkInsertAsync` uses each dialect's fastest write shape and does not return generated keys; use `BulkInsertReturningAsync` when you need them back. `BulkMergeAsync` batches default-key new rows through multi-row `INSERT ... RETURNING` on PG/SQLite and row-by-row on MySQL; `[ConcurrencyCheck]` entities stay row-by-row.

## 🔧 Configuration

> Start from the three presets (Development / Production / Testing); override any of the 30 settings as needed, connection-string auto-tuning only fills driver defaults. Full list: [configuration reference](docs/配置参考.md) (Chinese).

```csharp
var dev  = DbOptions.Development(connectionString);            // development
var prod = DbOptions.Production(connectionString, readConn);  // production (pooling + read/write splitting)
var test = DbOptions.Testing(connectionString);               // testing (zero retries + short timeouts)
var env  = DbOptions.FromEnvironment("PALORM_CONNECTION");    // environment variables (Docker/K8s friendly)
```

`FromEnvironment` reads `PALORM_*` variables (`PALORM_CONNECTION` required) and validates them at startup; full list in the [configuration reference](docs/配置参考.md) (Chinese).

## Database compatibility

| Database | Verified | Driver | Floor |
| --- | --- | --- | --- |
| PostgreSQL | **18.6** (CI `postgres:18`) | Npgsql 11.0.0 | none; the source does no version probing, so the real floor follows the SQL used (Binary COPY, JSONB `->>`, `pg_advisory_xact_lock`) |
| MySQL | **8.4.11** (CI `mysql:8.4`) | MySqlConnector 3.0.0 | **8.0.19** (`UPDATE JOIN VALUES ROW`); older servers fall back to `CASE WHEN`, and the version parser accepts 5.7 strings |
| SQLite | **3.54.1** (SQLite3MC 2.8.0) | Microsoft.Data.Sqlite.Core 11.0.1 | **3.35+** (`INSERT ... RETURNING`, declared unconditionally); bulk delete `json_each` uses a runtime probe and falls back to `IN` |

> Verified versions come from CI. The MySQL 8.0.19 and SQLite 3.35 floors are syntax branches visible in the source; SQLite `json_each` and MySQL `JSON_TABLE` (8.0.4+) use a runtime engine capability probe and fall back when unavailable; PostgreSQL is not version-checked.

> Verified versions are what CI runs; floors are syntax limits visible in the source. Build and benchmark environment: see [CONTRIBUTING.md](CONTRIBUTING.md).

## 🤝 Contributing

Issues and PRs are welcome; keep zero warnings (`TreatWarningsAsErrors`) and attach before/after benchmarks for performance changes. Workflow: [CONTRIBUTING.md](CONTRIBUTING.md).

## 💬 Community

<div align="center">

<img src="docs/qq-group.jpg" width="260" alt="QQ group QR code: C#/.NET New Tech Exchange Group (group no. 1125599744)">

**C#/.NET New Tech Exchange Group** (group no. **1125599744**)

</div>

## 🤖 AI-generated code

All code in this project is generated by AI.

This is an experimental project and is not recommended for production use.

## 📄 License

[Apache-2.0](LICENSE)

Licensing is divided by release version, not by when code was introduced:

- v6.7.0 and earlier released versions: AGPL-3.0-only (a granted license is not revoked by a later relicense)
- v6.8.0 (2026-10-26) and later released versions: Apache-2.0 (covers all source in that release, including code inherited from before 6.7)

All source currently in this repository is licensed under Apache-2.0.
