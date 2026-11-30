# Architecture

This document explains how a request travels through the layers of RowAccess: where the identity and the context are set, where they are stored, and where EF Core reads them to filter queries and validate writes. For the API itself, see the [usage guide](guide.md).

## Layers at a glance

```mermaid
flowchart TB
    subgraph HTTP["ASP.NET Core (RowAccess.EntityFrameworkCore.AspNetCore)"]
        A["Authentication middleware<br/>builds HttpContext.User (claims)"]
        B["UseRowAccess() middleware<br/>subject + context resolvers"]
        S["IAccessGrantStore<br/>EF store + HybridCache"]
    end

    subgraph DI["Request scope (dependency injection)"]
        C["AccessContext (scoped, implements IAccessContext)<br/>Subject · ContextKeys · Grants · Bypass"]
    end

    subgraph APP["Your application"]
        D["DbContext<br/>IAccessDbContext, or the request scope through AddDbContext"]
        E["Query code<br/>db.Orders (filtered automatically)"]
    end

    subgraph CORE["EF Core (RowAccess.EntityFrameworkCore)"]
        F["AccessFilterBuilder<br/>grants → LINQ predicate + markers"]
        G["AccessQueryInterceptor<br/>IQueryExpressionInterceptor, at compile time"]
        H["AccessSaveChangesInterceptor<br/>SaveChanges / SaveChangesAsync"]
    end

    DB[("Database")]

    A --> B
    B -- "1. resolve subject and contexts" --> C
    B -- "2. load grants" --> S
    S -- "AccessGrant rows" --> C
    C -- "3. injected into" --> D
    E -- "4. reads db.AccessContext" --> F
    F --> G
    D -. "SaveChanges" .-> H
    H -- "reads db.AccessContext" --> C
    G -- "SQL with WHERE / EXISTS" --> DB
    H -- "validation queries" --> DB
```

Outside ASP.NET Core (background jobs, tests, console apps) there is no middleware: you create an `AccessContext`, set `Subject` and `ContextKey(s)`, call `LoadGrantsAsync(store)` and pass it to your `DbContext`. Everything from step 3 onwards is the same.

## Request flow

```mermaid
sequenceDiagram
    autonumber
    participant Client
    participant Auth as Authentication
    participant MW as UseRowAccess middleware
    participant Ctx as AccessContext (scoped)
    participant Store as Grant store (cached)
    participant Db as DbContext
    participant RA as ApplyAccessFilter + interceptors
    participant SQL as Database

    Client->>Auth: GET /orders (Bearer token, X-Company: 1)
    Auth->>MW: HttpContext.User with claims
    MW->>MW: SubjectFromClaims: "sub" → user, "client_id" → machine, roles
    MW->>MW: ContextFromHeader("X-Company") → ["1"]
    MW->>Ctx: Subject = u:ana (+ r:roles), ContextKeys = ["1"]
    MW->>Store: LoadAsync(subject keys, context keys)
    Store-->>Ctx: Grants (from HybridCache or the AccessGrant table)
    opt RejectContextWithoutGrants
        MW-->>Client: 403 if a requested context has no grants
    end
    MW->>Db: request continues, endpoint resolves the DbContext
    Note over Db,Ctx: The DbContext receives the same scoped IAccessContext
    Db->>RA: db.Orders (AccessQueryProvider applies the filter)
    RA->>Ctx: read Subject, ContextKeys and Grants
    RA->>RA: build predicate (context AND (rule1 OR rule2 ...)), values as parameters
    RA->>SQL: SELECT ... WHERE CompanyId = @p0 AND EXISTS (...)
    SQL-->>Client: only the rows the subject may read
```

### Who sets what

| Data | Set by | Stored in | Read by |
|---|---|---|---|
| Subject (user, machine client, roles) | Subject resolver in `UseRowAccess()`, or your code | `AccessContext.Subject` | Filter builder (scopes compare against `Subject.Id`), grant loading (`GrantKeys()`) |
| Context keys (company, store...) | Context resolver in `UseRowAccess()`, or your code | `AccessContext.ContextKeys` | Filter builder (`BindContext` AND), grant loading |
| Grants | `IAccessGrantStore` via `LoadGrantsAsync` | `AccessContext.Grants` | Filter builder and write validation |
| Bypass | Your code (system tasks) | `AccessContext.Bypass` | Filter builder and write validation |
| Entity configuration, scopes, policies | Your startup code | `AccessOptions` (singleton) | Everything |

Subject keys follow a fixed convention: `u:{id}` for users, `m:{id}` for machine clients and `r:{role}` for each role. A request loads the grants of all its keys for its active contexts, plus grants with a `null` context.

## Reading data

`ApplyAccessFilter()` runs every time a query is built, so it knows the current subject. With `UseRowAccess`, `AccessQueryProvider` (a subclass of EF Core's query provider, scoped to the `DbContext`) calls it for every unmarked protected root just before EF Core extracts parameters and looks up its query cache:

1. It finds the entity configuration and the grants of the requested action.
2. It turns each rule into a LINQ predicate. User-specific values (subject id, context key, `Values` lists) are captured variables, so EF Core sends them as SQL parameters.
3. It combines them: `OR` over active contexts of `(context AND (rule1 OR rule2 ...))`.
4. It wraps the query in marker methods that carry the denied columns and the filters of every protected entity reachable by navigation, as part of the expression tree.

`AccessQueryInterceptor` is an EF Core `IQueryExpressionInterceptor`. It runs **once per query shape**, when EF Core compiles the query, not on every execution. It:

- removes the markers (if the interceptor is not registered, EF Core cannot translate them and the query fails: fail closed);
- throws `UnguardedQueryException` when a protected entity is queried without a marker;
- rewrites navigations to protected entities with their own filters, and replaces denied columns with `default` in projections, or throws if they are used in filters, ordering or keys.

Because the interceptor only runs at compile time, everything that changes its output travels as structure in the expression tree and becomes part of EF Core's query cache key. Values travel as parameters. As a result, users whose rules have the same shape share one compiled query, and the number of compiled shapes is bounded by the rule kinds, not by the number of users.

## Writing data

`AccessSaveChangesInterceptor` runs inside `SaveChanges` and `SaveChangesAsync`. It reads the `IAccessContext` from the `DbContext` (through `IAccessDbContext` when implemented, otherwise from the application service provider that `AddDbContext` attaches) and, for each protected entity type and action:

- **Added**: checks the new row against the Create rule.
- **Modified**: checks the stored row (queried by key) and the new values against the Update rule.
- **Deleted**: checks the stored row against the Delete rule.

Checks are batched: one query per entity type and action with the keys of all affected rows. Denied rows throw `AccessDeniedException` or are skipped, depending on `OnWriteDenied`.

`ExecuteUpdate` and `ExecuteDelete` do not go through `SaveChanges`. Their source must carry the guard of `AccessAction.Update` or `AccessAction.Delete`, which the query interceptor checks. With `UseRowAccess` the provider adds it to the source root automatically; in explicit mode it comes from `ApplyAccessFilter(action)`.

## Grant caching

```mermaid
flowchart LR
    MW["UseRowAccess()"] --> C["CachedAccessGrantStore"]
    C -- "hit" --> HC[("HybridCache<br/>key: partition + subject keys + context keys<br/>tags: one per subject key")]
    C -- "miss" --> EF["EfAccessGrantStore"] --> T[("AccessGrant table")]
    ADM["IAccessGrantAdmin<br/>Grant / Revoke / Replace"] --> T
    ADM -- "RemoveByTag(subject)" --> HC
```

With one database per tenant, configure a cache partition so that the same subject key in two tenants never shares an entry. If a partition is configured and cannot be resolved, the store throws.

## Pooling

Pooled `DbContext` instances are created once and reused, so the access context cannot come from the constructor. `AccessDbContextFactory<TContext>` (scoped) leases an instance from the pool and calls `SetAccessContext` with the scope's `IAccessContext`; the instance clears it when it returns to the pool. See the [usage guide](guide.md#dbcontext-pooling).

## Known limitations

| Area | Status |
|---|---|
| Lazy loading | Not supported; fails closed. |
| Column visibility | Per query (union of denied columns), not per row. |
| SQL Server | Supported by the test suite, not yet verified. |
| MySQL on EF Core 10 | Depends on the `Microting.EntityFrameworkCore.MySql` fork until the official Pomelo provider supports EF Core 10. |
| Performance | Measured on SQLite, SQL Server and PostgreSQL ([results](performance.md)): reads cost about the same as a hand-written filter, `Values` grants on the same property are merged into one `IN`, and scope checks in `SaveChanges` are batched. |
| Operations | No built-in migrations for the grant table, administration UI or `Explain()` yet. Logs, metrics and traces are described in [Diagnostics](diagnostics.md). |
