namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Implemented by the application's <see cref="Microsoft.EntityFrameworkCore.DbContext"/> so that
/// <see cref="AccessQueryableExtensions.ApplyAccessFilter{T}(Microsoft.EntityFrameworkCore.DbSet{T})"/> and the
/// save-changes interceptor can find the current access state without extra arguments.
/// </summary>
public interface IAccessDbContext
{
    /// <summary>Gets the access state of the current unit of work.</summary>
    IAccessContext AccessContext { get; }

    /// <summary>Gets the access configuration.</summary>
    AccessOptions AccessOptions { get; }
}
