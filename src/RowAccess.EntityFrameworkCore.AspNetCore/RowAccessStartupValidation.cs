using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Checks the access configuration against the EF model of <typeparamref name="TDbContext"/> when the application starts,
/// so that configuration errors stop the application instead of failing on the first request.
/// </summary>
internal sealed class RowAccessStartupValidation<TDbContext>(IServiceProvider services, AccessOptions options) : IStartupFilter
    where TDbContext : DbContext
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        using (var scope = services.CreateScope())
        {
            if (scope.ServiceProvider.GetService<TDbContext>() is { } db)
            {
                if (!ReferenceEquals(db.GetAccessOptions(), options))
                {
                    throw new InvalidOperationException($"RowAccess: {typeof(TDbContext).Name} does not use the options registered by AddRowAccess.");
                }

                options.ApplyModel(db.Model);
            }
        }

        return next;
    }
}
