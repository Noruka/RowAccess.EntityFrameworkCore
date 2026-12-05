using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The meter, instruments and activity source of RowAccess. Names follow the OpenTelemetry conventions: lowercase dotted
/// names, '_' between words, UCUM units and <c>error.type</c> for failures.
/// </summary>
internal static class RowAccessTelemetry
{
    public const string EntityTag = "rowaccess.entity";
    public const string ActionTag = "rowaccess.action";
    public const string DecisionTag = "rowaccess.decision";
    public const string NavigationTag = "rowaccess.navigation";
    public const string BehaviorTag = "rowaccess.write.behavior";
    public const string ErrorTypeTag = "error.type";

    // The informational version ends in "+<commit sha>"; instrumentation scopes expect a semver.
    private static readonly string? Version = typeof(RowAccessTelemetry).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];

    // Building a filter takes microseconds; loading grants and validating writes take milliseconds.
    private static readonly InstrumentAdvice<double> ShortDurations = new()
    {
        HistogramBucketBoundaries = [0.000_005, 0.000_01, 0.000_025, 0.000_05, 0.000_1, 0.000_25, 0.000_5, 0.001, 0.002_5, 0.005, 0.01, 0.025, 0.05, 0.1],
    };

    private static readonly InstrumentAdvice<double> IoDurations = new()
    {
        HistogramBucketBoundaries = [0.000_1, 0.000_5, 0.001, 0.002_5, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
    };

    public static readonly ActivitySource Source = new(RowAccessDiagnostics.ActivitySourceName, Version);

    public static readonly Meter Meter = new(RowAccessDiagnostics.MeterName, Version);

    public static readonly Counter<long> FilterDecisions = Meter.CreateCounter<long>(
        "rowaccess.filter.decisions", "{decision}", "Access filters built, by entity, action and decision.");

    public static readonly Histogram<double> FilterDuration = Meter.CreateHistogram(
        "rowaccess.filter.duration", "s", "Time to build the access filter of a query root, navigation targets included.", advice: ShortDurations);

    public static readonly Counter<long> QueriesRejected = Meter.CreateCounter<long>(
        "rowaccess.query.rejected", "{query}", "Queries rejected with an AccessControlException.");

    public static readonly Histogram<double> WriteValidationDuration = Meter.CreateHistogram(
        "rowaccess.write.validation.duration", "s", "Time to validate the pending writes of SaveChanges.", advice: IoDurations);

    public static readonly Counter<long> WriteChecks = Meter.CreateCounter<long>(
        "rowaccess.write.checks", "{entry}", "Protected entries validated in SaveChanges, by entity and action.");

    public static readonly Counter<long> WritesDenied = Meter.CreateCounter<long>(
        "rowaccess.write.denied", "{entry}", "Writes denied in SaveChanges, by entity, action and behavior.");

    public static readonly Histogram<double> GrantLoadDuration = Meter.CreateHistogram(
        "rowaccess.grants.load.duration", "s", "Time to load the grants of a subject from the grant store, cache included.", advice: IoDurations);

    public static readonly Histogram<long> GrantsLoaded = Meter.CreateHistogram<long>(
        "rowaccess.grants.loaded", "{grant}", "Grants loaded per subject and unit of work.");

    public static string ActionName(AccessAction action) => action switch
    {
        AccessAction.Read => "read",
        AccessAction.Create => "create",
        AccessAction.Update => "update",
        AccessAction.Delete => "delete",
        _ => action.ToString().ToLowerInvariant(),
    };

    public static string DecisionName(string decision) => decision switch
    {
        AccessDecisions.Rules => "rules",
        AccessDecisions.NoGrants => "no_grants",
        AccessDecisions.ActionDisabled => "action_disabled",
        AccessDecisions.Bypass => "bypass",
        AccessDecisions.EventBypass => "event_bypass",
        AccessDecisions.Ignored => "ignored",
        AccessDecisions.MissingDeny => "missing_deny",
        AccessDecisions.MissingAllow => "missing_allow",
        AccessDecisions.MissingFilter => "missing_filter",
        AccessDecisions.CompiledUnfiltered => "compiled_unfiltered",
        _ => decision,
    };

    public static string BehaviorName(WriteDeniedBehavior behavior) => behavior switch
    {
        WriteDeniedBehavior.Skip => "skip",
        _ => "throw",
    };

    public static double ElapsedSeconds(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;

    /// <summary>Records a rejected query on the metric, the current activity and the log.</summary>
    public static void QueryRejected(AccessControlException exception, Microsoft.Extensions.Logging.ILogger logger)
    {
        var errorType = exception.GetType().FullName!;
        if (QueriesRejected.Enabled)
        {
            QueriesRejected.Add(1, new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
        }

        // The exception itself is not logged: its message can contain client-controlled values.
        RowAccessLog.QueryRejected(logger, errorType);
    }
}
