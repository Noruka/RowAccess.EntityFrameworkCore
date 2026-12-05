using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Extension methods that register RowAccess on <see cref="DbContextOptionsBuilder"/>.
/// </summary>
public static class AccessDbContextOptionsExtensions
{
    /// <summary>
    /// Registers RowAccess on the DbContext: the query and save-changes interceptors, and the query provider that applies the
    /// access filter automatically to every query on a protected entity.
    /// </summary>
    /// <param name="builder">The DbContext options builder.</param>
    /// <param name="options">The access configuration.</param>
    /// <returns>The options builder.</returns>
    /// <remarks>
    /// With this registration <c>db.Orders</c> is filtered as if it were <c>db.Orders.ApplyAccessFilter()</c>. Use
    /// <c>IgnoreAccessFilter()</c> to skip the filter (authorized through <see cref="AccessOptions.CanIgnoreAccessFilter"/>)
    /// and <c>ApplyAccessFilter(action)</c> to filter with the rules of another action. Registering only the interceptors
    /// keeps the explicit mode, where reading a protected entity without <c>ApplyAccessFilter()</c> throws. Compiled queries
    /// (<c>EF.CompileQuery</c>) on protected entities follow <see cref="AccessOptions.CompiledQueries"/>.
    /// </remarks>
    /// <example>
    /// <code>optionsBuilder.UseSqlServer(connectionString).UseRowAccess(accessOptions);</code>
    /// </example>
    public static DbContextOptionsBuilder UseRowAccess(this DbContextOptionsBuilder builder, AccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return builder.UseRowAccess(new AccessQueryInterceptor(options), new AccessSaveChangesInterceptor(options));
    }

    /// <summary>
    /// Registers the given RowAccess interceptors on the DbContext together with the query provider that applies the access
    /// filter automatically.
    /// </summary>
    /// <param name="builder">The DbContext options builder.</param>
    /// <param name="queryInterceptor">The query interceptor.</param>
    /// <param name="saveChangesInterceptor">The save-changes interceptor.</param>
    /// <returns>The options builder.</returns>
    public static DbContextOptionsBuilder UseRowAccess(
        this DbContextOptionsBuilder builder,
        AccessQueryInterceptor queryInterceptor,
        AccessSaveChangesInterceptor saveChangesInterceptor)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(queryInterceptor);
        ArgumentNullException.ThrowIfNull(saveChangesInterceptor);
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new RowAccessOptionsExtension());
#pragma warning disable EF1001 // IQueryCompiler is an internal EF Core API.
        return builder
            .AddInterceptors(queryInterceptor, saveChangesInterceptor)
            .ReplaceService<IAsyncQueryProvider, AccessQueryProvider>()
            .ReplaceService<IQueryCompiler, AccessQueryCompiler>();
#pragma warning restore EF1001
    }

    /// <summary>
    /// Registers RowAccess on the DbContext: the query and save-changes interceptors, and the query provider that applies the
    /// access filter automatically to every query on a protected entity.
    /// </summary>
    /// <typeparam name="TContext">The DbContext type.</typeparam>
    /// <param name="builder">The DbContext options builder.</param>
    /// <param name="options">The access configuration.</param>
    /// <returns>The options builder.</returns>
    public static DbContextOptionsBuilder<TContext> UseRowAccess<TContext>(this DbContextOptionsBuilder<TContext> builder, AccessOptions options)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)((DbContextOptionsBuilder)builder).UseRowAccess(options);
}
