# <img src="https://raw.githubusercontent.com/Noruka/RowAccess.EntityFrameworkCore/master/assets/icon.png" alt="" width="40" height="40" align="top"> RowAccess.EntityFrameworkCore

[![Latest release](https://img.shields.io/github/v/release/Noruka/RowAccess.EntityFrameworkCore?include_prereleases&label=release)](https://github.com/Noruka/RowAccess.EntityFrameworkCore/releases)
[![RowAccess.EntityFrameworkCore on NuGet](https://img.shields.io/nuget/vpre/RowAccess.EntityFrameworkCore?label=RowAccess.EntityFrameworkCore)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore)
[![RowAccess.EntityFrameworkCore downloads](https://img.shields.io/nuget/dt/RowAccess.EntityFrameworkCore?label=downloads)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore)
[![RowAccess.EntityFrameworkCore.AspNetCore on NuGet](https://img.shields.io/nuget/vpre/RowAccess.EntityFrameworkCore.AspNetCore?label=RowAccess.EntityFrameworkCore.AspNetCore)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore.AspNetCore)
[![RowAccess.EntityFrameworkCore.AspNetCore downloads](https://img.shields.io/nuget/dt/RowAccess.EntityFrameworkCore.AspNetCore?label=downloads)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore.AspNetCore)
[![License: MIT](https://img.shields.io/github/license/Noruka/RowAccess.EntityFrameworkCore)](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/)
[![EF Core 10+](https://img.shields.io/badge/EF%20Core-10%2B-512BD4)](https://learn.microsoft.com/ef/core/)

Row-level access control for EF Core 10+. You declare, per entity, which rows a subject (a user, a role or a machine client) may read, create, update or delete. RowAccess turns those rules into ordinary LINQ predicates that EF Core translates to SQL, so the database only returns the rows the caller is allowed to see. It does not depend on any specific database provider.

> **Status: release candidate.** The public API is frozen until 10.0.0, the first stable release. Feedback and bug reports are welcome.

## Why

Most applications end up with access checks spread across controllers and repositories: `Where(x => x.CompanyId == user.CompanyId && ...)`. They are easy to forget, hard to audit and they drift. RowAccess moves those rules into one place:

- **Rules are data, not code.** Who can see what is stored as structured JSON grants in a table, so it can change at runtime, be validated and be audited. There are no free-form expressions to parse or inject.
- **The shape of the rules is code.** Scopes such as "my department" and how each entity reaches them are declared once at startup.
- **Automatic filter.** With `UseRowAccess`, every query on a protected entity is filtered, including `FromSql` roots, subqueries and `ExecuteUpdate` / `ExecuteDelete`. `IgnoreAccessFilter()` is the audited way out.
- **Fail closed.** A protected entity that cannot be filtered (for example a navigation from an unprotected entity) throws instead of being read unfiltered. A missing identity is denied by default. A denied column used in a `Where` throws instead of silently dropping the condition.

## Features

- **Four actions**: `Read`, `Create`, `Update` and `Delete`, each with its own permission and grants. Reads are filtered in SQL; `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` are validated. On a denied write you choose to throw or skip the row.
- **Rule kinds**: `All`, `Values` (a property in a list), `Scope` (relative to the subject, resolved as `EXISTS`) and `Fields` (closed set of operators such as `Eq`, `In`, `Between`, `Gt`).
- **Integrator-defined context**: bind an entity to any context key you define (company, store, region, project...) with `BindContext`. A grant never crosses contexts, and several active contexts are supported.
- **Navigations**: the target entity's rules are applied when navigating through `Include`, `ThenInclude`, projections, `Join` and `GroupBy`. Auto-including a protected entity is a model validation error, since auto-included rows cannot be filtered.
- **Column denial**: hide columns from projections; when several rules apply, denied columns are merged.
- **Hierarchies without denormalizing** through named paths (`.Path(name, navigation)`).
- **Explicit, authorized opt-out** with `IgnoreAccessFilter()`.
- **Compiled queries**: `EF.CompileQuery` and `EF.CompileAsyncQuery` are filtered with the current subject's rules by default; they can also be rejected or, explicitly and audited, run unfiltered.
- **Raw SQL**: `FromSql`, `FromSqlRaw` and `FromSqlInterpolated` roots are filtered as subqueries.
- **Diagnostics**: logs (`ILogger`), metrics (`Meter`) and traces (`ActivitySource`) named after the OpenTelemetry conventions, with no cost when nobody listens.
- **DbContext pooling** support.
- **ASP.NET Core integration**: `AddRowAccess`, subject and context resolvers (claims, header, route), an EF Core grant store and `HybridCache` grant caching with tenant partitioning.
- **Query cache friendly**: user-specific values are SQL parameters, so users whose rules have the same shape share one compiled query. Reads cost about the same as a hand-written filter ([benchmarks](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/performance.md)).

## Packages

| Package | Description |
|---|---|
| `RowAccess.EntityFrameworkCore` | Core library: rules, query filter, interceptors, grant store and administration. |
| `RowAccess.EntityFrameworkCore.AspNetCore` | ASP.NET Core integration: dependency injection, middleware, resolvers and caching. |

Both packages are published on NuGet by [shiruka](https://www.nuget.org/profiles/shiruka). Requirements: .NET 10 and EF Core 10.

```bash
dotnet add package RowAccess.EntityFrameworkCore --prerelease
dotnet add package RowAccess.EntityFrameworkCore.AspNetCore --prerelease   # optional
```

Namespaces match the package names.

## Quick start

The example uses a small HR domain (employees, departments and vacations). It is only an illustration: the library has no domain concepts of its own.

### 1. Choose the protected entities

Protection is opt-in. Mark an entity with an attribute, or keep your domain free of RowAccess and use a configuration class (next step). Both can be mixed; fluent configuration wins.

```csharp
using RowAccess.EntityFrameworkCore;

[RowAccess("vacation")]                  // stable name stored in grants; the lowercase type name when omitted
public class Vacation
{
    public int Id { get; set; }
    [RowAccessContext] public int CompanyId { get; set; }   // rows always belong to the active company
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
}
```

### 2. Add rules that need code (optional)

Scopes, paths and per-entity behaviors go in a class per entity, like EF Core's `IEntityTypeConfiguration<T>`. An entity configured this way does not need the attribute; set its stable name with `.Named("vacation")`.

```csharp
public sealed class VacationAccess : IEntityAccessConfiguration<Vacation>
{
    public void Configure(EntityAccessBuilder<Vacation> e) => e
        .Scope("department", v => v.Employee.DepartmentId)   // how a vacation reaches a department
        .Disable(AccessAction.Delete);                       // nobody can delete, whatever the grants say
}
```

### 3. Register it

The DbContext needs no RowAccess code besides mapping the grant table:

```csharp
public class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Vacation> Vacations => Set<Vacation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyRowAccess();
}
```

```csharp
using RowAccess.EntityFrameworkCore.AspNetCore;

builder.Services.AddDbContext<AppDb>(o => o.UseNpgsql(connectionString));

builder.Services.AddRowAccess<AppDb>(
    access => access
        .BindContextByConvention("CompanyId")                // optional: every protected entity with CompanyId
        .Scope<Employee>("department", e => e.UserId, e => e.DepartmentId, context: e => e.CompanyId),
    r => r.ContextFromHeader<int>("X-Company"));             // typed: 400 if it does not parse, 403 without grants

var app = builder.Build();
app.UseAuthentication();
app.UseRowAccess();                                          // after authentication
```

`AddRowAccess<AppDb>` applies these defaults, and each one can be changed:

| Default | Change it with |
|---|---|
| Configuration classes in the assembly of `AppDb` are applied; `[RowAccess]` entities are protected. | `access.ApplyConfigurationsFromAssembly(...)`, `access.Entity<T>(...)` |
| Interceptors and the automatic filter are added to `AppDb` (EF Core `ConfigureDbContext`). | `AddRowAccess(options, ...)` and `.UseRowAccess(sp)` for full control |
| The subject comes from the `sub`, role and `client_id` claims. | `r.SubjectFromClaims(...)`, `r.Subject(...)` |
| Grants are read from the `AccessGrant` table of `AppDb` and cached with `HybridCache` for 5 minutes. | `r.UseGrantStore(...)`, `r.CacheGrants(...)` |
| A context in which the subject has no grant is answered with 403. | `r.AllowContextWithoutGrants()` |
| The configuration is checked against the EF model at startup. | Errors are thrown with the full list of problems. |

### 4. Grant access

Grants are rows of the `AccessGrant` table: subject, context, permission, entity and a JSON rule. The default permissions are `{entity}.read`, `{entity}.create`, `{entity}.update` and `{entity}.delete`.

```csharp
// Ana can read vacations of her own department in company 1.
await admin.GrantAsync(   // IAccessGrantAdmin, registered by AddRowAccess; it validates every grant
    new AccessGrantKey(SubjectKey: "u:ana", ContextKey: "1", Permission: "vacation.read", Entity: "vacation"),
    AccessRule.ForScope("department"));

// Members of the "hr" role can read every vacation in any company.
await admin.GrantAsync(
    new AccessGrantKey("r:hr", ContextKey: null, "vacation.read", "vacation"),
    AccessRule.All());
```

Subject keys are `u:{id}` for users, `m:{id}` for machine clients and `r:{role}` for roles.

### 5. Query

```csharp
app.MapGet("/vacations", (AppDb db) => db.Vacations   // filtered automatically
    .OrderBy(v => v.Id)
    .ToListAsync());

// Skip the filter (authorized through CanIgnoreAccessFilter and audited):
var all = await db.Vacations.IgnoreAccessFilter().ToListAsync();
```

The filter is plain SQL (`EXISTS` and parameters), so paging, projections and includes keep working as usual.

### Without ASP.NET Core

The core package works with any host. Build the options yourself, register RowAccess with `UseRowAccess` and give the DbContext its access context through `IAccessDbContext`:

```csharp
var access = new AccessOptions()
    .ApplyConfigurationsFromAssembly(typeof(AppDb).Assembly)
    .Entity<Employee>("employee", e => e.BindContext(x => x.CompanyId));

public class AppDb(DbContextOptions<AppDb> options, IAccessContext accessContext, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => accessContext;
    public AccessOptions AccessOptions => accessOptions;
}

optionsBuilder.UseRowAccess(access);   // interceptors plus the automatic filter

var context = new AccessContext { Subject = new AccessSubject("ana", SubjectKind.User), ContextKey = "1" };
await context.LoadGrantsAsync(new EfAccessGrantStore(db));
```

## Learn more

- [Usage guide](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/guide.md): rules, contexts, actions and writes, navigations, columns, missing identity, automatic and explicit modes, compiled queries, raw SQL, events, grant administration, pooling and provider notes.
- [Diagnostics](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/diagnostics.md): logs, metrics and traces (OpenTelemetry).
- [Performance](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/performance.md): benchmark results on SQLite, SQL Server and PostgreSQL.
- [Architecture](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/architecture.md): how the filter and interceptors work, and the known limitations.
- [Design decisions](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/design-decisions.md): what was chosen, what was rejected and why.
- [Rule JSON Schema](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/schema/access-rule.schema.json), also shipped inside the NuGet package under `schema/`.

## Database providers

RowAccess only produces LINQ, so it works with any EF Core 10 provider that can translate it. These databases have been verified with EF Core 10:

| Database | Provider package | Test suite | End-to-end sample |
|---|---|---|---|
| SQLite | `Microsoft.EntityFrameworkCore.Sqlite` | Yes (default for local runs) | 65/65 requests |
| SQL Server 2022 | `Microsoft.EntityFrameworkCore.SqlServer` | Yes | 65/65 requests |
| PostgreSQL 17 | `Npgsql.EntityFrameworkCore.PostgreSQL` | Yes | 65/65 requests |
| MySQL 8.4 | `Microting.EntityFrameworkCore.MySql` | Yes | 65/65 requests |
| MariaDB 11.4 | `Microting.EntityFrameworkCore.MySql` | Yes | 65/65 requests |

- **Test suite**: the xUnit suite of this repository (164 tests at `10.0.0-rc.1`), passed in both the automatic and the explicit mode; the regression tests added after rc.1 have run on SQLite only so far (see [Running the tests](#running-the-tests)).
- **End-to-end sample**: with `10.0.0-preview.3`, a standalone ASP.NET Core Minimal API that consumes the NuGet package and exercises reads, writes, contexts, tenants with a partitioned grant cache, navigations, `Find`, `FromSql`, compiled queries, captured lambdas, query-syntax joins and invalid context headers through 65 HTTP requests with expected results. Every provider returned the same results as SQLite.

Other providers have not been tested. A provider is likely to work if it translates `EXISTS` subqueries and `Contains` over a parameterized collection.

**MySQL and MariaDB:** use `Microting.EntityFrameworkCore.MySql`, a fork of Pomelo that targets EF Core 10 (the official Pomelo provider has no EF Core 10 release yet). Configure collections as parameters, otherwise `Values` rules are inlined as literals and every set of values compiles its own query:

```csharp
o.UseMySql(cs, version, my => my.UseParameterizedCollectionMode(ParameterTranslationMode.MultipleParameters));
```

## EF Core versions

The library is compiled against EF Core 10.0.0 and runs on any EF Core 10.0.x patch. The automatic filter and the compiled query support derive from two EF Core internal types (`EntityQueryProvider` and `QueryCompiler`, diagnostic `EF1001`). `EfCoreCompatibilityTests` pins down everything the library relies on, so a breaking change in a new EF Core version shows up as a failing test with a clear message instead of a silent change in behavior. As of `10.0.0-rc.1`, the suite had been run on EF Core 10.0.15 and 11.0.0; write validation now also uses the internal `IStateManager`, pinned by the compatibility tests. See [Validating a new EF Core version](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CONTRIBUTING.md#validating-a-new-ef-core-version).

## Building from source

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Docker is only needed to run the tests against PostgreSQL, MySQL, MariaDB or SQL Server.

```bash
git clone https://github.com/Noruka/RowAccess.EntityFrameworkCore.git
cd RowAccess.EntityFrameworkCore
dotnet build RowAccess.EntityFrameworkCore.slnx
```

### Running the tests

By default the tests use SQLite in memory and need nothing else:

```bash
dotnet test RowAccess.EntityFrameworkCore.slnx
```

To run them against another provider, set `ROWACCESS_PROVIDER` to `sqlite`, `postgres`, `mysql` or `sqlserver`. Each test creates its own database and drops it afterwards. The connection string comes from `ROWACCESS_PG`, `ROWACCESS_MYSQL` or `ROWACCESS_SQLSERVER`; the defaults match these containers:

```bash
# PostgreSQL
docker run -d --name rowaccess-pg -e POSTGRES_PASSWORD=pg -p 5432:5432 postgres:17
ROWACCESS_PROVIDER=postgres dotnet test RowAccess.EntityFrameworkCore.slnx

# MySQL
docker run -d --name rowaccess-mysql -e MYSQL_ROOT_PASSWORD=my -p 3306:3306 mysql:8.4
ROWACCESS_PROVIDER=mysql dotnet test RowAccess.EntityFrameworkCore.slnx

# MariaDB (uses the MySQL settings)
docker run -d --name rowaccess-mariadb -e MARIADB_ROOT_PASSWORD=my -p 3306:3306 mariadb:11.4
ROWACCESS_PROVIDER=mysql dotnet test RowAccess.EntityFrameworkCore.slnx

# SQL Server
docker run -d --name rowaccess-mssql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='Pass@word1' -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
ROWACCESS_PROVIDER=sqlserver dotnet test RowAccess.EntityFrameworkCore.slnx
```

On Windows PowerShell, set the variable with `$env:ROWACCESS_PROVIDER = "postgres"` before `dotnet test`.

To run the tests against another EF Core version, pass `-p:EfCoreVersion=...` (for example `-p:EfCoreVersion=11.0.0`). See [Validating a new EF Core version](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CONTRIBUTING.md#validating-a-new-ef-core-version).

### Benchmarks

```bash
dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- --filter '*'
```

The suite runs on SQLite, SQL Server and PostgreSQL. See [Performance](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/performance.md) for the results and how to start the databases.

### Packing locally

```bash
dotnet pack src/RowAccess.EntityFrameworkCore -c Release -o artifacts
dotnet pack src/RowAccess.EntityFrameworkCore.AspNetCore -c Release -o artifacts
```

## Repository layout

| Path | Contents |
|---|---|
| `src/RowAccess.EntityFrameworkCore` | Core library. |
| `src/RowAccess.EntityFrameworkCore.AspNetCore` | ASP.NET Core integration. |
| `tests/RowAccess.EntityFrameworkCore.Tests` | xUnit tests over a sample domain (employees, departments and vacations across two companies). |
| `benchmarks/RowAccess.EntityFrameworkCore.Benchmarks` | BenchmarkDotNet suite. |
| `schema/access-rule.schema.json` | JSON Schema of the rule documents stored in grants. |
| `docs/` | Usage guide, diagnostics, performance, architecture and design decisions. |

## Versioning

Package versions follow [Semantic Versioning](https://semver.org/) with the major version aligned with EF Core, as Microsoft does for its own EF Core packages: `10.x` targets EF Core 10. Pre-releases use suffixes such as `10.0.0-preview.3`. The first stable release will be `10.0.0`, not `1.0.0`. Changes are listed in the [changelog](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CHANGELOG.md).

## Contributing

Contributions are welcome. Read the [contributing guide](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CONTRIBUTING.md) and the [code of conduct](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CODE_OF_CONDUCT.md) first. To report a vulnerability, follow the [security policy](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/SECURITY.md) instead of opening a public issue.

## License

[MIT](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/LICENSE)
