using Microsoft.EntityFrameworkCore;

namespace RowAccess.Sample.Api.Infrastructure;

/// <summary>
/// The sample has two tenants, each with its own database, selected with the <c>X-Tenant</c> header (default
/// <c>main</c>). They exist to show the partitioned grant cache: the same subject key has different grants in each.
/// </summary>
public static class Tenants
{
    public const string Header = "X-Tenant";
    public const string Main = "main";
    public const string Branch = "branch";

    public static IReadOnlyList<string> All { get; } = [Main, Branch];
}

/// <summary>Resolves the tenant of the current request.</summary>
public sealed class TenantAccessor(IHttpContextAccessor http)
{
    public string Tenant
    {
        get
        {
            var value = http.HttpContext?.Request.Headers[Tenants.Header].ToString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return Tenants.Main;
            }

            var tenant = value.Trim().ToLowerInvariant();
            return Tenants.All.Contains(tenant)
                ? tenant
                : throw new BadHttpRequestException($"Unknown tenant '{value}'. Use one of: {string.Join(", ", Tenants.All)}.");
        }
    }
}

/// <summary>Configures the database provider from <c>Database:Provider</c> (<c>Sqlite</c> or <c>SqlServer</c>).</summary>
public static class DatabaseSetup
{
    public static string Provider(IConfiguration configuration)
        => configuration["Database:Provider"] ?? "Sqlite";

    public static TBuilder UseTenantDatabase<TBuilder>(this TBuilder builder, IConfiguration configuration, string tenant)
        where TBuilder : DbContextOptionsBuilder
    {
        var provider = Provider(configuration);
        var connectionString = (configuration.GetConnectionString(provider)
            ?? throw new InvalidOperationException($"Missing connection string '{provider}'."))
            .Replace("{tenant}", tenant, StringComparison.Ordinal);

        switch (provider.ToLowerInvariant())
        {
            case "sqlite":
                builder.UseSqlite(connectionString);
                break;
            case "sqlserver":
                builder.UseSqlServer(connectionString);
                break;
            default:
                throw new InvalidOperationException($"Unsupported provider '{provider}'. Use Sqlite or SqlServer.");
        }

        return builder;
    }
}
