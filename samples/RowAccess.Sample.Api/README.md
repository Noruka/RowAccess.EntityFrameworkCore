# RowAccess sample API

A small ASP.NET Core Minimal API to try every RowAccess case by hand on `localhost`. It references the library projects
directly, seeds known data on startup and comes with [`requests.http`](requests.http): one request per case, each with
its expected result.

The domain (companies, departments, employees, vacations and expenses) is only an illustration. RowAccess has no
domain concepts of its own: here the company is simply the context key this sample chooses.

## Run it

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Docker only for SQL Server.

### SQLite (no setup)

```bash
cd samples/RowAccess.Sample.Api
dotnet run --launch-profile sqlite
```

The databases are files next to the project (`rowaccess-sample-main.db` and `rowaccess-sample-branch.db`).

### SQL Server (Docker)

```bash
cd samples/RowAccess.Sample.Api
docker compose up -d                      # wait until the container is healthy: docker ps
dotnet run --launch-profile sqlserver
```

The connection string is `ConnectionStrings:SqlServer` in `appsettings.json`; `{tenant}` is replaced with the tenant
name, so each tenant gets its own database. Stop the container with `docker compose down`.

Without a launch profile, set the provider yourself: `Database__Provider=SqlServer dotnet run`.

### Try the requests

The app listens on `http://localhost:5080`. Open `requests.http` in Visual Studio, Rider or VS Code (with the REST
Client extension) and send the requests one by one. `GET /` lists the identities and endpoints.

Every startup deletes and recreates the databases with the seed data. Requests in the "Writes" section change data;
`POST /admin/reset` (with `X-Roles: admin`) recreates the current tenant's database.

In the console you can see, for every query, the RowAccess decision (from `OnAfterAccessFilter`) and the SQL that EF
Core sent to the database.

## How identity and context work

There is no identity provider. A development authentication handler reads headers and builds the claims that the real
`SubjectFromClaims()` resolver expects:

| Header | Meaning |
|---|---|
| `X-User: ana` | A user (claim `sub`). |
| `X-Client: payroll` | A machine client (claim `client_id`), used when there is no `X-User`. |
| `X-Roles: hr, auditor` | Roles, comma-separated. |
| `X-Company: 1` or `1,2` | The active context or contexts, read by `ContextFromHeader("X-Company")`. |
| `X-Tenant: main` or `branch` | The tenant database. Defaults to `main`. |

Do not use this handler outside local testing.

## Seed data

Tenant `main`:

| Company | Departments | Employees (user id) |
|---|---|---|
| 1 | 1 Engineering, 2 Operations | 1 Ana (`ana`, dept 1), 2 Bea (`bea`, dept 1), 3 Carl (`carl`, dept 2) |
| 2 | 3 Sales | 4 Dani (`dani`), 5 Ana (Sales) (`ana`) |

Vacations 1 to 4 belong to company 1 (1 and 2 Ana's, 3 Bea's, 4 Carl's; 2 is public) and 5 and 6 to company 2 (6 is
public). Expenses 1 to 5 belong to company 1 and 6 to company 2.

Grants:

| Subject | Company | Grants |
|---|---|---|
| `u:ana` | 1 | Vacations of her department without `Reason`; create, update and delete her own; her own employee record and expenses. |
| `u:ana` | 2 | Only her own vacations, `Reason` visible. |
| `u:bea` | 1 | Her department's employees without `Salary` and vacations; expenses of department 1 through the named path `DepartmentId`; her department. |
| `u:carl` | 1 | His own vacations. |
| `u:dani` | 2 | Vacations of his department. |
| `u:luis` | 1 | Vacations 1, 3 and 4 (`Values` rule). |
| `u:eva` | 1 | Expenses with `Amount` between 0 and 1000 and `Status` Open or Approved (`Fields` rule). |
| `r:hr` | 1 | Everything on vacations, employees, departments and expenses. |
| `m:payroll` | any (`null`) | Every vacation and employee. |

Users without grants: `olga` (use her with `X-Roles: auditor`), `zoe` (use her with `X-Roles: hr`) and `root` (use it
with `X-Roles: admin`).

Tenant `branch` has its own small database where `u:ana` can read every vacation. It exists to show the partitioned
grant cache.

## Access configuration

All the code that configures RowAccess is in [`Access/SampleAccess.cs`](Access/SampleAccess.cs) and
[`Program.cs`](Program.cs):

- Scopes `own` and `department`, resolved through the employee records of the current user in the active company.
- `Vacation`: bound to the company, both scopes, an `OnMissingIdentity` handler that shows public vacations to
  anonymous callers, and `OnWriteDenied` that skips denied deletes instead of failing the whole save.
- `Employee` and `Department`: read-only.
- `Expense`: a named path `DepartmentId` through the employee, and `Delete` disabled.
- `CanIgnoreAccessFilter`: only the `auditor` role.
- ASP.NET Core: `SubjectFromClaims`, `ContextFromHeader`, `RejectContextWithoutGrants`, `UseEfGrantStore` and
  `CacheGrants` partitioned by tenant.

`Infrastructure/AccessExceptionHandler.cs` maps the library exceptions to problem details: `AccessDeniedException`
to 403, `DeniedColumnException` and `AccessRuleValidationException` to 400, `UnguardedQueryException` to 500.

## Cases covered

| Area | Requests |
|---|---|
| Filtered reads: `Scope`, `Values`, `All`, role and machine grants | 1 to 8 |
| Same subject with different permissions per context, several contexts at once | 2, 3 |
| `RejectContextWithoutGrants`, missing context, anonymous callers | 7, 9 to 12 |
| Fail closed: missing filter, whole entities with denied columns, filters on denied columns | 13 to 17 |
| `IgnoreAccessFilter` | 18, 19 |
| Navigations: reference, `Join`, `GroupBy`, collections, `Include`, nested collections | 20 to 26 |
| Denied columns | 1, 3, 27, 28 |
| `Scope`, `Values` through a named path and `Fields` rules | 29 to 31 |
| Grant administration, validation and cache invalidation | 32 to 38 |
| Grant cache partitioned by tenant | 39 to 41 |
| Create, update and delete allowed and denied, `OnWriteDenied` skip, `ExecuteUpdate`, read-only entities and disabled actions | 42 to 53 |

## Notes

- `POST /admin/reset` recreates the database, but grants cached in the last 5 minutes survive it. Restart the app for
  a completely clean state.
- With SQL Server the seed uses `SET IDENTITY_INSERT` to keep the same ids as with SQLite, so the expected results in
  `requests.http` are the same for both providers.
