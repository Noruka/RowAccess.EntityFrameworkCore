using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Configures the ASP.NET Core integration: where the subject and the context come from, which grant store to use and
/// how grants are cached.
/// </summary>
public sealed class RowAccessBuilder
{
    internal RowAccessBuilder()
    {
    }

    internal List<Func<HttpContext, AccessSubject?>> SubjectResolvers { get; } = [];

    internal List<Func<HttpContext, IEnumerable<string>?>> ContextResolvers { get; } = [];

    internal Func<IServiceProvider, IAccessGrantStore>? StoreFactory { get; private set; }

    internal Func<IServiceProvider, IAccessGrantAdmin>? AdminFactory { get; private set; }

    internal bool RejectUnknownContexts { get; private set; }

    internal HybridCacheEntryOptions CacheEntry { get; private set; } = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(5),
    };

    internal Func<IServiceProvider, string?>? Partition { get; private set; }

    /// <summary>
    /// Resolves the subject from the authenticated user's claims: a user from <paramref name="userIdClaim"/> or, when it is <c>sub</c> and absent, from <see cref="ClaimTypes.NameIdentifier"/>
    /// (where JwtBearer maps <c>sub</c> by default); only when the principal has no user id, a machine client from
    /// <paramref name="machineIdClaim"/>.
    /// </summary>
    /// <param name="userIdClaim">The claim that holds the user id.</param>
    /// <param name="roleClaim">The claim that holds the roles. It may appear several times.</param>
    /// <param name="machineIdClaim">The claim that holds the machine client id, or <see langword="null"/> to ignore machine clients.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder SubjectFromClaims(string userIdClaim = "sub", string roleClaim = ClaimTypes.Role, string? machineIdClaim = "client_id")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userIdClaim);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleClaim);
        return Subject(http =>
        {
            var user = http.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                return null;
            }

            var roles = user.FindAll(roleClaim).Select(c => c.Value).ToList();
            // JwtBearer maps inbound 'sub' to NameIdentifier by default. A custom claim has no such alias.
            var userId = user.FindFirst(userIdClaim)?.Value is { Length: > 0 } id ? id
                : userIdClaim == "sub" ? user.FindFirst(ClaimTypes.NameIdentifier)?.Value : null;
            if (userId is { Length: > 0 })
            {
                return new AccessSubject(userId, SubjectKind.User, roles);
            }

            if (machineIdClaim is not null && user.FindFirst(machineIdClaim)?.Value is { Length: > 0 } machineId)
            {
                return new AccessSubject(machineId, SubjectKind.Machine, roles);
            }

            return null;
        });
    }

    /// <summary>
    /// Adds a custom subject resolver. Resolvers run in order and the first non-null result wins.
    /// </summary>
    /// <param name="resolver">The resolver.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder Subject(Func<HttpContext, AccessSubject?> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        SubjectResolvers.Add(resolver);
        return this;
    }

    /// <summary>
    /// Resolves the context from a request header. Several contexts can be separated by commas, for example <c>1,2</c>.
    /// </summary>
    /// <param name="header">The header name.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder ContextFromHeader(string header)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        return Context(http => http.Request.Headers.TryGetValue(header, out var values)
            ? values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : null);
    }

    /// <summary>
    /// Resolves the context from a route value.
    /// </summary>
    /// <param name="routeValue">The route value name.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder ContextFromRoute(string routeValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeValue);
        return Context(http => http.Request.RouteValues.TryGetValue(routeValue, out var value) && value?.ToString() is { Length: > 0 } key
            ? [key]
            : null);
    }

    /// <summary>
    /// Resolves the context from a request header whose values must parse as <typeparamref name="TKey"/>. A value that
    /// does not parse is answered with 400 Bad Request.
    /// </summary>
    /// <remarks>
    /// The client controls the header, so it only chooses among the contexts the subject already has grants for: grants never
    /// cross contexts, and <see cref="RejectContextWithoutGrants"/> answers 403 for any other context.
    /// </remarks>
    /// <typeparam name="TKey">The type of the context key, for example <see cref="int"/> or <see cref="Guid"/>.</typeparam>
    /// <param name="header">The header name.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder ContextFromHeader<TKey>(string header)
        where TKey : IParsable<TKey>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        return Context(http => http.Request.Headers.TryGetValue(header, out var values)
            ? Parsed<TKey>(values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), header)
            : null);
    }

    /// <summary>
    /// Resolves the context from a route value that must parse as <typeparamref name="TKey"/>. A value that does not parse
    /// is answered with 400 Bad Request.
    /// </summary>
    /// <typeparam name="TKey">The type of the context key.</typeparam>
    /// <param name="routeValue">The route value name.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder ContextFromRoute<TKey>(string routeValue)
        where TKey : IParsable<TKey>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeValue);
        return Context(http => http.Request.RouteValues.TryGetValue(routeValue, out var value) && value?.ToString() is { Length: > 0 } key
            ? Parsed<TKey>([key], routeValue)
            : null);
    }

    /// <summary>
    /// Resolves the contexts from a claim. The claim may appear several times, once per context.
    /// </summary>
    /// <param name="claim">The claim type.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder ContextFromClaim(string claim)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claim);
        return Context(http =>
        {
            var values = http.User.FindAll(claim).Select(c => c.Value).ToList();
            return values.Count > 0 ? values : null;
        });
    }

    /// <summary>
    /// Adds a custom context resolver. Resolvers run in order and the first one that returns at least one key wins.
    /// </summary>
    /// <param name="resolver">The resolver.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder Context(Func<HttpContext, IEnumerable<string>?> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ContextResolvers.Add(resolver);
        return this;
    }

    /// <summary>
    /// Runs requests for contexts in which the subject has no grants; they return no protected rows. Turns off the
    /// <see cref="RejectContextWithoutGrants"/> default of <c>AddRowAccess&lt;TDbContext&gt;</c>.
    /// </summary>
    /// <returns>This builder.</returns>
    public RowAccessBuilder AllowContextWithoutGrants()
    {
        RejectUnknownContexts = false;
        return this;
    }

    /// <summary>
    /// Responds with 403 Forbidden when the request asks for a context in which the subject has no grants, instead of
    /// running the request and returning nothing.
    /// </summary>
    /// <returns>This builder.</returns>
    public RowAccessBuilder RejectContextWithoutGrants()
    {
        RejectUnknownContexts = true;
        return this;
    }

    /// <summary>
    /// Stores grants in the <see cref="AccessGrant"/> table of <typeparamref name="TDbContext"/>, and registers an
    /// <see cref="IAccessGrantAdmin"/> that validates grants before saving them.
    /// </summary>
    /// <typeparam name="TDbContext">The DbContext that contains the grant table.</typeparam>
    /// <returns>This builder.</returns>
    public RowAccessBuilder UseEfGrantStore<TDbContext>()
        where TDbContext : DbContext
    {
        StoreFactory = sp => new EfAccessGrantStore(sp.GetRequiredService<TDbContext>());
        AdminFactory = sp => new EfAccessGrantAdmin(sp.GetRequiredService<TDbContext>(), sp.GetRequiredService<AccessOptions>());
        return this;
    }

    /// <summary>
    /// Uses a custom grant store.
    /// </summary>
    /// <param name="factory">Creates the store from the request services.</param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder UseGrantStore(Func<IServiceProvider, IAccessGrantStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        StoreFactory = factory;
        return this;
    }

    /// <summary>
    /// Sets how long loaded grants are cached.
    /// </summary>
    /// <param name="expiration">The cache entry lifetime.</param>
    /// <param name="partition">
    /// Separates the cache by tenant (or any other partition). Required when grants live in a database per tenant;
    /// otherwise the same subject key in two tenants would share an entry. It is resolved from the request services, for
    /// example <c>sp =&gt; sp.GetRequiredService&lt;ITenantAccessor&gt;().TenantId</c>. Returning <see langword="null"/> or
    /// an empty value throws, so the cache is never used without the requested partition.
    /// </param>
    /// <returns>This builder.</returns>
    public RowAccessBuilder CacheGrants(TimeSpan expiration, Func<IServiceProvider, string?>? partition = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(expiration, TimeSpan.Zero);
        CacheEntry = new HybridCacheEntryOptions { Expiration = expiration, LocalCacheExpiration = expiration };
        Partition = partition;
        return this;
    }

    internal string? ResolvePartition(IServiceProvider services)
    {
        if (Partition is null)
        {
            return null;
        }

        var partition = Partition(services);
        if (string.IsNullOrWhiteSpace(partition))
        {
            throw new AccessControlException("RowAccess: the grant cache partition (tenant) could not be resolved for this request.");
        }

        return partition;
    }

    private static List<string> Parsed<TKey>(IEnumerable<string> keys, string source)
        where TKey : IParsable<TKey>
    {
        var list = keys.ToList();
        foreach (var key in list)
        {
            if (!TKey.TryParse(key, CultureInfo.InvariantCulture, out _))
            {
                throw new InvalidContextKeyException($"RowAccess: '{source}' must be a {typeof(TKey).Name}.");
            }
        }

        return list;
    }
}

/// <summary>A context key sent by the client does not have the expected type.</summary>
internal sealed class InvalidContextKeyException(string message) : Exception(message);
