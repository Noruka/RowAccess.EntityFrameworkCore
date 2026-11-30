namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The kind of a <see cref="MissingDecision"/>.
/// </summary>
public enum MissingDecisionKind
{
    /// <summary>Deny every row.</summary>
    Deny,

    /// <summary>Throw <see cref="AccessContextMissingException"/>.</summary>
    Throw,

    /// <summary>Apply no restriction.</summary>
    Allow,

    /// <summary>Apply a custom predicate.</summary>
    Filter,
}
