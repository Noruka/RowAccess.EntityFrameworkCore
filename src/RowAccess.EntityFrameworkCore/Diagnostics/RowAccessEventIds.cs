namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The stable event ids of the RowAccess log messages, in the <see cref="RowAccessDiagnostics.LoggerCategory"/> category.
/// </summary>
public static class RowAccessEventIds
{
    /// <summary>Debug: the access filter of a query root was built, with its decision.</summary>
    public const int FilterBuilt = 1001;

    /// <summary>Debug: the access filter of a navigation target was built, with its decision.</summary>
    public const int NavigationFilterBuilt = 1002;

    /// <summary>Warning: a query was rejected with an <see cref="AccessControlException"/>.</summary>
    public const int QueryRejected = 1003;

    /// <summary>Debug: the pending writes of <c>SaveChanges</c> were validated.</summary>
    public const int WritesValidated = 2001;

    /// <summary>Warning: a write was denied. The configured <see cref="WriteDeniedBehavior"/> decides what happens next.</summary>
    public const int WriteDenied = 2002;

    /// <summary>Debug: the grants of the current subject were loaded.</summary>
    public const int GrantsLoaded = 3001;

    /// <summary>Information: a request was rejected because its context key could not be parsed (ASP.NET Core).</summary>
    public const int InvalidContextKey = 3002;

    /// <summary>Information: a request was rejected because the subject has no grant in a requested context (ASP.NET Core).</summary>
    public const int ContextWithoutGrants = 3003;
}
