namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// An <see cref="IAccessDbContext"/> that supports DbContext pooling (<c>AddDbContextPool</c> or
/// <c>AddPooledDbContextFactory</c>).
/// </summary>
/// <remarks>
/// A pooled context cannot receive the access context in its constructor. <see cref="AccessDbContextFactory{TContext}"/>
/// assigns it when the instance is leased, and the instance must clear it (pass <see langword="null"/>) when it is returned
/// to the pool, typically in <c>Dispose</c>/<c>DisposeAsync</c>. Without an access context it behaves as
/// <see cref="EmptyAccessContext"/>.
/// </remarks>
public interface IPoolableAccessDbContext : IAccessDbContext
{
    /// <summary>
    /// Assigns or clears the access context of this instance.
    /// </summary>
    /// <param name="access">The access context of the current scope, or <see langword="null"/> to clear it.</param>
    void SetAccessContext(IAccessContext? access);
}
