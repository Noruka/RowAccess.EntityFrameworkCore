using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// The denied columns of a protected root apply to every type of its hierarchy (TPH), and to the interfaces and base types
/// its rows are read as. Each test runs in the explicit and the automatic mode.
/// </summary>
public class HierarchyColumnTests
{
    [Theory, InlineData(false), InlineData(true)]
    public void Denied_columns_of_the_root_apply_to_derived_types(bool automatic)
    {
        using var env = new HcEnv(automatic);
        using var ana = env.As("ana");
        var animals = ana.Set<HcAnimal>().ApplyAccessFilter();

        Assert.Throws<DeniedColumnException>(() => animals.OfType<HcDog>().ToList());
        Assert.Throws<DeniedColumnException>(() => animals.Count(a => ((HcDog)a).Secret == "x"));
        Assert.Throws<DeniedColumnException>(() => animals.Count(a => EF.Property<string>((HcDog)a, nameof(HcAnimal.Secret)) == "x"));
        Assert.Throws<DeniedColumnException>(() => ana.Set<HcDog>().ApplyAccessFilter().Cast<HcAnimal>().ToList());
        Assert.Throws<DeniedColumnException>(() => animals.Cast<IHcSecret>().Count(s => s.Secret == "x"));
        Assert.Throws<DeniedColumnException>(() => CountSecrets(animals.OfType<HcDog>()));
        Assert.Throws<DeniedColumnException>(() => animals.Cast<object>().ToList());
        if (automatic)
        {
            Assert.Throws<DeniedColumnException>(() => ana.Set<HcDog>().Count(d => ((HcAnimal)d).Secret == "x")); // unmarked
            Assert.Throws<DeniedColumnException>(() => ana.Set<HcDog>().Cast<HcAnimal>().ToList());
        }

        Assert.Equal(new[] { "rex" }, animals.OfType<HcDog>().Select(d => d.Name).ToArray());
        Assert.Equal(new string?[] { null }, animals.OfType<HcDog>().Select(d => d.Secret).ToArray()); // defaulted, not read
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Bulk_operations_on_derived_types_cannot_use_denied_columns(bool automatic)
    {
        using var env = new HcEnv(automatic);
        using var ana = env.As("ana");

        Assert.Throws<DeniedColumnException>(() => ana.Set<HcAnimal>().ApplyAccessFilter(AccessAction.Update).OfType<HcDog>()
            .ExecuteUpdate(s => s.SetProperty(d => d.Name, d => d.Secret)));
        Assert.Throws<DeniedColumnException>(() => ana.Set<HcAnimal>().ApplyAccessFilter(AccessAction.Delete).OfType<HcDog>()
            .Where(d => d.Secret == "ana-secret").ExecuteDelete());

        using var bypass = env.Bypass();
        Assert.Equal(new[] { "rex", "bobdog", "anacat" }, bypass.Set<HcAnimal>().ApplyAccessFilter().OrderBy(a => a.Id).Select(a => a.Name).ToArray());
    }

    private static int CountSecrets<T>(IQueryable<T> query)
        where T : IHcSecret
        => query.Count(x => x.Secret == "x");
}

public interface IHcSecret
{
    string Secret { get; }
}

public class HcAnimal : IHcSecret
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Secret { get; set; } = "";
}

public class HcDog : HcAnimal
{
    public string Breed { get; set; } = "";
}

public class HcDb(DbContextOptions<HcDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<HcAnimal>().UseTphMappingStrategy().Property(a => a.Id).ValueGeneratedNever();
        b.Entity<HcDog>();
    }
}

/// <summary>Ana owns dog 1 and animal 3; she cannot read Secret.</summary>
public sealed class HcEnv : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly DbContextOptions<HcDb> _options;
    private readonly InMemoryAccessGrantStore _grants;
    private readonly AccessOptions _accessOptions = new AccessOptions().EntityNames(EntityNameStyle.TypeName).Entity<HcAnimal>();

    public HcEnv(bool automatic)
    {
        _conn.Open();
        var builder = new DbContextOptionsBuilder<HcDb>().UseSqlite(_conn)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        _options = (automatic
            ? builder.UseRowAccess(_accessOptions)
            : builder.AddInterceptors(new AccessQueryInterceptor(_accessOptions), new AccessSaveChangesInterceptor(_accessOptions))).Options;

        _grants = new InMemoryAccessGrantStore(
            from action in new[] { "read", "update", "delete" }
            select AccessGrant.Create("u:ana", null, $"{nameof(HcAnimal)}.{action}", nameof(HcAnimal),
                AccessRule.ForValues(nameof(HcAnimal.OwnerId), new[] { "ana" }, nameof(HcAnimal.Secret))));

        using var seed = Bypass();
        seed.Database.EnsureCreated();
        seed.AddRange(
            new HcDog { Id = 1, OwnerId = "ana", Name = "rex", Secret = "ana-secret" },
            new HcDog { Id = 2, OwnerId = "bob", Name = "bobdog", Secret = "bob-secret" },
            new HcAnimal { Id = 3, OwnerId = "ana", Name = "anacat", Secret = "cat-secret" });
        seed.SaveChanges();
    }

    public HcDb Bypass() => new(_options, new AccessContext { Bypass = true }, _accessOptions);

    public HcDb As(string user)
    {
        var access = new AccessContext { Subject = new AccessSubject(user) };
        access.LoadGrantsAsync(_grants).GetAwaiter().GetResult();
        return new HcDb(_options, access, _accessOptions);
    }

    public void Dispose() => _conn.Dispose();
}
