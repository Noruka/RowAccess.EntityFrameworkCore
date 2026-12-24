# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The major version is aligned with EF Core: `10.x` targets EF Core 10.

## [Unreleased]

## [10.0.0-rc.3] - 2026-12-24

Third release candidate, with the fixes from a second review of the whole code base. The public API is unchanged, but some fixes change behavior: entries marked **Breaking** may require changes in applications that worked with rc.2.

### Security

- **Breaking:** `EfAccessGrantStore` and `EfAccessGrantAdmin` match subject and context keys ordinally, whatever the collation of the grant table. With a case-insensitive collation (the default in SQL Server and MySQL), the subject `ana` received the grants of `Ana`, a grant for one could be taken as already stored for the other, and revoking one removed both. If grants were stored with a different case than the identifiers of the subjects or contexts, rewrite them with the exact value.
- **Breaking:** calling `AddRowAccess` twice throws `InvalidOperationException`. The second registration replaced the configuration of the first one, so the entities of the first DbContext could be read unfiltered. Declare the entities of every DbContext in one `AccessOptions`; see "Several DbContexts" in the usage guide.
- In `SaveChanges`, a new or modified row whose string is null no longer satisfies a `Lt` or `Le` rule on it. The database never accepted it, but the check in memory did.
- A stored rule with an unsupported `version` is rejected when it is evaluated, not only when it is written through `IAccessGrantAdmin`.
- A grant change invalidates the grant cache even if the request is cancelled after the change is stored. A revoked grant could stay cached until it expired.
- `AccessContext.LoadGrantsAsync` clears the previous grants before loading, so a failed load leaves no grants instead of those of the previous subject.

### Fixed

- In automatic mode, exceptions raised while the filter is built (for example `AccessContextMissingException` with `MissingIdentityBehavior.Throw`) reach the caller as documented instead of wrapped in `TargetInvocationException`. The same applies to synchronous `SaveChanges` and to configuration classes.
- `SaveChanges` can validate entities whose primary key is a shadow property (it threw `ArgumentNullException`) or a `byte[]` (it always denied the write).
- Grants of subjects with many roles are cached: the cache key exceeded the `HybridCache` limit of 1024 characters, so they were read from the database on every request.
- Malformed stored rules (missing values, scope or operands) throw `InvalidOperationException` with the reason instead of `NullReferenceException` or `ArgumentOutOfRangeException`.
- EF models that are no longer used can be garbage collected; `AccessOptions` kept every model it had seen.

### Changed

- The library is built with the recommended .NET analyzers and code style rules as errors.
- The `tests` workflow runs the suite on SQLite in every pull request and, when started manually, on PostgreSQL, SQL Server, MySQL and MariaDB.
- The publish workflow runs the tests in a job without publishing permissions and pins its actions to commit SHAs.

## [10.0.0-rc.2] - 2026-12-08

Second release candidate. It fixes the access-control bypasses found in the rc.1 security audit. The public API is unchanged, but some fixes change behavior: entries marked **Breaking** may require changes in models or queries that worked with rc.1.

### Security

- **Breaking:** derived entity types (TPH, TPT, TPC) inherit the rules of the root of their hierarchy: `Set<Derived>()`, `OfType<Derived>()`, `ExecuteUpdate`/`ExecuteDelete` on a derived set and writes of derived entities are filtered and validated. Registering or marking a derived type is now a validation error (its rows are also reached through the root set, where only the root rules apply): protect the root.
- Writes to owned entities (`OwnsOne`, `OwnsMany`) are validated against the stored row of their owner with the owner's update rule; a change to an owned value that the owner's rule reads is denied.
- Deleting a principal (protected or not) is denied when the database would cascade (`Cascade`) or set null (`SetNull`) on protected dependents the subject may not delete or update. `ExecuteDelete` on such a principal throws.
- `Include("Path")` (string overload) and `EF.Property` navigations that reach protected entities throw instead of loading unfiltered rows.
- **Breaking:** `AutoInclude` of a navigation (or skip navigation) to a protected entity is a model validation error: auto-included rows cannot be filtered. Configure `Navigation(x => x.Nav).AutoInclude(false)` and `Include` it explicitly where needed. `IgnoreAutoIncludes()`, the rc.1 workaround, no longer helps: the model itself is rejected.
- Entities with denied columns handed to client code throw `DeniedColumnException`: invoked delegates, user-defined operators and conversions, arguments and instances of client-evaluated methods (`Select(c => Map(c.Orders))`, `c.Orders.First().Describe()`), both branches of a conditional or `??` bound into a DTO, and unmapped properties (`e.SalaryText`), which EF Core evaluates by loading the whole entity.
- With `WriteDeniedBehavior.Skip`, a skipped write that EF Core would apply again through a client-side cascade (`ClientCascade`, `ClientSetNull`) when saving throws `AccessDeniedException` instead of being saved.
- A lambda `Include` of a collection whose target has denied columns throws `DeniedColumnException`; the included entities were loaded with those columns.
- `ExecuteUpdate`/`ExecuteDelete` of a protected entity accept only row-preserving operators (`Where`, `OfType`, ordering, `Skip`, `Take`, tags, tracking and filter switches) after the access filter: `SelectMany` or `Join` could reach the rows of another table.
- Cascades and orphan deletions that EF Core applies to tracked entities are validated also when `CascadeDeleteTiming` or `DeleteOrphansTiming` is `OnSaveChanges` (`CascadeTiming.Never` is left to EF Core).
- With `WriteDeniedBehavior.Skip`, writes that relied on a skipped change (the owner of an owned entity, a principal read by a navigating rule) are validated again.
- `ExecuteUpdate`: setters written with `EF.Property` are checked like member setters, setters that cannot be parsed are rejected, and read-denied columns can be neither read (predicates, values) nor written.
- Inside projections, denied columns used in the lambdas of query operators (predicates, orderings, keys, aggregate selectors) throw instead of being silently replaced by `default`. A denied column read by an operator without a lambda (for example `Select(o => o.Lines.Select(l => l.Secret).Max())`) is still replaced by `default`, so it never reaches the SQL.
- Rule JSON: `kind` is required and unknown members are rejected, so a missing kind or a typo (for example `deniedColums`) no longer widens a rule.
- `SubjectFromClaims` also reads `ClaimTypes.NameIdentifier` (where JWT bearer maps `sub` by default) when the user claim is `sub`, and only falls back to the machine claim when the principal has no user identifier.
- Pooled contexts that implement `IPoolableAccessDbContext` have their access context cleared automatically when returned to the pool.
- Context keys and exception messages are no longer written to logs by `QueryRejected`.

### Changed

- EF Core dependency constrained to `[10.0.0, 11.0.0)`: the library derives from internal EF Core types and EF Core 11 requires a new major version.
- Write validation evaluates string range comparisons ordinally (independent of the current culture; equal to the database under binary collations), and navigating rules read a principal added or modified in the same `SaveChanges` from the change tracker.
- Automatic mode builds navigation filters only for the protected types a query references, and caches the reachable-type analysis per model; `rowaccess.filter.decisions` and access-filter events no longer count unused navigations.
- Meter and ActivitySource versions no longer include the source revision suffix.
- Query results and DTO members typed as `object`, an interface, a base class or a non-generic collection are checked against every entity type they could hold: they throw when the query reads an entity with denied columns. Project concrete types instead.
- With `CompiledQueries = Throw`, rejected compiled queries are reported to logs and metrics.
- Docs: the whole suite (260 tests, explicit and automatic modes) passes on SQLite, SQL Server 2022, PostgreSQL 17, MySQL 8.4 and MariaDB 11.4.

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

- Default entity names are now the type name in lowercase (`Vacation` becomes `vacation`, permission `vacation.read`). Use `EntityNames(EntityNameStyle.TypeName)` to keep the previous behavior.
- `IAccessDbContext` is optional when the DbContext is registered with `AddDbContext`: the access context comes from the request scope.
- `SaveChanges` validation now also runs for DbContexts that do not implement `IAccessDbContext`; without an access context, writes to protected entities are denied.
- `UseRowAccess(IServiceProvider)` and `AddRowAccess<TDbContext>()` in `RowAccess.EntityFrameworkCore.AspNetCore` now enable the automatic filter. Register the interceptors with `AddInterceptors` to keep the explicit mode.
- **Behavior change:** with `UseRowAccess` (and `AddRowAccess<TDbContext>()`), compiled queries on protected entities no longer throw `UnguardedQueryException`: they are filtered with the current subject's rules, as if they had not been compiled. Set `AccessOptions.CompiledQueries = CompiledQueryBehavior.Throw` to keep rejecting them. In explicit mode (interceptors only) they still throw.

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

[Unreleased]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-rc.3...HEAD
[10.0.0-rc.3]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-rc.2...v10.0.0-rc.3
[10.0.0-rc.2]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-rc.1...v10.0.0-rc.2
[10.0.0-rc.1]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.3...v10.0.0-rc.1
[10.0.0-preview.3]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.2...v10.0.0-preview.3
[10.0.0-preview.2]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.1...v10.0.0-preview.2
[10.0.0-preview.1]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/releases/tag/v10.0.0-preview.1
