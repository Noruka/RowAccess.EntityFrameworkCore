using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Scoped factory over a pooled DbContext factory: every leased instance receives the <see cref="IAccessContext"/>
/// of the current scope.
/// </summary>
/// <typeparam name="TContext">The pooled DbContext type.</typeparam>
/// <remarks>
/// Follows the "Managing state in pooled contexts" pattern from the EF Core documentation. Register the pool as a singleton
/// and this factory as a scoped service.
/// </remarks>
public sealed class AccessDbContextFactory<TContext>
    where TContext : DbContext, IPoolableAccessDbContext
{
    private readonly IDbContextFactory<TContext> _pool;
    private readonly IAccessContext _access;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessDbContextFactory{TContext}"/> class.
    /// </summary>
    /// <param name="pool">The pooled factory.</param>
    /// <param name="access">The access context of the current scope.</param>
    public AccessDbContextFactory(IDbContextFactory<TContext> pool, IAccessContext access)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(access);
        _pool = pool;
        _access = access;
    }

    /// <summary>
    /// Leases a context from the pool and assigns the current access context to it.
    /// </summary>
    /// <returns>A context ready to use. Dispose it to return it to the pool.</returns>
    public TContext CreateDbContext()
    {
        var db = _pool.CreateDbContext();
        // EF Core only resets the services of a context it has initialized; initializing them here clears the access
        // context on return to the pool even if this lease never runs a query.
        _ = db.GetService<ICurrentDbContext>();
        db.SetAccessContext(_access);
        return db;
    }
}
