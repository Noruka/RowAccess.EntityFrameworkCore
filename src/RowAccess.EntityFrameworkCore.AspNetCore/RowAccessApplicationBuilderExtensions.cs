using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RowAccess.EntityFrameworkCore.AspNetCore;

/// <summary>
/// Adds the RowAccess middleware to the request pipeline.
/// </summary>
public static partial class RowAccessApplicationBuilderExtensions
{
    /// <summary>
    /// Adds a middleware that resolves the subject and contexts, loads their grants (cached) and fills the request's
    /// <see cref="IAccessContext"/>. Place it after <c>UseAuthentication()</c>. A context key that a typed resolver cannot parse is
    /// answered with 400, and a context without grants with 403 when <see cref="RowAccessBuilder.RejectContextWithoutGrants"/> is on.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder.</returns>
    public static IApplicationBuilder UseRowAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            var builder = http.RequestServices.GetRequiredService<RowAccessBuilder>();
            var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(RowAccessDiagnostics.LoggerCategory);
            var access = http.RequestServices.GetRequiredService<AccessContext>();
            access.Subject = builder.SubjectResolvers.Select(r => r(http)).FirstOrDefault(s => s is not null);
            try
            {
                access.ContextKeys = builder.ContextResolvers.Select(r => r(http)?.ToList()).FirstOrDefault(c => c is { Count: > 0 }) ?? [];
            }
            catch (InvalidContextKeyException ex)
            {
                if (logger is not null)
                {
                    InvalidContextKey(logger, ex);
                }

                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var start = Stopwatch.GetTimestamp();
            await access.LoadGrantsAsync(http.RequestServices.GetRequiredService<IAccessGrantStore>(), http.RequestAborted).ConfigureAwait(false);
            if (logger is not null && access.Subject is not null)
            {
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                GrantsLoaded(logger, access.Grants.Count, access.ContextKeys.Count, elapsed);
            }

            if (builder.RejectUnknownContexts && access.Subject is not null && access.ContextKeys.Count > 0 && !CoversAllContexts(access))
            {
                if (logger is not null)
                {
                    ContextWithoutGrants(logger, access.ContextKeys.Count);
                }

                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(http).ConfigureAwait(false);
        });
    }

    private static bool CoversAllContexts(AccessContext access)
        => access.Grants.Any(g => g.ContextKey is null)
           || access.ContextKeys.All(k => access.Grants.Any(g => g.ContextKey == k));

    [LoggerMessage(EventId = RowAccessEventIds.GrantsLoaded, EventName = nameof(RowAccessEventIds.GrantsLoaded), Level = LogLevel.Debug,
        Message = "Loaded {GrantCount} grant(s) for {ContextCount} context(s) in {ElapsedMilliseconds:0.###} ms.")]
    private static partial void GrantsLoaded(ILogger logger, int grantCount, int contextCount, double elapsedMilliseconds);

    [LoggerMessage(EventId = RowAccessEventIds.InvalidContextKey, EventName = nameof(RowAccessEventIds.InvalidContextKey), Level = LogLevel.Information,
        Message = "Request rejected with 400: a context key could not be parsed.")]
    private static partial void InvalidContextKey(ILogger logger, Exception exception);

    [LoggerMessage(EventId = RowAccessEventIds.ContextWithoutGrants, EventName = nameof(RowAccessEventIds.ContextWithoutGrants), Level = LogLevel.Information,
        Message = "Request rejected with 403: the subject has no grant in at least one of the {ContextCount} requested context(s).")]
    private static partial void ContextWithoutGrants(ILogger logger, int contextCount);
}
