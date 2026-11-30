# RowAccess.EntityFrameworkCore

[![NuGet](https://img.shields.io/nuget/vpre/RowAccess.EntityFrameworkCore.svg?label=RowAccess.EntityFrameworkCore)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore)
[![NuGet](https://img.shields.io/nuget/vpre/RowAccess.EntityFrameworkCore.AspNetCore.svg?label=RowAccess.EntityFrameworkCore.AspNetCore)](https://www.nuget.org/packages/RowAccess.EntityFrameworkCore.AspNetCore)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/LICENSE)

Row-level access control for EF Core 10+. You declare, per entity, which rows a subject (a user, a role or a machine client) may read, create, update or delete. RowAccess turns those rules into ordinary LINQ predicates that EF Core translates to SQL, so the database only returns the rows the caller is allowed to see. It does not depend on any specific database provider.

> **Status: preview.** The public API may still change before 10.0.0. Feedback and bug reports are welcome.

## Why

Most applications end up with access checks spread across controllers and repositories: `Where(x => x.CompanyId == user.CompanyId && ...)`. They are easy to forget, hard to audit and they drift. RowAccess moves those rules into one place:

- **Rules are data, not code.** Who can see what is stored as structured JSON grants in a table, so it can change at runtime, be validated and be audited. There are no free-form expressions to parse or inject.
- **The shape of the rules is code.** Scopes such as "my department" and how each entity reaches them are declared once at startup.
- **Fail closed.** Querying a protected entity without the access filter throws. A missing identity is denied by default. A denied column used in a `Where` throws instead of silently dropping the condition.

## Features

- **Four actions**: `Read`, `Create`, `Update` and `Delete`, each with its own permission and grants. Reads are filtered in SQL; `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` are validated. On a denied write you choose to throw or skip the row.
- **Rule kinds**: `All`, `Values` (a property in a list), `Scope` (relative to the subject, resolved as `EXISTS`) and `Fields` (closed set of operators such as `Eq`, `In`, `Between`, `Gt`).
- **Integrator-defined context**: bind an entity to any context key you define (company, store, region, project...) with `BindContext`. A grant never crosses contexts, and several active contexts are supported.
- **Navigations**: the target entity's rules are applied when navigating through `Include`, `ThenInclude`, projections, `Join`, `GroupBy` and auto-includes.
- **Column denial**: hide columns from projections; when several rules apply, denied columns are merged.
- **Hierarchies without denormalising** through named paths (`.Path(name, navigation)`).
- **Explicit, authorised opt-out** with `IgnoreAccessFilter()`.
- **DbContext pooling** support.
- **ASP.NET Core integration**: `AddRowAccess`, subject and context resolvers (claims, header, route), an EF Core grant store and `HybridCache` grant caching with tenant partitioning.
- **Query cache friendly**: user-specific values are SQL parameters, so users whose rules have the same shape share one compiled query.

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

### 1. Declare the rules

```csharp
using RowAccess.EntityFrameworkCore;

var access = new AccessOptions()
    // A scope says what the subject "is" or "belongs to". Here: the departments of the employee
    // record whose UserId is the current subject, within the active company.
    .Scope<Employee>("department",
        subjectProperty: nameof(Employee.UserId),
        valueProperty: nameof(Employee.DepartmentId),
        contextProperty: nameof(Employee.CompanyId))
    // Default permissions are vacation.read, vacation.create, vacation.update and vacation.delete.
    .Entity<Vacation>("vacation", e => e
        .BindContext(v => v.CompanyId)                         // rows always belong to the active company
        .Scope("department", v => v.Employee.DepartmentId)    // how a vacation reaches a department
        .Disable(AccessAction.Delete));                       // nobody can delete, whatever the grants say
```

### 2. Wire it into your DbContext

```csharp
public class AppDb(DbContextOptions<AppDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public DbSet<AccessGrant> AccessGrants => Set<AccessGrant>();

    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;
}

// When building the options:
optionsBuilder.AddInterceptors(
    new AccessQueryInterceptor(access),
    new AccessSaveChangesInterceptor(access));
```

### 3. Grant access

Grants are rows of the `AccessGrant` table: subject, context, permission, entity and a JSON rule.

```csharp
var admin = new EfAccessGrantAdmin(db, access);   // validates every grant against the configuration

// Ana can read vacations of her own department in company 1.
await admin.GrantAsync(
    new AccessGrantKey(SubjectKey: "u:ana", ContextKey: "1", Permission: "vacation.read", Entity: "vacation"),
    AccessRule.ForScope("department"));

// Members of the "hr" role can read every vacation in any company.
await admin.GrantAsync(
    new AccessGrantKey("r:hr", ContextKey: null, "vacation.read", "vacation"),
    AccessRule.All());
```

Subject keys are `u:{id}` for users, `m:{id}` for machine clients and `r:{role}` for roles.

### 4. Query

```csharp
var context = new AccessContext
{
    Subject = new AccessSubject("ana", SubjectKind.User, Roles: ["employee"]),
    ContextKey = "1",
};
await context.LoadGrantsAsync(new EfAccessGrantStore(db));

// With `db` built using that context:
var vacations = await db.Vacations
    .ApplyAccessFilter()        // required: querying db.Vacations without it throws
    .OrderBy(v => v.Start)
    .ToListAsync();
```

The filter is plain SQL (`EXISTS` and parameters), so paging, projections and includes keep working as usual.

### ASP.NET Core

```csharp
using RowAccess.EntityFrameworkCore.AspNetCore;

builder.Services.AddRowAccess(access, r => r
    .SubjectFromClaims()                  // "sub" claim + role claims; "client_id" for machine clients
    .ContextFromHeader("X-Company")       // the context is whatever you define
    .RejectContextWithoutGrants()         // 403 if the subject has no grant in the requested context
    .UseEfGrantStore<AppDb>()
    .CacheGrants(TimeSpan.FromMinutes(5)));

builder.Services.AddDbContext<AppDb>((sp, o) => o
    .UseNpgsql(connectionString)
    .UseRowAccess(sp));

var app = builder.Build();
app.UseAuthentication();
app.UseRowAccess();                       // after authentication
```

`AddRowAccess` registers `AccessOptions`, a scoped `IAccessContext`, the interceptors, the grant store and, with `UseEfGrantStore`, an `IAccessGrantAdmin` that invalidates the cache when grants change.

## Learn more

- [Sample API](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/samples/RowAccess.Sample.Api/README.md): a runnable Minimal API with one request per case, on SQLite or SQL Server.
- [Usage guide](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/guide.md): rules, contexts, actions and writes, navigations, columns, missing identity, events, grant administration, pooling and provider notes.
- [Architecture](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/architecture.md): how the filter and interceptors work, and the known limitations.
- [Design decisions](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/docs/design-decisions.md): what was chosen, what was rejected and why.
- [Rule JSON Schema](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/schema/access-rule.schema.json), also shipped inside the NuGet package under `schema/`.

## Database providers

RowAccess only produces LINQ, so it works with any EF Core 10 provider that can translate it. The test suite runs against:

| Provider | Package | Status |
|---|---|---|
| SQLite | `Microsoft.EntityFrameworkCore.Sqlite` | Default for local runs |
| PostgreSQL | `Npgsql.EntityFrameworkCore.PostgreSQL` | Verified |
| MySQL | `Microting.EntityFrameworkCore.MySql` | Verified (see the note below) |
| SQL Server | `Microsoft.EntityFrameworkCore.SqlServer` | Supported by the suite, not yet verified |

**MySQL:** the official Pomelo provider has no EF Core 10 release yet, so the tests use the `Microting.EntityFrameworkCore.MySql` fork. Configure collections as parameters, otherwise `Values` rules are inlined as literals and every set of values compiles its own query:

```csharp
o.UseMySql(cs, version, my => my.UseParameterizedCollectionMode(ParameterTranslationMode.MultipleParameters));
```

## Building from source

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Docker is only needed to run the tests against PostgreSQL, MySQL or SQL Server.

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

# SQL Server
docker run -d --name rowaccess-mssql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='Pass@word1' -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
ROWACCESS_PROVIDER=sqlserver dotnet test RowAccess.EntityFrameworkCore.slnx
```

On Windows PowerShell, set the variable with `$env:ROWACCESS_PROVIDER = "postgres"` before `dotnet test`.

### Benchmarks

```bash
dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- --filter '*'
```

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
| `samples/RowAccess.Sample.Api` | Minimal API to try every case by hand on SQLite or SQL Server (see its README). |
| `tests/RowAccess.EntityFrameworkCore.Tests` | xUnit tests over a sample domain (employees, departments and vacations across two companies). |
| `benchmarks/RowAccess.EntityFrameworkCore.Benchmarks` | BenchmarkDotNet suite. |
| `schema/access-rule.schema.json` | JSON Schema of the rule documents stored in grants. |
| `docs/` | Usage guide, architecture and design decisions. |

## Versioning

Package versions follow [Semantic Versioning](https://semver.org/) with the major version aligned with EF Core, as Microsoft does for its own EF Core packages: `10.x` targets EF Core 10. Pre-releases use suffixes such as `10.0.0-preview.1`. Changes are listed in the [changelog](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CHANGELOG.md).

## Contributing

Contributions are welcome. Read the [contributing guide](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CONTRIBUTING.md) and the [code of conduct](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/CODE_OF_CONDUCT.md) first. To report a vulnerability, follow the [security policy](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/SECURITY.md) instead of opening a public issue.

## License

[MIT](https://github.com/Noruka/RowAccess.EntityFrameworkCore/blob/master/LICENSE)
