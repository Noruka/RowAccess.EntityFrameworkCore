using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// A grant store that reads the <see cref="AccessGrant"/> table of an application DbContext.
/// </summary>
/// <remarks>
/// The DbContext model must include the <see cref="AccessGrant"/> entity. Subject and context keys are matched ordinally,
/// whatever the collation of the table.
/// </remarks>
public sealed class EfAccessGrantStore : IAccessGrantStore
{
    private readonly DbContext _db;

    /// <summary>
    /// Initializes a new instance of the <see cref="EfAccessGrantStore"/> class.
    /// </summary>
    /// <param name="db">The DbContext that contains the grant table.</param>
    public EfAccessGrantStore(DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AccessGrant>> LoadAsync(
        IReadOnlyList<string> subjectKeys,
        IReadOnlyList<string> contextKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjectKeys);
        ArgumentNullException.ThrowIfNull(contextKeys);
        var grants = await _db.Set<AccessGrant>()
            .AsNoTracking()
            .Where(g => subjectKeys.Contains(g.SubjectKey) && (g.ContextKey == null || contextKeys.Contains(g.ContextKey)))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Keys are ordinal. The database may compare them ignoring case, accents or trailing spaces, depending on its collation.
        return grants
            .Where(g => subjectKeys.Contains(g.SubjectKey, StringComparer.Ordinal)
                        && (g.ContextKey is null || contextKeys.Contains(g.ContextKey, StringComparer.Ordinal)))
            .ToList();
    }
}
