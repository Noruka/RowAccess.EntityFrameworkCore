using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Extension methods that apply access filters to queries.
/// </summary>
public static class AccessQueryableExtensions
{
    /// <summary>
    /// Returns the rows of <paramref name="set"/> the current subject may read.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="set">The set. Its DbContext must implement <see cref="IAccessDbContext"/>.</param>
    /// <returns>The filtered query.</returns>
    /// <example>
    /// <code>var ids = await db.Orders.ApplyAccessFilter().Select(o =&gt; o.Id).ToListAsync();</code>
    /// </example>
    public static IQueryable<T> ApplyAccessFilter<T>(this DbSet<T> set)
        where T : class
        => set.ApplyAccessFilter(AccessAction.Read);

    /// <summary>
    /// Returns the rows of <paramref name="set"/> the current subject may access with <paramref name="action"/>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="set">The set. Its DbContext must implement <see cref="IAccessDbContext"/>.</param>
    /// <param name="action">
    /// The action. <see cref="AccessAction.Update"/> and <see cref="AccessAction.Delete"/> are only valid as the source of
    /// <c>ExecuteUpdate</c> and <c>ExecuteDelete</c>. <see cref="AccessAction.Create"/> is not valid: creation is checked in
    /// <c>SaveChanges</c>.
    /// </param>
    /// <returns>The filtered query.</returns>
    public static IQueryable<T> ApplyAccessFilter<T>(this DbSet<T> set, AccessAction action)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(set);
        var (db, accessDb) = GetAccessDbContext(set);
        return AccessFilterBuilder.Apply(set, db, accessDb.AccessContext ?? EmptyAccessContext.Instance, accessDb.AccessOptions, action);
    }

    /// <summary>
    /// Returns every row, skipping the access filter, like <c>IgnoreQueryFilters()</c>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="set">The set. Its DbContext must implement <see cref="IAccessDbContext"/>.</param>
    /// <returns>The unfiltered query.</returns>
    /// <exception cref="AccessDeniedException"><see cref="AccessOptions.CanIgnoreAccessFilter"/> does not allow it.</exception>
    /// <remarks>
    /// Every use is reported through <see cref="AccessEvents.OnAfterAccessFilter"/> with
    /// <see cref="AccessDecisions.Ignored"/>. It fits the pattern of exposing pre-filtered sets, for example
    /// <c>public IQueryable&lt;Order&gt; Orders =&gt; Set&lt;Order&gt;().ApplyAccessFilter();</c>, and using
    /// <c>db.Set&lt;Order&gt;().IgnoreAccessFilter()</c> where needed.
    /// </remarks>
    public static IQueryable<T> IgnoreAccessFilter<T>(this DbSet<T> set)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(set);
        var (db, accessDb) = GetAccessDbContext(set);
        return AccessFilterBuilder.Apply(set, db, accessDb.AccessContext ?? EmptyAccessContext.Instance, accessDb.AccessOptions, ignore: true);
    }

    /// <summary>
    /// Applies the read filter with an explicit context and configuration. Use it in jobs, tests or when the DbContext does
    /// not implement <see cref="IAccessDbContext"/>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="db">The DbContext that runs the query.</param>
    /// <param name="access">The access context.</param>
    /// <param name="options">The access configuration.</param>
    /// <returns>The filtered query.</returns>
    public static IQueryable<T> ApplyAccessFilter<T>(this IQueryable<T> query, DbContext db, IAccessContext access, AccessOptions options)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(options);
        return AccessFilterBuilder.Apply(query, db, access, options);
    }

    private static (DbContext Db, IAccessDbContext AccessDb) GetAccessDbContext<T>(DbSet<T> set)
        where T : class
    {
        var db = ((IInfrastructure<IServiceProvider>)set).GetService<ICurrentDbContext>().Context;
        return db is IAccessDbContext accessDb
            ? (db, accessDb)
            : throw new InvalidOperationException($"{db.GetType().Name} must implement IAccessDbContext to use this method.");
    }
}
