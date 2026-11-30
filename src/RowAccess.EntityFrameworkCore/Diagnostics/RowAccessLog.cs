using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RowAccess.EntityFrameworkCore;

internal static partial class RowAccessLog
{
    /// <summary>Returns the RowAccess logger of the logger factory EF Core uses for <paramref name="db"/>.</summary>
    public static ILogger For(DbContext db)
        => db.GetService<ILoggerFactory>()?.CreateLogger(RowAccessDiagnostics.LoggerCategory) ?? NullLogger.Instance;

    [LoggerMessage(EventId = RowAccessEventIds.FilterBuilt, EventName = nameof(RowAccessEventIds.FilterBuilt), Level = LogLevel.Debug,
        Message = "Access filter for '{Entity}' ({Action}): {Decision}, {DeniedColumnCount} denied column(s).")]
    public static partial void FilterBuilt(ILogger logger, string entity, AccessAction action, string decision, int deniedColumnCount);

    [LoggerMessage(EventId = RowAccessEventIds.NavigationFilterBuilt, EventName = nameof(RowAccessEventIds.NavigationFilterBuilt), Level = LogLevel.Debug,
        Message = "Access filter for '{Entity}' ({Action}) navigated from {NavigatedFrom}: {Decision}, {DeniedColumnCount} denied column(s).")]
    public static partial void NavigationFilterBuilt(ILogger logger, string entity, AccessAction action, string navigatedFrom, string decision, int deniedColumnCount);

    [LoggerMessage(EventId = RowAccessEventIds.QueryRejected, EventName = nameof(RowAccessEventIds.QueryRejected), Level = LogLevel.Warning,
        Message = "Query rejected by RowAccess ({ErrorType}).")]
    public static partial void QueryRejected(ILogger logger, string errorType, Exception exception);

    [LoggerMessage(EventId = RowAccessEventIds.WritesValidated, EventName = nameof(RowAccessEventIds.WritesValidated), Level = LogLevel.Debug,
        Message = "Validated {EntryCount} write(s) in {ElapsedMilliseconds:0.###} ms: {DeniedCount} denied.")]
    public static partial void WritesValidated(ILogger logger, int entryCount, double elapsedMilliseconds, int deniedCount);

    [LoggerMessage(EventId = RowAccessEventIds.WriteDenied, EventName = nameof(RowAccessEventIds.WriteDenied), Level = LogLevel.Warning,
        Message = "{Action} denied on '{Entity}': {Reason}. Behavior: {Behavior}.")]
    public static partial void WriteDenied(ILogger logger, AccessAction action, string entity, string reason, WriteDeniedBehavior behavior);
}
