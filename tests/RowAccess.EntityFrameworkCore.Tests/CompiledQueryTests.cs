using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// EF.CompileQuery and EF.CompileAsyncQuery on protected entities, under each <see cref="CompiledQueryBehavior"/>.
/// </summary>
public class CompiledQueryTests
{
    // A compiled query is bound to one model, and each TestEnv builds its own: one instance per test.
    private readonly Func<TestDb, IEnumerable<int>> _vacationIds =
        EF.CompileQuery((TestDb db) => db.Vacations.OrderBy(v => v.Id).Select(v => v.Id));

    private static TestEnv Env(CompiledQueryBehavior behavior)
        => new(o => o.CompiledQueries = behavior, automatic: true);

    [Fact]
    public void Compiled_queries_on_protected_entities_are_filtered_by_default()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        using var outsider = env.As("zoe", "1");
        Assert.Equal(CompiledQueryBehavior.Filter, env.Options.CompiledQueries);
        Assert.Equal(new[] { 1, 2, 3 }, _vacationIds(ana).ToArray());
        Assert.Empty(_vacationIds(outsider));
    }

    [Fact]
    public void Throw_rejects_compiled_queries_on_protected_entities()
    {
        using var env = Env(CompiledQueryBehavior.Throw);
        using var ana = env.As("ana", "1");
        var query = EF.CompileQuery((TestDb db) => db.Vacations.Select(v => v.Id));
        var ex = Assert.Throws<UnguardedQueryException>(() => query(ana).ToList());
        Assert.Contains(nameof(CompiledQueryBehavior.AllowUnfiltered), ex.Message);
    }

    [Fact]
    public void Compiled_queries_on_unprotected_entities_are_not_affected()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        var query = EF.CompileQuery((TestDb db) => db.Departments.Count());
        Assert.Equal(3, query(ana));
    }

    [Fact]
    public void Explicit_mode_still_throws_whatever_the_option()
    {
        using var env = new TestEnv(o => o.CompiledQueries = CompiledQueryBehavior.AllowUnfiltered, automatic: false);
        using var ana = env.As("ana", "1");
        var query = EF.CompileQuery((TestDb db) => db.Vacations.Select(v => v.Id));
        Assert.Throws<UnguardedQueryException>(() => query(ana).ToList());
    }

    [Fact]
    public void Filter_applies_the_subject_of_each_execution()
    {
        using var env = Env(CompiledQueryBehavior.Filter);
        using var ana = env.As("ana", "1");
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        using var outsider = env.As("zoe", "1");

        // The same compiled query, interleaved: no subject sees the rows of the previous one.
        Assert.Equal(new[] { 1, 2, 3 }, _vacationIds(ana).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4 }, _vacationIds(hr).ToArray());
        Assert.Empty(_vacationIds(outsider));
        Assert.Equal(new[] { 1, 2, 3 }, _vacationIds(ana).ToArray());
    }

    [Fact]
    public void Filter_passes_the_compiled_query_parameters()
    {
        using var env = Env(CompiledQueryBehavior.Filter);
        using var ana = env.As("ana", "1");
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        var byId = EF.CompileQuery((TestDb db, int id) => db.Vacations.Where(v => v.Id == id).Select(v => v.Id).FirstOrDefault());

        Assert.Equal(2, byId(ana, 2));
        var compiled = env.CompileCount;
        Assert.Equal(0, byId(ana, 4));  // exists, but ana cannot see it
        Assert.Equal(1, byId(ana, 1));
        Assert.Equal(compiled, env.CompileCount); // new values are parameters: EF Core reuses its cached query
        Assert.Equal(4, byId(hr, 4));
    }

    [Fact]
    public async Task Filter_works_with_async_compiled_queries()
    {
        using var env = Env(CompiledQueryBehavior.Filter);
        using var ana = env.As("ana", "1");
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        var count = EF.CompileAsyncQuery((TestDb db) => db.Vacations.Count());
        var ids = EF.CompileAsyncQuery((TestDb db, int min) => db.Vacations.Where(v => v.Id >= min).OrderBy(v => v.Id).Select(v => v.Id));

        Assert.Equal(3, await count(ana));
        Assert.Equal(4, await count(hr));
        var list = new List<int>();
        await foreach (var id in ids(ana, 2))
        {
            list.Add(id);
        }

        Assert.Equal(new[] { 2, 3 }, list);
    }

    [Fact]
    public void Filter_keeps_denied_columns_and_reports_the_filter()
    {
        using var env = Env(CompiledQueryBehavior.Filter);
        var decisions = new List<string>();
        env.Options.Events.OnAfterAccessFilter += a => { lock (decisions) decisions.Add(a.Decision); };
        using var ana = env.As("ana", "1");
        var reasons = EF.CompileQuery((TestDb db) => db.Vacations.Select(v => v.Reason));

        Assert.All(reasons(ana).ToList(), r => Assert.Equal("", r ?? "")); // Reason is denied in company 1
        Assert.Contains(AccessDecisions.Rules, decisions);
    }

    [Fact]
    public void AllowUnfiltered_runs_without_filter_and_reports_every_execution()
    {
        using var env = Env(CompiledQueryBehavior.AllowUnfiltered);
        var events = new List<AfterAccessFilterArgs>();
        env.Options.Events.OnAfterAccessFilter += a => { lock (events) events.Add(a); };
        using var ana = env.As("ana", "1");
        using var outsider = env.As("zoe", "1");

        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, _vacationIds(ana).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, _vacationIds(outsider).ToArray());

        var unfiltered = events.Where(e => e.Decision == AccessDecisions.CompiledUnfiltered).ToList();
        Assert.Equal(2, unfiltered.Count);
        Assert.All(unfiltered, e => Assert.Equal(typeof(Vacation), e.EntityType));
        Assert.Equal(new[] { "ana", "zoe" }, unfiltered.Select(e => e.Access.Subject!.Id).ToArray());

        // Regular queries are still filtered.
        Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Empty(outsider.Vacations.Select(v => v.Id).ToList());
    }

    [Fact]
    public void AllowUnfiltered_covers_navigations_to_protected_entities()
    {
        using var env = Env(CompiledQueryBehavior.AllowUnfiltered);
        var types = new List<Type>();
        env.Options.Events.OnAfterAccessFilter += a => { if (a.Decision == AccessDecisions.CompiledUnfiltered) lock (types) types.Add(a.EntityType); };
        using var outsider = env.As("zoe", "1");
        var names = EF.CompileQuery((TestDb db) => db.Vacations.Select(v => v.Employee.Name));

        Assert.Equal(6, names(outsider).Count());
        Assert.Contains(typeof(Vacation), types);
        Assert.Contains(typeof(Employee), types);
    }
}
