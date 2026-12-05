# Diagnostics

RowAccess reports what it does through the standard .NET diagnostics APIs: `ILogger` for logs, `System.Diagnostics.Metrics` for metrics and `ActivitySource` for traces. Nothing has to be configured to turn them on, and nothing is recorded when nobody listens.

| Signal | Name | Where it goes |
|---|---|---|
| Logs | category `RowAccess.EntityFrameworkCore` | The `ILoggerFactory` that EF Core uses for the DbContext. With `AddDbContext` that is the application's logging, as for EF Core's own logs. Without it, use `UseLoggerFactory(...)`. |
| Metrics | meter `RowAccess.EntityFrameworkCore` | Any `MeterListener`: OpenTelemetry, `dotnet-counters`, Aspire. |
| Traces | activity source `RowAccess.EntityFrameworkCore` | Any `ActivityListener`: OpenTelemetry, Aspire, Application Insights. |

The three names are available as constants in `RowAccessDiagnostics`. The [events](guide.md#events) (`OnBeforeAccessFilter` and `OnAfterAccessFilter`) are still there for code that has to change or audit a filter.

## OpenTelemetry

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(RowAccessDiagnostics.MeterName))
    .WithTracing(t => t.AddSource(RowAccessDiagnostics.ActivitySourceName));
```

Logs reach OpenTelemetry through the usual logging provider (`builder.Logging.AddOpenTelemetry(...)`).

To watch the metrics of a running process without changing it:

```bash
dotnet-counters monitor -n MyApp --counters RowAccess.EntityFrameworkCore
```

## Logs

Messages use source-generated `LoggerMessage` methods, so a disabled level costs one `IsEnabled` check and nothing is formatted. Event ids are stable and listed in `RowAccessEventIds`.

| Id | Name | Level | When |
|---:|---|---|---|
| 1001 | `FilterBuilt` | Debug | The access filter of a query root was built: entity, action, decision and number of denied columns. |
| 1002 | `NavigationFilterBuilt` | Debug | The same for an entity reached through a navigation, with the entity it was reached from. |
| 1003 | `QueryRejected` | Warning | A query threw an `AccessControlException`: unguarded query, denied column, `IgnoreAccessFilter()` not allowed, missing identity with `Throw`, and so on. Only the exception type is logged, not the exception: its message can contain client-controlled values. |
| 2001 | `WritesValidated` | Debug | `SaveChanges` validated its protected entries: count, time and how many were denied. |
| 2002 | `WriteDenied` | Warning | A write was denied, with the action, entity, reason and the configured `WriteDeniedBehavior`. |
| 3001 | `GrantsLoaded` | Debug | The ASP.NET Core middleware loaded the grants of the request: count, contexts and time. |
| 3002 | `InvalidContextKey` | Information | The middleware answered 400 because a typed context key did not parse. |
| 3003 | `ContextWithoutGrants` | Information | The middleware answered 403 because the subject has no grant in a requested context. |

Logs never include the subject id, the context keys or rule values, so they do not leak personal data. Entity names are the stable names used in grants. To see the decisions while developing:

```json
{
  "Logging": {
    "LogLevel": {
      "RowAccess.EntityFrameworkCore": "Debug"
    }
  }
}
```

Debug messages are written for every filtered query, so keep the category at `Information` or above in production. `QueryRejected` and `WriteDenied` are warnings: in a correct application they mean a bug or an attempt to reach data out of scope.

## Metrics

Names follow the [OpenTelemetry naming guidelines](https://opentelemetry.io/docs/specs/semconv/general/metrics/) as [recommended for .NET](https://learn.microsoft.com/dotnet/core/diagnostics/metrics-instrumentation): lowercase dotted names, `_` between words, UCUM units and `error.type` for failures.

| Instrument | Type | Unit | Tags | Description |
|---|---|---|---|---|
| `rowaccess.filter.decisions` | Counter | `{decision}` | `rowaccess.entity`, `rowaccess.action`, `rowaccess.decision`, `rowaccess.navigation` | Access filters built. One per protected entity of a query, navigation targets included. |
| `rowaccess.filter.duration` | Histogram | `s` | `rowaccess.entity`, `rowaccess.action` | Time to build the filter of a query root, navigation targets included. It does not include EF Core's compilation or the database. |
| `rowaccess.query.rejected` | Counter | `{query}` | `error.type` | Queries rejected with an `AccessControlException`. |
| `rowaccess.write.checks` | Counter | `{entry}` | `rowaccess.entity`, `rowaccess.action` | Protected entries validated in `SaveChanges`. |
| `rowaccess.write.denied` | Counter | `{entry}` | `rowaccess.entity`, `rowaccess.action`, `rowaccess.write.behavior` | Writes denied in `SaveChanges`. |
| `rowaccess.write.validation.duration` | Histogram | `s` | | Time to validate the writes of one `SaveChanges`, validation queries included. |
| `rowaccess.grants.load.duration` | Histogram | `s` | `error.type` on failure | Time to load the grants of a subject (`AccessContext.LoadGrantsAsync`), cache included. |
| `rowaccess.grants.loaded` | Histogram | `{grant}` | | Grants loaded per subject. |

Tag values:

- `rowaccess.entity`: the stable entity name (`vacation`).
- `rowaccess.action`: `read`, `create`, `update` or `delete`.
- `rowaccess.decision`: the `AccessDecisions` value in snake case: `rules`, `no_grants`, `action_disabled`, `bypass`, `event_bypass`, `ignored`, `missing_deny`, `missing_allow`, `missing_filter` or `compiled_unfiltered` (each execution of a compiled query allowed with `CompiledQueryBehavior.AllowUnfiltered`).
- `rowaccess.navigation`: `true` when the entity was reached through a navigation.
- `rowaccess.write.behavior`: `throw` or `skip`.
- `error.type`: the full name of the exception type.

Every tag has a small, fixed set of values, so the number of series is bounded by entities × actions × decisions. Subjects and contexts are never tags.

Useful queries: a growing `rowaccess.query.rejected` after a deployment points to a query that was not updated for RowAccess; `rowaccess.filter.decisions` with `decision = ignored` or `bypass` shows how often the filter is skipped; `rowaccess.grants.loaded` shows whether some subjects carry many more grants than expected (see [performance](performance.md)).

## Traces

Activities are `ActivityKind.Internal` and become children of the current activity, for example the ASP.NET Core request.

| Activity | Tags | Description |
|---|---|---|
| `rowaccess.filter` | `rowaccess.entity`, `rowaccess.action`, `rowaccess.decision`; `error.type` on failure | Building the access filter of a query root. It runs before EF Core compiles or runs the query, so the database span is not inside it. |
| `rowaccess.write.validate` | `rowaccess.write.entries`, `rowaccess.write.denied`; `error.type` on failure | Validating the writes of one `SaveChanges`, including its validation queries. |
| `rowaccess.grants.load` | `rowaccess.context.count`, `rowaccess.grants.count`; `error.type` on failure | Loading the grants of a subject, including the grant store query or cache. |

A failed activity has status `Error`. Tags are only filled in when the listener asks for all data (`Activity.IsAllDataRequested`).

## Cost

- Without listeners, `ActivitySource.StartActivity` returns `null`, every instrument is checked with `Enabled` before tags are built, and disabled log levels are skipped by the generated code. The only fixed cost per filtered query is resolving the logger from the DbContext.
- With listeners, the cost is that of the listener itself. The [benchmarks](performance.md#diagnostics) measure both cases.
