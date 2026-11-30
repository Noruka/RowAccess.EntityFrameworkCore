# Performance

This page reports what RowAccess costs compared with plain EF Core, measured with the BenchmarkDotNet suite in `benchmarks/RowAccess.EntityFrameworkCore.Benchmarks` on SQLite, SQL Server and PostgreSQL. The raw tables are produced by the suite itself; the numbers below are their means, rounded.

## Summary

- **Reads cost about the same as a hand-written filter.** On SQL Server and PostgreSQL, a query filtered by RowAccess takes 0 to 20% more than the same filter written by hand (about 0.05 to 0.2 ms per query), in both the explicit (`ApplyAccessFilter()`) and the automatic mode. Building the filter itself takes about 15 µs.
- **Compiled queries are shared.** Different subjects whose rules have the same shape use one compiled query; values travel as SQL parameters. Each new rule shape is compiled once, and costs 0.2 to 1.5 ms more than compiling the hand-written query.
- **Many grants per subject cost little.** `Values` grants on the same property are merged into one `IN`, so 100 grants cost 8 to 29% more than a hand-written `IN`, instead of 2 to 8 times more before the merge.
- **Load grants through the cache.** Reading the grants of a subject from the table costs 1 to 2 ms per request on a server database; the HybridCache of `CacheGrants()` brings it down to 0.05 to 0.3 ms.
- **Writes have a moderate cost.** `SaveChanges` validates stored rows with one batched query and the new values in memory. Rules that need the database for the new values, such as scopes, run one query per distinct value instead of one per row. A `SaveChanges` of 100 rows costs 1 to 6 ms more than plain EF Core on a server database.
- **Telemetry is close to free.** Without listeners, the new logs, metrics and traces add about 1 µs to the 15 µs it takes to build a filter, within the noise of the measurement. With listeners that record everything, about 3 to 4 µs.

## Environment

| | |
|---|---|
| Machine | Cloud container, 4 vCPU, 16 GB, Linux |
| Runtime | .NET 10, EF Core 10.0, Npgsql 10, Microsoft.Data.SqlClient (EF Core SQL Server 10) |
| Databases | SQL Server 2022 and PostgreSQL 16 in Docker on the same machine; SQLite in memory |
| Data | 20,000 rows in 2 tenants, 2,000 owners, 200 groups; 1,000 users in 5 groups each; indexes on (tenant, owner) and (tenant, group) |
| Job | BenchmarkDotNet, 1 launch, 3 warmups, 12 iterations; each operation opens a new DbContext, as a web request does |

The databases share the CPU with the benchmark and there is no network between them, so a round trip is cheaper than in production and the relative overhead of RowAccess looks larger than it will be. SQLite in memory is the noisiest case: its standard deviation reached 40% in some runs, and the same query measured -7% in one table and +159% in another. Read the SQLite rows as a CPU sanity check and draw conclusions from the server databases.

## Reads

Every operation runs `Where(Amount > 900).Select(Id).ToListAsync()` for one of 1,000 users in turn. The baseline writes the same filter by hand: the tenant condition plus `IN` (values), `EXISTS` on the membership table (scope) or nothing else (all).

| Rule | Provider | Hand-written | `ApplyAccessFilter()` | Automatic |
|---|---|---:|---:|---:|
| values (10 owners) | PostgreSQL | 0.93 ms | 1.08 ms (+16%) | 1.11 ms (+19%) |
| values (10 owners) | SQL Server | 1.74 ms | 1.91 ms (+11%) | 1.83 ms (+6%) |
| scope (EXISTS) | PostgreSQL | 1.54 ms | 1.62 ms (+6%) | 1.62 ms (+6%) |
| scope (EXISTS) | SQL Server | 5.01 ms | 5.05 ms (+1%) | 5.09 ms (+2%) |
| all (context only, ~5,000 rows) | PostgreSQL | 2.80 ms | 2.96 ms (+6%) | 2.85 ms (+2%) |
| all (context only, ~5,000 rows) | SQL Server | 6.06 ms | 5.07 ms (-14%) | 5.24 ms (-11%) |

Allocations grow by 7 to 22 KB per query: the filter expression, the guard markers and the access context. The automatic mode costs the same as the explicit one; the extra tree walk is lost in the noise.

### First execution of a rule shape

EF Core compiles a query the first time it sees its shape. To measure that, each operation adds a new constant to the query so that it is never found in the cache.

| Rule | Provider | Hand-written | `ApplyAccessFilter()` | Automatic |
|---|---|---:|---:|---:|
| values | PostgreSQL | 4.58 ms | 4.72 ms (+4%) | 4.57 ms (+1%) |
| values | SQL Server | 8.95 ms | 10.40 ms (+17%) | 8.39 ms (-6%) |
| values | SQLite | 2.95 ms | 3.39 ms (+17%) | 3.37 ms (+16%) |
| scope | PostgreSQL | 5.22 ms | 5.45 ms (+5%) | 5.58 ms (+7%) |
| scope | SQL Server | 9.24 ms | 9.71 ms (+5%) | 5.89 ms (-36%) |
| scope | SQLite | 2.81 ms | 3.29 ms (+18%) | 3.26 ms (+17%) |

The negative values on SQL Server are noise; the consistent signal is SQLite, where the database work is smallest: about 0.45 ms more per new shape, paid once.

### Query cache

`dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- cache <provider>` counts EF Core compilations (meter `Microsoft.EntityFrameworkCore`) while 200 users run the same query. The result is the same on the three providers and in both modes:

| Scenario | Compilations for 200 users |
|---|---:|
| Values, a different value per user | 1 |
| Values, 1 to 20 values per user | 0 (same shape as above) |
| Scope | 1 |
| Fields (`Between`) with different bounds | 1 |
| 1 to 5 OR rules per user | 5 (one per number of rules) |

The number of compiled queries depends on the number of rule shapes, not on the number of subjects. A shape is the combination of rule kinds, properties, operators and number of rules per context.

### Number of grants

N grants with one owner each, against one grant with N owners and the hand-written `IN`. Within a context, `Values` rules on the same property are merged into one `IN` with the union of their values, so the SQL and the compiled query do not depend on how many grants a subject has.

| Grants | Provider | Hand-written | 1 grant, N values | N grants, before the merge | N grants |
|---:|---|---:|---:|---:|---:|
| 10 | PostgreSQL | 1.04 ms | 1.32 ms (+28%) | 1.43 ms | 1.33 ms (+28%) |
| 10 | SQL Server | 1.65 ms | 1.79 ms (+8%) | 1.98 ms | 2.01 ms (+22%) |
| 100 | PostgreSQL | 1.68 ms | 1.72 ms (+3%) | 11.69 ms | 2.16 ms (+29%) |
| 100 | SQL Server | 4.77 ms | 4.94 ms (+4%) | 10.79 ms | 5.14 ms (+8%) |
| 100 | SQLite | 1.22 ms | 1.21 ms (+1%) | 2.92 ms | 1.45 ms (+20%) |

The remaining difference between N grants and one grant is reading and merging N rules for every query. Grants are indexed by entity and permission once per `AccessContext`, so grants of other entities are never scanned.

## Loading grants

`AccessContext.LoadGrantsAsync` once per request for one of 1,000 users, from the grant table (indexed by subject) and through `CachedAccessGrantStore` over an in-memory HybridCache that is already warm.

| Grants per user | Provider | Grant table | Cached |
|---:|---|---:|---:|
| 10 | PostgreSQL | 1.16 ms | 0.04 ms |
| 10 | SQL Server | 1.85 ms | 0.11 ms |
| 100 | PostgreSQL | 1.06 ms | 0.21 ms |
| 100 | SQL Server | 2.03 ms | 0.30 ms |

The cached cost grows with the number of grants because HybridCache deserializes the list on every read.

## Writes

`SaveChanges` of N attached rows (update) or new rows (insert, in a transaction that is rolled back). The values rule is an `IN` on the group; the scope rule is the group membership.

| Operation | Provider | EF Core | RowAccess values | RowAccess scope | Scope, one query per row (before) |
|---|---|---:|---:|---:|---:|
| Update 1 row | PostgreSQL | 1.28 ms | 2.46 ms | 3.88 ms | 3.84 ms |
| Update 1 row | SQL Server | 2.27 ms | 3.56 ms | 5.64 ms | 4.83 ms |
| Update 100 rows | PostgreSQL | 5.30 ms | 7.45 ms | 9.25 ms | 85.2 ms |
| Update 100 rows | SQL Server | 9.40 ms | 12.16 ms | 15.77 ms | 123.9 ms |
| Insert 100 rows | PostgreSQL | 5.30 ms | 6.01 ms | 7.49 ms | 62.2 ms |
| Insert 100 rows | SQL Server | 10.70 ms | 13.26 ms | 13.75 ms | 114.2 ms |

An update needs one extra round trip for the stored rows (batched, 500 keys per query). A values rule is then checked in memory. A scope rule, or a rule that reads a navigation, needs the database for the new values:

- A navigation (`v.Employee.DepartmentId`) is read once per distinct foreign key.
- A scope check `Any(s => ... && s.Value == v)` on a key-like type (integers, enums, `Guid`, `bool`) that only differs in `v` runs as one query per 500 distinct values: `Where(s => ... && values.Contains(s.Value)).Select(s => s.Value).Distinct()`. Matching the returned values in memory is only exact for these types.
- Other existence checks on the same source, such as scopes compared on strings, decimals or dates, run as columns of one query per 100 checks: `source.OrderBy(key).Select(_ => new[] { check1, check2, ... }).FirstOrDefault()`. Each column is the check of one row exactly as written, so the database applies the same rules as in the query of one row (collation, case, trailing spaces, precision). An empty source means that every check is false.
- Other subqueries run once per distinct query.

The scope compared on a string (a text code, 100 distinct codes per `SaveChanges`):

| Operation | Provider | EF Core | RowAccess text scope | One query per distinct value (before) |
|---|---|---:|---:|---:|
| Insert 1 row | PostgreSQL | 1.52 ms | 2.51 ms | 2.43 ms |
| Insert 1 row | SQL Server | 2.98 ms | 4.18 ms | 4.44 ms |
| Insert 100 rows | PostgreSQL | 5.71 ms | 14.62 ms | 83.3 ms |
| Insert 100 rows | SQL Server | 11.54 ms | 16.35 ms | 147.6 ms |

The values are constants in these queries, as in the query of one row, so a new set of values compiles a new query (the benchmark repeats the same codes, so it measures the cached query). The integer scope stays cheaper (8.4 and 14.8 ms) because it needs one `IN` instead of one `EXISTS` per value.

Two bottlenecks were found and fixed with these benchmarks. The new values were checked by compiling an expression for every row; interpreting it instead (`Compile(preferInterpretation: true)`) changed an update of 100 rows with a values rule from 40.5 to 7.6 ms on PostgreSQL and from 50.0 to 12.4 ms on SQL Server. And the scope checks ran one query per row; batching them changed an update of 100 rows with a scope rule from 85.2 to 9.2 ms on PostgreSQL and from 123.9 to 15.8 ms on SQL Server.

## Diagnostics

Building the access filter of a query on a DbContext that already exists, without the database (`ApplyAccessFilter().Expression`), on the commit before the diagnostics were added and with them:

| | Mean |
|---|---:|
| Before diagnostics | 14.6 µs |
| With diagnostics, no listeners | 15.8 µs |
| With diagnostics, MeterListener and ActivityListener recording everything | 19.2 µs |

The difference without listeners is about one standard deviation; most of it is resolving the logger from the DbContext.

## Recommendations

1. **Cache grants in production** with `CacheGrants(...)`, with a partition when databases are per tenant.
2. **Keep rule shapes few.** The number of compiled queries grows with the combinations of rule kinds and properties a subject can have, not with the number of subjects or values.
3. **Prefer key-like scope values** (integers, `Guid`) when large `SaveChanges` are common: their checks become one `IN`. Checks on strings, decimals or dates are batched too, with one `EXISTS` per distinct value.

## Running the benchmarks

```bash
# SQL Server and PostgreSQL in Docker (the defaults of the suite)
docker run -d --name mssql -e ACCEPT_EULA=Y -e 'MSSQL_SA_PASSWORD=Pass@word1' -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
docker run -d --name pg -e POSTGRES_PASSWORD=pg -p 5432:5432 postgres:16

# Everything (about 25 minutes on 4 vCPU)
dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- --filter '*'

# One class or one provider
ROWACCESS_BENCH_PROVIDERS=postgres dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- --filter '*QueryBenchmarks*'

# Check that the suite works: every benchmark once
ROWACCESS_BENCH_DRY=1 dotnet run -c Release --project benchmarks/RowAccess.EntityFrameworkCore.Benchmarks -- --filter '*'
```

`ROWACCESS_SQLSERVER` and `ROWACCESS_PG` override the connection strings. The first run of each provider creates and seeds a `rowaccess_bench` database. The classes are `QueryBenchmarks`, `CompilationBenchmarks`, `GrantCountBenchmarks`, `GrantLoadBenchmarks`, `SaveChangesBenchmarks` and `DiagnosticsBenchmarks`.
