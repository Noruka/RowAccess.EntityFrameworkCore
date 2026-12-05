using System.Text.Json;
using Json.Schema;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

public class IhAnimal
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
}

public class IhDog : IhAnimal
{
    public string Breed { get; set; } = "";
}

/// <summary>Root entity <see cref="IhAnimal"/> with a derived <see cref="IhDog"/>, mapped with the strategy of each subclass.</summary>
public abstract class IhDb(DbContextOptions options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected abstract void Map(EntityTypeBuilder<IhAnimal> animal);

    protected override void OnModelCreating(ModelBuilder b)
    {
        Map(b.Entity<IhAnimal>());
        b.Entity<IhAnimal>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<IhDog>();
        b.ApplyRowAccess();
    }
}

public sealed class IhTphDb(DbContextOptions o, IAccessContext a, AccessOptions ao) : IhDb(o, a, ao)
{
    protected override void Map(EntityTypeBuilder<IhAnimal> animal) => animal.UseTphMappingStrategy();
}

public sealed class IhTptDb(DbContextOptions o, IAccessContext a, AccessOptions ao) : IhDb(o, a, ao)
{
    protected override void Map(EntityTypeBuilder<IhAnimal> animal) => animal.UseTptMappingStrategy();
}

public sealed class IhTpcDb(DbContextOptions o, IAccessContext a, AccessOptions ao) : IhDb(o, a, ao)
{
    protected override void Map(EntityTypeBuilder<IhAnimal> animal) => animal.UseTpcMappingStrategy();
}

public enum IhColor { Red, Green }

/// <summary>
/// Derived entity types (TPH, TPT, TPC) use the rules of their protected root for reads, bulk operations and writes; rule
/// JSON fails closed; context key errors do not leak the key.
/// </summary>
public sealed class InheritanceAndRuleJsonTests : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public InheritanceAndRuleJsonTests() => _conn.Open();

    public void Dispose() => _conn.Dispose();

    public static TheoryData<string, bool> Modes() => new()
    {
        { "tph", false }, { "tph", true },
        { "tpt", false }, { "tpt", true },
        { "tpc", false }, { "tpc", true },
    };

    private sealed class Env(Func<IAccessContext, IhDb> create, AccessOptions options, bool automatic)
    {
        public AccessOptions Options => options;

        public IhDb Bypass() => create(new AccessContext { Bypass = true });

        public IhDb As(string user)
        {
            var access = new AccessContext { Subject = new AccessSubject(user) };
            using (var loader = Bypass())
            {
                access.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
            }

            return create(access);
        }

        /// <summary>The set for an action: filtered automatically, or explicitly with ApplyAccessFilter(action).</summary>
        public IQueryable<T> Set<T>(IhDb db, AccessAction action = AccessAction.Read)
            where T : class
            => automatic ? db.Set<T>() : db.Set<T>().ApplyAccessFilter(action);
    }

    private Env Create(string strategy, bool automatic, AccessOptions? options = null)
    {
        options ??= new AccessOptions().Entity<IhAnimal>();
        var builder = new DbContextOptionsBuilder().UseSqlite(_conn)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (automatic)
        {
            builder.UseRowAccess(options);
        }
        else
        {
            builder.AddInterceptors(new AccessQueryInterceptor(options), new AccessSaveChangesInterceptor(options));
        }

        var dbo = builder.Options;
        Func<IAccessContext, IhDb> create = strategy switch
        {
            "tph" => a => new IhTphDb(dbo, a, options),
            "tpt" => a => new IhTptDb(dbo, a, options),
            _ => a => new IhTpcDb(dbo, a, options),
        };
        var env = new Env(create, options, automatic);

        using var seed = env.Bypass();
        seed.Database.EnsureCreated();
        seed.AddRange(
            new IhDog { Id = 1, OwnerId = "ana", Name = "rex" },
            new IhDog { Id = 2, OwnerId = "bob", Name = "bobdog" },
            new IhAnimal { Id = 3, OwnerId = "bob", Name = "bobcat" },
            new IhAnimal { Id = 4, OwnerId = "ana", Name = "anacat" });
        foreach (var action in new[] { "read", "create", "update", "delete" })
        {
            // Grants use the root's entity name: derived types inherit it.
            seed.Add(AccessGrant.Create("u:ana", null, $"ihanimal.{action}", "ihanimal", AccessRule.ForValues("OwnerId", new[] { "ana" })));
        }

        seed.SaveChanges();
        return env;
    }

    private static int[] Ids<T>(IQueryable<T> query)
        where T : IhAnimal
        => query.OrderBy(a => a.Id).Select(a => a.Id).ToArray();

    private static IhAnimal? Stored(Env env, int id)
    {
        using var db = env.Bypass();
        return env.Set<IhAnimal>(db).AsNoTracking().SingleOrDefault(a => a.Id == id);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Derived_set_reads_use_the_root_rules(string strategy, bool automatic)
    {
        var env = Create(strategy, automatic);
        using var ana = env.As("ana");

        Assert.Equal(new[] { 1 }, Ids(env.Set<IhDog>(ana)));
        Assert.Equal(new[] { 1, 4 }, Ids(env.Set<IhAnimal>(ana)));
        Assert.Equal(new[] { 1 }, Ids(env.Set<IhAnimal>(ana).OfType<IhDog>()));
        Assert.Equal("ihanimal", env.Options.EntityName<IhDog>());
        if (!automatic)
        {
            Assert.Throws<UnguardedQueryException>(() => ana.Set<IhDog>().ToList());
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Bulk_operations_on_the_derived_set_only_reach_allowed_rows(string strategy, bool automatic)
    {
        var env = Create(strategy, automatic);
        using (var ana = env.As("ana"))
        {
            Assert.Equal(1, env.Set<IhDog>(ana, AccessAction.Update).ExecuteUpdate(s => s.SetProperty(d => d.Breed, "pwned")));
        }

        using (var db = env.Bypass())
        {
            Assert.Equal(new[] { "", "pwned" }, env.Set<IhDog>(db).OrderByDescending(d => d.Id).Select(d => d.Breed).ToArray());
        }

        using (var ana = env.As("ana"))
        {
            if (strategy == "tpt")
            {
                // EF Core cannot delete across the TPT tables; it must fail rather than delete another subject's rows.
                var ex = Assert.Throws<InvalidOperationException>(() => env.Set<IhDog>(ana, AccessAction.Delete).ExecuteDelete());
                Assert.Contains("TPT", ex.Message);
            }
            else
            {
                Assert.Equal(1, env.Set<IhDog>(ana, AccessAction.Delete).ExecuteDelete());
                Assert.Null(Stored(env, 1));
            }
        }

        Assert.Equal("bobdog", Stored(env, 2)?.Name);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Writes_of_derived_entities_use_the_root_rules(string strategy, bool automatic)
    {
        var env = Create(strategy, automatic);
        using (var ana = env.As("ana"))
        {
            var bobs = new IhDog { Id = 2, OwnerId = "bob", Name = "bobdog" };
            ana.Attach(bobs);
            bobs.Name = "pwned";
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using (var ana = env.As("ana"))
        {
            ana.Remove(new IhDog { Id = 2, OwnerId = "bob" });
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using (var ana = env.As("ana"))
        {
            ana.Add(new IhDog { Id = 10, OwnerId = "bob" });
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using (var ana = env.As("ana"))
        {
            var own = new IhDog { Id = 1, OwnerId = "ana", Name = "rex" };
            ana.Attach(own);
            own.Name = "rex2";
            ana.Add(new IhDog { Id = 11, OwnerId = "ana" });
            ana.SaveChanges();
        }

        Assert.Equal("bobdog", Stored(env, 2)?.Name);
        Assert.Null(Stored(env, 10));
        Assert.Equal("rex2", Stored(env, 1)?.Name);
        Assert.NotNull(Stored(env, 11));

        using (var ana = env.As("ana"))
        {
            ana.Remove(new IhDog { Id = 11, OwnerId = "ana" });
            ana.SaveChanges();
        }

        Assert.Null(Stored(env, 11));
    }

    [Fact]
    public void A_derived_type_registered_without_its_root_is_rejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Create("tph", automatic: true, new AccessOptions().Entity<IhDog>()));
        Assert.Contains("IhDog derives from IhAnimal, which is not protected", ex.Message);
        Assert.Contains("Protect IhAnimal", ex.Message);
    }

    [Fact]
    public void A_derived_type_registered_with_its_root_is_rejected()
    {
        // Its own rules would not apply to its rows read or written through the root set (OfType, ExecuteUpdate on the root).
        var ex = Assert.Throws<InvalidOperationException>(
            () => Create("tph", automatic: true, new AccessOptions().Entity<IhAnimal>().Entity<IhDog>()));
        Assert.Contains("IhDog derives from protected IhAnimal", ex.Message);
    }

    [Fact]
    public void Registrations_after_the_model_was_applied_are_applied_and_validated_again()
    {
        var options = new AccessOptions();
        var env = Create("tph", automatic: true, options);
        using var db = env.Bypass();
        Assert.Throws<InvalidOperationException>(() => options.EntityName<IhDog>());

        options.Entity<IhAnimal>();
        options.ApplyModel(db.Model);
        Assert.Equal("ihanimal", options.EntityName<IhDog>());

        options.Scope<IhAnimal>("owner", "Nope", nameof(IhAnimal.Id));
        var ex = Assert.Throws<InvalidOperationException>(() => options.ApplyModel(db.Model));
        Assert.Contains("IhAnimal.Nope does not exist", ex.Message);
    }

    [Theory]
    [InlineData("""{"scope":"department"}""")]                                        // no kind: it must not mean All
    [InlineData("""{"kind":"All","deniedColums":["Secret"]}""")]                      // misspelled member
    [InlineData("""{"$schema":"x","kind":"All"}""")]                                  // the schema allows no extra members
    [InlineData("""{"kind":"Fields","conditions":[{"property":"Id","values":[1]}]}""")] // condition without op
    [InlineData("""{"kind":"Fields","conditions":[{"op":"Eq","values":[1]}]}""")]       // condition without property
    [InlineData("""{"kind":"Fields","conditions":[{"property":"Id","op":"Eq","values":[1],"x":1}]}""")]
    public void Rule_json_that_the_schema_rejects_does_not_parse(string json)
    {
        Assert.ThrowsAny<JsonException>(() => AccessRule.Parse(json));
        Assert.False(Schema().Evaluate(JsonDocument.Parse(json).RootElement).IsValid);
    }

    [Fact]
    public void Rule_json_round_trips_unchanged()
    {
        string[] json =
        [
            """{"version":1,"kind":"Scope","scope":"department","deniedColumns":["Reason"]}""",
            """{"version":1,"kind":"Fields","conditions":[{"property":"Amount","op":"Between","values":[0,1000]}],"deniedColumns":[]}""",
        ];
        Assert.Equal(json[0], AccessRule.ForScope("department", "Reason").ToJson());
        Assert.Equal(json[1], AccessRule.ForFields(FieldCondition.Of("Amount", FieldOperator.Between, 0, 1000)).ToJson());
        foreach (var j in json)
        {
            Assert.Equal(j, AccessRule.Parse(j).ToJson());
        }

        Assert.Equal(RuleKind.All, AccessRule.Parse("""{"Kind":"All"}""").Kind);
    }

    [Theory]
    [InlineData("secret-key", typeof(int), "Int32")]
    [InlineData("secret-key", typeof(int?), "Int32")]
    [InlineData("99999999999", typeof(int), "Int32")]
    [InlineData("secret-key", typeof(Guid), "Guid")]
    [InlineData("secret-key", typeof(IhColor), "IhColor")]
    public void Context_key_errors_do_not_include_the_key(string key, Type target, string typeName)
    {
        var ex = Assert.Throws<AccessControlException>(() => ContextKeyConverter.Convert(key, target));
        Assert.Equal($"A context key is not a valid {typeName}.", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public void Context_keys_convert_to_the_property_type()
    {
        var guid = Guid.NewGuid();
        Assert.Equal(42, ContextKeyConverter.Convert("42", typeof(int)));
        Assert.Equal(42, ContextKeyConverter.Convert("42", typeof(int?)));
        Assert.Equal(guid, ContextKeyConverter.Convert(guid.ToString(), typeof(Guid)));
        Assert.Equal(IhColor.Green, ContextKeyConverter.Convert("Green", typeof(IhColor)));
        Assert.Equal("abc", ContextKeyConverter.Convert("abc", typeof(string)));
        Assert.Throws<AccessControlException>(() => ContextKeyConverter.Convert("1", typeof(IhAnimal)));
    }

    // Built once with its own registry: the schema $id may only be registered once per registry.
    private static readonly Lazy<JsonSchema> RuleSchema = new(() => JsonSchema.FromText(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "access-rule.schema.json")),
        new BuildOptions { SchemaRegistry = new SchemaRegistry() }));

    private static JsonSchema Schema() => RuleSchema.Value;
}
