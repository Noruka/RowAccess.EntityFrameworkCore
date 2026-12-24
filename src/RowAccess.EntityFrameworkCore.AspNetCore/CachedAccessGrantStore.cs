using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Hybrid;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Caches grants per subject (with roles) and contexts using <see cref="HybridCache"/>.
/// </summary>
/// <remarks>
/// Each entry is tagged with one tag per subject key (<c>u:ana</c>, <c>r:hr</c>...) so that only the affected entries are
/// invalidated when a grant changes. With a partition (tenant), keys and tags include it, so a tenant never reads or
/// invalidates another tenant's entries.
/// </remarks>
public sealed class CachedAccessGrantStore : IAccessGrantStore
{
    /// <summary>
    /// Longer keys (subjects with many roles) are hashed: <see cref="HybridCache"/> does not cache keys over
    /// <see cref="HybridCacheOptions.MaximumKeyLength"/>, 1024 characters by default.
    /// </summary>
    private const int MaxPlainKeyLength = 512;

    private readonly IAccessGrantStore _inner;
    private readonly HybridCache _cache;
    private readonly HybridCacheEntryOptions _entryOptions;
    private readonly string? _partition;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedAccessGrantStore"/> class.
    /// </summary>
    /// <param name="inner">The store that is cached.</param>
    /// <param name="cache">The cache.</param>
    /// <param name="entryOptions">The cache entry options.</param>
    /// <param name="partition">The cache partition (tenant), or <see langword="null"/> for none.</param>
    public CachedAccessGrantStore(IAccessGrantStore inner, HybridCache cache, HybridCacheEntryOptions entryOptions, string? partition = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(entryOptions);
        _inner = inner;
        _cache = cache;
        _entryOptions = entryOptions;
        _partition = partition;
    }

    /// <summary>
    /// Returns the tag shared by every grant entry of a partition.
    /// </summary>
    /// <param name="partition">The partition, or <see langword="null"/> for none.</param>
    /// <returns>The tag.</returns>
    public static string AllTag(string? partition = null) => Prefix(partition) + "grants";

    /// <summary>
    /// Returns the tag of the entries that include a subject key.
    /// </summary>
    /// <param name="subjectKey">The subject key.</param>
    /// <param name="partition">The partition, or <see langword="null"/> for none.</param>
    /// <returns>The tag.</returns>
    public static string SubjectTag(string subjectKey, string? partition = null) => Prefix(partition) + "s:" + subjectKey;

    /// <inheritdoc />
    public async Task<IReadOnlyList<AccessGrant>> LoadAsync(
        IReadOnlyList<string> subjectKeys,
        IReadOnlyList<string> contextKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjectKeys);
        ArgumentNullException.ThrowIfNull(contextKeys);
        var key = "g:"
                  + string.Join('|', subjectKeys.Order(StringComparer.Ordinal).Select(Escape))
                  + "#" + string.Join('|', contextKeys.Order(StringComparer.Ordinal).Select(Escape));
        if (key.Length > MaxPlainKeyLength)
        {
            key = "h:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        }

        var tags = subjectKeys.Select(k => SubjectTag(k, _partition)).Append(AllTag(_partition)).ToArray();
        return await _cache.GetOrCreateAsync(
                Prefix(_partition) + key,
                async token => (await _inner.LoadAsync(subjectKeys, contextKeys, token).ConfigureAwait(false)).ToList(),
                _entryOptions,
                tags,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string Prefix(string? partition) => partition is null ? "rowaccess:" : $"rowaccess:p:{Escape(partition)}:";

    // ':', '|' and '#' separate the parts of a key, so they are escaped to stop one partition from imitating another.
    private static string Escape(string value)
        => value.Replace("%", "%25", StringComparison.Ordinal)
                .Replace(":", "%3A", StringComparison.Ordinal)
                .Replace("|", "%7C", StringComparison.Ordinal)
                .Replace("#", "%23", StringComparison.Ordinal);
}
