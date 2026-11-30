using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace RowAccess.Sample.Api.Infrastructure;

/// <summary>
/// Development-only authentication: the caller says who they are with headers, so the sample needs no identity
/// provider. <c>X-User</c> signs in a user (claim <c>sub</c>), <c>X-Client</c> a machine client (claim
/// <c>client_id</c>), and <c>X-Roles</c> adds comma-separated roles. Without those headers the request is anonymous.
/// Never use this outside local testing.
/// </summary>
public sealed class DevAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Dev";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new List<Claim>();
        if (Header("X-User") is { } user)
        {
            claims.Add(new Claim("sub", user));
        }
        else if (Header("X-Client") is { } client)
        {
            claims.Add(new Claim("client_id", client));
        }
        else
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        foreach (var role in (Header("X-Roles") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    private string? Header(string name)
        => Request.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.ToString().Trim() : null;
}
