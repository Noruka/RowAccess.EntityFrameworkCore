using Microsoft.Extensions.Caching.Hybrid;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Decorates an <see cref="IAccessGrantAdmin"/> so that every change invalidates the cached grants of the affected subject.
/// </summary>
public sealed class CacheInvalidatingGrantAdmin : IAccessGrantAdmin
{
    private readonly IAccessGrantAdmin _inner;
    private readonly HybridCache _cache;
    private readonly string? _partition;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheInvalidatingGrantAdmin"/> class.
    /// </summary>
    /// <param name="inner">The decorated administration service.</param>
    /// <param name="cache">The cache used by <see cref="CachedAccessGrantStore"/>.</param>
    /// <param name="partition">The cache partition (tenant), or <see langword="null"/> for none.</param>
    public CacheInvalidatingGrantAdmin(IAccessGrantAdmin inner, HybridCache cache, string? partition = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        _inner = inner;
        _cache = cache;
        _partition = partition;
    }

    /// <inheritdoc />
    public async Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken cancellationToken = default)
    {
        var result = await _inner.GrantAsync(key, rule, cancellationToken).ConfigureAwait(false);
        await InvalidateAsync(key.SubjectKey).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    /// <remarks>The subject of the grant is unknown, so the whole partition is invalidated.</remarks>
    public async Task<bool> RevokeAsync(int grantId, CancellationToken cancellationToken = default)
    {
        var result = await _inner.RevokeAsync(grantId, cancellationToken).ConfigureAwait(false);
        await InvalidateAsync(null).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public async Task<int> RevokeAsync(AccessGrantKey key, CancellationToken cancellationToken = default)
    {
        var result = await _inner.RevokeAsync(key, cancellationToken).ConfigureAwait(false);
        await InvalidateAsync(key.SubjectKey).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public async Task<int> RevokeAllAsync(string subjectKey, CancellationToken cancellationToken = default)
    {
        var result = await _inner.RevokeAllAsync(subjectKey, cancellationToken).ConfigureAwait(false);
        await InvalidateAsync(subjectKey).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AccessGrant>> ReplaceAsync(
        AccessGrantKey key,
        IEnumerable<AccessRule> rules,
        CancellationToken cancellationToken = default)
    {
        var result = await _inner.ReplaceAsync(key, rules, cancellationToken).ConfigureAwait(false);
        await InvalidateAsync(key.SubjectKey).ConfigureAwait(false);
        return result;
    }

    // Not cancellable: the change is already stored, and a revoked grant must not stay cached because the client disconnected.
    private ValueTask InvalidateAsync(string? subjectKey)
        => _cache.RemoveByTagAsync(
            subjectKey is null ? CachedAccessGrantStore.AllTag(_partition) : CachedAccessGrantStore.SubjectTag(subjectKey, _partition),
            CancellationToken.None);
}
