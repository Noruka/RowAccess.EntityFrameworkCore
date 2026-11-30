namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// A grant store backed by an in-memory list. Useful for tests and static configurations.
/// </summary>
public sealed class InMemoryAccessGrantStore : IAccessGrantStore
{
    private readonly List<AccessGrant> _grants;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryAccessGrantStore"/> class.
    /// </summary>
    /// <param name="grants">The grants. The list is copied.</param>
    public InMemoryAccessGrantStore(IEnumerable<AccessGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        _grants = grants.ToList();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AccessGrant>> LoadAsync(
        IReadOnlyList<string> subjectKeys,
        IReadOnlyList<string> contextKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjectKeys);
        ArgumentNullException.ThrowIfNull(contextKeys);
        IReadOnlyList<AccessGrant> result = _grants
            .Where(g => subjectKeys.Contains(g.SubjectKey) && (g.ContextKey == null || contextKeys.Contains(g.ContextKey)))
            .ToList();
        return Task.FromResult(result);
    }
}
