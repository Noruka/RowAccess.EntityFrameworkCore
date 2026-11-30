namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Names of the logging category, meter and activity source that RowAccess emits telemetry with.
/// </summary>
/// <remarks>
/// Telemetry needs no configuration: logs go to the <c>ILoggerFactory</c> that EF Core uses for the DbContext (the application's
/// one with <c>AddDbContext</c>), and metrics and traces are only recorded when a listener such as OpenTelemetry subscribes to
/// <see cref="MeterName"/> or <see cref="ActivitySourceName"/>. Without listeners the instrumentation is skipped.
/// </remarks>
/// <example>
/// <code>
/// builder.Services.AddOpenTelemetry()
///     .WithMetrics(m =&gt; m.AddMeter(RowAccessDiagnostics.MeterName))
///     .WithTracing(t =&gt; t.AddSource(RowAccessDiagnostics.ActivitySourceName));
/// </code>
/// </example>
public static class RowAccessDiagnostics
{
    /// <summary>The logging category of every RowAccess log message.</summary>
    public const string LoggerCategory = "RowAccess.EntityFrameworkCore";

    /// <summary>The name of the <see cref="System.Diagnostics.Metrics.Meter"/> that RowAccess records metrics with.</summary>
    public const string MeterName = "RowAccess.EntityFrameworkCore";

    /// <summary>The name of the <see cref="System.Diagnostics.ActivitySource"/> that RowAccess creates activities with.</summary>
    public const string ActivitySourceName = "RowAccess.EntityFrameworkCore";
}
