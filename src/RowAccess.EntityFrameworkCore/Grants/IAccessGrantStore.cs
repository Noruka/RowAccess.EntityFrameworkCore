namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Reads grants.
/// </summary>
public interface IAccessGrantStore
{
    /// <summary>
    /// Loads the grants of the given subjects for the given contexts, plus the grants that apply in any context.
    /// </summary>
    /// <param name="subjectKeys">The subject keys (see <see cref="AccessSubject.GrantKeys"/>).</param>
    /// <param name="contextKeys">The active context keys.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The matching grants.</returns>
    Task<IReadOnlyList<AccessGrant>> LoadAsync(
        IReadOnlyList<string> subjectKeys,
        IReadOnlyList<string> contextKeys,
        CancellationToken cancellationToken = default);
}
