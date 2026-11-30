using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore.AspNetCore;
using RowAccess.Sample.Api.Access;
using RowAccess.Sample.Api.Data;
using RowAccess.Sample.Api.Endpoints;
using RowAccess.Sample.Api.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

var access = SampleAccess.Build();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<TenantAccessor>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddExceptionHandler<AccessExceptionHandler>();
builder.Services
    .AddAuthentication(DevAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, DevAuthenticationHandler>(DevAuthenticationHandler.SchemeName, null);

builder.Services.AddRowAccess(access, r => r
    .SubjectFromClaims(userIdClaim: "sub", machineIdClaim: "client_id")
    .ContextFromHeader("X-Company")
    .RejectContextWithoutGrants()
    .UseEfGrantStore<SampleDb>()
    // Each tenant has its own database, so the same subject key can have different grants in each one.
    .CacheGrants(TimeSpan.FromMinutes(5), partition: sp => sp.GetRequiredService<TenantAccessor>().Tenant));

builder.Services.AddDbContext<SampleDb>((sp, o) => o
    .UseTenantDatabase(builder.Configuration, sp.GetRequiredService<TenantAccessor>().Tenant)
    .UseRowAccess(sp));

var app = builder.Build();

access.Events.OnAfterAccessFilter += e => app.Logger.LogInformation(
    "RowAccess {Entity} {Action}: {Decision}{Navigation}{Columns}",
    e.EntityType.Name,
    e.Action,
    e.Decision,
    e.NavigatedFrom is null ? "" : $" (via {e.NavigatedFrom.Name})",
    e.DeniedColumns.Count == 0 ? "" : $", denied columns: {string.Join(", ", e.DeniedColumns)}");

foreach (var tenant in Tenants.All)
{
    var options = new DbContextOptionsBuilder<SampleDb>().UseTenantDatabase(app.Configuration, tenant).Options;
    await using var db = new SampleDb(options, new AccessContext { Bypass = true }, access);
    await SeedData.ResetAsync(db, tenant);
}

app.Logger.LogInformation("Sample databases created with provider {Provider}.", DatabaseSetup.Provider(app.Configuration));

app.UseExceptionHandler();
app.UseAuthentication();
app.UseRowAccess();

app.MapGet("/", () => Results.Text(SampleIndex.Text, "text/plain")).ExcludeFromDescription();
app.MapVacationEndpoints();
app.MapEmployeeEndpoints();
app.MapAdminEndpoints();

app.Run();
