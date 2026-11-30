using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>DbContext apto para pooling: solo DbContextOptions en el constructor; el contexto de acceso se asigna al prestar
/// y se limpia al devolver al pool.</summary>
public class PooledTestDb(DbContextOptions<PooledTestDb> options) : DbContext(options), IPoolableAccessDbContext
{
    private IAccessContext? _access;
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public IAccessContext AccessContext => _access!; // null → la librería lo trata como "sin identidad"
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

        AccessContext Ctx(string user) // en una app real: el IAccessContext scoped de la petición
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
        Assert.Same(first, second); // es la misma instancia del pool

        // Alguien toma la instancia del pool sin pasar por la fábrica: no hereda a Carl, queda "sin identidad" (Deny).
        using var raw = pool.CreateDbContext();
        Assert.Same(first, raw);
        Assert.Empty(Ids(raw));
        raw.Vacations.Add(new Vacation { Id = 40, CompanyId = 1, EmployeeId = 3 });
        Assert.Throws<AccessDeniedException>(() => raw.SaveChanges());
    }
}
