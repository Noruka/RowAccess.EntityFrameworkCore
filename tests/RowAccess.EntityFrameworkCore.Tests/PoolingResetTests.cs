using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>A poolable DbContext that never clears its access context itself (the app forgot to).</summary>
public class PrForgetfulDb(DbContextOptions<PrForgetfulDb> options) : DbContext(options), IPoolableAccessDbContext
{
    public IAccessContext? Current { get; private set; }
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public IAccessContext AccessContext => Current!; // null is treated as "no identity"
    public AccessOptions AccessOptions => this.GetAccessOptions();
    public void SetAccessContext(IAccessContext? access) => Current = access;

    protected override void OnModelCreating(ModelBuilder b) => TestDb.Configure(b);
}

public class PoolingResetTests
{
    private static DbContextOptions<PrForgetfulDb> Options(TestEnv env)
    {
        var ob = new DbContextOptionsBuilder<PrForgetfulDb>();
        env.UseDatabase(ob);
        return ob.UseRowAccess(env.Options)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
    }

    private static AccessContext Ctx(TestEnv env, string user)
    {
        var ac = new AccessContext { Subject = new AccessSubject(user), ContextKey = "1" };
        using var loader = env.AsBypass();
        ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
        return ac;
    }

    private static int[] Ids(PrForgetfulDb db) => db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pool_return_clears_the_access_context_even_if_the_app_does_not(bool disposeAsync)
    {
        using var env = new TestEnv();
        var options = Options(env);
        Assert.NotNull(options.FindExtension<RowAccessOptionsExtension>());
        var pool = new PooledDbContextFactory<PrForgetfulDb>(options, poolSize: 1);

        var ana = new AccessDbContextFactory<PrForgetfulDb>(pool, Ctx(env, "ana")).CreateDbContext();
        Assert.Equal(new[] { 1, 2, 3 }, Ids(ana));
        if (disposeAsync) { await ana.DisposeAsync(); } else { ana.Dispose(); }

        using (var carl = new AccessDbContextFactory<PrForgetfulDb>(pool, Ctx(env, "carl")).CreateDbContext())
        {
            Assert.Same(ana, carl);
            Assert.Equal(new[] { 4 }, Ids(carl));
        }

        // Leased without the factory: it does not run as Carl, it has no identity (MissingIdentity = Deny).
        using var raw = pool.CreateDbContext();
        Assert.Same(ana, raw);
        Assert.Null(raw.Current);
        Assert.Empty(Ids(raw));
        raw.Vacations.Add(new Vacation { Id = 40, CompanyId = 1, EmployeeId = 3 });
        Assert.Throws<AccessDeniedException>(() => raw.SaveChanges());
    }

    [Fact]
    public void Pool_return_clears_the_access_context_of_a_lease_that_ran_nothing()
    {
        using var env = new TestEnv();
        var pool = new PooledDbContextFactory<PrForgetfulDb>(Options(env), poolSize: 1);

        var ana = new AccessDbContextFactory<PrForgetfulDb>(pool, Ctx(env, "ana")).CreateDbContext();
        ana.Dispose();

        using var raw = pool.CreateDbContext();
        Assert.Same(ana, raw);
        Assert.Null(raw.Current);
    }

    [Fact]
    public void Non_pooled_context_keeps_its_access_context_on_dispose()
    {
        using var env = new TestEnv();
        var access = Ctx(env, "ana");
        var db = new PrForgetfulDb(Options(env));
        db.SetAccessContext(access);
        Assert.Equal(new[] { 1, 2, 3 }, Ids(db));

        db.Dispose();

        Assert.Same(access, db.Current);
    }

    [Fact]
    public void UseRowAccess_registers_the_extension_once()
    {
        var ob = new DbContextOptionsBuilder<PrForgetfulDb>().UseSqlite("DataSource=:memory:");
        var options = new AccessOptions();
        ob.UseRowAccess(options).UseRowAccess(options);

        Assert.Single(ob.Options.Extensions.OfType<RowAccessOptionsExtension>());
    }
}
