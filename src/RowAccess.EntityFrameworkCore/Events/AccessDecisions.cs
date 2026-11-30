namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The values of <see cref="AfterAccessFilterArgs.Decision"/>.
/// </summary>
public static class AccessDecisions
{
    /// <summary>The filter was built from the subject's grants.</summary>
    public const string Rules = "Rules";

    /// <summary>The subject has no grants for the action: every row is denied.</summary>
    public const string NoGrants = "NoGrants";

    /// <summary>The action is disabled for the entity: every row is denied.</summary>
    public const string ActionDisabled = "ActionDisabled";

    /// <summary>The access context requested a bypass (<see cref="IAccessContext.Bypass"/>).</summary>
    public const string Bypass = "Bypass";

    /// <summary>An <see cref="AccessEvents.OnBeforeAccessFilter"/> handler requested a bypass.</summary>
    public const string EventBypass = "EventBypass";

    /// <summary>The query used <c>IgnoreAccessFilter()</c>.</summary>
    public const string Ignored = "Ignored";

    /// <summary>
    /// A compiled query read the entity without any filter because <see cref="AccessOptions.CompiledQueries"/> is
    /// <see cref="CompiledQueryBehavior.AllowUnfiltered"/>.
    /// </summary>
    public const string CompiledUnfiltered = "CompiledUnfiltered";

    /// <summary>The identity or context is missing and the rows are denied.</summary>
    public const string MissingDeny = "MissingDeny";

    /// <summary>The identity or context is missing and no restriction applies.</summary>
    public const string MissingAllow = "MissingAllow";

    /// <summary>The identity or context is missing and a custom predicate applies.</summary>
    public const string MissingFilter = "MissingFilter";
}
