using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Registers RowAccess in the service collection and on DbContext options.
/// </summary>
public static class RowAccessServiceCollectionExtensions
{
    /// <summary>
    /// Registers RowAccess: the options and interceptors (singletons), <see cref="IAccessContext"/> (scoped), the grant store
    /// with <see cref="HybridCache"/> caching, and, when available, a grant administration service that invalidates the cache.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The access configuration.</param>
    /// <param name="configure">Configures the integration. A grant store is required.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">No grant store is configured.</exception>
    public static IServiceCollection AddRowAccess(this IServiceCollection services, AccessOptions options, Action<RowAccessBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        var builder = new RowAccessBuilder();
        configure?.Invoke(builder);
        if (builder.StoreFactory is not { } storeFactory)
        {
            throw new InvalidOperationException("Configure a grant store: UseEfGrantStore<TDbContext>() or UseGrantStore(...).");
        }

        services.AddSingleton(options);
        services.AddSingleton(builder);
        services.AddSingleton(new AccessQueryInterceptor(options));
        services.AddSingleton(new AccessSaveChangesInterceptor(options));
        services.AddScoped<AccessContext>();
        services.AddScoped<IAccessContext>(sp => sp.GetRequiredService<AccessContext>());
        services.AddHybridCache();
        services.AddScoped<IAccessGrantStore>(sp => new CachedAccessGrantStore(
            storeFactory(sp),
            sp.GetRequiredService<HybridCache>(),
            builder.CacheEntry,
            builder.ResolvePartition(sp)));
        if (builder.AdminFactory is { } adminFactory)
        {
            services.AddScoped<IAccessGrantAdmin>(sp => new CacheInvalidatingGrantAdmin(
                adminFactory(sp),
                sp.GetRequiredService<HybridCache>(),
                builder.ResolvePartition(sp)));
        }

        return services;
    }

    /// <summary>
    /// Adds the RowAccess interceptors registered by <see cref="AddRowAccess"/> to the DbContext options, and the query
    /// provider that applies the access filter automatically to every query on a protected entity.
    /// </summary>
    /// <param name="options">The DbContext options builder.</param>
    /// <param name="services">The application services.</param>
    /// <returns>The options builder.</returns>
    /// <example>
    /// <code>builder.Services.AddDbContext&lt;AppDb&gt;((sp, o) =&gt; o.UseNpgsql(cs).UseRowAccess(sp));</code>
    /// </example>
    public static DbContextOptionsBuilder UseRowAccess(this DbContextOptionsBuilder options, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        return options.UseRowAccess(
            services.GetRequiredService<AccessQueryInterceptor>(),
            services.GetRequiredService<AccessSaveChangesInterceptor>());
    }
}
