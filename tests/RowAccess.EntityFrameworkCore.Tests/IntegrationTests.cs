using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Tests;

public class IgnoreAccessFilterTests
{
    [Fact]
    public void Filtered_dbset_pattern_and_IgnoreAccessFilter_is_opt_in_and_audited()
    {
        using var env = new TestEnv(tweak: o => o.CanIgnoreAccessFilter = (a, t) => a.Subject?.Roles?.Contains("auditor") == true);
        var audit = new List<string>();
        env.Options.Events.OnAfterAccessFilter += a => { if (a.Decision == "Ignored") audit.Add($"{a.Access.Subject?.Id}:{a.EntityType.Name}"); };

        using var ana = env.As("ana", "1");
        Assert.Equal(new[] { 1, 2, 3 }, ana.VisibleVacations.OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray());
        Assert.Throws<AccessDeniedException>(() => ana.Set<Vacation>().IgnoreAccessFilter().Select(v => v.Id).ToList());

        using var auditor = env.As("ines", "1", roles: ["auditor"]);
        Assert.Equal(6, auditor.Set<Vacation>().IgnoreAccessFilter().Select(v => v.Id).Count()); // todas, de todas las empresas
        Assert.Contains("ines:Vacation", audit);
        // Las navegaciones exigen su propio permiso de ignorar: aquí también lo tiene (misma regla para todos los tipos).
        Assert.Equal(6, auditor.Set<Vacation>().IgnoreAccessFilter().Select(v => v.Employee.Name).Count(n => n != null));
    }
}

public class AspNetCoreIntegrationTests
{
    private sealed class CountingStore(IAccessGrantStore inner) : IAccessGrantStore
    {
        public static int Loads;
        public Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> s, IReadOnlyList<string> c, CancellationToken ct = default)
        { Interlocked.Increment(ref Loads); return inner.LoadAsync(s, c, ct); }
    }

    private static (TestServer server, TestEnv env) Start(bool counting = false)
    {
        var env = new TestEnv();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRowAccess(env.Options, r =>
        {
            r.SubjectFromClaims().ContextFromHeader("X-Company").RejectContextWithoutGrants().UseEfGrantStore<TestDb>();
            if (counting) r.UseGrantStore(sp => new CountingStore(new EfAccessGrantStore(sp.GetRequiredService<TestDb>())));
        });
        builder.Services.AddDbContext<TestDb>((sp, o) => env.UseDatabase(o).UseRowAccess(sp)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)));

        var app = builder.Build();
        app.Use(async (http, next) => // autenticación de mentira: X-User / X-Roles
        {
            if (http.Request.Headers.TryGetValue("X-User", out var u))
            {
                var claims = new List<Claim> { new("sub", u!) };
                claims.AddRange(http.Request.Headers["X-Roles"].SelectMany(x => x!.Split(',')).Select(r => new Claim(ClaimTypes.Role, r)));
                http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            }
            await next(http);
        });
        app.UseRowAccess();
        app.MapGet("/vacations", async (TestDb db) =>
            await db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToListAsync());
        app.MapPost("/grants/{user}/{company}", async (string user, string company, IAccessGrantAdmin admin) =>
        {
            await admin.GrantAsync(new AccessGrantKey("u:" + user, company, "vacations.read", "Vacation"), AccessRule.All());
            return Results.Ok();
        });
        app.StartAsync().GetAwaiter().GetResult();
        return (app.GetTestServer(), env);
    }

    private static async Task<(HttpStatusCode, int[]?)> Get(TestServer s, string? user, string? company, string? roles = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/vacations");
        if (user is not null) req.Headers.Add("X-User", user);
        if (company is not null) req.Headers.Add("X-Company", company);
        if (roles is not null) req.Headers.Add("X-Roles", roles);
        var res = await s.CreateClient().SendAsync(req);
        return (res.StatusCode, res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<int[]>() : null);
    }

    [Fact]
    public async Task Subject_and_context_come_from_the_request()
    {
        var (s, env) = Start();
        using var _ = env;
        Assert.Equal(new[] { 1, 2, 3 }, (await Get(s, "ana", "1")).Item2);
        Assert.Equal(new[] { 6 }, (await Get(s, "ana", "2")).Item2);
        Assert.Equal(new[] { 1, 2, 3, 6 }, (await Get(s, "ana", "1,2")).Item2);           // varios contextos
        Assert.Equal(new[] { 1, 2, 3, 4 }, (await Get(s, "rrhh", "1", roles: "hr")).Item2);
        Assert.Empty((await Get(s, null, "1")).Item2!);                                     // sin identidad: Deny
    }

    [Fact]
    public async Task Context_without_grants_is_rejected()
    {
        var (s, env) = Start();
        using var _ = env;
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(s, "ana", "9")).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(s, "ana", "1,9")).Item1);
        Assert.Equal(HttpStatusCode.OK, (await Get(s, "bea", "1")).Item1);
    }

    [Fact]
    public async Task Grants_are_cached_and_invalidated_by_subject_when_admin_changes_them()
    {
        CountingStore.Loads = 0;
        var (s, env) = Start(counting: true);
        using var _ = env;
        await Get(s, "bea", "1");
        await Get(s, "bea", "1");
        Assert.Equal(1, CountingStore.Loads);                                   // segunda petición: de caché

        Assert.Equal(new[] { 1, 2, 3 }, (await Get(s, "bea", "1")).Item2);
        (await s.CreateClient().PostAsync("/grants/bea/1", null)).EnsureSuccessStatusCode();
        Assert.Equal(new[] { 1, 2, 3, 4 }, (await Get(s, "bea", "1")).Item2);   // nuevo grant visible sin esperar a que caduque
        Assert.Equal(2, CountingStore.Loads);
    }
}
