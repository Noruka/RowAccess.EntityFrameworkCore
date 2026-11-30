using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>A poolable DbContext: only DbContextOptions in the constructor; the access context is assigned on lease
/// and cleared when returned to the pool.</summary>
public class PooledTestDb(DbContextOptions<PooledTestDb> options) : DbContext(options), IPoolableAccessDbContext
{
    private IAccessContext? _access;
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public IAccessContext AccessContext => _access!; // null is treated as "no identity"
    public AccessOptions AccessOptions => this.GetAccessOptions();
    public void SetAccessContext(IAccessContext? access) => _access = access;

    protected override void OnModelCreating(ModelBuilder b) => TestDb.Configure(b);

    public override void Dispose() { _access = null; base.Dispose(); }
    public override ValueTask DisposeAsync() { _access = null; return base.DisposeAsync(); }
}

public class PoolingTests
{
    [Fact]
    public void Pooled_instance_gets_the_access_context_of_each_scope_and_never_leaks_the_previous_one()
    {
        using var env = new TestEnv();
        var ob = new DbContextOptionsBuilder<PooledTestDb>();
        env.UseDatabase(ob);
        var options = ob
            .AddInterceptors(new AccessQueryInterceptor(env.Options), new AccessSaveChangesInterceptor(env.Options))
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var pool = new PooledDbContextFactory<PooledTestDb>(options, poolSize: 1);

        AccessContext Ctx(string user) // in a real app: the scoped IAccessContext of the request
        {
            var ac = new AccessContext { Subject = new AccessSubject(user), ContextKey = "1" };
            using var loader = env.AsBypass();
            ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
            return ac;
        }
        int[] Ids(PooledTestDb db) => db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray();

        PooledTestDb first, second;
        using (var ana = new AccessDbContextFactory<PooledTestDb>(pool, Ctx("ana")).CreateDbContext())
        {
            first = ana;
            Assert.Equal(new[] { 1, 2, 3 }, Ids(ana));
        }
        using (var carl = new AccessDbContextFactory<PooledTestDb>(pool, Ctx("carl")).CreateDbContext())
        {
            second = carl;
            Assert.Equal(new[] { 4 }, Ids(carl));
        }
        Assert.Same(first, second); // it is the same pooled instance

        // Someone takes the pooled instance without the factory: it does not inherit Carl and has no identity (Deny).
        using var raw = pool.CreateDbContext();
        Assert.Same(first, raw);
        Assert.Empty(Ids(raw));
        raw.Vacations.Add(new Vacation { Id = 40, CompanyId = 1, EmployeeId = 3 });
        Assert.Throws<AccessDeniedException>(() => raw.SaveChanges());
    }
}
