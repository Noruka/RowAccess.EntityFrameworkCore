namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Manages grants.
/// </summary>
/// <remarks>
/// Several rules under the same <see cref="AccessGrantKey"/> are combined with OR. Changes do not affect an
/// <see cref="AccessContext"/> that is already loaded: call <see cref="AccessContext.LoadGrantsAsync"/> again.
/// </remarks>
public interface IAccessGrantAdmin
{
    /// <summary>
    /// Adds a grant. The operation is idempotent: if the same rule already exists under the key, it is returned.
    /// </summary>
    /// <param name="key">The grant key.</param>
    /// <param name="rule">The rule.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The new or existing grant.</returns>
    Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a grant by id.
    /// </summary>
    /// <param name="grantId">The grant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the grant existed.</returns>
    Task<bool> RevokeAsync(int grantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every grant under the exact key.
    /// </summary>
    /// <param name="key">The grant key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The number of grants removed.</returns>
    Task<int> RevokeAsync(AccessGrantKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every grant of a subject, in any context. Use it when a user or client is removed.
    /// </summary>
    /// <param name="subjectKey">The subject key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The number of grants removed.</returns>
    Task<int> RevokeAllAsync(string subjectKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces every grant under the key with the given rules. An empty list revokes the key.
    /// </summary>
    /// <param name="key">The grant key.</param>
    /// <param name="rules">The new rules. Duplicates are stored once.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The grants that were added.</returns>
    Task<IReadOnlyList<AccessGrant>> ReplaceAsync(
        AccessGrantKey key,
        IEnumerable<AccessRule> rules,
        CancellationToken cancellationToken = default);
}
