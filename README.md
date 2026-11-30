# RowAccess.EntityFrameworkCore

Row-level access control for EF Core 10+. Declarative, context-aware rules that filter reads and guard writes, updates and deletes, with no dependency on a specific database provider.

> **Status: preview.** The API may still change.

## Features

- **Declarative rules per entity**: scopes (e.g. "own department"), value lists and field rules, translated to SQL by EF Core.
- **Four actions**: `Read`, `Create`, `Update`, `Delete`. Reads are filtered; `SaveChanges` and bulk operations (`ExecuteUpdate`/`ExecuteDelete`) are validated. On a denied write you choose `Throw` or `Skip`.
- **Integrator-defined context**: bind rules to any context key you define (company, store, region...) via `BindContext`, with different permissions per context.
- **Navigations**: rules of the target entity are applied when navigating (`Include`, `ThenInclude`, projections, `Join`, `GroupBy`, auto-includes).
- **Column denial**: hide columns; when several rules apply, denied columns are merged (union).
- **Hierarchies without denormalising** via `.Path(name, navigation)`.
- **Explicit, authorised opt-out** with `IgnoreAccessFilter()`.
- **DbContext pooling** support.
- **ASP.NET Core package**: `AddRowAccess`, subject/context resolvers (claims, header, route), EF grant store and `HybridCache` caching with tenant partitioning.
- **Provider-agnostic**: tested on SQLite, PostgreSQL and MySQL.

## Packages

| Package | Purpose |
|---|---|
| `RowAccess.EntityFrameworkCore` | Core: rules, query filter, interceptors. |
| `RowAccess.EntityFrameworkCore.AspNetCore` | ASP.NET Core integration. |

Requires .NET 10 and EF Core 10.

```bash
dotnet add package RowAccess.EntityFrameworkCore --prerelease
dotnet add package RowAccess.EntityFrameworkCore.AspNetCore --prerelease   # optional
```

Namespaces match the package names: `RowAccess.EntityFrameworkCore` and `RowAccess.EntityFrameworkCore.AspNetCore`.

## Quick start

```csharp
using RowAccess.EntityFrameworkCore;

var options = new AccessOptions()
    .Scope<Employee>("department", nameof(Employee.UserId), nameof(Employee.DepartmentId), nameof(Employee.CompanyId))
    // Default permissions: vacation.read, vacation.create, vacation.update, vacation.delete.
    // .Read("x") etc. only rename them; .Disable(AccessAction.Delete) or .ReadOnly() close actions.
    .Entity<Vacation>("vacation", e => e
        .Read("vacations.read")
        .Disable(AccessAction.Delete)
        .BindContext(v => v.CompanyId)
        .Scope("department", v => v.Employee.DepartmentId));

// DbContext : IAccessDbContext, with
// AddInterceptors(new AccessQueryInterceptor(options), new AccessSaveChangesInterceptor(options))
var ids = await db.Vacations.ApplyAccessFilter().Select(v => v.Id).ToListAsync();
```

### ASP.NET Core

```csharp
using RowAccess.EntityFrameworkCore.AspNetCore;

builder.Services.AddRowAccess(options, r => r
    .SubjectFromClaims()                 // sub + roles
    .ContextFromHeader("X-Company")      // context defined by you (company, store...)
    .RejectContextWithoutGrants()
    .UseEfGrantStore<AppDb>()
    .CacheGrants(TimeSpan.FromMinutes(5),
        partition: sp => sp.GetRequiredService<ITenantAccessor>().TenantId)); // required with DB-per-tenant
builder.Services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql(cs).UseRowAccess(sp));
app.UseRowAccess();

// Writes: SaveChanges validates Create/Update/Delete; bulk operations use the action's filter
await db.Vacations.ApplyAccessFilter(AccessAction.Delete)
    .Where(v => v.Reason == "Test")
    .ExecuteDeleteAsync();

// Explicit, authorised opt-out
options.CanIgnoreAccessFilter = (access, type) => access.Subject?.Roles?.Contains("auditor") == true;
var all = await db.Set<Vacation>().IgnoreAccessFilter().ToListAsync();
```

### Hierarchies

```csharp
.Entity<Payroll>("payroll", e => e
    .BindContext(p => p.CompanyId)
    .Path("WorkCenterId", p => p.Employee.WorkCenterId)) // ForValues("WorkCenterId", [3, 5]) applies here and on Employee
```

### MySQL

With the EF Core 10 MySQL provider (`Microting.EntityFrameworkCore.MySql`), configure collections as parameters, otherwise they are inlined as literals:

```csharp
o.UseMySql(cs, version, my => my.UseParameterizedCollectionMode(ParameterTranslationMode.MultipleParameters));
```

## Repository layout

- `src/RowAccess.EntityFrameworkCore` — core library.
- `src/RowAccess.EntityFrameworkCore.AspNetCore` — ASP.NET Core integration.
- `schema/access-rule.schema.json` — JSON Schema for rules.
- `tests/RowAccess.EntityFrameworkCore.Tests` — sample scenario (employees, departments, vacations across two companies; the domain is only an example).
- `benchmarks/RowAccess.EntityFrameworkCore.Benchmarks` — BenchmarkDotNet suite.
- `docs/` — design notes and decisions (Spanish).

## Versioning

Versions follow [SemVer 2.0](https://semver.org) and, like Microsoft's EF Core packages, the major version matches the
EF Core major version it targets: `10.x` targets EF Core 10. Previews use the `-preview.N` suffix (for example
`10.0.0-preview.1`), then `-rc.N`, then the stable `10.0.0`.

## Releasing

Push a tag such as `v10.0.0-preview.1`. The `publish` workflow tests, packs both packages with the version taken from
the tag (with symbols) and pushes them to nuget.org using Trusted Publishing, so no API key is stored.

## Build and test

```bash
dotnet test RowAccess.EntityFrameworkCore.slnx
```

Pick the provider with `ROWACCESS_PROVIDER=sqlite|postgres|mysql|sqlserver` and its connection string in `ROWACCESS_PG`, `ROWACCESS_MYSQL` or `ROWACCESS_SQLSERVER` (see `tests/RowAccess.EntityFrameworkCore.Tests/TestEnv.cs`). SQLite needs nothing.

Benchmarks:

```bash
cd benchmarks/RowAccess.EntityFrameworkCore.Benchmarks && dotnet run -c Release -- --filter '*'
```

## License

[MIT](LICENSE)
