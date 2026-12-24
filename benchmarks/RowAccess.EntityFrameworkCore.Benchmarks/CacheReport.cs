using System.Diagnostics.Metrics;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// Counts EF Core query compilations (Microsoft.EntityFrameworkCore meter) while 200 users with different grants run the same
/// query. Users whose rules have the same shape must share one compiled query.
/// </summary>
public static class CacheReport
{
    public static void Run(string provider)
    {
        using var env = new BenchEnvironment(provider);
        long hits = 0, misses = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == "Microsoft.EntityFrameworkCore" && i.Name.Contains("compiled_query_cache", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(i);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, v, _, _) =>
        {
            if (i.Name.EndsWith("hits", StringComparison.Ordinal))
            {
                hits = v;
            }
            else
            {
                misses = v;
            }
        });
        listener.Start();

        (long Hits, long Misses) Read()
        {
            listener.RecordObservableInstruments();
            return (hits, misses);
        }

        void Scenario(string name, Mode mode, Func<int, AccessGrant[]> grantsFor, int users = 200)
        {
            var before = Read();
            for (var u = 0; u < users; u++)
            {
                using var db = env.Create(mode, BenchEnvironment.As(u, grantsFor(u)));
                var query = mode == Mode.Explicit ? db.Items.ApplyAccessFilter() : db.Items;
                _ = query.Select(i => i.Id).Take(5).ToList();
            }

            var after = Read();
            Console.WriteLine($"| {name} | {mode} | {users} | {after.Misses - before.Misses} | {after.Hits - before.Hits} |");
        }

        Console.WriteLine($"Provider: {provider}");
        Console.WriteLine("| Scenario | Mode | Users | Compilations | Cache hits |");
        Console.WriteLine("|---|---|---:|---:|---:|");
        foreach (var mode in new[] { Mode.Explicit, Mode.Automatic })
        {
            Scenario("Values, 1 distinct value per user", mode, u => [BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { u + 1 }))]);
            Scenario("Values, 1..20 values per user", mode, u => [BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), Enumerable.Range(1, u % 20 + 1)))]);
            Scenario("Scope", mode, u => [BenchEnvironment.Grant(u, AccessRule.ForScope("group"))]);
            Scenario("Fields (Between) with distinct values", mode, u => [BenchEnvironment.Grant(u, AccessRule.ForFields(FieldCondition.Of(nameof(Item.Amount), FieldOperator.Between, (decimal)u, (decimal)u + 100)))]);
            Scenario("1..5 OR rules per user (5 shapes)", mode, u => Enumerable.Range(0, u % 5 + 1)
                .Select(k => BenchEnvironment.Grant(u, AccessRule.ForValues(nameof(Item.OwnerId), new[] { k + 1 }))).ToArray());
        }
    }
}
