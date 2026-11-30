using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// How the number of grants of a subject affects a query: N grants with one owner each (OR of N conditions) against one
/// grant with N owners (one IN) and the hand-written IN.
/// </summary>
[Config(typeof(BenchConfig))]
public class GrantCountBenchmarks
{
    private BenchEnvironment _env = null!;
    private int[][] _owners = null!;
    private AccessGrant[][] _many = null!, _one = null!;
    private int _next;

    [ParamsSource(typeof(Providers), nameof(Providers.All))]
    public string Provider { get; set; } = "sqlite";

    [Params(1, 10, 100)]
    public int Grants { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment(Provider);
        _owners = Enumerable.Range(0, BenchEnvironment.Users)
            .Select(u => Enumerable.Range(0, Grants).Select(k => (u * 13 + k * 17) % BenchEnvironment.Owners + 1).ToArray())
            .ToArray();
        _many = _owners.Select((o, u) => o.Select(owner => BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { owner }))).ToArray()).ToArray();
        _one = _owners.Select((o, u) => new[] { BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), o)) }).ToArray();
    }

    [GlobalCleanup]
    public void Cleanup() => _env.Dispose();

    private int NextUser() => _next = (_next + 1) % BenchEnvironment.Users;

    [Benchmark(Baseline = true, Description = "EF Core, hand-written IN")]
    public async Task<List<int>> Hand()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        var tenant = BenchEnvironment.Tenant;
        var owners = _owners[u];
        return await db.Items.Where(i => i.TenantId == tenant && owners.Contains(i.OwnerId) && i.Amount > 900).Select(i => i.Id).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, 1 grant with N values")]
    public async Task<List<int>> OneGrant()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Explicit, BenchEnvironment.As(u, _one[u]));
        return await db.Items.ApplyAccessFilter().Where(i => i.Amount > 900).Select(i => i.Id).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, N grants")]
    public async Task<List<int>> ManyGrants()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Explicit, BenchEnvironment.As(u, _many[u]));
        return await db.Items.ApplyAccessFilter().Where(i => i.Amount > 900).Select(i => i.Id).ToListAsync();
    }
}
