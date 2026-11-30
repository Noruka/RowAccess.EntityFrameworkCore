# Performance

This page reports what RowAccess costs compared with plain EF Core, measured with the BenchmarkDotNet suite in `benchmarks/RowAccess.EntityFrameworkCore.Benchmarks` on SQLite, SQL Server and PostgreSQL. The raw tables are produced by the suite itself; the numbers below are their means, rounded.

## Summary

- **Reads cost about the same as a hand-written filter.** On SQL Server and PostgreSQL, a query filtered by RowAccess takes 0 to 20% more than the same filter written by hand (about 0.05 to 0.2 ms per query), in both the explicit (`ApplyAccessFilter()`) and the automatic mode. Building the filter itself takes about 15 µs.
- **Compiled queries are shared.** Different subjects whose rules have the same shape use one compiled query; values travel as SQL parameters. Each new rule shape is compiled once, and costs 0.2 to 1.5 ms more than compiling the hand-written query.
- **Many grants per subject are the main read bottleneck.** Every grant becomes one `OR` branch: 100 `Values` grants made a query 2 to 8 times slower than one grant with the same 100 values. Prefer one grant with many values; merging them automatically is proposed below.
- **Load grants through the cache.** Reading the grants of a subject from the table costs 1 to 2 ms per request on a server database; the HybridCache of `CacheGrants()` brings it down to 0.05 to 0.3 ms.
- **Writes have a real cost.** `SaveChanges` validates stored rows with one batched query and the new values in memory. With `Values` rules that adds about 1 to 4 ms per `SaveChanges` of 100 rows. Rules that need the database for the new values, such as scopes, still run one query per row (about 1 ms per row on a server database); batching them is proposed below.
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

N grants with one owner each, against one grant with N owners and the hand-written `IN`:

| Grants | Provider | Hand-written | 1 grant, N values | N grants |
|---:|---|---:|---:|---:|
| 10 | PostgreSQL | 0.93 ms | 1.10 ms (+19%) | 1.43 ms (+56%) |
| 10 | SQL Server | 1.67 ms | 1.74 ms (+4%) | 1.98 ms (+19%) |
| 100 | PostgreSQL | 1.49 ms | 1.69 ms (+15%) | 11.69 ms (+695%) |
| 100 | SQL Server | 5.65 ms | 5.39 ms (-4%) | 10.79 ms (+91%) |
| 100 | SQLite | 1.26 ms | 1.26 ms (+2%) | 2.92 ms (+136%) |

With 100 grants the SQL has 100 `OR` branches with their own parameters, allocations grow to about 1 MB per query, and each distinct grant count is a distinct compiled query.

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

| Operation | Provider | EF Core | RowAccess values | RowAccess scope |
|---|---|---:|---:|---:|
| Update 1 row | PostgreSQL | 1.42 ms | 2.38 ms | 3.84 ms |
| Update 1 row | SQL Server | 2.56 ms | 3.88 ms | 4.83 ms |
| Update 100 rows | PostgreSQL | 5.46 ms | 7.57 ms | 85.2 ms |
| Update 100 rows | SQL Server | 8.61 ms | 12.39 ms | 123.9 ms |
| Insert 100 rows | PostgreSQL | 5.35 ms | 5.84 ms | 62.2 ms |
| Insert 100 rows | SQL Server | 11.01 ms | 12.07 ms | 114.2 ms |

An update needs one extra round trip for the stored rows (batched, 500 keys per query). A values rule is then checked in memory. A scope rule, or a rule that reads a navigation, needs the database for the new values, and that is still one query per row.

This run also found and fixed a bottleneck: the new values were checked by compiling an expression for every row. Interpreting it instead (`Compile(preferInterpretation: true)`) changed an update of 100 rows with a values rule from 40.5 to 7.6 ms on PostgreSQL, from 50.0 to 12.4 ms on SQL Server and from 30.9 to 3.0 ms on SQLite.

## Diagnostics

Building the access filter of a query on a DbContext that already exists, without the database (`ApplyAccessFilter().Expression`), on the commit before the diagnostics were added and with them:

| | Mean |
|---|---:|
| Before diagnostics | 14.6 µs |
| With diagnostics, no listeners | 15.8 µs |
| With diagnostics, MeterListener and ActivityListener recording everything | 19.2 µs |

The difference without listeners is about one standard deviation; most of it is resolving the logger from the DbContext.

## Proposed improvements

1. **Merge `Values` rules on the same property.** Within a context, combine every `Values` rule on the same property into one `IN` with the union of their values. N grants would then cost the same as one grant with N values, the SQL would have one parameter list instead of N branches, and the number of compiled shapes would no longer depend on how many grants a subject has. Denied columns are already merged as a union, so the result is the same.
2. **Batch the database checks of new values in `SaveChanges`.** Scopes and navigations are evaluated with one query per row. They could be evaluated with one query per entity type and action, as the stored rows already are, by sending the candidate values (`IN` over the scope values or the foreign keys) and checking the answers in memory.
3. **Cache grants in production.** Use `CacheGrants(...)`; with a partition when databases are per tenant.
4. **Prefer few grants with many values** until the first proposal is in place.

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
