using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>SubjectFromClaims with JwtBearer-mapped claims, and telemetry of compiled queries rejected by Throw.</summary>
public class DiagnosticsAndClaimsTests
{
    private static Task<AccessSubject?> Resolve(params Claim[] claims) => ResolveWith("sub", claims);

    private static async Task<AccessSubject?> ResolveWith(string userIdClaim, params Claim[] claims)
    {
        await using var sp = new ServiceCollection()
            .AddRowAccess(new AccessOptions(), r => r.UseGrantStore(_ => new InMemoryAccessGrantStore([])).SubjectFromClaims(userIdClaim))
            .BuildServiceProvider();
        using var scope = sp.CreateScope();
        var pipeline = new ApplicationBuilder(scope.ServiceProvider).UseRowAccess().Build();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, claims.Length > 0 ? "test" : null)),
        };
        await pipeline(http);
        return scope.ServiceProvider.GetRequiredService<IAccessContext>().Subject;
    }

    [Fact]
    public async Task NameIdentifier_is_the_user_even_when_the_token_has_client_id()
    {
        var subject = await Resolve(new(ClaimTypes.NameIdentifier, "ana"), new("client_id", "app"));
        Assert.Equal("ana", subject!.Id);
        Assert.Equal(SubjectKind.User, subject.Kind);
    }

    [Fact]
    public async Task Sub_is_the_user_even_when_the_token_has_client_id()
    {
        var subject = await Resolve(new("sub", "ana"), new("client_id", "app"));
        Assert.Equal("ana", subject!.Id);
        Assert.Equal(SubjectKind.User, subject.Kind);
    }

    [Fact]
    public async Task A_custom_user_claim_does_not_fall_back_to_NameIdentifier()
    {
        var subject = await ResolveWith("oid", new(ClaimTypes.NameIdentifier, "other-idp-user"), new("client_id", "app"));
        Assert.Equal("app", subject!.Id);
        Assert.Equal(SubjectKind.Machine, subject.Kind);
    }

    [Fact]
    public async Task Only_client_id_is_a_machine()
    {
        var subject = await Resolve(new Claim("client_id", "app"));
        Assert.Equal("app", subject!.Id);
        Assert.Equal(SubjectKind.Machine, subject.Kind);
    }

    [Fact]
    public async Task Unauthenticated_has_no_subject() => Assert.Null(await Resolve());

    [Fact]
    public void Throw_on_compiled_queries_records_the_rejection()
    {
        using var env = new TestEnv(o => o.CompiledQueries = CompiledQueryBehavior.Throw, automatic: true);
        using var ana = env.As("ana", "1");
        var query = EF.CompileQuery((TestDb db) => db.Vacations.Select(v => v.Id));
        var (thread, rejected) = (Environment.CurrentManagedThreadId, 0);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == RowAccessDiagnostics.MeterName && i.Name == "rowaccess.query.rejected")
            {
                l.EnableMeasurementEvents(i);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (Environment.CurrentManagedThreadId == thread)
            {
                rejected++;
            }
        });
        listener.Start();

        Assert.Throws<UnguardedQueryException>(() => query(ana).ToList());
        Assert.Equal(1, rejected);
    }
}
