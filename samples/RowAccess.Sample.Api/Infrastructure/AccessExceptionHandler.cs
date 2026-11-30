using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.Sample.Api.Infrastructure;

/// <summary>
/// Turns RowAccess exceptions into problem details, so each denied case answers with a clear status code and the
/// library's message instead of a generic 500.
/// </summary>
public sealed class AccessExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var error = Find(exception);
        var (status, extensions) = error switch
        {
            AccessRuleValidationException e => (StatusCodes.Status400BadRequest, new Dictionary<string, object?> { ["errors"] = e.Errors }),
            DeniedColumnException => (StatusCodes.Status400BadRequest, null),
            AccessDeniedException => (StatusCodes.Status403Forbidden, null),
            AccessContextMissingException => (StatusCodes.Status401Unauthorized, null),
            UnguardedQueryException => (StatusCodes.Status500InternalServerError, null),
            AccessControlException => (StatusCodes.Status500InternalServerError, null),
            BadHttpRequestException e => (e.StatusCode, null),
            _ => (StatusCodes.Status500InternalServerError, (Dictionary<string, object?>?)null),
        };

        var problem = new ProblemDetails
        {
            Status = status,
            Title = error.GetType().Name,
            Detail = error.Message,
        };
        foreach (var (key, value) in extensions ?? [])
        {
            problem.Extensions[key] = value;
        }

        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
    }

    private static Exception Find(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is AccessControlException or BadHttpRequestException)
            {
                return e;
            }
        }

        return exception;
    }
}
