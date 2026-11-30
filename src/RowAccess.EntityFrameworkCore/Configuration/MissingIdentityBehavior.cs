namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// What to do when a query or write has no subject, or no context for an entity bound to one.
/// </summary>
public enum MissingIdentityBehavior
{
    /// <summary>Deny every row (the query returns nothing; writes are denied).</summary>
    Deny,

    /// <summary>Throw <see cref="AccessContextMissingException"/>.</summary>
    Throw,

    /// <summary>Apply no restriction.</summary>
    Allow,
}
