using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Manages the <see cref="AccessGrant"/> table of an application DbContext.
/// </summary>
public sealed class EfAccessGrantAdmin : IAccessGrantAdmin
{
    private readonly DbContext _db;
    private readonly AccessOptions? _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="EfAccessGrantAdmin"/> class.
    /// </summary>
    /// <param name="db">The DbContext that contains the grant table.</param>
    /// <param name="options">
    /// The access configuration. When provided, every grant is validated with <see cref="AccessGrantValidator"/> before it
    /// is saved.
    /// </param>
    public EfAccessGrantAdmin(DbContext db, AccessOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        _options = options;
    }

    /// <inheritdoc />
    /// <exception cref="AccessRuleValidationException">The grant does not match the configuration.</exception>
    public async Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Validate(key, rule);
        var json = rule.ToJson();
        if ((await ByKeyAsync(key, cancellationToken).ConfigureAwait(false)).Find(g => g.RuleJson == json) is { } existing)
        {
            return existing;
        }

        var grant = AccessGrant.Create(key.SubjectKey, key.ContextKey, key.Permission, key.Entity, rule);
        _db.Set<AccessGrant>().Add(grant);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return grant;
    }

    /// <inheritdoc />
    public async Task<bool> RevokeAsync(int grantId, CancellationToken cancellationToken = default)
    {
        var grant = await _db.Set<AccessGrant>().FindAsync([grantId], cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            return false;
        }

        _db.Remove(grant);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> RevokeAsync(AccessGrantKey key, CancellationToken cancellationToken = default)
    {
        var grants = await ByKeyAsync(key, cancellationToken).ConfigureAwait(false);
        _db.RemoveRange(grants);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return grants.Count;
    }

    /// <inheritdoc />
    public async Task<int> RevokeAllAsync(string subjectKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectKey);
        var grants = await _db.Set<AccessGrant>()
            .Where(g => g.SubjectKey == subjectKey)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        grants.RemoveAll(g => g.SubjectKey != subjectKey);
        _db.RemoveRange(grants);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return grants.Count;
    }

    /// <inheritdoc />
    /// <exception cref="AccessRuleValidationException">A rule does not match the configuration.</exception>
    public async Task<IReadOnlyList<AccessGrant>> ReplaceAsync(
        AccessGrantKey key,
        IEnumerable<AccessRule> rules,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var ruleList = rules.ToList();
        foreach (var rule in ruleList)
        {
            Validate(key, rule);
        }

        _db.RemoveRange(await ByKeyAsync(key, cancellationToken).ConfigureAwait(false));
        var added = new List<AccessGrant>();
        foreach (var json in ruleList.Select(r => r.ToJson()).Distinct())
        {
            var grant = new AccessGrant
            {
                SubjectKey = key.SubjectKey,
                ContextKey = key.ContextKey,
                Permission = key.Permission,
                Entity = key.Entity,
                RuleJson = json,
            };
            added.Add(grant);
            _db.Set<AccessGrant>().Add(grant);
        }

        // A single SaveChanges call runs in a single transaction, so the replacement is atomic.
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return added;
    }

    private void Validate(AccessGrantKey key, AccessRule rule)
    {
        if (_options is not null)
        {
            _options.ApplyModel(_db.Model);
            AccessGrantValidator.EnsureValid(_options, key, rule, _db.Model);
        }
    }

    /// <summary>
    /// The grants under the exact key. The database narrows them with its own collation, which may ignore case, so the
    /// result is compared again ordinally.
    /// </summary>
    private async Task<List<AccessGrant>> ByKeyAsync(AccessGrantKey key, CancellationToken cancellationToken)
    {
        var grants = await _db.Set<AccessGrant>()
            .Where(g => g.SubjectKey == key.SubjectKey
                        && g.ContextKey == key.ContextKey
                        && g.Permission == key.Permission
                        && g.Entity == key.Entity)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        grants.RemoveAll(g => new AccessGrantKey(g.SubjectKey, g.ContextKey, g.Permission, g.Entity) != key);
        return grants;
    }
}
