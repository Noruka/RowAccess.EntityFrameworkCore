using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>Configuración de la integración: de dónde salen el sujeto y el contexto, qué store de grants usar y la caché.</summary>
public sealed class RowAccessBuilder
{
    internal List<Func<HttpContext, AccessSubject?>> SubjectResolvers { get; } = new();
    internal List<Func<HttpContext, IEnumerable<string>?>> ContextResolvers { get; } = new();
    internal Func<IServiceProvider, IAccessGrantStore>? StoreFactory { get; private set; }
    internal Func<IServiceProvider, IAccessGrantAdmin>? AdminFactory { get; private set; }
    internal bool RejectUnknownContexts { get; private set; }
    internal HybridCacheEntryOptions CacheEntry { get; private set; } = new() { Expiration = TimeSpan.FromMinutes(5), LocalCacheExpiration = TimeSpan.FromMinutes(5) };

    /// <summary>Sujeto desde los claims: usuario por <paramref name="userIdClaim"/>; si no hay, app M2M por <paramref name="machineIdClaim"/>.</summary>
    public RowAccessBuilder SubjectFromClaims(string userIdClaim = "sub", string roleClaim = ClaimTypes.Role, string? machineIdClaim = "client_id")
    {
        SubjectResolvers.Add(http =>
        {
            var u = http.User;
            if (u.Identity?.IsAuthenticated != true) return null;
            var roles = u.FindAll(roleClaim).Select(c => c.Value).ToList();
            if (u.FindFirst(userIdClaim)?.Value is { Length: > 0 } id) return new AccessSubject(id, SubjectKind.User, roles);
            if (machineIdClaim is not null && u.FindFirst(machineIdClaim)?.Value is { Length: > 0 } m) return new AccessSubject(m, SubjectKind.Machine, roles);
            return null;
        });
        return this;
    }

    public RowAccessBuilder Subject(Func<HttpContext, AccessSubject?> resolver) { SubjectResolvers.Add(resolver); return this; }

    /// <summary>Contexto desde una cabecera. Varios contextos separados por comas ("1,2").</summary>
    public RowAccessBuilder ContextFromHeader(string header)
        => Context(http => http.Request.Headers.TryGetValue(header, out var v)
            ? v.SelectMany(x => (x ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : null);

    public RowAccessBuilder ContextFromRoute(string routeValue)
        => Context(http => http.Request.RouteValues.TryGetValue(routeValue, out var v) && v?.ToString() is { Length: > 0 } s ? [s] : null);

    /// <summary>Contexto(s) desde un claim (puede repetirse: un valor por contexto).</summary>
    public RowAccessBuilder ContextFromClaim(string claim)
        => Context(http => http.User.FindAll(claim).Select(c => c.Value) is var vs && vs.Any() ? vs : null);

    /// <summary>Resolver propio. Se prueban en orden; gana el primero que devuelve algo.</summary>
    public RowAccessBuilder Context(Func<HttpContext, IEnumerable<string>?> resolver) { ContextResolvers.Add(resolver); return this; }

    /// <summary>Si la petición pide un contexto en el que el sujeto no tiene ningún grant → 403 (no se "prueba" a ver qué sale).</summary>
    public RowAccessBuilder RejectContextWithoutGrants() { RejectUnknownContexts = true; return this; }

    /// <summary>Grants en la tabla AccessGrant del DbContext indicado (store + administración con validación).</summary>
    public RowAccessBuilder UseEfGrantStore<TDbContext>() where TDbContext : DbContext
    {
        StoreFactory = sp => new EfAccessGrantStore(sp.GetRequiredService<TDbContext>());
        AdminFactory = sp => new EfAccessGrantAdmin(sp.GetRequiredService<TDbContext>(), sp.GetRequiredService<AccessOptions>());
        return this;
    }

    public RowAccessBuilder UseGrantStore(Func<IServiceProvider, IAccessGrantStore> factory) { StoreFactory = factory; return this; }

    internal Func<IServiceProvider, string?>? Partition { get; private set; }

    /// <param name="partition">Separa la caché por tenant (u otra partición): obligatorio si los grants viven en una BD por
    /// tenant, o el mismo sujeto ("u:ana") de dos tenants compartiría entrada. Se resuelve con los servicios de la petición
    /// (p. ej. sp =&gt; sp.GetRequiredService&lt;ITenantAccessor&gt;().TenantId). Devolver null o vacío lanza: nunca se
    /// usa la caché sin partición cuando se ha pedido.</param>
    public RowAccessBuilder CacheGrants(TimeSpan expiration, Func<IServiceProvider, string?>? partition = null)
    {
        CacheEntry = new HybridCacheEntryOptions { Expiration = expiration, LocalCacheExpiration = expiration };
        Partition = partition;
        return this;
    }

    internal string? ResolvePartition(IServiceProvider sp)
    {
        if (Partition is null) return null;
        var p = Partition(sp);
        if (string.IsNullOrWhiteSpace(p))
            throw new AccessControlException("RowAccess: la partición de la caché de grants (tenant) no se ha resuelto en esta petición.");
        return p;
    }
}

public static class RowAccessServiceCollectionExtensions
{
    /// <summary>Registra RowAccess: opciones e interceptores (singleton), IAccessContext (scoped), store de grants con caché
    /// (HybridCache, invalidación por sujeto) y, si hay, la administración de grants que invalida la caché.</summary>
    public static IServiceCollection AddRowAccess(this IServiceCollection services, AccessOptions options, Action<RowAccessBuilder>? configure = null)
    {
        var builder = new RowAccessBuilder();
        configure?.Invoke(builder);
        if (builder.StoreFactory is null) throw new InvalidOperationException("Configura un store de grants: UseEfGrantStore<TDb>() o UseGrantStore(...).");

        services.AddSingleton(options);
        services.AddSingleton(builder);
        services.AddSingleton(new AccessQueryInterceptor(options));
        services.AddSingleton(new AccessSaveChangesInterceptor(options));
        services.AddScoped<AccessContext>();
        services.AddScoped<IAccessContext>(sp => sp.GetRequiredService<AccessContext>());
        services.AddHybridCache();
        services.AddScoped<IAccessGrantStore>(sp => new CachedAccessGrantStore(builder.StoreFactory(sp), sp.GetRequiredService<HybridCache>(),
            builder.CacheEntry, builder.ResolvePartition(sp)));
        if (builder.AdminFactory is { } admin)
            services.AddScoped<IAccessGrantAdmin>(sp => new CacheInvalidatingGrantAdmin(admin(sp), sp.GetRequiredService<HybridCache>(),
                builder.ResolvePartition(sp)));
        return services;
    }

    /// <summary>En AddDbContext((sp, o) =&gt; o.UseXxx(...).UseRowAccess(sp)): añade los interceptores singleton.</summary>
    public static DbContextOptionsBuilder UseRowAccess(this DbContextOptionsBuilder options, IServiceProvider sp)
        => options.AddInterceptors(sp.GetRequiredService<AccessQueryInterceptor>(), sp.GetRequiredService<AccessSaveChangesInterceptor>());

    /// <summary>Middleware: resuelve sujeto y contexto(s), carga los grants (con caché) y rellena el IAccessContext de la petición.
    /// Va después de UseAuthentication().</summary>
    public static IApplicationBuilder UseRowAccess(this IApplicationBuilder app)
        => app.Use(async (http, next) =>
        {
            var builder = http.RequestServices.GetRequiredService<RowAccessBuilder>();
            var access = http.RequestServices.GetRequiredService<AccessContext>();
            access.Subject = builder.SubjectResolvers.Select(r => r(http)).FirstOrDefault(s => s is not null);
            access.ContextKeys = builder.ContextResolvers.Select(r => r(http)?.ToList()).FirstOrDefault(c => c is { Count: > 0 }) ?? [];
            await access.LoadGrantsAsync(http.RequestServices.GetRequiredService<IAccessGrantStore>(), http.RequestAborted);

            if (builder.RejectUnknownContexts && access.Subject is not null && access.ContextKeys.Count > 0)
            {
                var covered = access.Grants.Any(g => g.ContextKey is null)
                    ? access.ContextKeys
                    : access.ContextKeys.Where(k => access.Grants.Any(g => g.ContextKey == k)).ToList();
                if (covered.Count != access.ContextKeys.Count)
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(http);
        });
}

/// <summary>Caché de grants por (sujeto+roles, contextos) con HybridCache. Cada entrada lleva una etiqueta por clave de sujeto
/// ("u:ana", "r:hr"...) para invalidar solo lo afectado cuando cambia un grant. Con partición (tenant), clave y etiquetas
/// llevan la partición: un tenant nunca lee ni invalida la caché de otro.</summary>
public sealed class CachedAccessGrantStore(IAccessGrantStore inner, HybridCache cache, HybridCacheEntryOptions entry, string? partition = null)
    : IAccessGrantStore
{
    private static string Prefix(string? partition) => partition is null ? "rowaccess:" : $"rowaccess:p:{Escape(partition)}:";
    // ':' y '|' separan partes de la clave: se escapan para que ninguna partición pueda imitar a otra.
    private static string Escape(string v) => v.Replace("%", "%25").Replace(":", "%3A").Replace("|", "%7C").Replace("#", "%23");

    public static string AllTag(string? partition = null) => Prefix(partition) + "grants";
    public static string SubjectTag(string subjectKey, string? partition = null) => Prefix(partition) + "s:" + subjectKey;

    public async Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> subjectKeys, IReadOnlyList<string> contextKeys, CancellationToken ct = default)
    {
        var key = Prefix(partition) + "g:" + string.Join('|', subjectKeys.Order(StringComparer.Ordinal).Select(Escape))
                  + "#" + string.Join('|', contextKeys.Order(StringComparer.Ordinal).Select(Escape));
        var tags = subjectKeys.Select(k => SubjectTag(k, partition)).Append(AllTag(partition)).ToArray();
        var list = await cache.GetOrCreateAsync(key,
            async c => (await inner.LoadAsync(subjectKeys, contextKeys, c)).ToList(), entry, tags, ct);
        return list;
    }
}

/// <summary>Administración que invalida la caché del sujeto afectado tras cada cambio.</summary>
public sealed class CacheInvalidatingGrantAdmin(IAccessGrantAdmin inner, HybridCache cache, string? partition = null) : IAccessGrantAdmin
{
    private ValueTask Invalidate(string? subjectKey)
        => cache.RemoveByTagAsync(subjectKey is null
            ? CachedAccessGrantStore.AllTag(partition)
            : CachedAccessGrantStore.SubjectTag(subjectKey, partition));

    public async Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken ct = default)
    { var r = await inner.GrantAsync(key, rule, ct); await Invalidate(key.SubjectKey); return r; }

    public async Task<bool> RevokeAsync(int grantId, CancellationToken ct = default)
    { var r = await inner.RevokeAsync(grantId, ct); await Invalidate(null); return r; }

    public async Task<int> RevokeAsync(AccessGrantKey key, CancellationToken ct = default)
    { var r = await inner.RevokeAsync(key, ct); await Invalidate(key.SubjectKey); return r; }

    public async Task<int> RevokeAllAsync(string subjectKey, CancellationToken ct = default)
    { var r = await inner.RevokeAllAsync(subjectKey, ct); await Invalidate(subjectKey); return r; }

    public async Task<IReadOnlyList<AccessGrant>> ReplaceAsync(AccessGrantKey key, IEnumerable<AccessRule> rules, CancellationToken ct = default)
    { var r = await inner.ReplaceAsync(key, rules, ct); await Invalidate(key.SubjectKey); return r; }
}
