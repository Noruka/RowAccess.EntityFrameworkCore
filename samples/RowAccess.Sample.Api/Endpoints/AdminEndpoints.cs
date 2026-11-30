using System.Text.Json;
using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Data;
using RowAccess.Sample.Api.Infrastructure;

namespace RowAccess.Sample.Api.Endpoints;

public sealed record GrantRequest(string SubjectKey, string? ContextKey, string Permission, string Entity, JsonElement? Rule);

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        // What RowAccess resolved for this request: subject, contexts and the grants loaded for them.
        app.MapGet("/me", (IAccessContext access, TenantAccessor tenant) => new
        {
            Tenant = tenant.Tenant,
            access.Subject,
            access.ContextKeys,
            Grants = access.Grants.Select(g => new { g.Id, g.SubjectKey, g.ContextKey, g.Permission, g.Entity, Rule = JsonDocument.Parse(g.RuleJson).RootElement }),
        }).WithTags("Admin");

        var admin = app.MapGroup("/admin").WithTags("Admin").AddEndpointFilter(async (ctx, next) =>
            ctx.HttpContext.User.IsInRole("admin") ? await next(ctx) : Results.Problem("Requires the 'admin' role (X-Roles: admin).", statusCode: StatusCodes.Status403Forbidden));

        // Grants are validated against the configuration, and the grant cache is invalidated for the subject.
        admin.MapPost("/grants", async (IAccessGrantAdmin grants, GrantRequest request) =>
        {
            var rule = request.Rule is { } json ? AccessRule.Parse(json.GetRawText()) : AccessRule.All();
            var grant = await grants.GrantAsync(new AccessGrantKey(request.SubjectKey, request.ContextKey, request.Permission, request.Entity), rule);
            return Results.Ok(new { grant.Id, grant.SubjectKey, grant.ContextKey, grant.Permission, grant.Entity, grant.RuleJson });
        });

        admin.MapDelete("/grants/{id:int}", async (IAccessGrantAdmin grants, int id) =>
            await grants.RevokeAsync(id) ? Results.NoContent() : Results.NotFound());

        // Recreates the current tenant's database with the seed data. Cached grants expire on their own (see README).
        admin.MapPost("/reset", async (SampleDb db, TenantAccessor tenant, IAccessContext access) =>
        {
            ((AccessContext)access).Bypass = true;
            await SeedData.ResetAsync(db, tenant.Tenant);
            return Results.Ok(new { Reset = tenant.Tenant });
        });
    }
}
