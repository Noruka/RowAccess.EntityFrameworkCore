namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// What to do when a write does not satisfy the rule of its action.
/// </summary>
public enum WriteDeniedBehavior
{
    /// <summary>Throw <see cref="AccessDeniedException"/>; nothing is saved. This is the default.</summary>
    Throw,

    /// <summary>
    /// Discard only that row and save the rest. Added entries are detached; modified and deleted entries go back to
    /// <c>Unchanged</c>.
    /// </summary>
    Skip,
}
