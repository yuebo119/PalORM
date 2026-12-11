<div align="center">

# PalORM

**A .NET 10 micro-ORM for Native AOT: entity CRUD generated at compile time, zero reflection at runtime**

*An AOT-native, compile-time-verifiable micro-ORM with SQL you control*

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/PalORM.Core)](https://www.nuget.org/packages/PalORM.Core)
[![CI](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalORM/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

[![Native AOT](https://img.shields.io/badge/Native_AOT-3_dialects_verified-512BD4)](docs/AOT部署指南.md)
[![Diagnostics](https://img.shields.io/badge/Compile--time_diagnostics-55_rules-512BD4)](docs/API参考.md)
[![Dialects](https://img.shields.io/badge/Dialects-PostgreSQL_·_MySQL_·_SQLite-512BD4)](#database-compatibility)

[简体中文](README.md) | English

</div>

A Roslyn source generator produces the SQL, parameter binding, object mapping, and migration DDL for entity CRUD at compile time — zero reflection, zero IL Emit at runtime. Chainable queries build SQL at runtime from their shape (still parameterized, still reflection-free). PostgreSQL / MySQL / SQLite across three dialects, with enterprise features out of the box: multi-tenancy, optimistic locking, soft delete, auditing, advisory locks, and more.

> Detailed docs (in Chinese) live under [docs/](docs/) — [API reference](docs/API参考.md), [architecture](docs/架构设计.md), [AOT deployment guide](docs/AOT部署指南.md), [benchmark methodology](docs/性能基准规范.md).

---

Deep docs: [Best practices](docs/最佳实践.md) · [Feature panorama](docs/功能特性.md) · [API reference](docs/API参考.md) · [Configuration reference](docs/配置参考.md) · [AOT deployment guide](docs/AOT部署指南.md) · [Architecture](docs/架构设计.md) · [Benchmark methodology](docs/性能基准规范.md) · [Coding standards](docs/编码规范.md) · [Release SOP](docs/发布规范.md) · [Upgrade guide](docs/升级指南.md) · [ADRs](docs/adr/) · [Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md)

---

## ✨ Features

- **Compile-time generation**: A Roslyn source generator emits RowFactory, CommandFactory, and three-dialect Migration DDL for every `[Table]` entity, plus materializers for `[Projection]` DTOs, with zero runtime reflection and zero IL Emit.
- **Compile-time safety net**: 55 Roslyn diagnostics cover missing keys, nullable tenant columns bypassing isolation, zero-value optimistic-lock baselines, loop N+1 queries, and structurally invalid SQL in `[SqlFile]`/`Compile` literals. Missing keys and nullable tenant columns are `Error` and block by default; N+1 and the optimistic-lock baseline are `Warning` (this project turns on `TreatWarningsAsErrors`, so they block here too). All but two (the generator-skip case has no location; the degraded-checks info only points at the file) jump to the declaration site or to the offending `.sql` line (PALORM061/062).
- **Full-pipeline Native AOT**: Publish verification and native execution pass on SQLite, PostgreSQL, and MySQL, and consumers need no TrimmerRootAssembly.
- **Floor-level performance**: Single-row CRUD matches hand-written ADO.NET, bulk writes automatically take the fastest per-dialect path (PG Binary COPY, MySQL LOAD DATA, SQLite row-prepared batches and json_each bulk delete), and a session pool is built in for request-per-session web services.
- **Enterprise cross-cutting**: Multi-tenant column isolation, optimistic locking, soft delete, audit interception, read/write splitting, advisory locks, resilient retry, and circuit breaking work out of the box.
- **SQL assets managed at compile time**: `[SqlFile]` embeds and validates .sql files, `[SqlTemplate]` turns interpolated SQL into constants, and AutoTagging (`PalORMAutoTagging=true` opt-in) injects "file:line member" locating comments automatically.
- **Operations and observability**: Health checks, a cross-dialect unified exception family, and OpenTelemetry tracing and metrics are built in.
- **Dialect-specific capabilities**: PostgreSQL gets UNNEST, advisory locks, LISTEN/NOTIFY, a pgvector text-boundary recipe (`VectorText` + `::vector` cast), and JSONB path queries; MySQL gets local_infile degradation and UPDATE JOIN; SQLite gets driver-level AES-256 encryption at rest and automatic PRAGMA tuning.
- **Schema and seeding**: `MigrateAsync` runs three-dialect DDL in foreign-key topological order, `SeedAsync` seeds idempotently inside a transaction, and `ValidateSchemaAsync` reports missing columns against entity declarations.
- **Zero-dependency core**: PalORM.Core has no third-party runtime dependencies; code uses only the BCL, ADO.NET abstractions, and the logging abstraction in the shared framework. Build time adds only SonarAnalyzer (`PrivateAssets=all`, absent from consumer dependencies; SourceLink is built into the .NET 10 SDK with no explicit package reference).

## 🆚 Comparison with mainstream ORMs

> Versions (verified 2026-12-10): PalORM 7.5.0 · Dapper 2.1.100 + Dapper.AOT 1.1.0 · EF Core 10.0.15 · RepoDb 1.17.1.

| Feature | **PalORM** | Dapper | EF Core | RepoDb |
|------|:---:|:---:|:---:|:---:|
| **AOT & generation timing** | ✓ entity CRUD SQL / binding / mapping / DDL fully source-generated at compile time; chainable queries build SQL at runtime; zero reflection at runtime | △ hand-written SQL; optional Dapper.AOT (interceptor-based generation) | △ runtime expression trees + model building; AOT needs Compiled Model + precompiled queries | △ runtime reflection + compiled expressions, AOT relies on trimming annotations |
| **Compile-time diagnostics** | ✓ 55 rules (50 analyzers + 5 generators), jumps to declarations or .sql lines | ❌ fails at runtime | △ migration checks (design time) | ❌ fails at runtime |
| **SQL injection surface** | △ query family uses `FormattableString`; `Compile<T>(string sql)`, `Raw(string)`, and `UnsafeWindowOver` are explicit bare-string entry points | △ `string` + anonymous-object params (reflection-bound) | △ LINQ parameterized, `FromSqlRaw` keeps a bare-string shape | △ values flow into runtime expression trees |
| **Query authoring model** | ✓ chained builder (SQL visible) + `FormattableString` | △ hand-written SQL | ✓ strongly-typed LINQ translation | △ QueryBuilder |
| **Per-dialect bulk strategies** | ✓ COPY / BulkCopy / row-prepared / `= ANY`; key sets batched by dialect parameter limits (`WhereIn` splits above 500 values) | ❌ hand-written multi-value SQL and IN strings | △ varies by provider | △ bulk extension packages cover 17 providers, no auto-batching |
| **Single-statement multi-row UPDATE** | ✓ FROM VALUES / JOIN VALUES ROW / CASE WHEN | ❌ | ❌ `ExecuteUpdate` is single-value per WHERE | ❌ |
| **Bulk UPSERT** | ✓ `BulkMergeAsync` (conflict updates tenant-scoped) | ❌ hand-written | ❌ raw SQL required | △ `Merge` in the core package |
| **Optimistic locking** | ✓ `[ConcurrencyCheck]`; bulk uses versioned single statements | ❌ hand-written | ✓ `RowVersion` automatic | ❌ hand-written |
| **Soft delete** | ✓ `[SoftDelete]` automatic filtering (bulk delete becomes UPDATE) | ❌ | ✓ global filters | ❌ |
| **Multi-tenant isolation** | ✓ `[TenantAware]` compile-time isolation + cross-tenant write guards | ❌ | △ manual implementation | ❌ |
| **Schema migration** | ✓ `MigrateAsync` (FK order + race tolerance) | ❌ no migration system | ✓ Migrations (most complete) | ❌ |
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

| Dimension&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp; | PalORM 7.5.0                                                                                                                                           | Dapper.AOT 1.1.0                                                                                                                                                                                                                                                             | RepoDb 1.17.1&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;                                         | EF Core 10.0.15&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;                                                                       | FreeSql 3.5.312                                                                                                                                                                              |
|-----------------------------------------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Implementation approach** | Entity CRUD generated at compile time, chainable queries built at runtime; zero runtime reflection | Source generation + interceptors replacing call sites | Runtime expression trees, interpreted under AOT | Runtime expression-tree compilation + model building | Runtime reflection, no AOT adaptation |
| **AOT support level** | ✅ **Full**: three-dialect publish passes, zero IL warnings, 5-platform CI matrix | 🟦 **High**: core APIs generated, explicit opt-in | 🟨 **Medium**: regular entities and LINQ work | 🟧 **Low**: Compiled Model + precompiled queries, experimental | 🟥 **None**: zero annotations, no AOT CI, 7 of 9 default-publish projects fail |
| **Defects & failure modes** | Most unsupported shapes are diagnosed at compile time; `BulkUpdateSetBasedAsync` + `[ConcurrencyCheck]` is only a warning, and `WhereJson` off PostgreSQL or `ForUpdate`/`ForShare` on SQLite throw `NotSupportedException` at runtime | Uncovered APIs fall back to reflection (unsafe); Contrib and non-generic `typeof` unsupported; misconfigured interceptors silently skip | dynamic / Expando annotated unsafe; SQLite smoke only; interpreted execution slower | Precompiled queries and model must be hand-written and maintained; capability is a JIT subset | Needs TrimmerRootAssembly roots; 212 IL warnings with analyzers on; crashes at runtime (trimmed constructors) |
| **Performance under AOT** | AOT has no tiered compilation or dynamic PGO, so steady-state throughput differs from JIT by deployment form; compare only same-form ratios | Bypasses reflection; officially AOT-safe | Per-query overhead above JIT | Depends on precompilation, no commitment | Interpreted degradation + one-time metadata build |
| **Integration constraints** | `[Table]` / `[Projection]` annotations + public parameterless ctor; generator ships with the package | Zero rewrite; explicit opt-in; declarative type handlers | Works out of the box; avoid dynamic APIs under AOT | Precompiled queries + Compiled Model required | TrimmerRootAssembly + per-feature native smoke tests |
| **Escape hatch & boundaries** | `FormattableString` / `[SqlFile]` are the AOT-safe outlets; no dynamic entities, no full LINQ translation | Uncovered calls must be rewritten; minor behavioral differences allowed | No safe outlet; wide API surface under JIT, 22 providers | No escape-hatch promise; most complete JIT feature set | No escape hatch; broadest surface, AOT is the user's responsibility |

> Scale (under AOT): ✅ Full · 🟦 High (with defects) · 🟨 Medium · 🟧 Low · 🟥 None

## 📊 Performance

> **Test environment**: AMD Ryzen 9 8945HX · Windows 10 22H2 · .NET 10.0.15 (measured on the `net10.0` single-target build) · SQLite temp-file database (WAL + 2 MB cache + mmap, default since 7.2.0) · PostgreSQL 18.6 / MySQL 8.4.11 local containers.
>
> **Data source**: 9 groups measured in the same batch, 2026-12-10, batch `crossbench-20261210-160516.json` (1566 measurements, two reverse-order passes); the PalORM column uses the 7.5.0 code baseline (net10 adaptation). The groups are PalORM / Dapper / Dapper.AOT / linq2db / EF Core / SqlSugar / FreeSql / RepoDb plus hand-written ADO.NET SQL as the baseline, each written in its ecosystem idiomatic form. Historical full report: [性能全量报告-2026-12-09.md](docs/性能全量报告-2026-12-09.md).

### Overview

9 groups × three dialects × two tiers (2000 / 20000) × 17 operations (transactions on the smallest tier only) = **87 cells**, each operation averaged over two reverse-order passes. All ratios use hand-written ADO.NET SQL from the same batch as the 1.00 baseline; below 1 means faster.

| Group | Wins /87 | Median latency ratio | Median memory ratio |
|---|---:|---:|---:|
| ADO | — | 1.00 | 1.00 |
| PalORM | 22 | 1.01 | 1.00 |
| Dapper.AOT | 10 | 1.08 | 1.16 |
| RepoDb | 4 | 1.14 | 1.46 |
| EF Core | 8 | 3.03 | 8.69 |
| Dapper | 2 | 1.12 | 1.69 |
| FreeSql | 0 | 1.46 | 2.02 |
| linq2db | 4 | 1.19 | 2.12 |
| SqlSugar | 2 | 1.56 | 3.39 |

- **PalORM**: wins 22/87 (25%), median latency ratio **1.01** (full range 0.39 ~ 1.77), median memory ratio **1.00**; worst cell MySQL/QueryAll/20000 at 1.77x.
- **Largest outliers**: SqlSugar UpsertBatch (SQLite 123.6x, 114.1x) and EF Core UpsertBatch (SQLite 57.1x, the per-operation DbContext shape).

### Operation comparison (latency [ratio] and memory [relative to baseline]; colors follow the six percentage bands via MathJax)


#### SQLite (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;7.1&nbsp;µs<br>1.00<br>2.1&nbsp;KB<br>1.00 | 🏆&nbsp;6.3&nbsp;µs<br>$\color{#65a30d}{0.89}$<br>2.3&nbsp;KB<br>$\color{#ea580c}{1.10}$ | 6.8&nbsp;µs<br>0.96<br>2.1&nbsp;KB<br>1.00 | 13.6&nbsp;µs<br>1.91<br>4.5&nbsp;KB<br>**2.14** | 160.2&nbsp;µs<br>**22.56**<br>53.8&nbsp;KB<br>**25.44** | 9.2&nbsp;µs<br>1.30<br>2.8&nbsp;KB<br>1.34 | 36.8&nbsp;µs<br>**5.18**<br>10.3&nbsp;KB<br>**4.87** | 14.9&nbsp;µs<br>**2.10**<br>6.6&nbsp;KB<br>**3.11** | 88.4&nbsp;µs<br>**12.45**<br>30.4&nbsp;KB<br>**14.40** |
| GetByKey | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;6.2&nbsp;µs<br>1.00<br>2.1&nbsp;KB<br>1.00 | 6.2&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.3&nbsp;KB<br>$\color{#ea580c}{1.10}$ | 7.6&nbsp;µs<br>1.22<br>2.1&nbsp;KB<br>1.00 | 8.6&nbsp;µs<br>1.38<br>4.5&nbsp;KB<br>**2.10** | 101.6&nbsp;µs<br>**16.26**<br>54.2&nbsp;KB<br>**25.53** | 7.0&nbsp;µs<br>1.13<br>2.8&nbsp;KB<br>1.33 | 33.3&nbsp;µs<br>**5.33**<br>10.4&nbsp;KB<br>**4.91** | 16.9&nbsp;µs<br>**2.70**<br>6.6&nbsp;KB<br>**3.10** | 82.1&nbsp;µs<br>**13.14**<br>30.3&nbsp;KB<br>**14.24** |
| GetAllAsync | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 1.04&nbsp;ms<br>1.00<br>309&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;969.9&nbsp;µs<br>$\color{#2563eb}{0.93}$<br>292&nbsp;KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.10<br>356&nbsp;KB<br>1.15 | 1.19&nbsp;ms<br>1.14<br>372&nbsp;KB<br>1.21 | 1.39&nbsp;ms<br>1.34<br>733&nbsp;KB<br>**2.37** | 1.39&nbsp;ms<br>1.33<br>513&nbsp;KB<br>1.66 | 1.44&nbsp;ms<br>1.39<br>314&nbsp;KB<br>1.02 | 1.37&nbsp;ms<br>1.31<br>311&nbsp;KB<br>1.01 | 3.08&nbsp;ms<br>**2.96**<br>580&nbsp;KB<br>1.88 |
| GetAllAsync | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 9.77&nbsp;ms<br>1.00<br>3340&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;9.72&nbsp;ms<br>$\color{#d97706}{0.99}$<br>2984&nbsp;KB<br>$\color{#65a30d}{0.89}$ | 11.72&nbsp;ms<br>1.20<br>3814&nbsp;KB<br>1.14 | 11.76&nbsp;ms<br>1.20<br>3972&nbsp;KB<br>1.19 | 13.97&nbsp;ms<br>1.43<br>7150&nbsp;KB<br>**2.14** | 14.27&nbsp;ms<br>1.46<br>5386&nbsp;KB<br>1.61 | 13.93&nbsp;ms<br>1.43<br>3356&nbsp;KB<br>1.00 | 13.93&nbsp;ms<br>1.43<br>3353&nbsp;KB<br>1.00 | 31.68&nbsp;ms<br>**3.24**<br>5916&nbsp;KB<br>1.77 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;952.1&nbsp;µs<br>1.00<br>309&nbsp;KB<br>1.00 | 💾&nbsp;963.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>293&nbsp;KB<br>$\color{#2563eb}{0.95}$ | 1.15&nbsp;ms<br>1.21<br>356&nbsp;KB<br>1.15 | 1.17&nbsp;ms<br>1.23<br>372&nbsp;KB<br>1.21 | 1.37&nbsp;ms<br>1.44<br>733&nbsp;KB<br>**2.38** | 1.38&nbsp;ms<br>1.45<br>513&nbsp;KB<br>1.66 | 1.44&nbsp;ms<br>1.51<br>314&nbsp;KB<br>1.02 | 1.37&nbsp;ms<br>1.44<br>311&nbsp;KB<br>1.01 | 3.06&nbsp;ms<br>**3.21**<br>579&nbsp;KB<br>1.88 |
| QueryAll | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;9.89&nbsp;ms<br>1.00<br>3340&nbsp;KB<br>1.00 | 💾&nbsp;10.02&nbsp;ms<br>$\color{#d97706}{1.01}$<br>2985&nbsp;KB<br>$\color{#65a30d}{0.89}$ | 11.68&nbsp;ms<br>1.18<br>3814&nbsp;KB<br>1.14 | 11.75&nbsp;ms<br>1.19<br>3971&nbsp;KB<br>1.19 | 13.77&nbsp;ms<br>1.39<br>7150&nbsp;KB<br>**2.14** | 14.42&nbsp;ms<br>1.46<br>5387&nbsp;KB<br>1.61 | 14.13&nbsp;ms<br>1.43<br>3356&nbsp;KB<br>1.00 | 13.60&nbsp;ms<br>1.38<br>3353&nbsp;KB<br>1.00 | 31.34&nbsp;ms<br>**3.17**<br>5915&nbsp;KB<br>1.77 |
| Insert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;17.9&nbsp;µs<br>1.00<br>2.8&nbsp;KB<br>1.00 | 🏆&nbsp;17.6&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>2.9&nbsp;KB<br>$\color{#d97706}{1.03}$ | 18.0&nbsp;µs<br>1.01<br>2.8&nbsp;KB<br>1.02 | 19.9&nbsp;µs<br>1.11<br>3.1&nbsp;KB<br>1.10 | 133.3&nbsp;µs<br>**7.45**<br>57.7&nbsp;KB<br>**20.76** | 18.6&nbsp;µs<br>1.04<br>3.6&nbsp;KB<br>1.28 | 30.9&nbsp;µs<br>1.72<br>5.8&nbsp;KB<br>**2.08** | 23.6&nbsp;µs<br>1.32<br>13.8&nbsp;KB<br>**4.96** | 57.2&nbsp;µs<br>**3.20**<br>12.2&nbsp;KB<br>**4.39** |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;17.4&nbsp;µs<br>1.00<br>2.9&nbsp;KB<br>1.00 | 17.4&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>2.9&nbsp;KB<br>$\color{#d97706}{1.01}$ | 💾&nbsp;17.9&nbsp;µs<br>1.03<br>2.8&nbsp;KB<br>0.99 | 21.2&nbsp;µs<br>1.22<br>3.0&nbsp;KB<br>1.05 | 107.0&nbsp;µs<br>**6.15**<br>57.5&nbsp;KB<br>**20.11** | 18.3&nbsp;µs<br>1.05<br>3.6&nbsp;KB<br>1.26 | 31.0&nbsp;µs<br>1.78<br>5.8&nbsp;KB<br>**2.02** | 21.4&nbsp;µs<br>1.23<br>13.7&nbsp;KB<br>**4.79** | 61.5&nbsp;µs<br>**3.54**<br>12.2&nbsp;KB<br>**4.27** |
| Update | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;7.2&nbsp;µs<br>1.00<br>2.5&nbsp;KB<br>1.00 | 7.3&nbsp;µs<br>$\color{#d97706}{1.01}$<br>2.8&nbsp;KB<br>$\color{#ea580c}{1.13}$ | 7.8&nbsp;µs<br>1.08<br>2.8&nbsp;KB<br>1.11 | 9.1&nbsp;µs<br>1.26<br>4.0&nbsp;KB<br>1.61 | 104.0&nbsp;µs<br>**14.45**<br>57.8&nbsp;KB<br>**22.98** | 8.1&nbsp;µs<br>1.12<br>3.3&nbsp;KB<br>1.30 | 20.4&nbsp;µs<br>**2.84**<br>7.5&nbsp;KB<br>**2.97** | 10.6&nbsp;µs<br>1.47<br>13.2&nbsp;KB<br>**5.26** | 44.1&nbsp;µs<br>**6.12**<br>14.8&nbsp;KB<br>**5.90** |
| Update | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;8.2&nbsp;µs<br>1.00<br>2.5&nbsp;KB<br>1.00 | 🏆&nbsp;7.2&nbsp;µs<br>$\color{#65a30d}{0.88}$<br>2.8&nbsp;KB<br>$\color{#ea580c}{1.13}$ | 8.6&nbsp;µs<br>1.05<br>2.8&nbsp;KB<br>1.11 | 9.2&nbsp;µs<br>1.13<br>4.0&nbsp;KB<br>1.60 | 103.2&nbsp;µs<br>**12.67**<br>57.8&nbsp;KB<br>**22.93** | 8.1&nbsp;µs<br>0.99<br>3.3&nbsp;KB<br>1.30 | 23.2&nbsp;µs<br>**2.85**<br>7.5&nbsp;KB<br>**2.98** | 12.3&nbsp;µs<br>1.52<br>13.2&nbsp;KB<br>**5.26** | 54.7&nbsp;µs<br>**6.71**<br>14.9&nbsp;KB<br>**5.91** |
| BulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;2.54&nbsp;ms<br>1.00<br>1759&nbsp;KB<br>1.00 | 2.58&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1758&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 4.23&nbsp;ms<br>1.67<br>4353&nbsp;KB<br>**2.47** | 16.78&nbsp;ms<br>**6.60**<br>2705&nbsp;KB<br>1.54 | 19.55&nbsp;ms<br>**7.69**<br>17796&nbsp;KB<br>**10.12** | 4.23&nbsp;ms<br>1.66<br>4354&nbsp;KB<br>**2.48** | 10.13&nbsp;ms<br>**3.99**<br>6818&nbsp;KB<br>**3.88** | 💾&nbsp;2.91&nbsp;ms<br>1.15<br>1283&nbsp;KB<br>0.73 | 5.91&nbsp;ms<br>**2.33**<br>4508&nbsp;KB<br>**2.56** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;27.71&nbsp;ms<br>1.00<br>17564&nbsp;KB<br>1.00 | 28.54&nbsp;ms<br>$\color{#d97706}{1.03}$<br>17563&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 45.03&nbsp;ms<br>1.63<br>43519&nbsp;KB<br>**2.48** | 159.20&nbsp;ms<br>**5.75**<br>26712&nbsp;KB<br>1.52 | 238.07&nbsp;ms<br>**8.59**<br>176995&nbsp;KB<br>**10.08** | 45.74&nbsp;ms<br>1.65<br>43531&nbsp;KB<br>**2.48** | 121.12&nbsp;ms<br>**4.37**<br>69404&nbsp;KB<br>**3.95** | 💾&nbsp;31.15&nbsp;ms<br>1.12<br>11164&nbsp;KB<br>0.64 | 74.95&nbsp;ms<br>**2.70**<br>45948&nbsp;KB<br>**2.62** |
| BulkUpdate | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.31&nbsp;ms<br>1.00<br>1735&nbsp;KB<br>1.00 | 2.42&nbsp;ms<br>$\color{#d97706}{1.05}$<br>1736&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 8.53&nbsp;ms<br>**3.70**<br>5641&nbsp;KB<br>**3.25** | 7.00&nbsp;ms<br>**3.03**<br>5307&nbsp;KB<br>**3.06** | 25.74&nbsp;ms<br>**11.16**<br>18480&nbsp;KB<br>**10.65** | 8.85&nbsp;ms<br>**3.84**<br>6501&nbsp;KB<br>**3.75** | 13.70&nbsp;ms<br>**5.94**<br>7405&nbsp;KB<br>**4.27** | 14.09&nbsp;ms<br>**6.11**<br>26422&nbsp;KB<br>**15.23** | 5.62&nbsp;ms<br>**2.43**<br>4501&nbsp;KB<br>**2.59** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.05&nbsp;ms<br>1.00<br>17398&nbsp;KB<br>1.00 | 26.50&nbsp;ms<br>$\color{#d97706}{1.06}$<br>17403&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 91.36&nbsp;ms<br>**3.65**<br>56487&nbsp;KB<br>**3.25** | 74.73&nbsp;ms<br>**2.98**<br>53103&nbsp;KB<br>**3.05** | 326.37&nbsp;ms<br>**13.03**<br>184054&nbsp;KB<br>**10.58** | 92.50&nbsp;ms<br>**3.69**<br>65078&nbsp;KB<br>**3.74** | 140.91&nbsp;ms<br>**5.63**<br>77171&nbsp;KB<br>**4.44** | 143.15&nbsp;ms<br>**5.72**<br>264280&nbsp;KB<br>**15.19** | 78.59&nbsp;ms<br>**3.14**<br>45848&nbsp;KB<br>**2.64** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 772.2&nbsp;µs<br>1.00<br>197&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;765.4&nbsp;µs<br>$\color{#d97706}{0.99}$<br>104&nbsp;KB<br>$\color{#16a34a}{0.53}$ | 22.17&nbsp;ms<br>**28.71**<br>1600&nbsp;KB<br>**8.12** | 19.99&nbsp;ms<br>**25.88**<br>3067&nbsp;KB<br>**15.56** | 9.27&nbsp;ms<br>**12.01**<br>2524&nbsp;KB<br>**12.80** | 22.11&nbsp;ms<br>**28.63**<br>1600&nbsp;KB<br>**8.12** | 1.53&nbsp;ms<br>1.98<br>568&nbsp;KB<br>**2.88** | 1.33&nbsp;ms<br>1.72<br>260&nbsp;KB<br>1.32 | 1.18&nbsp;ms<br>1.53<br>350&nbsp;KB<br>1.77 |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 8.36&nbsp;ms<br>1.00<br>2075&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;8.35&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1096&nbsp;KB<br>$\color{#16a34a}{0.53}$ | 222.32&nbsp;ms<br>**26.59**<br>15983&nbsp;KB<br>**7.70** | 200.37&nbsp;ms<br>**23.96**<br>29958&nbsp;KB<br>**14.44** | 94.88&nbsp;ms<br>**11.35**<br>25226&nbsp;KB<br>**12.16** | 221.23&nbsp;ms<br>**26.46**<br>15983&nbsp;KB<br>**7.70** | 18.22&nbsp;ms<br>**2.18**<br>6095&nbsp;KB<br>**2.94** | 13.38&nbsp;ms<br>1.60<br>2707&nbsp;KB<br>1.30 | 14.03&nbsp;ms<br>1.68<br>4286&nbsp;KB<br>**2.07** |
| UpsertBatch | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;2.36&nbsp;ms<br>1.00<br>1735&nbsp;KB<br>1.00 | 2.51&nbsp;ms<br>$\color{#d97706}{1.06}$<br>1737&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 109.52&nbsp;ms<br>**46.36**<br>8155&nbsp;KB<br>**4.70** | 18.24&nbsp;ms<br>**7.72**<br>11885&nbsp;KB<br>**6.85** | 19.51&nbsp;ms<br>**8.26**<br>5506&nbsp;KB<br>**3.17** | 4.10&nbsp;ms<br>1.73<br>4334&nbsp;KB<br>**2.50** | 3.77&nbsp;ms<br>1.60<br>2635&nbsp;KB<br>1.52 | 16.89&nbsp;ms<br>**7.15**<br>33710&nbsp;KB<br>**19.42** | 292.01&nbsp;ms<br>**123.61**<br>225522&nbsp;KB<br>**129.95** |
| UpsertBatch | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;25.66&nbsp;ms<br>1.00<br>17400&nbsp;KB<br>1.00 | 27.09&nbsp;ms<br>$\color{#d97706}{1.06}$<br>17405&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 1.07&nbsp;s<br>**41.58**<br>81510&nbsp;KB<br>**4.68** | 176.65&nbsp;ms<br>**6.88**<br>118907&nbsp;KB<br>**6.83** | 1.47&nbsp;s<br>**57.09**<br>58057&nbsp;KB<br>**3.34** | 45.11&nbsp;ms<br>1.76<br>43394&nbsp;KB<br>**2.49** | 54.58&nbsp;ms<br>**2.13**<br>27243&nbsp;KB<br>1.57 | 167.80&nbsp;ms<br>**6.54**<br>337156&nbsp;KB<br>**19.38** | 2.93&nbsp;s<br>**114.05**<br>2368.1&nbsp;MB<br>**139.37** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;54.4&nbsp;µs<br>1.00<br>18.0&nbsp;KB<br>1.00 | 59.3&nbsp;µs<br>$\color{#ea580c}{1.09}$<br>18.4&nbsp;KB<br>$\color{#d97706}{1.03}$ | 67.3&nbsp;µs<br>1.24<br>20.8&nbsp;KB<br>1.16 | 68.0&nbsp;µs<br>1.25<br>25.1&nbsp;KB<br>1.40 | 186.9&nbsp;µs<br>**3.44**<br>92.1&nbsp;KB<br>**5.13** | 78.8&nbsp;µs<br>1.45<br>29.3&nbsp;KB<br>1.63 | 108.0&nbsp;µs<br>1.99<br>28.0&nbsp;KB<br>1.56 | 84.6&nbsp;µs<br>1.56<br>23.4&nbsp;KB<br>1.30 | 237.1&nbsp;µs<br>**4.36**<br>63.7&nbsp;KB<br>**3.55** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;53.9&nbsp;µs<br>1.00<br>18.0&nbsp;KB<br>1.00 | 58.5&nbsp;µs<br>$\color{#d97706}{1.09}$<br>18.4&nbsp;KB<br>$\color{#d97706}{1.03}$ | 66.5&nbsp;µs<br>1.23<br>20.8&nbsp;KB<br>1.16 | 66.9&nbsp;µs<br>1.24<br>25.1&nbsp;KB<br>1.40 | 182.9&nbsp;µs<br>**3.40**<br>92.1&nbsp;KB<br>**5.13** | 78.0&nbsp;µs<br>1.45<br>29.3&nbsp;KB<br>1.63 | 108.0&nbsp;µs<br>**2.00**<br>28.0&nbsp;KB<br>1.56 | 84.7&nbsp;µs<br>1.57<br>23.4&nbsp;KB<br>1.30 | 235.0&nbsp;µs<br>**4.36**<br>63.7&nbsp;KB<br>**3.55** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 130.9&nbsp;µs<br>1.00<br>47.4&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;74.4&nbsp;µs<br>$\color{#16a34a}{0.57}$<br>17.5&nbsp;KB<br>$\color{#16a34a}{0.37}$ | 251.1&nbsp;µs<br>1.92<br>101&nbsp;KB<br>**2.13** | 258.9&nbsp;µs<br>1.98<br>91.7&nbsp;KB<br>1.94 | 308.3&nbsp;µs<br>**2.36**<br>209&nbsp;KB<br>**4.41** | 248.6&nbsp;µs<br>1.90<br>101&nbsp;KB<br>**2.14** | 166.9&nbsp;µs<br>1.28<br>45.3&nbsp;KB<br>0.96 | 148.4&nbsp;µs<br>1.13<br>36.9&nbsp;KB<br>0.78 | 352.2&nbsp;µs<br>**2.69**<br>110&nbsp;KB<br>**2.33** |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 127.8&nbsp;µs<br>1.00<br>48.0&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;76.2&nbsp;µs<br>$\color{#16a34a}{0.60}$<br>18.9&nbsp;KB<br>$\color{#16a34a}{0.39}$ | 241.6&nbsp;µs<br>1.89<br>102&nbsp;KB<br>**2.12** | 280.4&nbsp;µs<br>**2.20**<br>92.4&nbsp;KB<br>1.93 | 305.2&nbsp;µs<br>**2.39**<br>209&nbsp;KB<br>**4.36** | 241.9&nbsp;µs<br>1.89<br>102&nbsp;KB<br>**2.13** | 165.6&nbsp;µs<br>1.30<br>49.4&nbsp;KB<br>1.03 | 147.8&nbsp;µs<br>1.16<br>38.2&nbsp;KB<br>0.80 | 348.4&nbsp;µs<br>**2.73**<br>113&nbsp;KB<br>**2.35** |
| Count | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;4.5&nbsp;µs<br>1.00<br>1.0&nbsp;KB<br>1.00 | 5.2&nbsp;µs<br>$\color{#ea580c}{1.17}$<br>2.0&nbsp;KB<br>$\color{#dc2626}{1.99}$ | 4.8&nbsp;µs<br>1.09<br>1.1&nbsp;KB<br>1.11 | 5.1&nbsp;µs<br>1.15<br>1.3&nbsp;KB<br>1.33 | 79.2&nbsp;µs<br>**17.81**<br>51.5&nbsp;KB<br>**51.31** | 4.9&nbsp;µs<br>1.10<br>1.1&nbsp;KB<br>1.07 | 33.1&nbsp;µs<br>**7.44**<br>5.9&nbsp;KB<br>**5.87** | 7.4&nbsp;µs<br>1.66<br>2.4&nbsp;KB<br>**2.34** | 62.2&nbsp;µs<br>**13.99**<br>25.7&nbsp;KB<br>**25.62** |
| Count | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;9.1&nbsp;µs<br>1.00<br>1.0&nbsp;KB<br>1.00 | 9.7&nbsp;µs<br>$\color{#d97706}{1.07}$<br>2.0&nbsp;KB<br>$\color{#dc2626}{1.98}$ | 🏆&nbsp;8.2&nbsp;µs<br>0.90<br>1.1&nbsp;KB<br>1.11 | 9.6&nbsp;µs<br>1.05<br>1.3&nbsp;KB<br>1.32 | 83.8&nbsp;µs<br>**9.20**<br>51.5&nbsp;KB<br>**50.73** | 9.2&nbsp;µs<br>1.01<br>1.1&nbsp;KB<br>1.07 | 227.0&nbsp;µs<br>**24.95**<br>6.4&nbsp;KB<br>**6.33** | 11.1&nbsp;µs<br>1.22<br>2.4&nbsp;KB<br>**2.33** | 259.1&nbsp;µs<br>**28.47**<br>26.3&nbsp;KB<br>**25.84** |

#### MySQL (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;203.9&nbsp;µs<br>1.00<br>4.4&nbsp;KB<br>1.00 | 🏆&nbsp;202.0&nbsp;µs<br>$\color{#d97706}{0.99}$<br>5.6&nbsp;KB<br>$\color{#ea580c}{1.29}$ | 206.3&nbsp;µs<br>1.01<br>5.1&nbsp;KB<br>1.18 | 214.1&nbsp;µs<br>1.05<br>8.4&nbsp;KB<br>1.92 | 713.9&nbsp;µs<br>**3.50**<br>94.8&nbsp;KB<br>**21.76** | 206.6&nbsp;µs<br>1.01<br>5.7&nbsp;KB<br>1.32 | 429.1&nbsp;µs<br>**2.10**<br>16.3&nbsp;KB<br>**3.73** | 221.8&nbsp;µs<br>1.09<br>9.3&nbsp;KB<br>**2.12** | 283.4&nbsp;µs<br>1.39<br>32.9&nbsp;KB<br>**7.54** |
| GetByKey | 20,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;203.7&nbsp;µs<br>1.00<br>4.4&nbsp;KB<br>1.00 | 203.7&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>5.6&nbsp;KB<br>$\color{#ea580c}{1.29}$ | 203.8&nbsp;µs<br>1.00<br>5.1&nbsp;KB<br>1.18 | 213.6&nbsp;µs<br>1.05<br>8.4&nbsp;KB<br>1.92 | 690.8&nbsp;µs<br>**3.39**<br>94.8&nbsp;KB<br>**21.78** | 🏆&nbsp;203.6&nbsp;µs<br>1.00<br>5.7&nbsp;KB<br>1.32 | 434.9&nbsp;µs<br>**2.14**<br>16.5&nbsp;KB<br>**3.79** | 207.4&nbsp;µs<br>1.02<br>9.2&nbsp;KB<br>**2.12** | 283.0&nbsp;µs<br>1.39<br>32.9&nbsp;KB<br>**7.55** |
| GetAllAsync | 2,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 1.09&nbsp;ms<br>1.00<br>242&nbsp;KB<br>1.00 | 💾&nbsp;1.09&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>227&nbsp;KB<br>$\color{#2563eb}{0.94}$ | 1.10&nbsp;ms<br>1.01<br>243&nbsp;KB<br>1.00 | 1.14&nbsp;ms<br>1.04<br>244&nbsp;KB<br>1.01 | 3.18&nbsp;ms<br>**2.91**<br>4502&nbsp;KB<br>**18.62** | 1.23&nbsp;ms<br>1.13<br>447&nbsp;KB<br>1.85 | 1.38&nbsp;ms<br>1.27<br>250&nbsp;KB<br>1.04 | 🏆&nbsp;1.08&nbsp;ms<br>0.99<br>244&nbsp;KB<br>1.01 | 1.40&nbsp;ms<br>1.28<br>258&nbsp;KB<br>1.07 |
| GetAllAsync | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 9.62&nbsp;ms<br>1.00<br>2580&nbsp;KB<br>1.00 | 💾&nbsp;9.52&nbsp;ms<br>$\color{#2563eb}{0.99}$<br>2225&nbsp;KB<br>$\color{#65a30d}{0.86}$ | 9.74&nbsp;ms<br>1.01<br>2581&nbsp;KB<br>1.00 | 9.94&nbsp;ms<br>1.03<br>2584&nbsp;KB<br>1.00 | 31.38&nbsp;ms<br>**3.26**<br>47387&nbsp;KB<br>**18.37** | 11.15&nbsp;ms<br>1.16<br>4619&nbsp;KB<br>1.79 | 10.86&nbsp;ms<br>1.13<br>2593&nbsp;KB<br>1.00 | 🏆&nbsp;7.92&nbsp;ms<br>0.82<br>2578&nbsp;KB<br>1.00 | 12.70&nbsp;ms<br>1.32<br>2605&nbsp;KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;1.08&nbsp;ms<br>1.00<br>242&nbsp;KB<br>1.00 | 💾&nbsp;1.09&nbsp;ms<br>$\color{#d97706}{1.01}$<br>229&nbsp;KB<br>$\color{#2563eb}{0.95}$ | 1.10&nbsp;ms<br>1.02<br>243&nbsp;KB<br>1.00 | 1.11&nbsp;ms<br>1.03<br>244&nbsp;KB<br>1.01 | 3.16&nbsp;ms<br>**2.92**<br>4502&nbsp;KB<br>**18.62** | 1.20&nbsp;ms<br>1.11<br>447&nbsp;KB<br>1.85 | 1.39&nbsp;ms<br>1.29<br>251&nbsp;KB<br>1.04 | 1.08&nbsp;ms<br>1.00<br>244&nbsp;KB<br>1.01 | 1.40&nbsp;ms<br>1.30<br>258&nbsp;KB<br>1.07 |
| QueryAll | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 9.48&nbsp;ms<br>1.00<br>2580&nbsp;KB<br>1.00 | 💾&nbsp;9.44&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>2229&nbsp;KB<br>$\color{#65a30d}{0.86}$ | 9.63&nbsp;ms<br>1.02<br>2582&nbsp;KB<br>1.00 | 9.84&nbsp;ms<br>1.04<br>2583&nbsp;KB<br>1.00 | 34.31&nbsp;ms<br>**3.62**<br>47395&nbsp;KB<br>**18.37** | 10.95&nbsp;ms<br>1.15<br>4619&nbsp;KB<br>1.79 | 10.86&nbsp;ms<br>1.14<br>2593&nbsp;KB<br>1.01 | 🏆&nbsp;7.92&nbsp;ms<br>0.84<br>2579&nbsp;KB<br>1.00 | 12.78&nbsp;ms<br>1.35<br>2605&nbsp;KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 3.74&nbsp;ms<br>1.00<br>16.0&nbsp;KB<br>1.00 | 🏆&nbsp;3.60&nbsp;ms<br>$\color{#2563eb}{0.96}$<br>15.8&nbsp;KB<br>$\color{#2563eb}{0.99}$ | 💾&nbsp;3.63&nbsp;ms<br>0.97<br>14.9&nbsp;KB<br>0.93 | 3.63&nbsp;ms<br>0.97<br>16.4&nbsp;KB<br>1.02 | 4.79&nbsp;ms<br>1.28<br>120&nbsp;KB<br>**7.47** | 3.68&nbsp;ms<br>0.98<br>15.7&nbsp;KB<br>0.98 | 4.06&nbsp;ms<br>1.09<br>21.6&nbsp;KB<br>1.35 | 3.65&nbsp;ms<br>0.98<br>26.2&nbsp;KB<br>1.64 | 3.70&nbsp;ms<br>0.99<br>25.4&nbsp;KB<br>1.59 |
| Insert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;3.69&nbsp;ms<br>1.00<br>15.6&nbsp;KB<br>1.00 | 3.78&nbsp;ms<br>$\color{#d97706}{1.03}$<br>16.5&nbsp;KB<br>$\color{#d97706}{1.06}$ | 💾&nbsp;3.73&nbsp;ms<br>1.01<br>15.5&nbsp;KB<br>0.99 | 3.75&nbsp;ms<br>1.02<br>16.7&nbsp;KB<br>1.07 | 5.52&nbsp;ms<br>1.50<br>121&nbsp;KB<br>**7.74** | 3.77&nbsp;ms<br>1.02<br>15.8&nbsp;KB<br>1.01 | 4.19&nbsp;ms<br>1.14<br>22.1&nbsp;KB<br>1.42 | 3.84&nbsp;ms<br>1.04<br>26.7&nbsp;KB<br>1.71 | 3.92&nbsp;ms<br>1.06<br>27.3&nbsp;KB<br>1.75 |
| Update | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 203.9&nbsp;µs<br>1.00<br>5.2&nbsp;KB<br>1.00 | 🏆&nbsp;197.1&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>5.7&nbsp;KB<br>$\color{#ea580c}{1.12}$ | 💾&nbsp;198.8&nbsp;µs<br>0.97<br>4.7&nbsp;KB<br>0.90 | 220.9&nbsp;µs<br>1.08<br>7.4&nbsp;KB<br>1.44 | 702.8&nbsp;µs<br>**3.45**<br>93.0&nbsp;KB<br>**18.06** | 208.9&nbsp;µs<br>1.02<br>5.1&nbsp;KB<br>0.99 | 409.9&nbsp;µs<br>**2.01**<br>12.9&nbsp;KB<br>**2.51** | 226.8&nbsp;µs<br>1.11<br>17.4&nbsp;KB<br>**3.38** | 257.5&nbsp;µs<br>1.26<br>17.8&nbsp;KB<br>**3.46** |
| Update | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;186.7&nbsp;µs<br>1.00<br>5.1&nbsp;KB<br>1.00 | 194.7&nbsp;µs<br>$\color{#d97706}{1.04}$<br>5.7&nbsp;KB<br>$\color{#ea580c}{1.13}$ | 💾&nbsp;203.6&nbsp;µs<br>1.09<br>4.7&nbsp;KB<br>0.92 | 203.6&nbsp;µs<br>1.09<br>7.4&nbsp;KB<br>1.46 | 673.1&nbsp;µs<br>**3.61**<br>92.9&nbsp;KB<br>**18.26** | 192.3&nbsp;µs<br>1.03<br>5.1&nbsp;KB<br>0.99 | 399.9&nbsp;µs<br>**2.14**<br>13.0&nbsp;KB<br>**2.55** | 228.2&nbsp;µs<br>1.22<br>17.4&nbsp;KB<br>**3.42** | 252.7&nbsp;µs<br>1.35<br>17.8&nbsp;KB<br>**3.50** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 11.24&nbsp;ms<br>1.00<br>479&nbsp;KB<br>1.00 | 🏆&nbsp;10.98&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>480&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 26.71&nbsp;ms<br>**2.38**<br>6815&nbsp;KB<br>**14.24** | 💾&nbsp;10.98&nbsp;ms<br>0.98<br>478&nbsp;KB<br>1.00 | 78.30&nbsp;ms<br>**6.96**<br>20553&nbsp;KB<br>**42.94** | 32.17&nbsp;ms<br>**2.86**<br>6824&nbsp;KB<br>**14.26** | 17.04&nbsp;ms<br>1.52<br>3477&nbsp;KB<br>**7.27** | 18.23&nbsp;ms<br>1.62<br>1193&nbsp;KB<br>**2.49** | 13.94&nbsp;ms<br>1.24<br>2383&nbsp;KB<br>**4.98** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;55.73&nbsp;ms<br>1.00<br>4509&nbsp;KB<br>1.00 | 💾&nbsp;56.31&nbsp;ms<br>$\color{#d97706}{1.01}$<br>4503&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 247.53&nbsp;ms<br>**4.44**<br>67983&nbsp;KB<br>**15.08** | 56.25&nbsp;ms<br>1.01<br>4505&nbsp;KB<br>1.00 | 564.18&nbsp;ms<br>**10.12**<br>204102&nbsp;KB<br>**45.27** | 245.24&nbsp;ms<br>**4.40**<br>67982&nbsp;KB<br>**15.08** | 123.01&nbsp;ms<br>**2.21**<br>35657&nbsp;KB<br>**7.91** | 188.40&nbsp;ms<br>**3.38**<br>10317&nbsp;KB<br>**2.29** | 94.46&nbsp;ms<br>1.69<br>24928&nbsp;KB<br>**5.53** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 8.44&nbsp;ms<br>1.00<br>4687&nbsp;KB<br>1.00 | 🏆&nbsp;8.38&nbsp;ms<br>$\color{#d97706}{0.99}$<br>3735&nbsp;KB<br>$\color{#65a30d}{0.80}$ | 10.65&nbsp;ms<br>1.26<br>6608&nbsp;KB<br>1.41 | 💾&nbsp;150.79&nbsp;ms<br>**17.86**<br>1049&nbsp;KB<br>**0.22** | 118.55&nbsp;ms<br>**14.05**<br>36316&nbsp;KB<br>**7.75** | 10.74&nbsp;ms<br>1.27<br>6609&nbsp;KB<br>1.41 | 9.63&nbsp;ms<br>1.14<br>2202&nbsp;KB<br>**0.47** | 9.08&nbsp;ms<br>1.08<br>4579&nbsp;KB<br>0.98 | 11.06&nbsp;ms<br>1.31<br>2349&nbsp;KB<br>0.50 |
| BulkUpdate | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 79.04&nbsp;ms<br>1.00<br>14936&nbsp;KB<br>1.00 | 🏆&nbsp;78.36&nbsp;ms<br>$\color{#d97706}{0.99}$<br>13999&nbsp;KB<br>$\color{#2563eb}{0.94}$ | 140.80&nbsp;ms<br>1.78<br>66091&nbsp;KB<br>**4.42** | 💾&nbsp;392.08&nbsp;ms<br>**4.96**<br>5351&nbsp;KB<br>**0.36** | 1.26&nbsp;s<br>**15.94**<br>361314&nbsp;KB<br>**24.19** | 141.07&nbsp;ms<br>1.78<br>66088&nbsp;KB<br>**4.42** | 93.74&nbsp;ms<br>1.19<br>23185&nbsp;KB<br>1.55 | 99.91&nbsp;ms<br>1.26<br>45801&nbsp;KB<br>**3.07** | 98.74&nbsp;ms<br>1.25<br>24420&nbsp;KB<br>1.63 |
| BulkDelete | 2,000 | 🏆&nbsp;SqlSugar<br>💾&nbsp;PalORM | 11.17&nbsp;ms<br>1.00<br>880&nbsp;KB<br>1.00 | 💾&nbsp;12.96&nbsp;ms<br>$\color{#ea580c}{1.16}$<br>131&nbsp;KB<br>$\color{#16a34a}{0.15}$ | 11.92&nbsp;ms<br>1.07<br>1376&nbsp;KB<br>1.56 | 115.94&nbsp;ms<br>**10.38**<br>19930&nbsp;KB<br>**22.64** | 23.15&nbsp;ms<br>**2.07**<br>3778&nbsp;KB<br>**4.29** | 12.03&nbsp;ms<br>1.08<br>1440&nbsp;KB<br>1.64 | 17.22&nbsp;ms<br>1.54<br>650&nbsp;KB<br>0.74 | 11.71&nbsp;ms<br>1.05<br>283&nbsp;KB<br>**0.32** | 🏆&nbsp;11.07&nbsp;ms<br>0.99<br>368&nbsp;KB<br>**0.42** |
| BulkDelete | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;PalORM | 76.12&nbsp;ms<br>1.00<br>8652&nbsp;KB<br>1.00 | 💾&nbsp;73.76&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>1206&nbsp;KB<br>$\color{#16a34a}{0.14}$ | 71.22&nbsp;ms<br>0.94<br>13566&nbsp;KB<br>1.57 | 230.47&nbsp;ms<br>**3.03**<br>199914&nbsp;KB<br>**23.11** | 231.17&nbsp;ms<br>**3.04**<br>37786&nbsp;KB<br>**4.37** | 268.12&nbsp;ms<br>**3.52**<br>14117&nbsp;KB<br>1.63 | 174.71&nbsp;ms<br>**2.30**<br>6036&nbsp;KB<br>0.70 | 🏆&nbsp;68.66&nbsp;ms<br>0.90<br>2748&nbsp;KB<br>**0.32** | 182.17&nbsp;ms<br>**2.39**<br>4466&nbsp;KB<br>0.52 |
| UpsertBatch | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 7.78&nbsp;ms<br>1.00<br>2965&nbsp;KB<br>1.00 | 🏆&nbsp;7.59&nbsp;ms<br>$\color{#2563eb}{0.97}$<br>2502&nbsp;KB<br>$\color{#65a30d}{0.84}$ | 9.99&nbsp;ms<br>1.28<br>6779&nbsp;KB<br>**2.29** | 💾&nbsp;175.25&nbsp;ms<br>**22.51**<br>1111&nbsp;KB<br>**0.37** | 14.37&nbsp;ms<br>1.85<br>10422&nbsp;KB<br>**3.52** | 10.09&nbsp;ms<br>1.30<br>6778&nbsp;KB<br>**2.29** | 8.76&nbsp;ms<br>1.13<br>2629&nbsp;KB<br>0.89 | 8.87&nbsp;ms<br>1.14<br>4749&nbsp;KB<br>1.60 | 295.21&nbsp;ms<br>**37.93**<br>224810&nbsp;KB<br>**75.82** |
| UpsertBatch | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;RepoDb | 74.02&nbsp;ms<br>1.00<br>13158&nbsp;KB<br>1.00 | 🏆&nbsp;73.92&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>12700&nbsp;KB<br>$\color{#2563eb}{0.97}$ | 149.60&nbsp;ms<br>**2.02**<br>67743&nbsp;KB<br>**5.15** | 💾&nbsp;393.89&nbsp;ms<br>**5.32**<br>5409&nbsp;KB<br>**0.41** | 170.15&nbsp;ms<br>**2.30**<br>105863&nbsp;KB<br>**8.05** | 139.60&nbsp;ms<br>1.89<br>67736&nbsp;KB<br>**5.15** | 119.48&nbsp;ms<br>1.61<br>27161&nbsp;KB<br>**2.06** | 94.37&nbsp;ms<br>1.28<br>47462&nbsp;KB<br>**3.61** | 3.08&nbsp;s<br>**41.62**<br>2361.4&nbsp;MB<br>**183.77** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;251.8&nbsp;µs<br>1.00<br>16.8&nbsp;KB<br>1.00 | 265.1&nbsp;µs<br>$\color{#d97706}{1.05}$<br>20.1&nbsp;KB<br>$\color{#ea580c}{1.20}$ | 264.1&nbsp;µs<br>1.05<br>17.8&nbsp;KB<br>1.06 | 267.0&nbsp;µs<br>1.06<br>22.4&nbsp;KB<br>1.34 | 843.3&nbsp;µs<br>**3.35**<br>318&nbsp;KB<br>**18.96** | 265.3&nbsp;µs<br>1.05<br>28.5&nbsp;KB<br>1.70 | 503.1&nbsp;µs<br>2.00<br>30.5&nbsp;KB<br>1.82 | 293.6&nbsp;µs<br>1.17<br>22.6&nbsp;KB<br>1.35 | 364.2&nbsp;µs<br>1.45<br>50.3&nbsp;KB<br>**3.00** |
| KeysetPage | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;263.6&nbsp;µs<br>1.00<br>16.8&nbsp;KB<br>1.00 | 274.3&nbsp;µs<br>$\color{#d97706}{1.04}$<br>20.1&nbsp;KB<br>$\color{#ea580c}{1.20}$ | 270.1&nbsp;µs<br>1.02<br>17.8&nbsp;KB<br>1.06 | 282.9&nbsp;µs<br>1.07<br>22.4&nbsp;KB<br>1.34 | 853.5&nbsp;µs<br>**3.24**<br>318&nbsp;KB<br>**18.92** | 278.3&nbsp;µs<br>1.06<br>28.5&nbsp;KB<br>1.70 | 482.9&nbsp;µs<br>1.83<br>30.5&nbsp;KB<br>1.82 | 288.9&nbsp;µs<br>1.10<br>22.6&nbsp;KB<br>1.35 | 387.4&nbsp;µs<br>1.47<br>50.4&nbsp;KB<br>**3.00** |
| WhereIn | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;335.5&nbsp;µs<br>1.00<br>58.0&nbsp;KB<br>1.00 | 💾&nbsp;336.8&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>18.4&nbsp;KB<br>$\color{#16a34a}{0.32}$ | 363.6&nbsp;µs<br>1.08<br>90.4&nbsp;KB<br>1.56 | 457.6&nbsp;µs<br>1.36<br>102&nbsp;KB<br>1.76 | 1.16&nbsp;ms<br>**3.46**<br>491&nbsp;KB<br>**8.46** | 360.9&nbsp;µs<br>1.08<br>90.9&nbsp;KB<br>1.57 | 555.4&nbsp;µs<br>1.66<br>47.7&nbsp;KB<br>0.82 | 389.4&nbsp;µs<br>1.16<br>36.4&nbsp;KB<br>0.63 | 495.7&nbsp;µs<br>1.48<br>96.6&nbsp;KB<br>1.67 |
| WhereIn | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;358.1&nbsp;µs<br>1.00<br>58.1&nbsp;KB<br>1.00 | 💾&nbsp;361.4&nbsp;µs<br>$\color{#d97706}{1.01}$<br>18.7&nbsp;KB<br>$\color{#16a34a}{0.32}$ | 408.2&nbsp;µs<br>1.14<br>90.5&nbsp;KB<br>1.56 | 471.9&nbsp;µs<br>1.32<br>102&nbsp;KB<br>1.76 | 1.18&nbsp;ms<br>**3.31**<br>506&nbsp;KB<br>**8.71** | 375.4&nbsp;µs<br>1.05<br>90.9&nbsp;KB<br>1.57 | 590.2&nbsp;µs<br>1.65<br>51.3&nbsp;KB<br>0.88 | 392.2&nbsp;µs<br>1.10<br>37.0&nbsp;KB<br>0.64 | 502.2&nbsp;µs<br>1.40<br>98.6&nbsp;KB<br>1.70 |
| Count | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;linq2db | 532.5&nbsp;µs<br>1.00<br>3.9&nbsp;KB<br>1.00 | 🏆&nbsp;526.9&nbsp;µs<br>$\color{#2563eb}{0.99}$<br>5.7&nbsp;KB<br>$\color{#dc2626}{1.46}$ | 528.5&nbsp;µs<br>0.99<br>4.1&nbsp;KB<br>1.06 | 535.6&nbsp;µs<br>1.01<br>4.6&nbsp;KB<br>1.18 | 1.00&nbsp;ms<br>1.88<br>81.5&nbsp;KB<br>**21.01** | 534.9&nbsp;µs<br>1.00<br>4.0&nbsp;KB<br>1.03 | 741.0&nbsp;µs<br>1.39<br>12.1&nbsp;KB<br>**3.12** | 💾&nbsp;531.0&nbsp;µs<br>1.00<br>3.8&nbsp;KB<br>0.99 | 601.8&nbsp;µs<br>1.13<br>28.2&nbsp;KB<br>**7.26** |
| Count | 20,000 | 🏆&nbsp;linq2db<br>💾&nbsp;linq2db | 725.1&nbsp;µs<br>1.00<br>4.4&nbsp;KB<br>1.00 | 732.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>6.3&nbsp;KB<br>$\color{#dc2626}{1.42}$ | 725.0&nbsp;µs<br>1.00<br>4.7&nbsp;KB<br>1.05 | 723.1&nbsp;µs<br>1.00<br>5.1&nbsp;KB<br>1.15 | 1.18&nbsp;ms<br>1.62<br>82.0&nbsp;KB<br>**18.48** | 719.3&nbsp;µs<br>0.99<br>4.5&nbsp;KB<br>1.02 | 918.4&nbsp;µs<br>1.27<br>12.7&nbsp;KB<br>**2.86** | 🏆&nbsp;💾&nbsp;719.0&nbsp;µs<br>0.99<br>4.4&nbsp;KB<br>0.99 | 778.9&nbsp;µs<br>1.07<br>28.7&nbsp;KB<br>**6.46** |

#### PostgreSQL (2000 and 20000)

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| GetByKey | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 215.2&nbsp;µs<br>1.00<br>2.8&nbsp;KB<br>1.00 | 🏆&nbsp;209.5&nbsp;µs<br>$\color{#2563eb}{0.97}$<br>4.1&nbsp;KB<br>$\color{#dc2626}{1.44}$ | 💾&nbsp;211.2&nbsp;µs<br>0.98<br>2.5&nbsp;KB<br>0.90 | 215.3&nbsp;µs<br>1.00<br>5.6&nbsp;KB<br>2.00 | 321.8&nbsp;µs<br>1.49<br>43.8&nbsp;KB<br>**15.54** | 211.5&nbsp;µs<br>0.98<br>3.1&nbsp;KB<br>1.10 | 289.9&nbsp;µs<br>1.35<br>11.7&nbsp;KB<br>**4.14** | 234.0&nbsp;µs<br>1.09<br>7.9&nbsp;KB<br>**2.79** | 306.3&nbsp;µs<br>1.42<br>31.3&nbsp;KB<br>**11.11** |
| GetByKey | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 207.5&nbsp;µs<br>1.00<br>2.8&nbsp;KB<br>1.00 | 🏆&nbsp;206.7&nbsp;µs<br>$\color{#6b7280}{1.00}$<br>4.0&nbsp;KB<br>$\color{#dc2626}{1.45}$ | 💾&nbsp;207.1&nbsp;µs<br>1.00<br>2.5&nbsp;KB<br>0.90 | 214.0&nbsp;µs<br>1.03<br>5.6&nbsp;KB<br>**2.02** | 317.9&nbsp;µs<br>1.53<br>43.8&nbsp;KB<br>**15.68** | 208.8&nbsp;µs<br>1.01<br>3.1&nbsp;KB<br>1.10 | 277.0&nbsp;µs<br>1.33<br>11.7&nbsp;KB<br>**4.18** | 219.4&nbsp;µs<br>1.06<br>7.8&nbsp;KB<br>**2.80** | 304.1&nbsp;µs<br>1.47<br>31.3&nbsp;KB<br>**11.21** |
| GetAllAsync | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;PalORM | 657.5&nbsp;µs<br>1.00<br>239&nbsp;KB<br>1.00 | 💾&nbsp;669.2&nbsp;µs<br>$\color{#d97706}{1.02}$<br>225&nbsp;KB<br>$\color{#2563eb}{0.94}$ | 🏆&nbsp;652.9&nbsp;µs<br>0.99<br>239&nbsp;KB<br>1.00 | 666.1&nbsp;µs<br>1.01<br>241&nbsp;KB<br>1.01 | 909.8&nbsp;µs<br>1.38<br>652&nbsp;KB<br>**2.72** | 666.0&nbsp;µs<br>1.01<br>442&nbsp;KB<br>1.85 | 724.4&nbsp;µs<br>1.10<br>244&nbsp;KB<br>1.02 | 716.9&nbsp;µs<br>1.09<br>241&nbsp;KB<br>1.01 | 912.6&nbsp;µs<br>1.39<br>254&nbsp;KB<br>1.06 |
| GetAllAsync | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;4.99&nbsp;ms<br>1.00<br>2568&nbsp;KB<br>1.00 | 💾&nbsp;5.14&nbsp;ms<br>$\color{#d97706}{1.03}$<br>2214&nbsp;KB<br>$\color{#65a30d}{0.86}$ | 4.99&nbsp;ms<br>1.00<br>2562&nbsp;KB<br>1.00 | 5.12&nbsp;ms<br>1.03<br>2568&nbsp;KB<br>1.00 | 7.12&nbsp;ms<br>1.43<br>6357&nbsp;KB<br>**2.48** | 5.45&nbsp;ms<br>1.09<br>4595&nbsp;KB<br>1.79 | 5.77&nbsp;ms<br>1.16<br>2572&nbsp;KB<br>1.00 | 5.52&nbsp;ms<br>1.11<br>2565&nbsp;KB<br>1.00 | 7.24&nbsp;ms<br>1.45<br>2583&nbsp;KB<br>1.01 |
| QueryAll | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;654.7&nbsp;µs<br>1.00<br>239&nbsp;KB<br>1.00 | 💾&nbsp;661.5&nbsp;µs<br>$\color{#d97706}{1.01}$<br>226&nbsp;KB<br>$\color{#2563eb}{0.95}$ | 662.1&nbsp;µs<br>1.01<br>239&nbsp;KB<br>1.00 | 659.5&nbsp;µs<br>1.01<br>241&nbsp;KB<br>1.01 | 916.5&nbsp;µs<br>1.40<br>652&nbsp;KB<br>**2.72** | 677.6&nbsp;µs<br>1.03<br>442&nbsp;KB<br>1.85 | 738.4&nbsp;µs<br>1.13<br>244&nbsp;KB<br>1.02 | 729.2&nbsp;µs<br>1.11<br>241&nbsp;KB<br>1.01 | 905.5&nbsp;µs<br>1.38<br>254&nbsp;KB<br>1.06 |
| QueryAll | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;PalORM | 5.01&nbsp;ms<br>1.00<br>2568&nbsp;KB<br>1.00 | 💾&nbsp;5.08&nbsp;ms<br>$\color{#d97706}{1.01}$<br>2215&nbsp;KB<br>$\color{#65a30d}{0.86}$ | 5.03&nbsp;ms<br>1.00<br>2562&nbsp;KB<br>1.00 | 🏆&nbsp;4.93&nbsp;ms<br>0.98<br>2567&nbsp;KB<br>1.00 | 7.18&nbsp;ms<br>1.43<br>6357&nbsp;KB<br>**2.48** | 5.34&nbsp;ms<br>1.06<br>4595&nbsp;KB<br>1.79 | 5.46&nbsp;ms<br>1.09<br>2569&nbsp;KB<br>1.00 | 5.69&nbsp;ms<br>1.13<br>2565&nbsp;KB<br>1.00 | 7.37&nbsp;ms<br>1.47<br>2583&nbsp;KB<br>1.01 |
| Insert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.36&nbsp;ms<br>1.00<br>7.2&nbsp;KB<br>1.00 | 1.37&nbsp;ms<br>$\color{#d97706}{1.01}$<br>7.7&nbsp;KB<br>$\color{#d97706}{1.06}$ | 🏆&nbsp;💾&nbsp;1.33&nbsp;ms<br>0.97<br>6.3&nbsp;KB<br>0.86 | 1.39&nbsp;ms<br>1.02<br>7.4&nbsp;KB<br>1.03 | 1.47&nbsp;ms<br>1.08<br>51.6&nbsp;KB<br>**7.12** | 1.36&nbsp;ms<br>1.00<br>6.9&nbsp;KB<br>0.95 | 1.41&nbsp;ms<br>1.04<br>10.5&nbsp;KB<br>1.45 | 1.38&nbsp;ms<br>1.01<br>18.6&nbsp;KB<br>**2.56** | 1.42&nbsp;ms<br>1.04<br>18.4&nbsp;KB<br>**2.53** |
| Insert | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 1.34&nbsp;ms<br>1.00<br>7.2&nbsp;KB<br>1.00 | 🏆&nbsp;1.31&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>7.6&nbsp;KB<br>$\color{#d97706}{1.05}$ | 💾&nbsp;1.36&nbsp;ms<br>1.02<br>6.3&nbsp;KB<br>0.87 | 1.33&nbsp;ms<br>1.00<br>7.4&nbsp;KB<br>1.03 | 1.46&nbsp;ms<br>1.09<br>51.6&nbsp;KB<br>**7.12** | 1.32&nbsp;ms<br>0.99<br>6.9&nbsp;KB<br>0.95 | 1.42&nbsp;ms<br>1.06<br>11.5&nbsp;KB<br>1.58 | 1.38&nbsp;ms<br>1.03<br>18.5&nbsp;KB<br>**2.55** | 1.43&nbsp;ms<br>1.07<br>18.4&nbsp;KB<br>**2.55** |
| Update | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.40&nbsp;ms<br>1.00<br>7.1&nbsp;KB<br>1.00 | 1.37&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>7.7&nbsp;KB<br>$\color{#d97706}{1.08}$ | 🏆&nbsp;💾&nbsp;1.36&nbsp;ms<br>0.97<br>6.3&nbsp;KB<br>0.89 | 1.43&nbsp;ms<br>1.03<br>9.2&nbsp;KB<br>1.29 | 1.43&nbsp;ms<br>1.03<br>51.6&nbsp;KB<br>**7.24** | 1.37&nbsp;ms<br>0.98<br>6.7&nbsp;KB<br>0.94 | 1.44&nbsp;ms<br>1.03<br>12.7&nbsp;KB<br>1.78 | 1.40&nbsp;ms<br>1.00<br>18.2&nbsp;KB<br>**2.56** | 1.44&nbsp;ms<br>1.03<br>20.9&nbsp;KB<br>**2.93** |
| Update | 20,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;Dapper.AOT | 1.36&nbsp;ms<br>1.00<br>7.7&nbsp;KB<br>1.00 | 1.35&nbsp;ms<br>$\color{#d97706}{0.99}$<br>7.7&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 🏆&nbsp;💾&nbsp;1.34&nbsp;ms<br>0.99<br>6.3&nbsp;KB<br>0.82 | 1.36&nbsp;ms<br>1.00<br>9.1&nbsp;KB<br>1.18 | 1.46&nbsp;ms<br>1.08<br>51.6&nbsp;KB<br>**6.71** | 1.37&nbsp;ms<br>1.01<br>6.7&nbsp;KB<br>0.87 | 1.43&nbsp;ms<br>1.05<br>12.6&nbsp;KB<br>1.63 | 1.38&nbsp;ms<br>1.02<br>18.2&nbsp;KB<br>**2.36** | 1.43&nbsp;ms<br>1.06<br>21.0&nbsp;KB<br>**2.73** |
| BulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;4.96&nbsp;ms<br>1.00<br>338&nbsp;KB<br>1.00 | 🏆&nbsp;4.86&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>340&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 16.23&nbsp;ms<br>**3.27**<br>6846&nbsp;KB<br>**20.26** | 5.84&nbsp;ms<br>1.18<br>844&nbsp;KB<br>**2.50** | 41.43&nbsp;ms<br>**8.35**<br>16221&nbsp;KB<br>**48.00** | 15.88&nbsp;ms<br>**3.20**<br>6847&nbsp;KB<br>**20.26** | 13.80&nbsp;ms<br>**2.78**<br>4106&nbsp;KB<br>**12.15** | 12.02&nbsp;ms<br>**2.42**<br>1171&nbsp;KB<br>**3.47** | 26.00&nbsp;ms<br>**5.24**<br>7698&nbsp;KB<br>**22.78** |
| BulkInsert | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;20.92&nbsp;ms<br>1.00<br>3326&nbsp;KB<br>1.00 | 20.93&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>3329&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 204.00&nbsp;ms<br>**9.75**<br>68443&nbsp;KB<br>**20.58** | 26.94&nbsp;ms<br>1.29<br>8206&nbsp;KB<br>**2.47** | 423.93&nbsp;ms<br>**20.27**<br>156753&nbsp;KB<br>**47.13** | 200.94&nbsp;ms<br>**9.61**<br>68451&nbsp;KB<br>**20.58** | 118.67&nbsp;ms<br>**5.67**<br>42201&nbsp;KB<br>**12.69** | 122.13&nbsp;ms<br>**5.84**<br>10240&nbsp;KB<br>**3.08** | 279.49&nbsp;ms<br>**13.36**<br>78207&nbsp;KB<br>**23.51** |
| BulkUpdate | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;5.46&nbsp;ms<br>1.00<br>419&nbsp;KB<br>1.00 | 🏆&nbsp;5.33&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>422&nbsp;KB<br>$\color{#d97706}{1.01}$ | 16.21&nbsp;ms<br>**2.97**<br>6687&nbsp;KB<br>**15.97** | 52.36&nbsp;ms<br>**9.59**<br>3866&nbsp;KB<br>**9.24** | 58.59&nbsp;ms<br>**10.73**<br>16407&nbsp;KB<br>**39.19** | 15.59&nbsp;ms<br>**2.86**<br>6687&nbsp;KB<br>**15.97** | 13.99&nbsp;ms<br>**2.56**<br>2855&nbsp;KB<br>**6.82** | 15.78&nbsp;ms<br>**2.89**<br>5281&nbsp;KB<br>**12.61** | 37.09&nbsp;ms<br>**6.80**<br>12379&nbsp;KB<br>**29.57** |
| BulkUpdate | 20,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;64.32&nbsp;ms<br>1.00<br>4169&nbsp;KB<br>1.00 | 65.03&nbsp;ms<br>$\color{#d97706}{1.01}$<br>4173&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 199.79&nbsp;ms<br>**3.11**<br>66895&nbsp;KB<br>**16.05** | 504.75&nbsp;ms<br>**7.85**<br>38576&nbsp;KB<br>**9.25** | 595.01&nbsp;ms<br>**9.25**<br>158670&nbsp;KB<br>**38.06** | 214.52&nbsp;ms<br>**3.34**<br>66920&nbsp;KB<br>**16.05** | 134.67&nbsp;ms<br>**2.09**<br>29741&nbsp;KB<br>**7.13** | 177.49&nbsp;ms<br>**2.76**<br>53113&nbsp;KB<br>**12.74** | 373.02&nbsp;ms<br>**5.80**<br>126334&nbsp;KB<br>**30.30** |
| BulkDelete | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 3.49&nbsp;ms<br>1.00<br>785&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;2.42&nbsp;ms<br>$\color{#16a34a}{0.69}$<br>89.7&nbsp;KB<br>$\color{#16a34a}{0.11}$ | 3.75&nbsp;ms<br>1.07<br>1338&nbsp;KB<br>1.70 | 18.96&nbsp;ms<br>**5.43**<br>19622&nbsp;KB<br>**24.99** | 3.75&nbsp;ms<br>1.07<br>176&nbsp;KB<br>**0.22** | 3.81&nbsp;ms<br>1.09<br>1338&nbsp;KB<br>1.70 | 5.73&nbsp;ms<br>1.64<br>570&nbsp;KB<br>0.73 | 4.46&nbsp;ms<br>1.28<br>257&nbsp;KB<br>**0.33** | 3.85&nbsp;ms<br>1.10<br>346&nbsp;KB<br>**0.44** |
| BulkDelete | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 23.72&nbsp;ms<br>1.00<br>7791&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;13.23&nbsp;ms<br>$\color{#16a34a}{0.56}$<br>837&nbsp;KB<br>$\color{#16a34a}{0.11}$ | 27.64&nbsp;ms<br>1.17<br>13333&nbsp;KB<br>1.71 | 178.58&nbsp;ms<br>**7.53**<br>197586&nbsp;KB<br>**25.36** | 42.17&nbsp;ms<br>1.78<br>1754&nbsp;KB<br>**0.23** | 27.66&nbsp;ms<br>1.17<br>13336&nbsp;KB<br>1.71 | 61.57&nbsp;ms<br>**2.60**<br>6093&nbsp;KB<br>0.78 | 31.84&nbsp;ms<br>1.34<br>2625&nbsp;KB<br>**0.34** | 27.23&nbsp;ms<br>1.15<br>4443&nbsp;KB<br>0.57 |
| UpsertBatch | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 15.96&nbsp;ms<br>1.00<br>2779&nbsp;KB<br>1.00 | 💾&nbsp;8.32&nbsp;ms<br>$\color{#16a34a}{0.52}$<br>435&nbsp;KB<br>$\color{#16a34a}{0.16}$ | 19.53&nbsp;ms<br>1.22<br>6862&nbsp;KB<br>**2.47** | 25.07&nbsp;ms<br>1.57<br>5909&nbsp;KB<br>**2.13** | 🏆&nbsp;2.75&nbsp;ms<br>**0.17**<br>3040&nbsp;KB<br>1.09 | 20.16&nbsp;ms<br>1.26<br>6861&nbsp;KB<br>**2.47** | 18.31&nbsp;ms<br>1.15<br>2879&nbsp;KB<br>1.04 | 16.07&nbsp;ms<br>1.01<br>5292&nbsp;KB<br>1.90 | 307.00&nbsp;ms<br>**19.23**<br>224903&nbsp;KB<br>**80.92** |
| UpsertBatch | 20,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 143.08&nbsp;ms<br>1.00<br>11845&nbsp;KB<br>1.00 | 💾&nbsp;96.67&nbsp;ms<br>$\color{#16a34a}{0.68}$<br>4252&nbsp;KB<br>$\color{#16a34a}{0.36}$ | 219.21&nbsp;ms<br>1.53<br>68526&nbsp;KB<br>**5.79** | 249.14&nbsp;ms<br>1.74<br>58712&nbsp;KB<br>**4.96** | 🏆&nbsp;44.86&nbsp;ms<br>**0.31**<br>29744&nbsp;KB<br>**2.51** | 221.55&nbsp;ms<br>1.55<br>68534&nbsp;KB<br>**5.79** | 154.38&nbsp;ms<br>1.08<br>29812&nbsp;KB<br>**2.52** | 192.22&nbsp;ms<br>1.34<br>53164&nbsp;KB<br>**4.49** | 3.24&nbsp;s<br>**22.65**<br>2362.6&nbsp;MB<br>**204.25** |
| KeysetPage | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;234.9&nbsp;µs<br>1.00<br>15.2&nbsp;KB<br>1.00 | 249.0&nbsp;µs<br>$\color{#d97706}{1.06}$<br>18.7&nbsp;KB<br>$\color{#ea580c}{1.23}$ | 250.2&nbsp;µs<br>1.07<br>15.3&nbsp;KB<br>1.00 | 248.2&nbsp;µs<br>1.06<br>19.7&nbsp;KB<br>1.29 | 387.4&nbsp;µs<br>1.65<br>78.3&nbsp;KB<br>**5.15** | 243.3&nbsp;µs<br>1.04<br>25.8&nbsp;KB<br>1.70 | 337.9&nbsp;µs<br>1.44<br>25.9&nbsp;KB<br>1.70 | 271.1&nbsp;µs<br>1.15<br>21.2&nbsp;KB<br>1.39 | 366.8&nbsp;µs<br>1.56<br>48.9&nbsp;KB<br>**3.22** |
| KeysetPage | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;256.0&nbsp;µs<br>1.00<br>15.3&nbsp;KB<br>1.00 | 266.5&nbsp;µs<br>$\color{#d97706}{1.04}$<br>18.7&nbsp;KB<br>$\color{#ea580c}{1.23}$ | 260.2&nbsp;µs<br>1.02<br>15.3&nbsp;KB<br>1.00 | 🏆&nbsp;252.2&nbsp;µs<br>0.99<br>19.6&nbsp;KB<br>1.29 | 392.2&nbsp;µs<br>1.53<br>78.4&nbsp;KB<br>**5.13** | 261.1&nbsp;µs<br>1.02<br>25.9&nbsp;KB<br>1.70 | 329.9&nbsp;µs<br>1.29<br>25.9&nbsp;KB<br>1.70 | 281.6&nbsp;µs<br>1.10<br>21.2&nbsp;KB<br>1.39 | 366.4&nbsp;µs<br>1.43<br>48.9&nbsp;KB<br>**3.20** |
| WhereIn | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 330.6&nbsp;µs<br>1.00<br>52.6&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;276.4&nbsp;µs<br>$\color{#65a30d}{0.84}$<br>15.8&nbsp;KB<br>$\color{#16a34a}{0.30}$ | 362.5&nbsp;µs<br>1.10<br>86.9&nbsp;KB<br>1.65 | 448.9&nbsp;µs<br>1.36<br>94.6&nbsp;KB<br>1.80 | 414.6&nbsp;µs<br>1.25<br>76.7&nbsp;KB<br>1.46 | 356.9&nbsp;µs<br>1.08<br>87.4&nbsp;KB<br>1.66 | 458.9&nbsp;µs<br>1.39<br>43.3&nbsp;KB<br>0.82 | 411.6&nbsp;µs<br>1.25<br>35.4&nbsp;KB<br>0.67 | 529.8&nbsp;µs<br>1.60<br>94.6&nbsp;KB<br>1.80 |
| WhereIn | 20,000 | 🏆&nbsp;PalORM<br>💾&nbsp;PalORM | 381.7&nbsp;µs<br>1.00<br>52.7&nbsp;KB<br>1.00 | 🏆&nbsp;💾&nbsp;313.8&nbsp;µs<br>$\color{#65a30d}{0.82}$<br>16.0&nbsp;KB<br>$\color{#16a34a}{0.30}$ | 397.1&nbsp;µs<br>1.04<br>87.1&nbsp;KB<br>1.65 | 472.9&nbsp;µs<br>1.24<br>94.6&nbsp;KB<br>1.80 | 460.1&nbsp;µs<br>1.21<br>76.9&nbsp;KB<br>1.46 | 382.4&nbsp;µs<br>1.00<br>87.5&nbsp;KB<br>1.66 | 508.6&nbsp;µs<br>1.33<br>46.8&nbsp;KB<br>0.89 | 450.4&nbsp;µs<br>1.18<br>36.1&nbsp;KB<br>0.68 | 574.5&nbsp;µs<br>1.51<br>96.7&nbsp;KB<br>1.83 |
| Count | 2,000 | 🏆&nbsp;Dapper<br>💾&nbsp;ADO | 💾&nbsp;242.6&nbsp;µs<br>1.00<br>1.7&nbsp;KB<br>1.00 | 245.2&nbsp;µs<br>$\color{#d97706}{1.01}$<br>3.4&nbsp;KB<br>$\color{#dc2626}{2.02}$ | 241.1&nbsp;µs<br>0.99<br>1.8&nbsp;KB<br>1.10 | 243.1&nbsp;µs<br>1.00<br>2.5&nbsp;KB<br>1.49 | 332.0&nbsp;µs<br>1.37<br>40.8&nbsp;KB<br>**24.46** | 🏆&nbsp;226.5&nbsp;µs<br>0.93<br>1.8&nbsp;KB<br>1.06 | 292.8&nbsp;µs<br>1.21<br>7.3&nbsp;KB<br>**4.37** | 235.8&nbsp;µs<br>0.97<br>2.4&nbsp;KB<br>1.45 | 309.4&nbsp;µs<br>1.28<br>26.2&nbsp;KB<br>**15.72** |
| Count | 20,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;ADO | 💾&nbsp;656.0&nbsp;µs<br>1.00<br>2.8&nbsp;KB<br>1.00 | 645.8&nbsp;µs<br>$\color{#2563eb}{0.98}$<br>4.5&nbsp;KB<br>$\color{#dc2626}{1.59}$ | 639.5&nbsp;µs<br>0.97<br>3.0&nbsp;KB<br>1.04 | 🏆&nbsp;634.0&nbsp;µs<br>0.97<br>3.6&nbsp;KB<br>1.27 | 787.0&nbsp;µs<br>1.20<br>42.1&nbsp;KB<br>**14.84** | 643.7&nbsp;µs<br>0.98<br>2.9&nbsp;KB<br>1.04 | 759.0&nbsp;µs<br>1.16<br>8.6&nbsp;KB<br>**3.03** | 661.4&nbsp;µs<br>1.01<br>3.6&nbsp;KB<br>1.27 | 762.2&nbsp;µs<br>1.16<br>27.5&nbsp;KB<br>**9.70** |

### Transaction comparison (2000 tier only)

> 🏆 = fastest latency group · 💾 = least memory group

#### SQLite

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;Dapper.AOT<br>💾&nbsp;ADO | 💾&nbsp;20.4&nbsp;µs<br>1.00<br>4.0&nbsp;KB<br>1.00 | 20.6&nbsp;µs<br>$\color{#d97706}{1.01}$<br>4.5&nbsp;KB<br>$\color{#ea580c}{1.15}$ | 🏆&nbsp;20.1&nbsp;µs<br>0.99<br>4.1&nbsp;KB<br>1.03 | 22.1&nbsp;µs<br>1.08<br>4.3&nbsp;KB<br>1.08 | 123.9&nbsp;µs<br>**6.06**<br>60.9&nbsp;KB<br>**15.38** | 21.3&nbsp;µs<br>1.04<br>4.7&nbsp;KB<br>1.20 | 34.8&nbsp;µs<br>1.70<br>7.1&nbsp;KB<br>1.78 | 24.8&nbsp;µs<br>1.21<br>15.2&nbsp;KB<br>**3.83** | 92.5&nbsp;µs<br>**4.52**<br>13.6&nbsp;KB<br>**3.44** |
| TxHundredInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;PalORM | 🏆&nbsp;187.8&nbsp;µs<br>1.00<br>137&nbsp;KB<br>1.00 | 💾&nbsp;210.0&nbsp;µs<br>$\color{#ea580c}{1.12}$<br>93.2&nbsp;KB<br>$\color{#16a34a}{0.68}$ | 458.1&nbsp;µs<br>**2.44**<br>280&nbsp;KB<br>**2.05** | 562.0&nbsp;µs<br>**2.99**<br>297&nbsp;KB<br>**2.17** | 882.4&nbsp;µs<br>**4.70**<br>937&nbsp;KB<br>**6.85** | 247.1&nbsp;µs<br>1.32<br>220&nbsp;KB<br>1.61 | 1.63&nbsp;ms<br>**8.66**<br>550&nbsp;KB<br>**4.02** | 729.6&nbsp;µs<br>**3.89**<br>1361&nbsp;KB<br>**9.95** | 3.88&nbsp;ms<br>**20.69**<br>1216&nbsp;KB<br>**8.89** |
| TxBulkInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;linq2db | 🏆&nbsp;2.56&nbsp;ms<br>1.00<br>1758&nbsp;KB<br>1.00 | 2.59&nbsp;ms<br>$\color{#d97706}{1.01}$<br>1758&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 4.21&nbsp;ms<br>1.64<br>4353&nbsp;KB<br>**2.48** | 16.82&nbsp;ms<br>**6.57**<br>2705&nbsp;KB<br>1.54 | 19.39&nbsp;ms<br>**7.57**<br>17771&nbsp;KB<br>**10.11** | 4.20&nbsp;ms<br>1.64<br>4354&nbsp;KB<br>**2.48** | 8.04&nbsp;ms<br>**3.14**<br>3736&nbsp;KB<br>**2.13** | 💾&nbsp;2.90&nbsp;ms<br>1.13<br>1285&nbsp;KB<br>0.73 | 6.97&nbsp;ms<br>**2.72**<br>5627&nbsp;KB<br>**3.20** |
| TxRollback | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;585.3&nbsp;µs<br>1.00<br>435&nbsp;KB<br>1.00 | 704.6&nbsp;µs<br>$\color{#ea580c}{1.20}$<br>437&nbsp;KB<br>$\color{#d97706}{1.01}$ | 2.13&nbsp;ms<br>**3.64**<br>1410&nbsp;KB<br>**3.24** | 2.74&nbsp;ms<br>**4.68**<br>2005&nbsp;KB<br>**4.61** | 5.45&nbsp;ms<br>**9.31**<br>4629&nbsp;KB<br>**10.65** | 2.20&nbsp;ms<br>**3.77**<br>1625&nbsp;KB<br>**3.74** | 7.83&nbsp;ms<br>**13.38**<br>3591&nbsp;KB<br>**8.26** | 3.45&nbsp;ms<br>**5.90**<br>6605&nbsp;KB<br>**15.19** | 21.38&nbsp;ms<br>**36.53**<br>7383&nbsp;KB<br>**16.98** |
| EnumInserts | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;ADO | 🏆&nbsp;💾&nbsp;132.7&nbsp;µs<br>1.00<br>59.1&nbsp;KB<br>1.00 | 155.7&nbsp;µs<br>$\color{#ea580c}{1.17}$<br>59.5&nbsp;KB<br>$\color{#d97706}{1.01}$ | 336.1&nbsp;µs<br>**2.53**<br>190&nbsp;KB<br>**3.21** | 478.2&nbsp;µs<br>**3.60**<br>233&nbsp;KB<br>**3.94** | 757.0&nbsp;µs<br>**5.70**<br>765&nbsp;KB<br>**12.95** | 357.1&nbsp;µs<br>**2.69**<br>223&nbsp;KB<br>**3.77** | 1.27&nbsp;ms<br>**9.57**<br>503&nbsp;KB<br>**8.51** | 553.7&nbsp;µs<br>**4.17**<br>1053&nbsp;KB<br>**17.82** | 3.22&nbsp;ms<br>**24.26**<br>954&nbsp;KB<br>**16.13** |

#### MySQL

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;Dapper.AOT | 4.28&nbsp;ms<br>1.00<br>20.5&nbsp;KB<br>1.00 | 🏆&nbsp;4.20&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>22.2&nbsp;KB<br>$\color{#d97706}{1.08}$ | 💾&nbsp;4.27&nbsp;ms<br>1.00<br>19.9&nbsp;KB<br>0.97 | 4.31&nbsp;ms<br>1.01<br>21.2&nbsp;KB<br>1.03 | 5.53&nbsp;ms<br>1.29<br>133&nbsp;KB<br>**6.46** | 4.38&nbsp;ms<br>1.02<br>20.5&nbsp;KB<br>1.00 | 4.42&nbsp;ms<br>1.03<br>26.5&nbsp;KB<br>1.29 | 4.30&nbsp;ms<br>1.01<br>32.6&nbsp;KB<br>1.59 | 4.35&nbsp;ms<br>1.02<br>30.7&nbsp;KB<br>1.50 |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 25.28&nbsp;ms<br>1.00<br>347&nbsp;KB<br>1.00 | 💾&nbsp;26.09&nbsp;ms<br>$\color{#d97706}{1.03}$<br>328&nbsp;KB<br>$\color{#2563eb}{0.94}$ | 26.57&nbsp;ms<br>1.05<br>466&nbsp;KB<br>1.34 | 27.84&nbsp;ms<br>1.10<br>611&nbsp;KB<br>1.76 | 🏆&nbsp;9.32&nbsp;ms<br>**0.37**<br>1132&nbsp;KB<br>**3.26** | 25.82&nbsp;ms<br>1.02<br>350&nbsp;KB<br>1.01 | 29.81&nbsp;ms<br>1.18<br>808&nbsp;KB<br>**2.33** | 29.09&nbsp;ms<br>1.15<br>1604&nbsp;KB<br>**4.62** | 30.87&nbsp;ms<br>1.22<br>1512&nbsp;KB<br>**4.36** |
| TxBulkInsert | 2,000 | 🏆&nbsp;RepoDb<br>💾&nbsp;RepoDb | 11.25&nbsp;ms<br>1.00<br>479&nbsp;KB<br>1.00 | 11.20&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>490&nbsp;KB<br>$\color{#d97706}{1.02}$ | 22.66&nbsp;ms<br>**2.02**<br>6810&nbsp;KB<br>**14.21** | 🏆&nbsp;💾&nbsp;11.19&nbsp;ms<br>1.00<br>478&nbsp;KB<br>1.00 | 99.07&nbsp;ms<br>**8.81**<br>20607&nbsp;KB<br>**42.99** | 20.55&nbsp;ms<br>1.83<br>6802&nbsp;KB<br>**14.19** | 19.42&nbsp;ms<br>1.73<br>3666&nbsp;KB<br>**7.65** | 14.30&nbsp;ms<br>1.27<br>1188&nbsp;KB<br>**2.48** | 23.13&nbsp;ms<br>**2.06**<br>7044&nbsp;KB<br>**14.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;96.28&nbsp;ms<br>1.00<br>1284&nbsp;KB<br>1.00 | 98.07&nbsp;ms<br>$\color{#d97706}{1.02}$<br>1600&nbsp;KB<br>$\color{#ea580c}{1.25}$ | 103.02&nbsp;ms<br>1.07<br>2255&nbsp;KB<br>1.76 | 107.53&nbsp;ms<br>1.12<br>3632&nbsp;KB<br>**2.83** | 🏆&nbsp;29.76&nbsp;ms<br>**0.31**<br>9088&nbsp;KB<br>**7.08** | 103.21&nbsp;ms<br>1.07<br>2473&nbsp;KB<br>1.93 | 111.63&nbsp;ms<br>1.16<br>4953&nbsp;KB<br>**3.86** | 115.58&nbsp;ms<br>1.20<br>8650&nbsp;KB<br>**6.74** | 129.48&nbsp;ms<br>1.34<br>8822&nbsp;KB<br>**6.87** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;24.88&nbsp;ms<br>1.00<br>258&nbsp;KB<br>1.00 | 24.49&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>311&nbsp;KB<br>$\color{#ea580c}{1.21}$ | 25.27&nbsp;ms<br>1.02<br>397&nbsp;KB<br>1.54 | 26.77&nbsp;ms<br>1.08<br>520&nbsp;KB<br>**2.01** | 🏆&nbsp;8.31&nbsp;ms<br>**0.33**<br>845&nbsp;KB<br>**3.28** | 25.47&nbsp;ms<br>1.02<br>423&nbsp;KB<br>1.64 | 28.72&nbsp;ms<br>1.15<br>769&nbsp;KB<br>**2.98** | 26.84&nbsp;ms<br>1.08<br>1336&nbsp;KB<br>**5.18** | 30.84&nbsp;ms<br>1.24<br>1221&nbsp;KB<br>**4.73** |

#### PostgreSQL

| Operation | Tier | 🏆&nbsp;/&nbsp;💾 | ADO | PalORM | Dapper.AOT | RepoDb | EF Core | Dapper | FreeSql | linq2db | SqlSugar |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| TxSingleInsert | 2,000 | 🏆&nbsp;ADO<br>💾&nbsp;Dapper.AOT | 🏆&nbsp;1.48&nbsp;ms<br>1.00<br>8.2&nbsp;KB<br>1.00 | 1.54&nbsp;ms<br>$\color{#d97706}{1.04}$<br>9.5&nbsp;KB<br>$\color{#ea580c}{1.16}$ | 💾&nbsp;1.51&nbsp;ms<br>1.02<br>7.3&nbsp;KB<br>0.89 | 1.50&nbsp;ms<br>1.02<br>8.5&nbsp;KB<br>1.03 | 1.98&nbsp;ms<br>1.34<br>57.0&nbsp;KB<br>**6.93** | 1.52&nbsp;ms<br>1.03<br>7.9&nbsp;KB<br>0.96 | 1.60&nbsp;ms<br>1.08<br>11.8&nbsp;KB<br>1.43 | 1.48&nbsp;ms<br>1.00<br>20.2&nbsp;KB<br>**2.46** | 1.61&nbsp;ms<br>1.09<br>19.6&nbsp;KB<br>**2.39** |
| TxHundredInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;PalORM | 21.23&nbsp;ms<br>1.00<br>306&nbsp;KB<br>1.00 | 💾&nbsp;21.03&nbsp;ms<br>$\color{#d97706}{0.99}$<br>233&nbsp;KB<br>$\color{#65a30d}{0.76}$ | 19.91&nbsp;ms<br>0.94<br>306&nbsp;KB<br>1.00 | 22.76&nbsp;ms<br>1.07<br>425&nbsp;KB<br>1.39 | 🏆&nbsp;3.43&nbsp;ms<br>**0.16**<br>878&nbsp;KB<br>**2.86** | 21.28&nbsp;ms<br>1.00<br>276&nbsp;KB<br>0.90 | 23.89&nbsp;ms<br>1.13<br>679&nbsp;KB<br>**2.22** | 22.43&nbsp;ms<br>1.06<br>1527&nbsp;KB<br>**4.98** | 27.17&nbsp;ms<br>1.28<br>1516&nbsp;KB<br>**4.95** |
| TxBulkInsert | 2,000 | 🏆&nbsp;PalORM<br>💾&nbsp;ADO | 💾&nbsp;4.91&nbsp;ms<br>1.00<br>339&nbsp;KB<br>1.00 | 🏆&nbsp;4.82&nbsp;ms<br>$\color{#2563eb}{0.98}$<br>340&nbsp;KB<br>$\color{#6b7280}{1.00}$ | 15.50&nbsp;ms<br>**3.15**<br>6845&nbsp;KB<br>**20.18** | 5.80&nbsp;ms<br>1.18<br>844&nbsp;KB<br>**2.49** | 41.40&nbsp;ms<br>**8.42**<br>16229&nbsp;KB<br>**47.84** | 16.03&nbsp;ms<br>**3.26**<br>6846&nbsp;KB<br>**20.18** | 21.15&nbsp;ms<br>**4.30**<br>3658&nbsp;KB<br>**10.78** | 10.94&nbsp;ms<br>**2.23**<br>1177&nbsp;KB<br>**3.47** | 25.85&nbsp;ms<br>**5.26**<br>7701&nbsp;KB<br>**22.70** |
| TxRollback | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;106.16&nbsp;ms<br>1.00<br>900&nbsp;KB<br>1.00 | 106.55&nbsp;ms<br>$\color{#6b7280}{1.00}$<br>1209&nbsp;KB<br>$\color{#dc2626}{1.34}$ | 107.39&nbsp;ms<br>1.01<br>1503&nbsp;KB<br>1.67 | 113.89&nbsp;ms<br>1.07<br>2915&nbsp;KB<br>**3.24** | 🏆&nbsp;13.67&nbsp;ms<br>**0.13**<br>4239&nbsp;KB<br>**4.71** | 107.88&nbsp;ms<br>1.02<br>1718&nbsp;KB<br>1.91 | 117.60&nbsp;ms<br>1.11<br>4402&nbsp;KB<br>**4.89** | 116.44&nbsp;ms<br>1.10<br>7480&nbsp;KB<br>**8.31** | 140.69&nbsp;ms<br>1.33<br>8803&nbsp;KB<br>**9.78** |
| EnumInserts | 2,000 | 🏆&nbsp;EF Core<br>💾&nbsp;ADO | 💾&nbsp;20.29&nbsp;ms<br>1.00<br>155&nbsp;KB<br>1.00 | 19.36&nbsp;ms<br>$\color{#2563eb}{0.95}$<br>201&nbsp;KB<br>$\color{#dc2626}{1.30}$ | 19.63&nbsp;ms<br>0.97<br>249&nbsp;KB<br>1.61 | 20.71&nbsp;ms<br>1.02<br>340&nbsp;KB<br>**2.20** | 🏆&nbsp;3.14&nbsp;ms<br>**0.15**<br>665&nbsp;KB<br>**4.29** | 19.70&nbsp;ms<br>0.97<br>269&nbsp;KB<br>1.74 | 22.24&nbsp;ms<br>1.10<br>631&nbsp;KB<br>**4.08** | 22.51&nbsp;ms<br>1.11<br>1239&nbsp;KB<br>**8.00** | 26.40&nbsp;ms<br>1.30<br>1161&nbsp;KB<br>**7.50** |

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
<PackageReference Include="PalORM.PostgreSql" Version="7.3.0" />   <!-- or PalORM.MySql / PalORM.Sqlite -->
<PackageReference Include="PalORM.SourceGen" Version="7.3.0" PrivateAssets="all" />
```

The provider package brings `PalORM.Core` and the driver; the source generator must be referenced separately (`PalORM.SourceGen` with `PrivateAssets="all"` so it does not flow downstream). Six steps below, full patterns and decision tables in [Best practices](docs/最佳实践.md).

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

### Migrate and seed

```csharp
await db.MigrateAsync();                                                                    // three-dialect DDL, idempotent; FK order
await db.SeedAsync([new User { Id = 1, Email = "admin@example.com", CreatedAt = DateTime.UtcNow }]);   // idempotent upsert
List<string> missing = await db.ValidateSchemaAsync<User>();                                // diff the database against the entity
```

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
| SQLite | **3.54.1** (SQLite3MC 2.7.1) | Microsoft.Data.Sqlite.Core 11.0.0 | **3.35+** (`INSERT ... RETURNING`, declared unconditionally); bulk delete `json_each` uses a runtime probe and falls back to `IN` |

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
