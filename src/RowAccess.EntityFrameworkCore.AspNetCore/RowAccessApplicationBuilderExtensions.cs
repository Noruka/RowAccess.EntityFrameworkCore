using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Adds the RowAccess middleware to the request pipeline.
/// </summary>
public static class RowAccessApplicationBuilderExtensions
{
    /// <summary>
    /// Adds a middleware that resolves the subject and contexts, loads their grants (cached) and fills the request's
    /// <see cref="IAccessContext"/>. Place it after <c>UseAuthentication()</c>.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder.</returns>
    public static IApplicationBuilder UseRowAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            var builder = http.RequestServices.GetRequiredService<RowAccessBuilder>();
            var access = http.RequestServices.GetRequiredService<AccessContext>();
            access.Subject = builder.SubjectResolvers.Select(r => r(http)).FirstOrDefault(s => s is not null);
            access.ContextKeys = builder.ContextResolvers.Select(r => r(http)?.ToList()).FirstOrDefault(c => c is { Count: > 0 }) ?? [];
            await access.LoadGrantsAsync(http.RequestServices.GetRequiredService<IAccessGrantStore>(), http.RequestAborted).ConfigureAwait(false);

            if (builder.RejectUnknownContexts && access.Subject is not null && access.ContextKeys.Count > 0 && !CoversAllContexts(access))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(http).ConfigureAwait(false);
        });
    }

    private static bool CoversAllContexts(AccessContext access)
        => access.Grants.Any(g => g.ContextKey is null)
           || access.ContextKeys.All(k => access.Grants.Any(g => g.ContextKey == k));
}
