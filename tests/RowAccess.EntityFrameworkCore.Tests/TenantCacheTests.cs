using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>BD por tenant + caché de grants compartida: la partición (tenant) separa claves y etiquetas.</summary>
public class TenantCacheTests
{
    private sealed class Tenant { public string? Id; public IAccessGrantStore Store = null!; }

    private sealed class Counting(IAccessGrantStore inner) : IAccessGrantStore
    {
        public int Loads;
        public Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> s, IReadOnlyList<string> c, CancellationToken ct = default)
        { Interlocked.Increment(ref Loads); return inner.LoadAsync(s, c, ct); }
    }

    private sealed class NoOpAdmin : IAccessGrantAdmin
    {
        public Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken ct = default)
            => Task.FromResult(AccessGrant.Create(key.SubjectKey, key.ContextKey, key.Permission, key.Entity, rule));
        public Task<bool> RevokeAsync(int grantId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<int> RevokeAsync(AccessGrantKey key, CancellationToken ct = default) => Task.FromResult(1);
        public Task<int> RevokeAllAsync(string subjectKey, CancellationToken ct = default) => Task.FromResult(1);
        public Task<IReadOnlyList<AccessGrant>> ReplaceAsync(AccessGrantKey key, IEnumerable<AccessRule> rules, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccessGrant>>([]);
    }

    // Mismo sujeto "u:ana" en dos tenants con grants distintos.
    private static readonly Counting StoreA = new(new InMemoryAccessGrantStore([
        AccessGrant.Create("u:ana", "1", "vacations.read", nameof(Vacation), AccessRule.All())]));
    private static readonly Counting StoreB = new(new InMemoryAccessGrantStore([
        AccessGrant.Create("u:ana", "1", "vacations.read", nameof(Vacation), AccessRule.ForValues("Id", new[] { 1 }))]));

    private static ServiceProvider Services(bool partitioned) => new ServiceCollection()
        .AddScoped<Tenant>()
        .AddRowAccess(new AccessOptions(), r => r
            .UseGrantStore(sp => sp.GetRequiredService<Tenant>().Store)
            .CacheGrants(TimeSpan.FromMinutes(5), partitioned ? sp => sp.GetRequiredService<Tenant>().Id : null))
        .BuildServiceProvider();

    private static async Task<RuleKind> LoadAs(ServiceProvider sp, string? tenant, Counting store)
    {
        using var scope = sp.CreateScope();
        var t = scope.ServiceProvider.GetRequiredService<Tenant>();
        t.Id = tenant; t.Store = store;
        var grants = await scope.ServiceProvider.GetRequiredService<IAccessGrantStore>().LoadAsync(["u:ana"], ["1"]);
        return grants.Single().GetRule().Kind;
    }

    [Fact]
    public async Task Without_partition_two_tenants_share_the_cache_entry_which_is_why_partition_exists()
    {
        await using var sp = Services(partitioned: false);
        Assert.Equal(RuleKind.All, await LoadAs(sp, "A", StoreA));
        Assert.Equal(RuleKind.All, await LoadAs(sp, "B", StoreB)); // fuga: B recibe los grants de A
    }

    [Fact]
    public async Task With_partition_each_tenant_reads_its_own_grants()
    {
        await using var sp = Services(partitioned: true);
        Assert.Equal(RuleKind.All, await LoadAs(sp, "A", StoreA));
        Assert.Equal(RuleKind.Values, await LoadAs(sp, "B", StoreB));
        Assert.Equal(RuleKind.All, await LoadAs(sp, "A", StoreA)); // desde caché, sigue siendo el de A
    }

    [Fact]
    public async Task Invalidating_one_tenant_does_not_touch_the_other()
    {
        await using var sp = Services(partitioned: true);
        await LoadAs(sp, "A", StoreA); await LoadAs(sp, "B", StoreB);
        var (a0, b0) = (StoreA.Loads, StoreB.Loads);

        var admin = new CacheInvalidatingGrantAdmin(new NoOpAdmin(), sp.GetRequiredService<HybridCache>(), "A");
        await admin.RevokeAllAsync("u:ana");

        await LoadAs(sp, "A", StoreA); await LoadAs(sp, "B", StoreB);
        Assert.Equal(a0 + 1, StoreA.Loads); // A se recarga
        Assert.Equal(b0, StoreB.Loads);     // B sigue en caché
    }

    [Fact]
    public async Task A_partition_that_does_not_resolve_fails_instead_of_using_a_shared_entry()
    {
        await using var sp = Services(partitioned: true);
        await Assert.ThrowsAsync<AccessControlException>(() => LoadAs(sp, null, StoreA));
    }

    [Fact]
    public void Partition_values_cannot_impersonate_each_other()
    {
        Assert.NotEqual(CachedAccessGrantStore.SubjectTag("u:ana", "a:s"), CachedAccessGrantStore.SubjectTag("s:u:ana", "a"));
        Assert.NotEqual(CachedAccessGrantStore.AllTag("x"), CachedAccessGrantStore.AllTag(null));
    }
}
