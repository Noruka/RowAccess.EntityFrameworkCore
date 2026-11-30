using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// Cost of one query in a new DbContext (as in a web request), rotating over 1,000 users with different values and the same
/// rule shape. The baseline is the same filter written by hand with plain EF Core.
/// </summary>
[Config(typeof(BenchConfig))]
public class QueryBenchmarks
{
    private BenchEnvironment _env = null!;
    private AccessGrant[][] _grants = null!;
    private int[][] _owners = null!;
    private int _next;

    [ParamsSource(typeof(Providers), nameof(Providers.All))]
    public string Provider { get; set; } = "sqlite";

    /// <summary>all: only the context binding; values: 10 owners (IN); scope: group membership (EXISTS).</summary>
    [Params("all", "values", "scope")]
    public string Rule { get; set; } = "values";

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment(Provider);
        _owners = Enumerable.Range(0, BenchEnvironment.Users).Select(BenchEnvironment.OwnersOf).ToArray();
        _grants = Enumerable.Range(0, BenchEnvironment.Users).Select(u => new[]
        {
            BenchEnvironment.Grant(u, Rule switch
            {
                "all" => AccessRule.All(),
                "scope" => AccessRule.ForScope("group"),
                _ => AccessRule.ForValues(nameof(Item.OwnerId), _owners[u]),
            }),
        }).ToArray();
    }

    [GlobalCleanup]
    public void Cleanup() => _env.Dispose();

    private int NextUser() => _next = (_next + 1) % BenchEnvironment.Users;

    [Benchmark(Baseline = true, Description = "EF Core, hand-written filter")]
    public async Task<List<int>> Hand()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        var tenant = BenchEnvironment.Tenant;
        IQueryable<Item> query = db.Items.Where(i => i.TenantId == tenant);
        switch (Rule)
        {
            case "values":
                var owners = _owners[u];
                query = query.Where(i => owners.Contains(i.OwnerId));
                break;
            case "scope":
                var user = BenchEnvironment.User(u);
                query = query.Where(i => db.Members.Any(m => m.UserId == user && m.GroupId == i.GroupId && m.TenantId == tenant));
                break;
        }

        return await query.Where(i => i.Amount > 900).Select(i => i.Id).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, ApplyAccessFilter()")]
    public async Task<List<int>> Explicit()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Explicit, BenchEnvironment.As(u, _grants[u]));
        return await db.Items.ApplyAccessFilter().Where(i => i.Amount > 900).Select(i => i.Id).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, automatic filter")]
    public async Task<List<int>> Automatic()
    {
        var u = NextUser();
        await using var db = _env.Create(Mode.Automatic, BenchEnvironment.As(u, _grants[u]));
        return await db.Items.Where(i => i.Amount > 900).Select(i => i.Id).ToListAsync();
    }
}
