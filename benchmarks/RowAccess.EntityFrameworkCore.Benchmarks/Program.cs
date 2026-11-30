using System.Diagnostics.Metrics;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

// dotnet run -c Release -- cache          → informe de compilaciones (meter Microsoft.EntityFrameworkCore)
// dotnet run -c Release -- --filter '*'    → BenchmarkDotNet
if (args is ["cache", ..])
{
    CacheReport.Run();
    return;
}
BenchmarkSwitcher.FromAssembly(typeof(QueryBenchmarks).Assembly).Run(args);

// ---------- Modelo genérico (no es el dominio de los tests) ----------
public class Item
{
    public int Id { get; set; }
    public int TenantId { get; set; }
    public int OwnerId { get; set; }
    public int GroupId { get; set; }
    public decimal Amount { get; set; }
}

public class Member
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public int GroupId { get; set; }
    public int TenantId { get; set; }
}

public class BenchDb(DbContextOptions<BenchDb> o, IAccessContext access, AccessOptions opts) : DbContext(o), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => opts;
    public DbSet<Item> Items => Set<Item>();
    public DbSet<Member> Members => Set<Member>();
}

public static class Bench
{
    public const string Permission = "items.read";
    public const int Items = 20_000;

    public static AccessOptions Options() => new AccessOptions()
        .Scope<Member>("group", nameof(Member.UserId), nameof(Member.GroupId), nameof(Member.TenantId))
        .Entity<Item>("item", e => e.Read(Permission).BindContext(i => i.TenantId).Scope("group", i => i.GroupId));

    public static AccessGrant G(string user, AccessRule rule) => AccessGrant.Create("u:" + user, "1", Permission, "item", rule);

    public static (SqliteConnection Conn, DbContextOptions<BenchDb> Filtered, DbContextOptions<BenchDb> Raw, AccessOptions Options) Create()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = Options();
        var filtered = new DbContextOptionsBuilder<BenchDb>().UseSqlite(conn)
            .AddInterceptors(new AccessQueryInterceptor(options), new AccessSaveChangesInterceptor(options)).Options;
        var raw = new DbContextOptionsBuilder<BenchDb>().UseSqlite(conn).Options;

        using var db = new BenchDb(raw, new AccessContext { Bypass = true }, options);
        db.Database.EnsureCreated();
        var rnd = new Random(42);
        db.Items.AddRange(Enumerable.Range(1, Items).Select(i => new Item
        {
            Id = i, TenantId = i % 2 + 1, OwnerId = rnd.Next(1, 2001), GroupId = rnd.Next(1, 201), Amount = rnd.Next(0, 1000)
        }));
        db.Members.AddRange(Enumerable.Range(1, 5).Select(g => new Member { Id = g, UserId = "u1", GroupId = g * 10, TenantId = 1 }));
        db.SaveChanges();
        return (conn, filtered, raw, options);
    }

    public static BenchDb As(DbContextOptions<BenchDb> o, AccessOptions opts, string user, IEnumerable<AccessGrant> grants)
    {
        var ac = new AccessContext { Subject = new AccessSubject(user), ContextKey = "1" };
        ac.SetGrants(grants);
        return new BenchDb(o, ac, opts);
    }
}

// ---------- Coste por consulta (contexto nuevo por iteración, como una petición) ----------
[MemoryDiagnoser]
public class QueryBenchmarks
{
    private SqliteConnection _conn = null!;
    private DbContextOptions<BenchDb> _filtered = null!, _raw = null!;
    private AccessOptions _options = null!;
    private AccessGrant[] _all = null!, _values10 = null!, _values1000 = null!, _scope = null!, _grants100 = null!;
    private int[] _ids10 = null!;

    [GlobalSetup]
    public void Setup()
    {
        (_conn, _filtered, _raw, _options) = Bench.Create();
        _ids10 = Enumerable.Range(1, 10).Select(i => i * 7).ToArray();
        _all = [Bench.G("u1", AccessRule.All())];
        _values10 = [Bench.G("u1", AccessRule.ForValues(nameof(Item.OwnerId), _ids10))];
        _values1000 = [Bench.G("u1", AccessRule.ForValues(nameof(Item.OwnerId), Enumerable.Range(1, 1000)))];
        _scope = [Bench.G("u1", AccessRule.ForScope("group"))];
        _grants100 = Enumerable.Range(1, 100).Select(i => Bench.G("u1", AccessRule.ForValues(nameof(Item.OwnerId), new[] { i * 3 }))).ToArray();
    }

    [GlobalCleanup] public void Cleanup() => _conn.Dispose();

    private List<int> Run(AccessGrant[] grants)
    {
        using var db = Bench.As(_filtered, _options, "u1", grants);
        return db.Items.ApplyAccessFilter().Where(i => i.Amount > 500).Select(i => i.Id).ToList();
    }

    [Benchmark(Baseline = true, Description = "Sin filtro")]
    public List<int> Raw()
    {
        using var db = new BenchDb(_raw, new AccessContext { Bypass = true }, _options);
        return db.Items.Where(i => i.TenantId == 1 && i.Amount > 500).Select(i => i.Id).ToList();
    }

    [Benchmark(Description = "Escrito a mano: Values 10")]
    public List<int> HandValues10()
    {
        using var db = new BenchDb(_raw, new AccessContext { Bypass = true }, _options);
        var ids = _ids10;
        return db.Items.Where(i => i.TenantId == 1 && ids.Contains(i.OwnerId) && i.Amount > 500).Select(i => i.Id).ToList();
    }

    [Benchmark(Description = "RowAccess: All")] public List<int> All() => Run(_all);
    [Benchmark(Description = "RowAccess: Values 10")] public List<int> Values10() => Run(_values10);
    [Benchmark(Description = "RowAccess: Values 1000")] public List<int> Values1000() => Run(_values1000);
    [Benchmark(Description = "RowAccess: Scope (EXISTS)")] public List<int> Scope() => Run(_scope);
    [Benchmark(Description = "RowAccess: 100 grants")] public List<int> Grants100() => Run(_grants100);
}

// ---------- Compilaciones: usuarios distintos con la misma forma de regla deben compartir compilación ----------
public static class CacheReport
{
    public static void Run()
    {
        var (conn, filtered, _, options) = Bench.Create();
        using var _ = conn;
        long hits = 0, misses = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == "Microsoft.EntityFrameworkCore" && i.Name.Contains("compiled_query_cache")) l.EnableMeasurementEvents(i);
        };
        listener.SetMeasurementEventCallback<long>((i, v, _, _) =>
        {
            if (i.Name.EndsWith("hits")) hits = v; else misses = v;
        });
        listener.Start();

        (long Hits, long Misses) Read() { listener.RecordObservableInstruments(); return (hits, misses); }

        void Scenario(string name, Func<int, AccessGrant[]> grantsFor, int users = 200)
        {
            var before = Read();
            for (var u = 0; u < users; u++)
            {
                using var db = Bench.As(filtered, options, "u" + u, grantsFor(u));
                db.Items.ApplyAccessFilter().Select(i => i.Id).Take(5).ToList();
            }
            var after = Read();
            Console.WriteLine($"{name,-45} usuarios={users} compilaciones={after.Misses - before.Misses} aciertos={after.Hits - before.Hits}");
        }

        Scenario("Values, 1 valor distinto por usuario", u => [Bench.G("u" + u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { u + 1 }))]);
        Scenario("Values, 1..20 valores por usuario", u => [Bench.G("u" + u, AccessRule.ForValues(nameof(Item.OwnerId), Enumerable.Range(1, u % 20 + 1)))]);
        Scenario("Scope", u => [Bench.G("u" + u, AccessRule.ForScope("group"))]);
        Scenario("Campos (Between) con valores distintos", u => [Bench.G("u" + u, AccessRule.ForFields(FieldCondition.Of(nameof(Item.Amount), FieldOperator.Between, (decimal)u, (decimal)u + 100)))]);
        Scenario("1..5 reglas OR por usuario (forma distinta)", u => Enumerable.Range(0, u % 5 + 1)
            .Select(k => Bench.G("u" + u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { k + 1 }))).ToArray());
    }
}
