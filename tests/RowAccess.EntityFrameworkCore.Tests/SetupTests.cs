using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Protected with the marker attribute only.</summary>
[RowAccess("ticket")]
public class Ticket
{
    public int Id { get; set; }

    [RowAccessContext]
    public int CompanyId { get; set; }

    public string Title { get; set; } = "";
}

/// <summary>Protected with a configuration class; bound to the context by convention.</summary>
public class Invoice
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public decimal Total { get; set; }
}

/// <summary>Not protected: queried without a filter.</summary>
public class Country
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class InvoiceAccess : IEntityAccessConfiguration<Invoice>
{
    public void Configure(EntityAccessBuilder<Invoice> builder) => builder.Named("invoice").ReadOnly();
}

/// <summary>A DbContext with no RowAccess code besides the grant table mapping.</summary>
public class SetupDb(DbContextOptions<SetupDb> options) : DbContext(options)
{
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<Country> Countries => Set<Country>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyRowAccess();
}

public class SetupTests
{
    private static readonly Lazy<IModel> SharedModel = new(() =>
    {
        using var db = new SetupDb(new DbContextOptionsBuilder<SetupDb>().UseSqlite("DataSource=:memory:")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        return db.Model;
    });

    private static IModel Model() => SharedModel.Value;

    [Fact]
    public void Attributes_configuration_classes_and_conventions_build_the_configuration()
    {
        var options = new AccessOptions()
            .BindContextByConvention(nameof(Invoice.CompanyId))
            .ApplyConfigurationsFromAssembly(typeof(SetupTests).Assembly);
        options.ApplyModel(Model());

        var ticket = options.GetConfigByName("ticket")!;
        Assert.Equal(typeof(Ticket), ticket.EntityType);
        Assert.Equal(nameof(Ticket.CompanyId), ticket.ContextProperty);
        Assert.Equal("ticket.read", ticket.PermissionFor(AccessAction.Read));

        var invoice = options.GetConfigByName("invoice")!;
        Assert.Equal(nameof(Invoice.CompanyId), invoice.ContextProperty);
        Assert.Null(invoice.PermissionFor(AccessAction.Delete));

        Assert.Null(options.GetConfigByName(nameof(Country)));
        Assert.Null(options.GetConfigByName(nameof(AccessGrant)));
    }

    public class VacationRequest
    {
        public int Id { get; set; }
    }

    [Theory]
    [InlineData(null, "vacationrequest")]
    [InlineData(EntityNameStyle.TypeName, "VacationRequest")]
    [InlineData(EntityNameStyle.CamelCase, "vacationRequest")]
    [InlineData(EntityNameStyle.KebabCase, "vacation-request")]
    [InlineData(EntityNameStyle.SnakeCase, "vacation_request")]
    public void Default_entity_names_are_lowercase_and_the_style_can_be_changed_at_any_time(EntityNameStyle? style, string expected)
    {
        var options = new AccessOptions().Entity<VacationRequest>().Entity<Invoice>(e => e.Named("Bill"));
        if (style is { } s)
        {
            options.EntityNames(s);
        }

        Assert.Equal(expected, options.EntityName<VacationRequest>());
        Assert.Equal($"{expected}.read", options.GetConfigByName(expected)!.PermissionFor(AccessAction.Read));
        Assert.Equal("Bill", options.EntityName<Invoice>());
    }

    [Fact]
    public void Custom_entity_naming_and_clashes()
    {
        var options = new AccessOptions().EntityNames(t => "x_" + t.Name).Entity<VacationRequest>();
        Assert.Equal("x_VacationRequest", options.EntityName<VacationRequest>());
        Assert.Throws<InvalidOperationException>(() => new AccessOptions().Entity<VacationRequest>().Entity<Invoice>().EntityNames(_ => "same"));
    }

    [Fact]
    public void Explicit_configuration_wins_over_attributes_and_conventions()
    {
        var options = new AccessOptions()
            .BindContextByConvention(nameof(Invoice.CompanyId))
            .Entity<Ticket>(e => e.Named("support-ticket").WithoutContext())
            .Entity<Invoice>("bill", e => e.BindContext(i => i.Id));
        options.ApplyModel(Model());

        Assert.Null(options.GetConfigByName("ticket"));
        Assert.Null(options.GetConfigByName("support-ticket")!.ContextProperty);
        Assert.Equal(nameof(Invoice.Id), options.GetConfigByName("bill")!.ContextProperty);
    }

    [Fact]
    public void Typed_scopes_and_invalid_configuration_are_reported_against_the_model()
    {
        var typed = new AccessOptions().Scope<Employee>("department", e => e.UserId, e => e.DepartmentId, e => e.CompanyId);
        Assert.Throws<ArgumentException>(() => new AccessOptions().Scope<Employee>("bad", e => e.UserId.Length, e => e.DepartmentId));

        var options = new AccessOptions().Entity<Invoice>(e => e.Scope("missing", i => i.Id));
        var error = Assert.Throws<InvalidOperationException>(() => options.ApplyModel(Model()));
        Assert.Contains("scope 'missing' is not registered", error.Message);

        Assert.Throws<InvalidOperationException>(() => new AccessOptions().Entity<Invoice>("ticket", _ => { }).ApplyModel(Model()));
    }

    private sealed class Host : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required SqliteConnection Connection { get; init; }
        public HttpClient Client => App.GetTestClient();

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<Host> StartAsync(Action<AccessOptions>? access = null)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<SetupDb>(o => o.UseSqlite(conn)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)));
        builder.Services.AddRowAccess<SetupDb>(
            o => { o.BindContextByConvention("CompanyId"); access?.Invoke(o); },
            r => r.ContextFromHeader<int>("X-Company"));

        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers.TryGetValue("X-User", out var user))
            {
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user!)], "test"));
            }

            await next(http);
        });
        app.UseRowAccess();
        app.MapGet("/tickets", async (SetupDb db) => await db.Tickets.ApplyAccessFilter().OrderBy(t => t.Id).Select(t => t.Id).ToListAsync());
        app.MapGet("/tickets/auto", async (SetupDb db) => await db.Tickets.OrderBy(t => t.Id).Select(t => t.Id).ToListAsync());
        app.MapGet("/countries", async (SetupDb db) => await db.Countries.CountAsync());
        app.MapPost("/invoices", async (SetupDb db) =>
        {
            db.Invoices.Add(new Invoice { CompanyId = 1, Total = 10 });
            await db.SaveChangesAsync();
        });
        app.MapPost("/tickets/{company:int}", async (int company, SetupDb db) =>
        {
            db.Tickets.Add(new Ticket { CompanyId = company, Title = "new" });
            await db.SaveChangesAsync();
        });
        await app.StartAsync();

        using (var scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<AccessContext>().Bypass = true;
            var db = scope.ServiceProvider.GetRequiredService<SetupDb>();
            db.Database.EnsureCreated();
            db.Tickets.AddRange(
                new Ticket { Id = 1, CompanyId = 1, Title = "a" },
                new Ticket { Id = 2, CompanyId = 1, Title = "b" },
                new Ticket { Id = 3, CompanyId = 2, Title = "c" });
            db.Countries.Add(new Country { Id = 1, Name = "Spain" });
            db.Set<AccessGrant>().AddRange(
                AccessGrant.Create("u:ana", "1", "ticket.read", "ticket", AccessRule.All()),
                AccessGrant.Create("u:ana", "1", "ticket.create", "ticket", AccessRule.All()),
                AccessGrant.Create("u:bea", "1", "ticket.read", "ticket", AccessRule.ForValues("Id", new[] { 2 })),
                AccessGrant.Create("u:bea", "2", "ticket.read", "ticket", AccessRule.All()));
            await db.SaveChangesAsync();
        }

        return new Host { App = app, Connection = conn };
    }

    private static HttpRequestMessage Get(string url, string user, string company)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-User", user);
        request.Headers.Add("X-Company", company);
        return request;
    }

    [Fact]
    public async Task AddRowAccess_filters_every_query_automatically_per_request()
    {
        await using var host = await StartAsync();
        var client = host.Client;
        for (var round = 0; round < 2; round++)
        {
            Assert.Equal(new[] { 1, 2 }, await (await client.SendAsync(Get("/tickets/auto", "ana", "1"))).Content.ReadFromJsonAsync<int[]>());
            Assert.Equal(new[] { 2 }, await (await client.SendAsync(Get("/tickets/auto", "bea", "1"))).Content.ReadFromJsonAsync<int[]>());
            Assert.Equal(new[] { 3 }, await (await client.SendAsync(Get("/tickets/auto", "bea", "2"))).Content.ReadFromJsonAsync<int[]>());
        }
    }

    [Fact]
    public async Task AddRowAccess_for_a_DbContext_works_without_any_RowAccess_code_in_the_DbContext()
    {
        await using var host = await StartAsync();
        var client = host.Client;

        var ana = await client.SendAsync(Get("/tickets", "ana", "1"));
        Assert.Equal(new[] { 1, 2 }, await ana.Content.ReadFromJsonAsync<int[]>());

        // Each request reads its own scoped access context.
        var bea = await client.SendAsync(Get("/tickets", "bea", "1"));
        Assert.Equal(new[] { 2 }, await bea.Content.ReadFromJsonAsync<int[]>());
        var beaCompany2 = await client.SendAsync(Get("/tickets", "bea", "2"));
        Assert.Equal(new[] { 3 }, await beaCompany2.Content.ReadFromJsonAsync<int[]>());

        var countries = await client.SendAsync(Get("/countries", "ana", "1"));
        Assert.Equal(1, await countries.Content.ReadFromJsonAsync<int>());
    }

    [Fact]
    public async Task Typed_context_header_is_validated_and_limited_to_contexts_with_grants()
    {
        await using var host = await StartAsync();
        var client = host.Client;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Get("/tickets", "ana", "abc"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Get("/tickets", "ana", "2"))).StatusCode);
    }

    [Fact]
    public async Task Writes_are_validated_without_IAccessDbContext()
    {
        await using var host = await StartAsync();
        HttpRequestMessage Post(string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("X-User", "ana");
            request.Headers.Add("X-Company", "1");
            return request;
        }

        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Post("/tickets/1"))).StatusCode);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Client.SendAsync(Post("/tickets/2")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Client.SendAsync(Post("/invoices")));
    }

    [Fact]
    public async Task Configuration_errors_stop_the_application_at_startup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(o => o.Entity<Ticket>(e => e.Scope("missing", t => t.Id))));
        Assert.Contains("scope 'missing'", error.Message);
    }
}
