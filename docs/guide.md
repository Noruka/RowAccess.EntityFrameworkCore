# Usage guide

This guide covers the main features of RowAccess.EntityFrameworkCore. The examples use an HR domain (companies, employees, departments, vacations) only as an illustration. For a first working setup, start with the [README](../README.md#quick-start).

- [Core concepts](#core-concepts)
- [Configuring entities](#configuring-entities)
- [Rules](#rules)
- [Contexts](#contexts)
- [Actions and writes](#actions-and-writes)
- [Navigations](#navigations)
- [Denied columns](#denied-columns)
- [Missing identity or context](#missing-identity-or-context)
- [Bypass and IgnoreAccessFilter](#bypass-and-ignoreaccessfilter)
- [Events](#events)
- [Managing grants](#managing-grants)
- [DbContext pooling](#dbcontext-pooling)
- [ASP.NET Core](#aspnet-core)
- [Provider notes](#provider-notes)
- [Limitations](#limitations)

## Core concepts

| Concept | What it is | Where it lives |
|---|---|---|
| **Subject** | Who is asking: a user, a machine client, plus optional roles (`AccessSubject`). | Per request, in `IAccessContext`. |
| **Context** | The integrator-defined boundary the request runs in: a company, a store, a project... Zero, one or several keys. | Per request, in `IAccessContext`. |
| **Entity configuration** | Which entities are protected, their stable name, how they bind to the context and how they reach each scope. | Code (`AccessOptions`), at startup. |
| **Scope** | A named relation between the subject and a value, such as "the departments I belong to". | Code (`AccessOptions.Scope`). |
| **Permission** | A string per entity and action, by default `{entity}.{action}` (`vacation.read`). | Code; referenced by grants. |
| **Grant** | A row saying "subject S, in context C, has permission P on entity E with rule R". | Database (`AccessGrant` table) or any `IAccessGrantStore`. |
| **Rule** | A structured JSON document: `All`, `Values`, `Scope` or `Fields`, plus optional denied columns. | Inside each grant (`RuleJson`). |

How grants combine:

- Several grants for the same entity and action are combined with **OR**: the least restrictive rule wins.
- The context is a hard **AND**: a grant for company 1 never opens rows of company 2.
- With several active contexts, the filter is the **OR** of `(context AND rules of that context)`.
- A grant with a `null` context applies in every active context.
- No grant means no rows (deny by default).

Subject keys in grants are `u:{id}` for users, `m:{id}` for machine clients and `r:{role}` for roles. `AccessSubject.GrantKeys()` returns all the keys of a subject.

## Configuring entities

Protection is opt-in: only the entities you declare are filtered. There are three ways to declare one, and they can be mixed:

| Way | Example | Use it for |
|---|---|---|
| Marker attribute | `[RowAccess("vacation")]` on the class, `[RowAccessContext]` on the context property | Entities that only need a name and a context. |
| Configuration class | `class VacationAccess : IEntityAccessConfiguration<Vacation>` | Scopes, paths and per-entity behaviors, keeping the domain free of RowAccess. |
| Inline fluent API | `access.Entity<Vacation>("vacation", e => ...)` | Small models and tests. |

Precedence: fluent configuration (inline or in a configuration class) wins over attributes, and attributes win over conventions.

- **Attributes** are found in the EF model the first time a DbContext uses the options, or when `AccessOptions.ApplyModel(model)` is called. Mark only the root of an entity hierarchy: derived types (TPH, TPT, TPC) use its rules and name (registering or marking them is a validation error), and `CanIgnoreAccessFilter` receives the derived type. `[RowAccess(ReadOnly = true)]` disables create, update and delete.
- **Configuration classes** are applied with `ApplyConfigurationsFromAssembly(assembly)` (any constructor without parameters, public or not) or `ApplyConfiguration(new VacationAccess())`. `AddRowAccess<TDbContext>` scans the assembly of the DbContext.
- **Context convention.** `BindContextByConvention("CompanyId")` binds every protected entity that has that property. `BindContext(...)` or `[RowAccessContext]` override it, and `.WithoutContext()` opts an entity out.
- **Validation.** When the options meet an EF model, they check that context properties exist, that every scope used by an entity is registered and that scope sources are part of the model, that no derived entity type is registered on its own and that no navigation auto-includes a protected entity. Errors are reported together. `AddRowAccess<TDbContext>` runs this check at startup; otherwise it runs on the first query or save of each model.

```csharp
var access = new AccessOptions()
    .Scope<Employee>("own",        e => e.UserId, e => e.Id,           context: e => e.CompanyId)
    .Scope<Employee>("department", e => e.UserId, e => e.DepartmentId, context: e => e.CompanyId)
    .Entity<Vacation>("vacation", e => e
        .BindContext(v => v.CompanyId)
        .Scope("own", v => v.EmployeeId)
        .Scope("department", v => v.Employee.DepartmentId))
    .Entity<Employee>("employee", e => e
        .BindContext(x => x.CompanyId)
        .Scope("own", x => x.Id)
        .Scope("department", x => x.DepartmentId)
        .ReadOnly());
```

- **Stable name.** `Entity<T>("vacation", ...)`, `.Named("vacation")` or `[RowAccess("vacation")]` store grants under `vacation`. Renaming the class does not break existing grants, and two classes with the same name in different namespaces do not collide. Without a name, the type name is formatted with `EntityNames(...)`: lowercase by default (`VacationRequest` becomes `vacationrequest`), or `TypeName`, `CamelCase`, `KebabCase`, `SnakeCase`, or a custom `Func<Type, string>`. Default names change when the class is renamed, so give explicit names to entities with grants in production. Names must be unique.
- **Permissions.** Each action gets `{name}.read`, `{name}.create`, `{name}.update` and `{name}.delete`. `.Read("x")`, `.Create("x")`, `.Update("x")` and `.Delete("x")` only rename a permission (`.Permission("x")` is the same as `.Read("x")`).
- **Disabled actions.** `.Disable(AccessAction.Delete)` or `.ReadOnly()` deny an action whatever the grants say. The validator rejects grants for disabled actions.
- **Listing permissions.** `EntityAccessConfig.EffectivePermissions` and `AccessOptions.GetConfigByName(name)` help build an administration UI.

### Scopes

`Scope<TSource>(name, subject, value, context)` (property selectors, or property names as strings) reads: "in `TSource`, the rows where `subjectProperty` equals the subject id (and `contextProperty` equals the active context) give the values of `valueProperty`". Each entity then says how it reaches that value with `.Scope(name, path)`. The result is translated as an `EXISTS` subquery, so it is always evaluated against current data.

Scopes are resolved inside the active context: if the same person has a different employee record in another company, each company uses its own record.

### Named paths

`.Path(name, path)` lets `Values` and `Fields` rules filter on a property reached through references, without denormalizing:

```csharp
.Entity<Payroll>("payroll", e => e
    .BindContext(p => p.CompanyId)
    .Path("WorkCenterId", p => p.Employee.WorkCenterId))
```

A rule `AccessRule.ForValues("WorkCenterId", [3, 5])` now works on both `Employee` (direct property) and `Payroll` (path). Paths can only follow properties and references, not collections, and the name cannot clash with an existing property.

## Rules

Rules are stored as JSON in `AccessGrant.RuleJson`. Create them with the factory methods:

```csharp
AccessRule.All();                                       // every row in the context
AccessRule.ForScope("department");                      // rows reachable through a scope
AccessRule.ForValues("DepartmentId", new[] { 1, 2 });   // a property (or named path) in a list
AccessRule.ForFields(                                   // conditions combined with AND
    FieldCondition.Of("Amount", FieldOperator.Between, 0, 1000),
    FieldCondition.Of("Status", FieldOperator.In, "Open", "Approved"));
```

`All`, `ForScope` and `ForValues` take optional denied columns as the last arguments (see [Denied columns](#denied-columns)).

Field operators form a closed set: `Eq`, `Ne`, `In`, `NotIn`, `Between`, `Gt`, `Ge`, `Lt`, `Le`, `IsNull` and `IsNotNull`. Strings are compared with `string.Compare`, which EF Core translates. Values are captured as SQL parameters.

The JSON is camelCase and omits nulls. Its schema is [`schema/access-rule.schema.json`](../schema/access-rule.schema.json) (JSON Schema draft 2020-12), also shipped inside the NuGet package under `schema/`. Example:

```json
{ "version": 1, "kind": "Fields", "conditions": [ { "property": "Amount", "op": "Between", "values": [0, 1000] } ], "deniedColumns": [] }
```

Rules contain no free-form expressions, so there is nothing to parse or inject.

## Contexts

The library has no notion of "tenant". You decide what a context is and bind entities to it:

```csharp
.Entity<Document>("document", e => e.BindContext(d => d.WorkspaceId))
```

Context keys are strings in `IAccessContext` and in grants. They are converted to the property type with `IParsable<T>`, so `int`, `Guid`, `string`, enums and similar types work. A key that cannot be converted throws.

Several contexts can be active at once:

```csharp
var context = new AccessContext { Subject = subject, ContextKeys = ["1", "2"] };
```

Each context applies only its own grants. An entity without `BindContext` is not restricted by context, but grants still only load for the active contexts (and `null`).

## Actions and writes

Every action has its own permission and grants.

- **Read**: every query on the entity gets the read filter (with `UseRowAccess`), or `ApplyAccessFilter()` adds it explicitly.
- **Create**: on `SaveChanges`, each added row must satisfy the Create rule.
- **Update**: on `SaveChanges`, the stored row must satisfy the Update rule **before** the change and the new values **after** it. You cannot move a row out of your scope.
- **Delete**: on `SaveChanges`, the stored row must satisfy the Delete rule.

`AccessSaveChangesInterceptor` performs these checks with one query per entity type and action (keys in batches), in both `SaveChanges` and `SaveChangesAsync`. Rules that navigate (`v.Employee.DepartmentId`) are resolved through foreign keys, and scopes through subqueries.

### Denied writes

By default a denied write throws `AccessDeniedException` and nothing is saved. You can skip only the denied rows instead, globally or per entity:

```csharp
access.OnWriteDenied = _ => WriteDeniedBehavior.Throw;   // default

.Entity<Vacation>("vacation", e => e
    .OnWriteDenied(ctx => ctx.Action == AccessAction.Delete
        ? WriteDeniedBehavior.Skip                          // detach and keep saving the rest
        : WriteDeniedBehavior.Throw))
```

`WriteDeniedContext` exposes the `EntityEntry`, the action, the reason and the access context. With `Skip`, an added row is detached and modified or deleted rows go back to `Unchanged`. A write that another check relied on (the owner of an owned entity, or a principal a navigating rule read) is validated again after a skip, so it cannot stand on a skipped change. A skipped delete or update that EF Core would apply again when saving, through a client-side cascade (`ClientCascade`, `ClientSetNull`) from a principal deleted in the same save, throws `AccessDeniedException`.

### Bulk operations

`ExecuteUpdate` and `ExecuteDelete` use the filter of their action. With `UseRowAccess` it is applied automatically to the source of the operation; in explicit mode the source must be `ApplyAccessFilter(action)`:

```csharp
// Automatic: only the rows the subject may delete.
await db.Vacations.Where(v => v.Reason == "Test").ExecuteDeleteAsync();

// Explicit mode:
await db.Vacations
    .ApplyAccessFilter(AccessAction.Update)
    .ExecuteUpdateAsync(s => s.SetProperty(v => v.IsPublic, true));
```

Only row-preserving operators (`Where`, `OfType`, `OrderBy`/`ThenBy` (and `Descending`), `Skip`, `Take`, `TagWith`/`TagWithCallSite`, `AsNoTracking`/`AsTracking`, `IgnoreQueryFilters`, `IgnoreAutoIncludes`) may sit between the filter and the bulk operation of a protected entity; `SelectMany`, `Join` and other operators throw `AccessDeniedException`. Using the read filter for a bulk operation, or reading rows with a write filter, throws `AccessDeniedException`. Because bulk updates are not checked row by row, `ExecuteUpdate` cannot set columns that the Update rule depends on; use `SaveChanges` for that.

Concurrency between the check and the write (the row changes in between) is an application concern: use concurrency tokens or transactions as for any other write.

## Navigations

Each entity keeps its own rules when reached through a navigation. The source row stays visible, and the data of a target row the subject cannot see comes back as `default`:

```csharp
// Ana sees her vacation; if she cannot read the employee, EmployeeName is null.
var rows = await db.Vacations.ApplyAccessFilter()
    .Select(v => new { v.Id, EmployeeName = v.Employee.Name })
    .ToListAsync();
```

- **References** become `CASE WHEN <target filter> THEN <value> END`, in projections and also in `Where` and `OrderBy`, so the filter cannot be used as an oracle.
- **Collections** are filtered: `e.Vacations` becomes `e.Vacations.Where(<filter>)`, including `Count`, `Any`, `Select` and `Include`.
- `Include`, `ThenInclude`, `Join`, `GroupJoin`, `LeftJoin`, `RightJoin` and `GroupBy` are supported, in method syntax and in query syntax (`from ... join ... where ... select`).
- The library's own filter is never rewritten: a scope path such as `v => v.Employee.DepartmentId` is not affected by the rules of `Employee`.
- Foreign keys are columns of the source: `v.EmployeeId` is visible, `v.Employee.Id` is not if the employee is hidden.

Cases that would expose data without a filter fail closed:

- Projecting a whole protected entity through a reference (`new { v.Employee }`) or a reference `Include` throws `DeniedColumnException`, and so does a collection `Include` whose target has denied columns; project the columns you need.
- A protected collection projected without `Select` throws `NotSupportedException`.
- Navigating to a protected entity from an unprotected root throws `UnguardedQueryException`.
- `AutoInclude` of a navigation to a protected entity is a model validation error (`InvalidOperationException` on first use): auto-included rows cannot be filtered. Configure `Navigation(x => x.Nav).AutoInclude(false)` and use an explicit `Include` (collections are filtered) or project the columns.
- `Include("Path")` and `EF.Property<T>(x, "Navigation")` that reach a protected entity throw; use the lambda `Include` (collections are filtered) or project the columns.
- Derived types (TPH, TPT, TPC) use the rules of the root of their hierarchy; protect the root, not the derived types.
- Owned entities are written under the owner's update rule, checked on the owner's stored row. A change to an owned value that the owner's rule reads (for example `Address.Country`) is denied: the new owner row cannot be evaluated before saving. Rules that read owned values cannot evaluate an owner that is being created or updated either (`NotSupportedException`), so keep such rules on owner columns.
- Cascades that EF Core applies to tracked entities (also with `CascadeDeleteTiming` or `DeleteOrphansTiming` set to `OnSaveChanges`) are validated like explicit deletes.
- Deleting a row whose foreign keys cascade (`Cascade` or `SetNull`) in the database to protected rows is denied unless the subject may delete (or update, for `SetNull`) every affected row. `ExecuteDelete` on such a row always throws, also for bypass subjects: the check is part of query compilation.
- Lazy loading is not supported.

## Denied columns

A rule can hide columns:

```csharp
AccessRule.ForScope("department", nameof(Vacation.Reason))
```

- In projections, a denied column is not selected and comes back as `default`.
- In `Where`, `OrderBy`, join or grouping keys, or `EF.Property`, it throws `DeniedColumnException`. A condition is never dropped silently.
- Materializing the whole entity while a column is denied throws and asks for a `Select`. So does handing it to client code: as an argument or instance of a method EF Core evaluates on the client (`Map(c.Orders)`, `c.Orders.First().Describe()`), through a conditional or `??` in a DTO member, or by reading an unmapped property (`e.SalaryText`). A value typed as `object` is checked against every guarded entity.
- If any active rule hides a column, it is hidden for the whole query (union of denied columns).

Column rules are kept intentionally simple: row filtering is the main feature, and per-row column visibility is not planned for now.

## Missing identity or context

When there is no subject or no context, the default is to deny (empty results):

```csharp
access.MissingIdentity = MissingIdentityBehavior.Deny;   // Deny | Throw | Allow
access.MissingContext  = MissingIdentityBehavior.Deny;
```

Per entity, a handler can decide, including a custom predicate that goes to SQL:

```csharp
.Entity<Vacation>("vacation", e => e
    .OnMissingIdentity(ctx => ctx.Reason == MissingReason.NoSubject
        ? MissingDecision.Filter<Vacation>(v => v.IsPublic)
        : MissingDecision.Deny))
```

`Throw` raises `AccessContextMissingException`.

A missing identity never widens access beyond the context binding. For an entity with `BindContext`, the `NoSubject`
decision (`Filter` or `Allow`) is combined with the active contexts, so an anonymous caller in company 1 only sees the public
rows of company 1. If there is no context either, the `NoContext` decision is applied as well (by default, `Deny`).

## Bypass and IgnoreAccessFilter

- **Bypass**: `new AccessContext { Bypass = true }` skips every check. Use it for system tasks such as seeding or migrations. It is reported in the After event.
- **IgnoreAccessFilter**: `db.Set<Vacation>().IgnoreAccessFilter()` skips the filter for one query, only if `AccessOptions.CanIgnoreAccessFilter` allows it for the current context. Otherwise it throws `AccessDeniedException`. It is reported in the After event with `Decision == AccessDecisions.Ignored`.

```csharp
access.CanIgnoreAccessFilter = (ctx, entityType) => ctx.Subject?.Roles?.Contains("auditor") == true;
```

### Automatic and explicit modes

`UseRowAccess` registers the interceptors and a query provider that adds the read filter to every query on a protected entity, so `db.Vacations` behaves as `db.Vacations.ApplyAccessFilter()`:

```csharp
optionsBuilder.UseSqlServer(cs).UseRowAccess(access);                // without ASP.NET Core
builder.Services.AddRowAccess<AppDb>(...);                           // ASP.NET Core: enabled by default
```

- The filter is added before EF Core parameterizes and caches the query, exactly as `ApplyAccessFilter()` would: the shape of the rules is part of the cache key and their values are SQL parameters, so subjects never share rows, and subjects with rules of the same shape share one compiled query.
- Queries captured in lambdas (`Where(v => db.Employees.Any(...))`, `db.Set<Employee>()`) are filtered with the same subject. `Find` and explicit loading are filtered too.
- `ApplyAccessFilter(action)` and `IgnoreAccessFilter()` keep working and are not filtered again.
- `EF.CompileQuery` / `EF.CompileAsyncQuery` on protected entities follow `AccessOptions.CompiledQueries` (see [Compiled queries](#compiled-queries)).
- The provider derives from EF Core's `EntityQueryProvider`, an internal API (`EF1001`), and replaces `IAsyncQueryProvider` through `ReplaceService`. It does not work with `UseInternalServiceProvider`.

Registering only the interceptors (`AddInterceptors(new AccessQueryInterceptor(access), new AccessSaveChangesInterceptor(access))`) keeps the explicit mode: querying a protected entity without `ApplyAccessFilter()` throws. In that mode you can expose pre-filtered sets from the `DbContext`:

```csharp
public IQueryable<Vacation> VisibleVacations => Set<Vacation>().ApplyAccessFilter();
```

### Compiled queries

EF Core compiles `EF.CompileQuery` and `EF.CompileAsyncQuery` once and reuses the result for every `DbContext`, so a compiled query cannot carry the filter of each subject. `AccessOptions.CompiledQueries` decides what happens when one reads a protected entity, directly or through a navigation. Compiled queries on unprotected entities are not affected.

| Value | Behavior |
|---|---|
| `Filter` (default) | Runs the query through the regular pipeline with the filter of the current subject, as if it had not been compiled. Safe, but it loses the benefit of compilation: on each execution EF Core extracts the parameters and looks the query up in its cache (it does not recompile it). |
| `Throw` | Throws `UnguardedQueryException` when the query runs. Use it to forbid compiled queries on protected entities. |
| `AllowUnfiltered` | Runs the query as compiled by EF Core, **without any access control**: every subject sees every row and column of the protected entities it reads. Each execution raises `OnAfterAccessFilter` with `AccessDecisions.CompiledUnfiltered` for each protected entity, so it can be audited. |

```csharp
// Forbid compiled queries on protected entities:
var access = new AccessOptions { CompiledQueries = CompiledQueryBehavior.Throw };

// Only for projects that already rely on compiled queries and accept the risk:
access.CompiledQueries = CompiledQueryBehavior.AllowUnfiltered;
access.Events.OnAfterAccessFilter += e =>
{
    if (e.Decision == AccessDecisions.CompiledUnfiltered)
    {
        logger.LogWarning("Unfiltered compiled query on {Entity} for {Subject}", e.EntityType.Name, e.Access.Subject?.Id);
    }
};
```

The option is a global setting. The default, `Filter`, keeps existing compiled queries working and safe; use `AllowUnfiltered` only when the compiled queries do not expose data the subject must not see. It only applies with `UseRowAccess` (or `AddRowAccess`): it replaces EF Core's `QueryCompiler`, an internal API (`EF1001`), overriding only `CreateCompiledQuery` and `CreateCompiledAsyncQuery`. With only the interceptors (explicit mode), compiled queries on protected entities always throw.

### Raw SQL

- `FromSql`, `FromSqlRaw` and `FromSqlInterpolated` on a protected entity are filtered like any other query: EF Core wraps the SQL as a subquery and adds the access filter around it, also under `ExecuteUpdate` and `ExecuteDelete`. In explicit mode they fail closed unless the query goes through `ApplyAccessFilter(db, access, options)`.
- `Database.SqlQuery`, `Database.SqlQueryRaw`, `Database.ExecuteSql` and `Database.ExecuteSqlRaw` are **out of scope**: they do not target an entity type, and the SQL is sent as written. Do not use them for data the subject must not see, or apply the access rules in the SQL yourself.

## Events

```csharp
access.Events.OnBeforeAccessFilter += e =>
{
    if (e.Access.Subject?.Id == "system") e.Bypass = true;
    else if (e.EntityType == typeof(Vacation)) e.AddPredicate<Vacation>(v => !v.IsArchived);
};

access.Events.OnAfterAccessFilter += e =>
    logger.LogDebug("{Entity} {Action}: {Decision}, denied columns: {Columns}",
        e.EntityType.Name, e.Action, e.Decision, string.Join(",", e.DeniedColumns));
```

The Before event can add predicates or bypass the filter. The After event reports the decision (one of the `AccessDecisions` constants), the final predicate and the denied columns, and `NavigatedFrom` when the entity was reached through a navigation. Use it for auditing and diagnostics.

For logs, metrics and traces through `ILogger`, `Meter` and `ActivitySource` (OpenTelemetry), see [Diagnostics](diagnostics.md). They need no code.

## Managing grants

`IAccessGrantAdmin` changes grants. `EfAccessGrantAdmin` works on the `AccessGrant` table of your `DbContext`; map it, with its index on the subject key, with:

```csharp
modelBuilder.ApplyRowAccess();   // table "AccessGrants"; ApplyRowAccess("MyTable") to rename it
```

```csharp
var admin = new EfAccessGrantAdmin(db, access);   // passing AccessOptions enables validation
var key = new AccessGrantKey("u:ana", "1", "vacation.read", "vacation");

await admin.GrantAsync(key, AccessRule.ForScope("own"));            // idempotent
await admin.ReplaceAsync(key, [AccessRule.ForScope("department")]); // atomic replace of everything under the key
await admin.RevokeAsync(key);                                       // by key, or RevokeAsync(grantId)
await admin.RevokeAllAsync("u:ana");                                // remove a subject everywhere
```

Grants are validated when they are written, not when they are queried: entity, permission, disabled actions, scope, properties and paths, operator arity, and conversion of each value to the property type. Invalid grants throw `AccessRuleValidationException` with the list of errors. You can also call `AccessGrantValidator.Validate` or `EnsureValid` yourself.

Subject and context keys are compared ordinally: `u:ana` and `u:Ana` are different subjects, whatever the collation of the grant table. Scopes, in contrast, compare the subject id with a column of your model in the database, with the collation of that column; use a case-sensitive one if two identifiers can differ only in case.

`EfAccessGrantAdmin` saves through the `DbContext` it receives, so other pending changes tracked by that context are saved too. If you call it inside your own transaction, the grant cache is invalidated before the commit, and another request may cache the old grants again until they expire; commit first when that matters.

An `AccessContext` that has already loaded its grants does not see later changes until `LoadGrantsAsync` runs again. In ASP.NET Core that happens on the next request, and the cache is invalidated automatically.

To keep grants somewhere else, implement `IAccessGrantStore` (and `IAccessGrantAdmin` if needed). `InMemoryAccessGrantStore` is available for tests.

## DbContext pooling

`AddRowAccess<TDbContext>` targets `AddDbContext`, where RowAccess reads the request's access context from the scoped service provider. With `AddDbContextPool` or `AddPooledDbContextFactory`, the access context cannot be injected in the constructor. Implement `IPoolableAccessDbContext` and clear the context when the instance goes back to the pool:

```csharp
public class AppDb(DbContextOptions<AppDb> options) : DbContext(options), IPoolableAccessDbContext
{
    private IAccessContext? _access;

    public IAccessContext AccessContext => _access!;              // null is treated as "no identity"
    public AccessOptions AccessOptions => this.GetAccessOptions(); // read from the registered interceptor
    public void SetAccessContext(IAccessContext? access) => _access = access;

    public override void Dispose() { _access = null; base.Dispose(); }
    public override ValueTask DisposeAsync() { _access = null; return base.DisposeAsync(); }
}
```

Then lease instances through `AccessDbContextFactory<AppDb>`, registered as scoped, which assigns the current `IAccessContext` on each lease. This follows the EF Core guidance on [managing state in pooled contexts](https://learn.microsoft.com/ef/core/performance/advanced-performance-topics#managing-state-in-pooled-contexts).

## ASP.NET Core

```csharp
builder.Services.AddDbContext<AppDb>(o => o.UseNpgsql(cs));

builder.Services.AddRowAccess<AppDb>(
    access => access.BindContextByConvention("CompanyId"),
    r => r.ContextFromHeader<int>("X-Company").ContextFromClaim("company"));

app.UseAuthentication();
app.UseRowAccess();
```

`AddRowAccess<TDbContext>` registers everything with defaults: configuration classes from the DbContext assembly, the interceptors on `TDbContext` (through EF Core's `ConfigureDbContext`), `SubjectFromClaims()`, the EF grant store of `TDbContext` with caching, `RejectContextWithoutGrants()` and a check of the configuration against the model at startup. The DbContext does not need to implement `IAccessDbContext`: RowAccess takes the options from the interceptor and the access context from the request scope.

For full control, build the options yourself and use the non-generic overload:

```csharp
builder.Services.AddRowAccess(access, r => r
    .SubjectFromClaims(userIdClaim: "sub", machineIdClaim: "client_id")
    .ContextFromHeader("X-Company")
    .RejectContextWithoutGrants()
    .UseEfGrantStore<AppDb>()
    .CacheGrants(TimeSpan.FromMinutes(5)));

builder.Services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql(cs).UseRowAccess(sp));
```

### Several DbContexts

Register RowAccess once: a second `AddRowAccess` call throws. Declare the entities of every DbContext in the same options and add `UseRowAccess(sp)` to each additional DbContext. Options are checked against each model separately, so an entity that is not part of a model is ignored there.

```csharp
builder.Services.AddRowAccess<AppDb>(access => access
    .ApplyConfigurationsFromAssembly(typeof(ReportsDb).Assembly));   // only if it is another assembly

builder.Services.AddDbContext<ReportsDb>((sp, o) => o.UseNpgsql(reportsCs).UseRowAccess(sp));
```

All of them share the access context of the request and the grant store of `AppDb`. Only the model of `AppDb` is checked at startup; the others are checked on first use.

### Resolvers and middleware

- **Subject resolvers**: `SubjectFromClaims(...)` (user id claim, role claim, machine client claim) or `Subject(http => ...)`.
- **Context resolvers**: `ContextFromHeader` (several keys separated by commas), `ContextFromRoute`, `ContextFromClaim` (one claim per key) or `Context(http => ...)`. They run in order and the first one that returns keys wins, so `ContextFromHeader(...).ContextFromClaim(...)` uses the header when present and the token otherwise.
- **Typed context keys**: `ContextFromHeader<int>("X-Company")` and `ContextFromRoute<Guid>("workspaceId")` answer 400 when a value does not parse as the key type.
- **`RejectContextWithoutGrants()`** answers 403 when the request asks for a context in which the subject has no grant. It is on by default with `AddRowAccess<TDbContext>`; `AllowContextWithoutGrants()` turns it off.
- **Grant store**: `UseEfGrantStore<TDbContext>()` or `UseGrantStore(sp => ...)`. Map the grant table with `modelBuilder.ApplyRowAccess()`.
- **Middleware**: `UseRowAccess()` resolves the subject and contexts, loads the grants and fills the scoped `IAccessContext`. Register it after `UseAuthentication()`.

### Is a context header safe?

The client controls the header, so it only selects among the contexts the subject is already allowed to use:

- Grants never cross contexts. A grant for company 1 opens no rows of company 2, so asking for company 2 without a grant there returns nothing.
- With `RejectContextWithoutGrants()` (the default of `AddRowAccess<TDbContext>`), that request is answered with 403 instead.
- A grant with a `null` context applies in every context by design; give it only to subjects that may see all of them.
- Typed resolvers reject malformed values with 400 before any query runs.

### Grant caching and tenants

Grants are cached with `HybridCache`, tagged by subject key, and invalidated by the registered `IAccessGrantAdmin` when grants change.

If each tenant has its own database, the same subject key (`u:ana`) can exist in several tenants. Partition the cache so tenants never share entries:

```csharp
.CacheGrants(TimeSpan.FromMinutes(5),
    partition: sp => sp.GetRequiredService<ITenantAccessor>().TenantId)
```

When a partition is configured and cannot be resolved for a request, the store throws instead of falling back to a shared entry.

## Provider notes

RowAccess produces plain LINQ and works with any EF Core 10 provider that can translate it.

- **SQLite, PostgreSQL, SQL Server**: no special configuration. PostgreSQL sends collections as a single array parameter (`= ANY (@p)`).
- **MySQL and MariaDB**: the supported provider is `Microting.EntityFrameworkCore.MySql`, a fork of Pomelo for EF Core 10 (the official Pomelo provider has no EF Core 10 release yet). Use `UseParameterizedCollectionMode(ParameterTranslationMode.MultipleParameters)`. Without it, `Values` rules are inlined as constants and each set of values compiles its own query.

The [README](../README.md#database-providers) lists the database versions that have been verified.

## Limitations

- Lazy loading is not supported (fails closed).
- Columns can be hidden per query, not per row.
- `ExecuteUpdate` cannot change columns its own Update rule depends on.
- Grants changed during a request are visible from the next grant load.

See [architecture](architecture.md) for how the filter works and [design decisions](design-decisions.md) for the reasons behind these choices.
