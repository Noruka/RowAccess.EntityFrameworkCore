using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Registers RowAccess in the service collection and on DbContext options.
/// </summary>
public static class RowAccessServiceCollectionExtensions
{
    /// <summary>
    /// Registers RowAccess for <typeparamref name="TDbContext"/> with sensible defaults, so that only the protected entities
    /// and the context source need to be declared.
    /// </summary>
    /// <remarks>
    /// <para>Defaults, all of which can be changed in <paramref name="configure"/>:</para>
    /// <list type="bullet">
    /// <item><description>Every <see cref="IEntityAccessConfiguration{T}"/> in the assembly of <typeparamref name="TDbContext"/> is applied, and entities marked with <see cref="RowAccessAttribute"/> are protected.</description></item>
    /// <item><description>The interceptors are added to <typeparamref name="TDbContext"/> with <c>ConfigureDbContext</c>, so <c>AddDbContext</c> needs no RowAccess call.</description></item>
    /// <item><description>The subject comes from the claims (<see cref="RowAccessBuilder.SubjectFromClaims"/>).</description></item>
    /// <item><description>Grants are read from the <see cref="AccessGrant"/> table of <typeparamref name="TDbContext"/> (<see cref="RowAccessBuilder.UseEfGrantStore{TDbContext}"/>).</description></item>
    /// <item><description>A request for a context in which the subject has no grant is answered with 403 (<see cref="RowAccessBuilder.RejectContextWithoutGrants"/>).</description></item>
    /// <item><description>The configuration is checked against the EF model when the application starts.</description></item>
    /// </list>
    /// </remarks>
    /// <typeparam name="TDbContext">The application DbContext.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configureAccess">Declares protected entities, scopes and conventions.</param>
    /// <param name="configure">Configures the ASP.NET Core integration.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddRowAccess<TDbContext>(
        this IServiceCollection services,
        Action<AccessOptions>? configureAccess = null,
        Action<RowAccessBuilder>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new AccessOptions().ApplyConfigurationsFromAssembly(typeof(TDbContext).Assembly);
        configureAccess?.Invoke(options);
        services.AddRowAccess(options, builder =>
        {
            builder.RejectContextWithoutGrants();
            configure?.Invoke(builder);
            if (builder.SubjectResolvers.Count == 0)
            {
                builder.SubjectFromClaims();
            }

            if (builder.StoreFactory is null)
            {
                builder.UseEfGrantStore<TDbContext>();
            }
        });
        services.ConfigureDbContext<TDbContext>((sp, o) => o.UseRowAccess(sp));
        services.AddTransient<IStartupFilter, RowAccessStartupValidation<TDbContext>>();
        return services;
    }

    /// <summary>
    /// Registers RowAccess: the options and interceptors (singletons), <see cref="IAccessContext"/> (scoped), the grant store
    /// with <see cref="HybridCache"/> caching, and, when available, a grant administration service that invalidates the cache.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The access configuration.</param>
    /// <param name="configure">Configures the integration. A grant store is required.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// Call it once per application. To protect several DbContexts, declare their entities in the same options and add
    /// <see cref="UseRowAccess"/> to the options of each DbContext.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No grant store is configured, or RowAccess is already registered.</exception>
    public static IServiceCollection AddRowAccess(this IServiceCollection services, AccessOptions options, Action<RowAccessBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        if (services.Any(d => d.ServiceType == typeof(RowAccessBuilder)))
        {
            throw new InvalidOperationException(
                "RowAccess is already registered. A second registration would replace the configuration of the first one and leave its "
                + "entities unprotected. Declare the entities of every DbContext in one AccessOptions and call UseRowAccess(sp) on the others.");
        }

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
        var query = services.GetRequiredService<AccessQueryInterceptor>();
        var registered = options.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
        return registered?.Contains(query) == true
            ? options
            : options.UseRowAccess(query, services.GetRequiredService<AccessSaveChangesInterceptor>());
    }
}
