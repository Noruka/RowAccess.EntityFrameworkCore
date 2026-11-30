using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// SaveChanges of N rows with and without write validation. Updates check the stored rows (one batched query) and the new
/// values; inserts check the new values (the scope rule needs a query). Inserts run in a transaction that is rolled back.
/// </summary>
[Config(typeof(BenchConfig))]
public class SaveChangesBenchmarks
{
    private BenchEnvironment _env = null!;
    private Item[] _rows = null!;
    private AccessGrant[] _values = null!, _scope = null!, _codeScope = null!;
    private string[] _codes = null!;
    private int[] _groups = null!;
    private int _toggle, _nextId = 10_000_000;

    [ParamsSource(typeof(Providers), nameof(Providers.All))]
    public string Provider { get; set; } = "sqlite";

    [Params(1, 100)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment(Provider);
        using var db = _env.Create(Mode.Plain, BenchEnvironment.Bypass());
        _groups = db.Members.Where(m => m.UserId == BenchEnvironment.User(0)).Select(m => m.GroupId).ToArray();
        _rows = db.Items.AsNoTracking()
            .Where(i => i.TenantId == BenchEnvironment.Tenant && _groups.Contains(i.GroupId))
            .OrderBy(i => i.Id).Take(Rows).ToArray();
        if (_rows.Length < Rows)
        {
            throw new InvalidOperationException($"Only {_rows.Length} rows are writable by the benchmark user.");
        }

        AccessGrant[] Both(AccessRule rule) =>
        [
            BenchEnvironment.Grant(0, rule, BenchEnvironment.UpdatePermission),
            BenchEnvironment.Grant(0, rule, BenchEnvironment.CreatePermission),
        ];
        _values = Both(AccessRule.ForValues(nameof(Item.GroupId), _groups));
        _scope = Both(AccessRule.ForScope("group"));
        _codeScope = Both(AccessRule.ForScope("code"));
        _codes = BenchEnvironment.CodesOf(0).Distinct().ToArray();
    }

    [GlobalCleanup]
    public void Cleanup() => _env.Dispose();

    private async Task<int> Update(Mode mode, AccessGrant[] grants)
    {
        await using var db = _env.Create(mode, mode == Mode.Plain ? BenchEnvironment.Bypass() : BenchEnvironment.As(0, grants));
        var delta = (_toggle++ % 2 == 0) ? 1 : -1;
        foreach (var row in _rows)
        {
            var copy = new Item { Id = row.Id, TenantId = row.TenantId, OwnerId = row.OwnerId, GroupId = row.GroupId, Amount = row.Amount };
            db.Attach(copy);
            copy.Amount += delta;
        }

        return await db.SaveChangesAsync();
    }

    private async Task<int> Insert(Mode mode, AccessGrant[] grants)
    {
        await using var db = _env.Create(mode, mode == Mode.Plain ? BenchEnvironment.Bypass() : BenchEnvironment.As(0, grants));
        await using var tx = await db.Database.BeginTransactionAsync();
        for (var k = 0; k < Rows; k++)
        {
            db.Items.Add(new Item { Id = Interlocked.Increment(ref _nextId), TenantId = BenchEnvironment.Tenant, OwnerId = 1, GroupId = _groups[k % _groups.Length], Amount = k, Code = _codes[k % _codes.Length] });
        }

        var saved = await db.SaveChangesAsync();
        await tx.RollbackAsync();
        return saved;
    }

    [Benchmark(Baseline = true, Description = "Update, EF Core")]
    public Task<int> UpdatePlain() => Update(Mode.Plain, []);

    [Benchmark(Description = "Update, RowAccess values")]
    public Task<int> UpdateValues() => Update(Mode.Explicit, _values);

    [Benchmark(Description = "Update, RowAccess scope")]
    public Task<int> UpdateScope() => Update(Mode.Explicit, _scope);

    [Benchmark(Description = "Insert, EF Core")]
    public Task<int> InsertPlain() => Insert(Mode.Plain, []);

    [Benchmark(Description = "Insert, RowAccess values")]
    public Task<int> InsertValues() => Insert(Mode.Explicit, _values);

    [Benchmark(Description = "Insert, RowAccess scope")]
    public Task<int> InsertScope() => Insert(Mode.Explicit, _scope);

    [Benchmark(Description = "Insert, RowAccess text scope")]
    public Task<int> InsertCodeScope() => Insert(Mode.Explicit, _codeScope);
}
