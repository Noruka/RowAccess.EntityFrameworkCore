using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Extension methods for <see cref="DbContext"/>.
/// </summary>
public static class AccessDbContextExtensions
{
    /// <summary>
    /// Returns the <see cref="AccessOptions"/> registered on the context through its <see cref="AccessQueryInterceptor"/>.
    /// Useful in pooled contexts, whose constructor only receives <see cref="DbContextOptions"/>.
    /// </summary>
    /// <param name="db">The context.</param>
    /// <returns>The access configuration.</returns>
    /// <exception cref="InvalidOperationException">The interceptor is not registered.</exception>
    public static AccessOptions GetAccessOptions(this DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?
                   .OfType<AccessQueryInterceptor>().FirstOrDefault()?.Options
               ?? throw new InvalidOperationException("RowAccess: AccessQueryInterceptor is not registered on the DbContext.");
    }
}
