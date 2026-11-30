using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using RowAccess.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore.AspNetCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// Loading the grants of a subject once per request, from the grant table (indexed by subject) and through the HybridCache
/// of <c>CacheGrants()</c> (in-memory L1, warm after the first request of each user). The table holds the grants of 1,000
/// users.
/// </summary>
[Config(typeof(BenchConfig))]
public class GrantLoadBenchmarks
{
    private BenchEnvironment _env = null!;
    private ServiceProvider _services = null!;
    private HybridCache _cache = null!;
    private readonly HybridCacheEntryOptions _entry = new() { Expiration = TimeSpan.FromMinutes(5), LocalCacheExpiration = TimeSpan.FromMinutes(5) };
    private int _next;

    [ParamsSource(typeof(Providers), nameof(Providers.All))]
    public string Provider { get; set; } = "sqlite";

    [Params(10, 100)]
    public int GrantsPerUser { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment(Provider);
        using (var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass()))
        {
            db.Grants.ExecuteDelete();
            foreach (var users in Enumerable.Range(0, BenchEnvironment.Users).Chunk(100))
            {
                db.Grants.AddRange(users.SelectMany(u => Enumerable.Range(0, GrantsPerUser).Select(k =>
                    BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { k + 1 })))));
                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        _services = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        _cache = _services.GetRequiredService<HybridCache>();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _services.Dispose();
        _env.Dispose();
    }

    private int NextUser() => _next = (_next + 1) % BenchEnvironment.Users;

    [Benchmark(Baseline = true, Description = "Grant table (EfAccessGrantStore)")]
    public async Task<int> Store()
    {
        var access = new AccessContext { Subject = new AccessSubject(BenchEnvironment.User(NextUser())), ContextKey = "1" };
        await using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        await access.LoadGrantsAsync(new EfAccessGrantStore(db));
        return access.Grants.Count;
    }

    [Benchmark(Description = "Cached (HybridCache, warm)")]
    public async Task<int> Cached()
    {
        var access = new AccessContext { Subject = new AccessSubject(BenchEnvironment.User(NextUser())), ContextKey = "1" };
        await using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        await access.LoadGrantsAsync(new CachedAccessGrantStore(new EfAccessGrantStore(db), _cache, _entry));
        return access.Grants.Count;
    }
}
