namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The access state of the current unit of work (typically one HTTP request): who is asking, in which
/// context, and which grants apply.
/// </summary>
/// <remarks>
/// Register it as a scoped service. In ASP.NET Core the RowAccess middleware fills it; outside HTTP, populate an
/// <see cref="AccessContext"/> yourself.
/// </remarks>
public interface IAccessContext
{
    /// <summary>Gets the current subject, or <see langword="null"/> when there is no identity.</summary>
    AccessSubject? Subject { get; }

    /// <summary>
    /// Gets the primary active context key (whatever the integrator defines: a company, a store, a project...),
    /// or <see langword="null"/> when there is no active context.
    /// </summary>
    string? ContextKey { get; }

    /// <summary>
    /// Gets all active context keys. Each context applies its own grants and the results are combined with OR.
    /// </summary>
    IReadOnlyList<string> ContextKeys => ContextKey is null ? [] : [ContextKey];

    /// <summary>
    /// Gets a value indicating whether access checks are bypassed entirely (system or super-administrator operations).
    /// Bypassed queries are still reported through <see cref="AccessEvents.OnAfterAccessFilter"/>.
    /// </summary>
    bool Bypass { get; }

    /// <summary>Gets the grants loaded for the current subject and contexts.</summary>
    IReadOnlyList<AccessGrant> Grants { get; }
}
