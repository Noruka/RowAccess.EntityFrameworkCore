using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Tests;

public class HdParent { public int Id { get; set; } }

public class HdChild
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public int? Level { get; set; }
    public string? Label { get; set; }
}

/// <summary>Its primary key is a shadow property.</summary>
public class HdShadow { public string Label { get; set; } = ""; }

public class HdBinary
{
    public byte[] Id { get; set; } = [];
    public string Label { get; set; } = "";
}

public sealed class HdDb(DbContextOptions<HdDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.ApplyRowAccess();
        b.Entity<HdParent>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<HdChild>(c =>
        {
            c.Property(x => x.Id).ValueGeneratedNever();
            c.HasOne<HdParent>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HdShadow>().Property<int>("Id").ValueGeneratedNever();
        b.Entity<HdShadow>().HasKey("Id");
        b.Entity<HdBinary>().Property(x => x.Id).ValueGeneratedNever();

        // As in databases whose default collation ignores case (SQL Server, MySQL).
        b.Entity<AccessGrant>().Property(g => g.SubjectKey).UseCollation("NOCASE");
        b.Entity<AccessGrant>().Property(g => g.ContextKey).UseCollation("NOCASE");
    }
}

/// <summary>A second DbContext over the same table, with no RowAccess code.</summary>
public sealed class HdPlainDb(DbContextOptions<HdPlainDb> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) => b.Entity<HdChild>();
}

/// <summary>Edge cases that failed open, or failed with a misleading error.</summary>
public sealed class HardeningTests : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly AccessOptions _options = new AccessOptions()
        .Entity<HdChild>("child", _ => { })
        .Entity<HdShadow>("shadow", _ => { })
        .Entity<HdBinary>("binary", _ => { });

    public HardeningTests()
    {
        _conn.Open();
        using var db = Open(new AccessContext { Bypass = true });
        db.Database.EnsureCreated();
        db.AddRange(new HdParent { Id = 1 }, new HdParent { Id = 2 });
        db.AddRange(
            new HdChild { Id = 1, ParentId = 1, Level = null, Label = null },
            new HdChild { Id = 2, ParentId = 2, Level = 1, Label = "a" });
        foreach (var (id, label) in new[] { (1, "mine"), (2, "other") })
        {
            var shadow = new HdShadow { Label = label };
            db.Entry(shadow).Property("Id").CurrentValue = id;
            db.Add(shadow);
        }

        db.AddRange(new HdBinary { Id = [1], Label = "mine" }, new HdBinary { Id = [2], Label = "other" });
        db.SaveChanges();
    }

    public void Dispose() => _conn.Dispose();

    private HdDb Open(IAccessContext access)
        => new(new DbContextOptionsBuilder<HdDb>().UseSqlite(_conn).UseRowAccess(_options)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options, access, _options);

    private HdDb As(params (string Permission, AccessRule Rule)[] grants)
    {
        var access = new AccessContext { Subject = new AccessSubject("ana") };
        access.SetGrants(grants.Select(g => AccessGrant.Create("u:ana", null, g.Permission, g.Permission.Split('.')[0], g.Rule)));
        return Open(access);
    }

    [Theory]
    [InlineData(FieldOperator.Lt)]
    [InlineData(FieldOperator.Le)]
    [InlineData(FieldOperator.Gt)]
    [InlineData(FieldOperator.Ge)]
    public void Cascade_to_a_row_whose_rule_compares_a_null_is_denied(FieldOperator op)
    {
        // Neither "Level < 5" nor its negation is true in SQL when Level is null.
        foreach (var condition in new[] { FieldCondition.Of("Level", op, op is FieldOperator.Lt or FieldOperator.Le ? 5 : 0), FieldCondition.Of("Label", op, op is FieldOperator.Lt or FieldOperator.Le ? "z" : "") })
        {
            using var db = As(("child.delete", AccessRule.ForFields(condition)));
            db.Remove(db.Set<HdParent>().Single(p => p.Id == 1));
            Assert.Throws<AccessDeniedException>(() => db.SaveChanges());
        }

        using var allowed = As(("child.delete", AccessRule.ForFields(FieldCondition.Of("Level", FieldOperator.Lt, 5))));
        allowed.Remove(allowed.Set<HdParent>().Single(p => p.Id == 2));
        Assert.Equal(1, allowed.SaveChanges());
    }

    [Theory]
    [InlineData(FieldOperator.Lt)]
    [InlineData(FieldOperator.Le)]
    public void A_null_string_does_not_satisfy_a_range_rule_on_write(FieldOperator op)
    {
        using var db = As(("child.create", AccessRule.ForFields(FieldCondition.Of("Label", op, "m"))));
        db.Add(new HdChild { Id = 10, ParentId = 1, Label = null });
        Assert.Throws<AccessDeniedException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();
        db.Add(new HdChild { Id = 11, ParentId = 1, Label = "b" });
        Assert.Equal(1, db.SaveChanges());
    }

    [Fact]
    public void Rows_with_a_shadow_primary_key_can_be_updated()
    {
        var mine = AccessRule.ForValues("Label", ["mine", "changed"]);
        using var db = As(("shadow.read", AccessRule.All()), ("shadow.update", mine));
        db.Set<HdShadow>().Single(s => s.Label == "mine").Label = "changed";
        Assert.Equal(1, db.SaveChanges());
        db.Set<HdShadow>().Single(s => s.Label == "other").Label = "changed";
        Assert.Throws<AccessDeniedException>(() => db.SaveChanges());
    }

    [Fact]
    public void Rows_with_a_binary_primary_key_can_be_updated()
    {
        var mine = AccessRule.ForValues("Label", ["mine", "changed"]);
        using var db = As(("binary.read", AccessRule.All()), ("binary.update", mine));
        db.Set<HdBinary>().Single(s => s.Label == "mine").Label = "changed";
        Assert.Equal(1, db.SaveChanges());
        db.Set<HdBinary>().Single(s => s.Label == "other").Label = "changed";
        Assert.Throws<AccessDeniedException>(() => db.SaveChanges());
    }

    [Fact]
    public async Task Grants_are_matched_ordinally_whatever_the_collation_of_the_grant_table()
    {
        using var db = Open(new AccessContext { Bypass = true });
        var admin = new EfAccessGrantAdmin(db);
        var upper = await admin.GrantAsync(new AccessGrantKey("u:Ana", "A", "child.read", "child"), AccessRule.All());
        var store = new EfAccessGrantStore(db);
        Assert.Empty(await store.LoadAsync(["u:ana"], ["A"]));
        Assert.Empty(await store.LoadAsync(["u:Ana"], ["a"]));
        Assert.Single(await store.LoadAsync(["u:Ana"], ["A"]));

        var lower = await admin.GrantAsync(new AccessGrantKey("u:ana", "A", "child.read", "child"), AccessRule.All());
        Assert.NotEqual(upper.Id, lower.Id);
        Assert.Equal(1, await admin.RevokeAllAsync("u:ana"));
        Assert.Single(await store.LoadAsync(["u:Ana"], ["A"]));
    }

    [Fact]
    public void A_subject_that_differs_only_in_case_gets_no_grants_on_any_provider()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        using var other = env.As("ANA", "1");
        Assert.NotEmpty(ana.AccessContext.Grants);
        Assert.Empty(other.AccessContext.Grants);
    }

    [Fact]
    public void Automatic_mode_throws_the_documented_exception_without_identity()
    {
        _options.MissingIdentity = MissingIdentityBehavior.Throw;
        using var db = Open(new AccessContext());
        Assert.Throws<AccessContextMissingException>(() => db.Set<HdChild>().ToList());
    }

    [Fact]
    public void A_rule_of_an_unsupported_version_is_rejected()
    {
        var grant = new AccessGrant { SubjectKey = "u:ana", Permission = "child.read", Entity = "child", RuleJson = """{"version":2,"kind":"All"}""" };
        var access = new AccessContext { Subject = new AccessSubject("ana") };
        access.SetGrants([grant]);
        using var db = Open(access);
        Assert.Throws<InvalidOperationException>(() => db.Set<HdChild>().ToList());
    }

    [Theory]
    [InlineData("""{"kind":"Values","property":"Id"}""")]
    [InlineData("""{"kind":"Fields","conditions":[{"property":"Id","op":"Eq"}]}""")]
    [InlineData("""{"kind":"Scope"}""")]
    public void A_malformed_stored_rule_fails_with_a_clear_error(string json)
    {
        var access = new AccessContext { Subject = new AccessSubject("ana") };
        access.SetGrants([new AccessGrant { SubjectKey = "u:ana", Permission = "child.read", Entity = "child", RuleJson = json }]);
        using var db = Open(access);
        Assert.Throws<InvalidOperationException>(() => db.Set<HdChild>().ToList());
    }

    private sealed class FailingStore : IAccessGrantStore
    {
        public Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> s, IReadOnlyList<string> c, CancellationToken ct = default)
            => throw new TimeoutException();
    }

    [Fact]
    public async Task A_failed_load_does_not_keep_the_grants_of_the_previous_subject()
    {
        var access = new AccessContext { Subject = new AccessSubject("ana") };
        access.SetGrants([AccessGrant.Create("u:ana", null, "child.read", "child", AccessRule.All())]);
        access.Subject = new AccessSubject("bea");
        await Assert.ThrowsAsync<TimeoutException>(() => access.LoadGrantsAsync(new FailingStore()));
        Assert.Empty(access.Grants);
    }

    [Fact]
    public void Registering_RowAccess_twice_is_rejected()
    {
        var services = new ServiceCollection();
        services.AddRowAccess<SetupDb>(o => o.BindContextByConvention("CompanyId"));
        Assert.Throws<InvalidOperationException>(() => services.AddRowAccess<HdDb>());
    }

    [Fact]
    public void One_registration_protects_several_DbContexts()
    {
        var services = new ServiceCollection();
        services.AddDbContext<SetupDb>(o => Sqlite(o));
        services.AddRowAccess<SetupDb>(o => o.BindContextByConvention("CompanyId").Entity<HdChild>("child", _ => { }));
        services.AddDbContext<HdPlainDb>((sp, o) => Sqlite(o).UseRowAccess(sp));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HdPlainDb>();
        var access = scope.ServiceProvider.GetRequiredService<AccessContext>();
        Assert.Empty(db.Set<HdChild>().ToList());
        access.Subject = new AccessSubject("ana");
        access.SetGrants([AccessGrant.Create("u:ana", null, "child.read", "child", AccessRule.ForValues("Id", [2]))]);
        Assert.Equal(2, Assert.Single(db.Set<HdChild>().ToList()).Id);
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SetupDb>().Model);

        DbContextOptionsBuilder Sqlite(DbContextOptionsBuilder o)
            => o.UseSqlite(_conn).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }

    private sealed class CountingStore : IAccessGrantStore
    {
        public int Loads;

        public Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> s, IReadOnlyList<string> c, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Loads);
            return Task.FromResult<IReadOnlyList<AccessGrant>>([]);
        }
    }

    private sealed class CancellingAdmin(CancellationTokenSource source) : IAccessGrantAdmin
    {
        public Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RevokeAsync(int grantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RevokeAsync(AccessGrantKey key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AccessGrant>> ReplaceAsync(AccessGrantKey key, IEnumerable<AccessRule> rules, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(string subjectKey, CancellationToken ct = default)
        {
            source.Cancel(); // The client disconnects right after the change is committed.
            return Task.FromResult(1);
        }
    }

    private static (CachedAccessGrantStore Cached, CountingStore Inner, HybridCache Cache) Cached()
    {
        var cache = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();
        var inner = new CountingStore();
        return (new CachedAccessGrantStore(inner, cache, new HybridCacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) }), inner, cache);
    }

    [Fact]
    public async Task A_committed_change_invalidates_the_cache_even_if_the_request_is_cancelled()
    {
        var (cached, inner, cache) = Cached();
        await cached.LoadAsync(["u:ana"], []);
        using var source = new CancellationTokenSource();
        await new CacheInvalidatingGrantAdmin(new CancellingAdmin(source), cache).RevokeAllAsync("u:ana", source.Token);
        await cached.LoadAsync(["u:ana"], []);
        Assert.Equal(2, inner.Loads);
    }

    [Fact]
    public async Task Subjects_with_many_roles_are_cached()
    {
        var (cached, inner, _) = Cached();
        string[] keys = ["u:ana", .. Enumerable.Range(0, 200).Select(i => $"r:role-{i}")];
        await cached.LoadAsync(keys, ["1"]);
        await cached.LoadAsync(keys, ["1"]);
        Assert.Equal(1, inner.Loads);
        await cached.LoadAsync(keys, ["2"]);
        Assert.Equal(2, inner.Loads);
    }

    /// <summary>Generic, so that the tests that scan this assembly skip it.</summary>
    private sealed class ThrowingConfiguration<T> : IEntityAccessConfiguration<HdChild>
    {
        public void Configure(EntityAccessBuilder<HdChild> builder) => throw new FormatException("from the application");
    }

    private sealed class SingleTypeAssembly(Type type) : Assembly
    {
        public override Type[] GetTypes() => [type];
    }

    [Fact]
    public void An_error_in_a_configuration_class_is_not_wrapped()
        => Assert.Throws<FormatException>(
            () => new AccessOptions().ApplyConfigurationsFromAssembly(new SingleTypeAssembly(typeof(ThrowingConfiguration<int>))));
}
