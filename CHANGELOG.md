# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). The major version is aligned with EF Core: `10.x` targets EF Core 10.

## [Unreleased]

### Added

- `UseRowAccess(AccessOptions)` on `DbContextOptionsBuilder`, and `AccessQueryProvider`: the access filter is applied automatically to every query on a protected entity, including `FromSql` roots, queries captured in lambdas, `Find` and the source of `ExecuteUpdate` / `ExecuteDelete` (with the rules of their action). `IgnoreAccessFilter()` is the audited way to skip it and `ApplyAccessFilter(action)` still applies the rules of a specific action.

### Changed

- `UseRowAccess(IServiceProvider)` in `RowAccess.EntityFrameworkCore.AspNetCore` now enables the automatic filter. Register the interceptors with `AddInterceptors` to keep the explicit mode.

### Fixed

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

[Unreleased]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/compare/v10.0.0-preview.1...HEAD
[10.0.0-preview.1]: https://github.com/Noruka/RowAccess.EntityFrameworkCore/releases/tag/v10.0.0-preview.1
