# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The major version is aligned with EF Core: `10.x` targets EF Core 10.

## [Unreleased]

## [10.0.0-rc.1] - 2026-11-30

Release candidate. The public API is frozen until 10.0.0: only fixes are expected before the stable release.

### Added

- The public API of both packages is tracked with `Microsoft.CodeAnalysis.PublicApiAnalyzers` (`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` in each project), so any change to it fails the build until it is declared.
- Package icon (`assets/icon.png`, source in `assets/icon.svg`) for both packages.

### Changed

- **Breaking:** `AccessQueryProvider`, `AccessQueryCompiler`, `AccessMarkers` and `AccessSaveChangesInterceptor.BatchSize` are no longer public. They are implementation details (the first two derive from internal EF Core types) and are still used the same way through `UseRowAccess`.
- Docs: matrix of verified providers. The whole suite (164 tests, explicit and automatic modes) passes on SQLite, SQL Server 2022, PostgreSQL 17, MySQL 8.4 and MariaDB 11.4; MySQL and MariaDB through `Microting.EntityFrameworkCore.MySql`.

## [10.0.0-preview.3] - 2026-11-30

### Added

- `EfCoreCompatibilityTests`, which fail with a clear message when an EF Core version changes the internal APIs the automatic filter and compiled queries build on.
- The test project takes the EF Core version as an MSBuild property (`-p:EfCoreVersion=...`) to validate new EF Core versions; see CONTRIBUTING.

### Changed

- Performance: in `SaveChanges`, existence checks that cannot become one `IN` (for example scopes compared on strings, decimals or dates) run as columns of one query per 100 checks, each one exactly as in the query of one row, so the database compares values with the same rules. 100 rows with a scope on a string: 83 to 15 ms on PostgreSQL, 148 to 16 ms on SQL Server.

## [10.0.0-preview.2] - 2026-11-30

### Added

- `AddRowAccess<TDbContext>()`: one registration with defaults (configuration classes from the DbContext assembly, interceptors through `ConfigureDbContext`, claims subject, EF grant store, 403 for contexts without grants, validation at startup).
- `[RowAccess]` and `[RowAccessContext]` marker attributes.
- `IEntityAccessConfiguration<T>`, `ApplyConfiguration` and `ApplyConfigurationsFromAssembly`.
- `BindContextByConvention`, `EntityAccessBuilder.Named` and `WithoutContext`.
- `Scope<TSource>` overload with property selectors.
- `ContextFromHeader<TKey>` and `ContextFromRoute<TKey>`: typed context keys, 400 when a value does not parse; `AllowContextWithoutGrants()`.
- `EntityNames(EntityNameStyle)` and `EntityNames(Func<Type, string>)` to choose how default entity names are derived.
- `ModelBuilder.ApplyRowAccess()` maps the grant table.
- `AccessOptions.ApplyModel(model)` checks the configuration against an EF model.
- `UseRowAccess(AccessOptions)` on `DbContextOptionsBuilder`, and `AccessQueryProvider`: the access filter is applied automatically to every query on a protected entity, including `FromSql` roots, queries captured in lambdas, `Find` and the source of `ExecuteUpdate` / `ExecuteDelete` (with the rules of their action). `IgnoreAccessFilter()` is the audited way to skip it and `ApplyAccessFilter(action)` still applies the rules of a specific action.
- Diagnostics with the standard .NET APIs: source-generated `ILogger` messages with stable ids (`RowAccessEventIds`), metrics on the `RowAccess.EntityFrameworkCore` meter and activities on the `RowAccess.EntityFrameworkCore` activity source, named after the OpenTelemetry conventions. `RowAccessDiagnostics` holds the names. Nothing is recorded without listeners.
- Benchmarks on SQLite, SQL Server and PostgreSQL: reads, first compilation, grant count, grant loading, `SaveChanges` and diagnostics overhead. Results in `docs/performance.md`.
- `AccessOptions.CompiledQueries` (`CompiledQueryBehavior`) for compiled queries (`EF.CompileQuery`, `EF.CompileAsyncQuery`) on protected entities: `Filter` (default) runs them with the current subject's filter, `Throw` rejects them, and `AllowUnfiltered` runs them without access control and reports each execution with `AccessDecisions.CompiledUnfiltered`. `UseRowAccess` now also replaces EF Core's `QueryCompiler` (`AccessQueryCompiler`).

### Changed

- Default entity names are now the type name in lowercase (`Vacation` becomes `vacation`, permission `vacation.read`). Use `EntityNames(EntityNameStyle.TypeName)` to keep the previous behaviour.
- `IAccessDbContext` is optional when the DbContext is registered with `AddDbContext`: the access context comes from the request scope.
- `SaveChanges` validation now also runs for DbContexts that do not implement `IAccessDbContext`; without an access context, writes to protected entities are denied.
- `UseRowAccess(IServiceProvider)` and `AddRowAccess<TDbContext>()` in `RowAccess.EntityFrameworkCore.AspNetCore` now enable the automatic filter. Register the interceptors with `AddInterceptors` to keep the explicit mode.
- **Behaviour change:** with `UseRowAccess` (and `AddRowAccess<TDbContext>()`), compiled queries on protected entities no longer throw `UnguardedQueryException`: they are filtered with the current subject's rules, as if they had not been compiled. Set `AccessOptions.CompiledQueries = CompiledQueryBehavior.Throw` to keep rejecting them. In explicit mode (interceptors only) they still throw.

### Fixed

- Performance: `Values` rules on the same property are merged into one `IN` with the union of their values, so the cost and the compiled query no longer depend on the number of grants (100 grants: 11.7 to 2.2 ms per query on PostgreSQL). Grants are indexed by entity and permission once per `AccessContext`.
- Performance: in `SaveChanges`, navigations are read once per distinct foreign key and scope checks of new values are batched into one query per 500 distinct key-like values (100 rows: 85 to 9 ms on PostgreSQL).
- Performance: `SaveChanges` evaluated the new values of every row by compiling an expression; it now interprets it, which makes validating 100 rows with a values rule 4 to 10 times faster.
- Security: on an entity with `BindContext`, a missing identity decision (`MissingDecision.Filter` or `Allow`) no longer replaces the context filter. An anonymous caller only sees rows of the active contexts, and without a context the `NoContext` decision also applies.
- Query-syntax joins (`from ... join ... where ... select`) no longer throw `DeniedColumnException` when a joined entity has denied columns. Denied columns are still rejected in filters, ordering and keys, and returning whole entities with denied columns still throws, also inside anonymous types, collections or groupings.
- The test suite runs on SQL Server: test entities use explicit keys (`ValueGeneratedNever`).

## [10.0.0-preview.1]

First public preview.

### Added

- Row-level access control for EF Core 10 with `ApplyAccessFilter()`: rules are translated to SQL by EF Core and work with any provider.
- Rule kinds stored as structured JSON grants: `All`, `Values`, `Scope` and `Fields` (operators `Eq`, `Ne`, `In`, `NotIn`, `Between`, `Gt`, `Ge`, `Lt`, `Le`, `IsNull`, `IsNotNull`), with a JSON Schema in `schema/access-rule.schema.json`.
- Separate `Read`, `Create`, `Update` and `Delete` actions with default permissions `{entity}.{action}`, `Disable()` and `ReadOnly()`.
- Write validation in `SaveChanges` and `SaveChangesAsync` (batched), with `Throw` or `Skip` on denied writes, and guarded `ExecuteUpdate` / `ExecuteDelete`.
- Integrator-defined contexts with `BindContext`, several active contexts and `IParsable` key conversion.
- Navigation support: `Include`, `ThenInclude`, projections, `Join`, `GroupJoin`, `LeftJoin`, `RightJoin`, `GroupBy` and auto-includes.
- Denied columns, merged across active rules.
- Named paths (`.Path`) for rules on parent entities in a hierarchy.
- Missing identity and missing context policies (`Deny`, `Throw`, `Allow`, custom filter).
- `OnBeforeAccessFilter` and `OnAfterAccessFilter` events.
- Audited opt-out with `IgnoreAccessFilter()` and `CanIgnoreAccessFilter`.
- Grant administration (`IAccessGrantAdmin`, `EfAccessGrantAdmin`) with validation when grants are written.
- DbContext pooling support with `IPoolableAccessDbContext` and `AccessDbContextFactory<TContext>`.
- `RowAccess.EntityFrameworkCore.AspNetCore`: `AddRowAccess`, `UseRowAccess` middleware, subject and context resolvers, EF Core grant store and `HybridCache` grant caching with tenant partitioning.

[Unreleased]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-rc.1...HEAD
[10.0.0-rc.1]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.3...v10.0.0-rc.1
[10.0.0-preview.3]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.2...v10.0.0-preview.3
[10.0.0-preview.2]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.1...v10.0.0-preview.2
[10.0.0-preview.1]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/releases/tag/v10.0.0-preview.1
