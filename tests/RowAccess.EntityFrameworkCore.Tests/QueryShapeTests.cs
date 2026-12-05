using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Query shapes: Join, LeftJoin, GroupJoin, GroupBy, Include/ThenInclude and AutoInclude.</summary>
public class QueryShapeTests(ITestOutputHelper output)
{
    [Fact]
    public void Explicit_join_applies_both_sides_and_denied_columns_follow_projection_rules()
    {
        using var env = new TestEnv(automatic: false);
        using var ana = env.As("ana", "1");
        using var bea = env.As("bea", "1");

        var rows = ana.Vacations.ApplyAccessFilter()
            .Join(ana.Employees.ApplyAccessFilter(), v => v.EmployeeId, e => e.Id, (v, e) => new { v.Id, e.Name })
            .OrderBy(r => r.Id).ToList();
        Assert.Equal(new[] { 1, 2 }, rows.Select(r => r.Id).ToArray()); // Bea's vacation does not match: Ana cannot see her record

        var salaries = bea.Vacations.ApplyAccessFilter()
            .Join(bea.Employees.ApplyAccessFilter(), v => v.EmployeeId, e => e.Id, (v, e) => new { v.Id, e.Salary, v.Reason })
            .ToList();
        Assert.All(salaries, r => { Assert.Equal(0m, r.Salary); Assert.Null(r.Reason); }); // denied: default in the result selector

        Assert.Throws<DeniedColumnException>(() => bea.Vacations.ApplyAccessFilter()
            .Join(bea.Employees.ApplyAccessFilter(), v => v.Reason, e => e.Name, (v, e) => v.Id).ToList()); // key with a denied column
        Assert.Throws<UnguardedQueryException>(() => ana.Vacations.ApplyAccessFilter()
            .Join(ana.Employees, v => v.EmployeeId, e => e.Id, (v, e) => e.Name).ToList());               // unfiltered side
    }

    [Fact]
    public void LeftJoin_and_GroupJoin_keep_outer_rows_and_filter_inner()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");

        var left = ana.Vacations.ApplyAccessFilter()
            .LeftJoin(ana.Employees.ApplyAccessFilter(), v => v.EmployeeId, e => e.Id, (v, e) => new { v.Id, Name = e == null ? null : e.Name })
            .OrderBy(r => r.Id).ToList();
        Assert.Equal(new[] { "Ana", "Ana", null }, left.Select(r => r.Name).ToArray());

        var grouped = ana.Employees.ApplyAccessFilter()
            .GroupJoin(ana.Vacations.ApplyAccessFilter(), e => e.Id, v => v.EmployeeId, (e, vs) => new { e.Name, N = vs.Count() })
            .ToList();
        Assert.Equal(("Ana", 2), (grouped.Single().Name, grouped.Single().N));
    }

    [Fact]
    public void GroupBy_key_cannot_use_denied_columns_and_navigation_keys_are_filtered()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");

        Assert.Throws<DeniedColumnException>(() =>
            ana.Vacations.ApplyAccessFilter().GroupBy(v => v.Reason).Select(g => g.Count()).ToList());

        var byEmployee = ana.Vacations.ApplyAccessFilter().GroupBy(v => v.EmployeeId)
            .Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList();
        Assert.Equal(new[] { (1, 2), (2, 1) }, byEmployee.Select(g => (g.Key, g.N)).ToArray());

        var byName = ana.Vacations.ApplyAccessFilter().GroupBy(v => v.Employee.Name)
            .Select(g => new { g.Key, N = g.Count() }).ToList();
        Assert.Equal(2, byName.Single(g => g.Key == "Ana").N);
        Assert.Equal(1, byName.Single(g => g.Key == null).N); // Bea does not appear: grouped as not visible
        Assert.DoesNotContain(byName, g => g.Key == "Bea");
    }

    [Fact]
    public void ThenInclude_after_a_filtered_collection_works_and_protected_references_fail_closed()
    {
        using var env = new TestEnv();
        env.AddGrants(
            AccessGrant.Create("u:eva", "1", "employees.read", nameof(Employee), AccessRule.All()),
            AccessGrant.Create("u:eva", "1", "vacations.read", nameof(Vacation), AccessRule.ForValues("Id", new[] { 1 })));
        using var eva = env.As("eva", "1");

        var emps = eva.Employees.ApplyAccessFilter().Include(e => e.Vacations).ThenInclude(v => v.Notes).OrderBy(e => e.Id).ToList();
        Assert.Equal(new[] { 1, 0, 0 }, emps.Select(e => e.Vacations.Count).ToArray());
        Assert.Equal("note 1", emps[0].Vacations.Single().Notes.Single().Text);

        Assert.Throws<DeniedColumnException>(() =>
            eva.Employees.ApplyAccessFilter().Include(e => e.Vacations).ThenInclude(v => v.Employee).ToList());
    }

    [Fact]
    public void AutoInclude_towards_a_protected_entity_is_a_model_validation_error()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:eva", "1", "employees.read", nameof(Employee), AccessRule.All()));
        var ac = new AccessContext { Subject = new AccessSubject("eva"), ContextKey = "1" };
        using (var loader = env.AsBypass()) ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
        using var db = new AutoIncludeDb(env.DbOptions, ac, env.Options);

        var error = Assert.Throws<InvalidOperationException>(() => db.Employees.ApplyAccessFilter().IgnoreAutoIncludes().ToList());
        Assert.Contains("Employee.Vacations auto-includes Vacation", error.Message);
        using var valid = new TestDb(env.DbOptions, ac, env.Options);
        Assert.Equal(3, valid.Employees.ApplyAccessFilter().ToList().Count);
    }
}

/// <summary>Same model, but Employee auto-includes its (protected) vacations.</summary>
public class AutoIncludeDb(DbContextOptions<TestDb> o, IAccessContext a, AccessOptions ao) : TestDb(o, a, ao)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Employee>().Navigation(e => e.Vacations).AutoInclude();
    }
}
