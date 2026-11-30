using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>How the DbContext is configured.</summary>
public enum Mode
{
    /// <summary>EF Core without RowAccess.</summary>
    Plain,

    /// <summary>RowAccess interceptors; queries call ApplyAccessFilter().</summary>
    Explicit,

    /// <summary>UseRowAccess(): every query is filtered automatically.</summary>
    Automatic,
}

/// <summary>
/// One seeded database per provider. Providers: sqlite (in memory), sqlserver and postgres, with the connection strings of
/// ROWACCESS_SQLSERVER and ROWACCESS_PG (defaults match the Docker containers in docs/performance.md).
/// </summary>
public sealed class BenchEnvironment : IDisposable
{
    public const string Permission = "items.read";
    public const string UpdatePermission = "items.update";
    public const string CreatePermission = "items.create";
    public const int ItemCount = 20_000;
    public const int Owners = 2_000;
    public const int Groups = 200;
    public const int Users = 1_000;
    public const int Tenant = 1;
    public const int Codes = 1_000;
    public const int CodesPerUser = 100;

    private static readonly string SqlServer = Environment.GetEnvironmentVariable("ROWACCESS_SQLSERVER")
        ?? "Server=localhost;User Id=sa;Password=Pass@word1;TrustServerCertificate=true;Database=rowaccess_bench";

    private static readonly string Postgres = Environment.GetEnvironmentVariable("ROWACCESS_PG")
        ?? "Host=localhost;Username=postgres;Password=pg;Database=rowaccess_bench";

    private readonly SqliteConnection? _sqlite;
    private readonly Dictionary<Mode, DbContextOptions<BenchDb>> _options = [];

    public BenchEnvironment(string provider)
    {
        Provider = provider;
        if (provider == "sqlite")
        {
            _sqlite = new SqliteConnection("DataSource=:memory:");
            _sqlite.Open();
        }

        Access = new AccessOptions()
            .Scope<Member>("group", nameof(Member.UserId), nameof(Member.GroupId), nameof(Member.TenantId))
            .Scope<CodeMember>("code", nameof(CodeMember.UserId), nameof(CodeMember.Code), nameof(CodeMember.TenantId))
            .Entity<Item>("item", e => e.Read(Permission).Update(UpdatePermission).Create(CreatePermission)
                .BindContext(i => i.TenantId)
                .Scope("group", i => i.GroupId)
                .Scope("code", i => i.Code));

        using var db = Create(Mode.Plain, Bypass());
        if (db.Database.EnsureCreated() || !db.Items.Any())
        {
            Seed(db);
        }
    }

    public string Provider { get; }

    public AccessOptions Access { get; }

    public static AccessContext Bypass() => new() { Bypass = true };

    public static string User(int u) => "u" + u;

    /// <summary>The text codes of a user (for the scope compared on a string).</summary>
    public static string[] CodesOf(int u) => Enumerable.Range(0, CodesPerUser).Select(k => "C" + (u * 7 + k * 41) % Codes).ToArray();

    /// <summary>The ten owners a user may read with a Values rule. Different users get different values with the same shape.</summary>
    public static int[] OwnersOf(int u) => Enumerable.Range(0, 10).Select(k => (u * 13 + k * 197) % Owners + 1).ToArray();

    public static AccessGrant Grant(int u, AccessRule rule, string permission = Permission)
        => AccessGrant.Create("u:" + User(u), Tenant.ToString(), permission, "item", rule);

    public static AccessContext As(int u, IEnumerable<AccessGrant> grants)
    {
        var access = new AccessContext { Subject = new AccessSubject(User(u)), ContextKey = Tenant.ToString() };
        access.SetGrants(grants);
        return access;
    }

    public BenchDb Create(Mode mode, IAccessContext access)
    {
        if (!_options.TryGetValue(mode, out var options))
        {
            options = _options[mode] = Configure(mode, new DbContextOptionsBuilder<BenchDb>()).Options;
        }

        return new BenchDb(options, access, Access);
    }

    /// <summary>Applies the provider and the RowAccess mode to a builder.</summary>
    public DbContextOptionsBuilder<BenchDb> Configure(Mode mode, DbContextOptionsBuilder<BenchDb> builder)
    {
        _ = Provider switch
        {
            "sqlserver" => builder.UseSqlServer(SqlServer),
            "postgres" => builder.UseNpgsql(Postgres),
            _ => builder.UseSqlite(_sqlite!),
        };
        return mode switch
        {
            Mode.Explicit => builder.AddInterceptors(new AccessQueryInterceptor(Access), new AccessSaveChangesInterceptor(Access)),
            Mode.Automatic => builder.UseRowAccess(Access),
            _ => builder,
        };
    }

    private static void Seed(BenchDb db)
    {
        var rnd = new Random(42);
        foreach (var chunk in Enumerable.Range(1, ItemCount).Chunk(5_000))
        {
            db.Items.AddRange(chunk.Select(i => new Item
            {
                Id = i,
                TenantId = i % 2 + 1,
                OwnerId = rnd.Next(1, Owners + 1),
                GroupId = rnd.Next(1, Groups + 1),
                Amount = rnd.Next(0, 1000),
            }));
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        // Every user belongs to five groups of the tenant.
        db.Members.AddRange(Enumerable.Range(0, Users).SelectMany(u => Enumerable.Range(0, 5).Select(k => new Member
        {
            Id = u * 5 + k + 1,
            UserId = User(u),
            GroupId = (u * 7 + k * 41) % Groups + 1,
            TenantId = Tenant,
        })));
        db.SaveChanges();

        // Every user has a hundred text codes of the tenant (only the first ten users, to keep the seed small).
        db.CodeMembers.AddRange(Enumerable.Range(0, 10).SelectMany(u => CodesOf(u).Distinct().Select((c, k) => new CodeMember
        {
            Id = u * CodesPerUser + k + 1,
            UserId = User(u),
            Code = c,
            TenantId = Tenant,
        })));
        db.SaveChanges();
    }

    public void Dispose() => _sqlite?.Dispose();
}
