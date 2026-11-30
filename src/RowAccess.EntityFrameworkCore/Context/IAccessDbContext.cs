namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Implemented by the application's <see cref="Microsoft.EntityFrameworkCore.DbContext"/> so that
/// <see cref="AccessQueryableExtensions.ApplyAccessFilter{T}(Microsoft.EntityFrameworkCore.DbSet{T})"/> and the
/// save-changes interceptor can find the current access state without extra arguments.
/// </summary>
/// <remarks>
/// Optional. Without it, RowAccess reads the options from the registered interceptor and the access context from the
/// application service provider that <c>AddDbContext</c> attaches to the DbContext. Implement it when the DbContext is
/// created without dependency injection; pooled DbContexts implement <see cref="IPoolableAccessDbContext"/>.
/// </remarks>
public interface IAccessDbContext
{
    /// <summary>Gets the access state of the current unit of work.</summary>
    IAccessContext AccessContext { get; }

    /// <summary>Gets the access configuration.</summary>
    AccessOptions AccessOptions { get; }
}
