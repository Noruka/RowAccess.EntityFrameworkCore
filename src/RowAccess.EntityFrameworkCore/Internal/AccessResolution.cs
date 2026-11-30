using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore;

internal static class AccessResolution
{
    /// <summary>
    /// Finds the access context and options of a DbContext: from <see cref="IAccessDbContext"/> when implemented,
    /// otherwise from the registered interceptor and the application service provider that <c>AddDbContext</c> sets.
    /// A DbContext without either gets an empty context, which denies access.
    /// </summary>
    public static (IAccessContext Access, AccessOptions Options) Resolve(DbContext db, AccessOptions? options = null)
    {
        IAccessContext? access;
        if (db is IAccessDbContext accessDb)
        {
            access = accessDb.AccessContext;
            options ??= accessDb.AccessOptions;
        }
        else
        {
            options ??= db.GetAccessOptions();
            access = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?
                .GetService<IAccessContext>();
        }

        options.ApplyModel(db.Model);
        return (access ?? EmptyAccessContext.Instance, options);
    }
}
