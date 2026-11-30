using System.Linq.Expressions;
using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// The first execution of a query shape, which EF Core compiles before caching it. Every invocation adds a new inlined
/// constant, so it is never found in the query cache: the time is the compilation plus one execution.
/// </summary>
[Config(typeof(BenchConfig))]
[InvocationCount(32)]
public class CompilationBenchmarks
{
    private BenchEnvironment _env = null!;
    private AccessGrant[] _grants = null!;
    private int[] _owners = null!;
    private int _shape;

    [ParamsSource(typeof(Providers), nameof(Providers.All))]
    public string Provider { get; set; } = "sqlite";

    [Params("values", "scope")]
    public string Rule { get; set; } = "values";

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment(Provider);
        _owners = BenchEnvironment.OwnersOf(0);
        _grants = [BenchEnvironment.Grant(0, Rule == "scope" ? AccessRule.ForScope("group") : AccessRule.ForValues(nameof(Item.OwnerId), _owners))];
    }

    [GlobalCleanup]
    public void Cleanup() => _env.Dispose();

    /// <summary><c>i =&gt; i.Id != k</c> with <c>k</c> as a constant, a new cache key each time.</summary>
    private Expression<Func<Item, bool>> NewShape()
    {
        var i = Expression.Parameter(typeof(Item), "i");
        var k = Interlocked.Increment(ref _shape) + 10_000_000;
        return Expression.Lambda<Func<Item, bool>>(Expression.NotEqual(Expression.Property(i, nameof(Item.Id)), Expression.Constant(k)), i);
    }

    [Benchmark(Baseline = true, Description = "EF Core, hand-written filter")]
    public async Task<List<int>> Hand()
    {
        await using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        var tenant = BenchEnvironment.Tenant;
        var owners = _owners;
        var user = BenchEnvironment.User(0);
        var query = Rule == "scope"
            ? db.Items.Where(i => i.TenantId == tenant && db.Members.Any(m => m.UserId == user && m.GroupId == i.GroupId && m.TenantId == tenant))
            : db.Items.Where(i => i.TenantId == tenant && owners.Contains(i.OwnerId));
        return await query.Where(NewShape()).Select(i => i.Id).Take(5).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, ApplyAccessFilter()")]
    public async Task<List<int>> Explicit()
    {
        await using var db = _env.Create(Mode.Explicit, BenchEnvironment.As(0, _grants));
        return await db.Items.ApplyAccessFilter().Where(NewShape()).Select(i => i.Id).Take(5).ToListAsync();
    }

    [Benchmark(Description = "RowAccess, automatic filter")]
    public async Task<List<int>> Automatic()
    {
        await using var db = _env.Create(Mode.Automatic, BenchEnvironment.As(0, _grants));
        return await db.Items.Where(NewShape()).Select(i => i.Id).Take(5).ToListAsync();
    }
}
