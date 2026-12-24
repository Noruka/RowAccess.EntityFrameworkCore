# Design decisions

This document records the main design decisions of RowAccess.EntityFrameworkCore, the alternatives that were rejected and why. It is meant for contributors and for users who want to understand the trade-offs. For how the pieces fit together, see [architecture](architecture.md).

## Rules and grants

- **Grant table with structured JSON rules, not free-form expressions.** Rules can be validated, versioned and audited, and there is nothing to parse or inject.
- **Scopes and entity mappings in code; assignments in the table.** Scopes are a contract of the application and change with deployments. Who gets which rule changes at runtime.
- **Field rules with a closed set of operators.** They cover what an external rules engine would have offered. They are described by a JSON Schema and validated when a grant is written, not when a query runs.
- **Stable entity names in grants.** `Entity<T>("name", ...)` (by default the type name in lowercase, configurable with `EntityNames`; must be unique). Renaming a class does not break grants and classes with the same name in different namespaces do not collide.
- **Default permissions `{entity}.{action}`.** Less configuration. `.Read("x")`, `.Create("x")` and so on only rename a permission. To make sure an action can never be opened by a grant, use `.Disable(...)` or `.ReadOnly()`.
- **Named paths (`.Path`) for `Values` and `Fields` rules.** They model hierarchies without denormalizing. Using the same name throughout a hierarchy keeps grants uniform.

## Context

- **No built-in "tenant" concept.** The integrator defines what a context is (company, store, project...) and binds entities to it with `BindContext(...)`. Context keys are converted with `IParsable<T>` (int, Guid, enum, string).
- **The context is a hard AND.** A grant never crosses contexts. Several rules within a context are combined with OR, so the least restrictive one wins.
- **Several active contexts are the OR of (context AND rules of that context).** A user can see companies 1 and 2 at once without a grant from one company opening rows in the other.
- **Scopes relative to the subject are resolved within the active context.** "Own" or "department" use the subject's record in that context; the same person may have a different record in another company.
- **Tenants stay outside the library; the grant cache is partitioned.** With one database per tenant, the cache is split per tenant and fails closed if the partition cannot be resolved.

## Query filtering

- **Parameterized filters.** Per-user values are captured variables, so they do not pollute EF Core's query cache. Users whose rules have the same shape share one compiled query.
- **`Values` rules without `EF.Parameter`.** The captured value is already a parameter, and this respects each provider's collection translation mode (EF Core 10: `IN (@p1, ...)`).
- **Markers plus an `IQueryExpressionInterceptor`.** `ApplyAccessFilter` marks the query and the interceptor removes the markers and applies denied columns. The interceptor only runs when a query is compiled, so whatever affects its output travels as structure in the expression tree and is part of the cache key.
- **Automatic filter through the query provider.** `UseRowAccess` replaces `IAsyncQueryProvider` with `AccessQueryProvider`, which runs `ApplyAccessFilter` on every unmarked protected root (with the Update or Delete rules for the source of `ExecuteUpdate` / `ExecuteDelete`) before EF Core extracts parameters and looks up the query cache. The resulting tree is the same as the explicit one, so cache isolation between subjects is the same: rule shape in the key, values as parameters. The interceptor alone cannot do this: it only runs on a cache miss and does not know which subject will execute the cached query later.
- **The provider derives from `EntityQueryProvider` (internal API, `EF1001`).** It overrides only `Execute` and `ExecuteAsync`, whose signatures have been stable since EF Core 3. EF Core's own operators (`Include`, `AsNoTracking`...) check for that type, so a plain `IAsyncQueryProvider` decorator would disable them. Considered and rejected: replacing `IQueryCompiler` for regular queries (much larger internal surface; it is only subclassed for compiled queries), a custom `DbSet<T>` through `IDbSetSource` (also internal and with a far larger surface), a cache-key generator plus runtime parameters (needs `QueryCompilationContext`, which the interceptor does not receive).
- **The internal APIs are guarded by tests.** `EfCoreCompatibilityTests` checks the signatures of `EntityQueryProvider` and `QueryCompiler`, how EF Core calls them, and that the filter is still applied, and the suite can run against any EF Core version with `-p:EfCoreVersion=...` (see [CONTRIBUTING](../CONTRIBUTING.md#validating-a-new-ef-core-version)). Every new EF Core version, including patches, is validated that way before the dependency is raised.
- **Explicit mode is kept.** Registering only the interceptors keeps the previous behavior; `ApplyAccessFilter(action)` and `IgnoreAccessFilter()` work in both modes.
- **Fail closed.** Whatever the provider cannot see (compiled queries with `CompiledQueries = Throw`, queries built outside it) is still checked by the interceptor: querying a protected entity without a guard throws. Without the interceptor, EF Core cannot translate the markers.
- **Compiled queries: filtered by default, opt-in fail-closed or bypass.** `EF.CompileQuery` bypasses the query provider and is compiled once for every subject, so it cannot carry a per-subject filter. `AccessOptions.CompiledQueries` defaults to `Filter`, which runs each execution through the regular pipeline (rebinding the `DbContext` and the compiled-query parameters): safe and transparent, at the cost of the compilation benefit. `Throw` forbids them. `AllowUnfiltered` exists for projects that already rely on compiled queries without filtering; it is explicit, global, and reported through `OnAfterAccessFilter` on every execution. Both `Filter` and `AllowUnfiltered` need a subclass of EF Core's `QueryCompiler` (internal API) that overrides only `CreateCompiledQuery` and `CreateCompiledAsyncQuery`; the rest of the compiler is untouched.
- **Raw SQL.** `FromSql*` roots are entity query roots and get the filter as any other root. `Database.SqlQuery*` and `Database.ExecuteSql*` do not target an entity type and are out of scope.
- **Missing identity or context denies by default.** `Throw`, `Allow` or a per-entity handler (including a custom predicate that goes to SQL) are available.
- **Before and After events.** Before can add predicates or bypass the filter; After reports the decision, the predicate and the denied columns.
- **`IgnoreAccessFilter()` is opt-in and audited.** The integrator authorizes it through `CanIgnoreAccessFilter`; it is never allowed by default.
- **Automatic filtering instead of EF Core global query filters.** Pre-filtered sets exposed by the `DbContext` remain an option in explicit mode.

## Navigations

- **Target data becomes `default`, the source row is kept.** Each entity applies its own rules. Hiding the source row would let one entity's rules restrict another entity. Target filters are computed in `ApplyAccessFilter` (which knows the subject) and travel as tree structure; the interceptor applies them at compile time. The filter generated by the library itself is never rewritten.
- **Auto-includes of protected entities are a model validation error.** EF Core adds them outside the filter's view, so they cannot be filtered; configure `AutoInclude(false)` and use an explicit `Include`.

## Columns

- **Rows first, columns later.** Existing column denial is kept, but per-row column visibility (`CASE` per row) was rejected as too heavy for the generated SQL.
- **Denied columns are omitted from projections** (value `default`, not in the SQL). In `Where`, `OrderBy`, joins or when materializing the whole entity they throw. A condition is never dropped silently.
- **Denied columns are merged across active rules (union).** If any rule hides a column, it is hidden for the whole query. More restrictive, but never shows too much.

## Writes

- **Separate actions: read, create, update and delete.** Each has its own permission and grants; without grants it is denied, and `Disable()` / `ReadOnly()` close it regardless of grants. An update must satisfy the rule before and after the change. On a denied write, the integrator chooses `Throw` or `Skip`, globally or per entity.
- **Batched, async write validation.** One query per entity type and action, not one per row.
- **`ExecuteUpdate` cannot modify columns its own rule depends on.** Bulk updates are not validated row by row, so they could move rows out of scope; `SaveChanges` is the way to do that.
- **Write concurrency is out of scope.** If a row changes between the check and the write, that is an application concern (concurrency tokens, transactions), as with any write.

## Integration

- **Opt-in protection.** Only declared entities are filtered. Declaring is cheap (`[RowAccess]`, a configuration class or one fluent call), and an entity is never protected by accident.
- **Attributes are markers, not the full configuration.** `[RowAccess]` and `[RowAccessContext]` cover the simple case. Attribute arguments must be constants, so scopes, paths and handlers stay in fluent code, where navigation paths are lambdas checked by the compiler. Fluent configuration wins over attributes, as in EF Core.
- **Configuration classes** (`IEntityAccessConfiguration<T>` and assembly scanning) mirror EF Core's `IEntityTypeConfiguration<T>`, so the domain can stay free of RowAccess.
- **One registration per application.** RowAccess is registered once, with one `AccessOptions` for every DbContext; a second registration throws, because it would silently replace the first one. `AddRowAccess<TDbContext>` adds the interceptors with EF Core's `ConfigureDbContext` and resolves the access context from the request scope, so `IAccessDbContext` is optional. Defaults are the safe ones (403 for contexts without grants, validation at startup) and every one can be changed.

- **DbContext pooling through a scoped factory** that sets and clears the access context when an instance is leased and returned, following EF Core's guidance on state in pooled contexts, instead of constructor injection.
- **Grant administration**: idempotent `Grant`, `Revoke` (by id, key or subject) and atomic `Replace` per key. Changes are visible when the `AccessContext` reloads its grants.

## Providers

- **MySQL and MariaDB on EF Core 10 are supported through the `Microting.EntityFrameworkCore.MySql` fork**, because the official Pomelo provider has no EF Core 10 release yet. `UseParameterizedCollectionMode(MultipleParameters)` is recommended so that `Values` rules are sent as parameters.

## Rejected alternatives

- **microsoft/RulesEngine as the rules engine.** It evaluates C# expressions written as text (through System.Linq.Dynamic.Core) compiled into in-memory delegates. It does not produce an `IQueryable` that EF Core can translate to SQL, and it brings back free-form expressions (Dynamic LINQ had CVE-2023-32571).
- **Native PostgreSQL row-level security as the only mechanism.** The library must be database-agnostic and also handle columns.
- **EF Core global query filters on their own.** Fixed shape, no column handling and no fail-closed behavior.
- **EF Core 10 named global query filter with a fixed shape.** It would generate SQL with dead branches, limit `Values` rules to declared properties, and on required navigations EF Core drops the source row (inner join), against the "target becomes default" decision.
- **Replacing EF Core's `IQueryCompiler` or query provider as the only mechanism.** Full control, but it relies on internal APIs that break between EF Core versions. Automatic mode (`UseRowAccess`) does replace both, as an opt-in layer over the explicit `ApplyAccessFilter` + interceptor design; `EfCoreCompatibilityTests` and the `[10.0.0, 11.0.0)` dependency range contain the risk, and explicit mode does not depend on them.
