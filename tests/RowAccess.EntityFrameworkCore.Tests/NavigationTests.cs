using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Navigating to a protected entity applies its rules: the source row is visible, but the data of a target
/// that is not allowed comes back as default (like a filtered LEFT JOIN).</summary>
public class NavigationTests(ITestOutputHelper output)
{
    [Fact]
    public void Reference_navigation_applies_target_rules_and_nulls_what_is_not_visible()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1"); // Employee: only her record
        using var bea = env.As("bea", "1"); // Employee: her department

        var q = ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => new { v.Id, Name = v.Employee.Name });
        output.WriteLine(q.ToQueryString());
        var rows = q.ToList();
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(r => r.Id).ToArray());          // Bea's vacation is still visible...
        Assert.Equal(new[] { "Ana", "Ana", null }, rows.Select(r => r.Name).ToArray()); // ...but not Bea's name

        var beaNames = bea.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Employee.Name).ToList();
        Assert.Equal(new[] { "Ana", "Ana", "Bea" }, beaNames.ToArray());
    }

    [Fact]
    public void Former_known_gap_is_closed()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        var viaNav = ana.Vacations.ApplyAccessFilter().Select(v => v.Employee.Name).Distinct().ToList();
        Assert.DoesNotContain("Bea", viaNav);
    }

    [Fact]
    public void Navigation_in_where_and_orderby_cannot_be_used_as_an_oracle()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        using var bea = env.As("bea", "1");

        Assert.Empty(ana.Vacations.ApplyAccessFilter().Where(v => v.Employee.Name == "Bea").Select(v => v.Id).ToList());
        Assert.Equal(new[] { 3 }, bea.Vacations.ApplyAccessFilter().Where(v => v.Employee.Name == "Bea").Select(v => v.Id).ToList().ToArray());
        Assert.Equal(new[] { 3, 1, 2 }, bea.Vacations.ApplyAccessFilter()
            .OrderByDescending(v => v.Employee.Name).ThenBy(v => v.Id).Select(v => v.Id).ToList().ToArray());
    }

    [Fact]
    public void Denied_column_of_the_target_applies_through_navigation()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1"); // sees the Salary of her own record
        using var bea = env.As("bea", "1"); // Salary denied on Employee

        var q = bea.Vacations.ApplyAccessFilter().Select(v => v.Employee.Salary);
        Assert.DoesNotContain("Salary", q.ToQueryString());
        Assert.All(q.ToList(), s => Assert.Equal(0m, s));
        Assert.Throws<DeniedColumnException>(() => bea.Vacations.ApplyAccessFilter().Where(v => v.Employee.Salary > 0).Select(v => v.Id).ToList());

        var anaSalaries = ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Employee.Salary).ToList();
        Assert.Equal(new[] { 3000m, 3000m, 0m }, anaSalaries.ToArray());
    }

    [Fact]
    public void Library_scope_paths_through_navigations_are_not_restricted_by_target_rules()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        // The "department" scope of Vacation uses v.Employee.DepartmentId. If Employee's "own" rule were applied to it,
        // Ana would only see her own vacations (1, 2). She must still see her department's.
        Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray());
    }

    [Fact]
    public void Collection_navigation_is_filtered_in_projection_and_include()
    {
        using var env = new TestEnv();
        env.AddGrants(
            AccessGrant.Create("u:eva", "1", "employees.read", nameof(Employee), AccessRule.All()),
            AccessGrant.Create("u:eva", "1", "vacations.read", nameof(Vacation), AccessRule.ForValues("Id", new[] { 1, 3 })));
        using var eva = env.As("eva", "1");

        var q = eva.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => new { e.Name, N = e.Vacations.Count() });
        output.WriteLine(q.ToQueryString());
        Assert.Equal(new[] { ("Ana", 1), ("Bea", 1), ("Carl", 0) }, q.ToList().Select(r => (r.Name, r.N)).ToArray());

        var withProp = eva.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => e.Vacations.Count).ToList();
        Assert.Equal(new[] { 1, 1, 0 }, withProp.ToArray());

        var reasons = eva.Employees.ApplyAccessFilter().OrderBy(e => e.Id)
            .Select(e => e.Vacations.OrderBy(v => v.Id).Select(v => v.Reason).ToList()).ToList();
        Assert.Equal(new[] { "Wedding" }, reasons[0].ToArray());

        var included = eva.Employees.ApplyAccessFilter().Include(e => e.Vacations).OrderBy(e => e.Id).ToList();
        Assert.Equal(new[] { 1, 1, 0 }, included.Select(e => e.Vacations.Count).ToArray()); // filtered Include
    }

    [Fact]
    public void Denied_columns_inside_a_filtered_collection_follow_the_usual_rules()
    {
        using var env = new TestEnv();
        env.AddGrants(
            AccessGrant.Create("u:eva", "1", "employees.read", nameof(Employee), AccessRule.All()),
            AccessGrant.Create("u:eva", "1", "vacations.read", nameof(Vacation), AccessRule.All("Reason")));
        using var eva = env.As("eva", "1");

        var reasons = eva.Employees.ApplyAccessFilter().OrderBy(e => e.Id)
            .Select(e => e.Vacations.Select(v => v.Reason).ToList()).ToList();
        Assert.All(reasons.SelectMany(r => r), r => Assert.Null(r));
        Assert.Throws<DeniedColumnException>(() =>
            eva.Employees.ApplyAccessFilter().Where(e => e.Vacations.Any(v => v.Reason == "Wedding")).Select(e => e.Id).ToList());
    }

    [Fact]
    public void Whole_protected_navigation_or_reference_include_fails_closed()
    {
        using var env = new TestEnv();
        using var hr = env.As("hrstaff", "1", roles: ["hr"]); // no denied columns on Vacation

        Assert.Throws<DeniedColumnException>(() => hr.Vacations.ApplyAccessFilter().Select(v => new { v.Id, v.Employee }).ToList());
        Assert.Throws<DeniedColumnException>(() => hr.Vacations.ApplyAccessFilter().Include(v => v.Employee).ToList());
        Assert.Equal(4, hr.Vacations.ApplyAccessFilter().ToList().Count); // without navigating: still works

        // A protected collection projected as a whole (no Select) cannot be filtered while keeping List<T>.
        env.AddGrants(AccessGrant.Create("r:hr", "1", "employees.read", nameof(Employee), AccessRule.All()));
        using var hr2 = env.As("hrstaff", "1", roles: ["hr"]);
        Assert.Throws<NotSupportedException>(() => hr2.Employees.ApplyAccessFilter().Select(e => new { e.Name, e.Vacations }).ToList());
    }

    [Fact]
    public void Navigation_from_unprotected_root_to_protected_entity_fails_closed()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        Assert.Throws<UnguardedQueryException>(() => ana.Departments.Select(d => d.Employees.Count()).ToList());
        Assert.Throws<UnguardedQueryException>(() => ana.Departments.Select(d => d.Employees.Select(e => e.Name).ToList()).ToList());
        Assert.Equal(3, ana.Departments.Select(d => d.Name).ToList().Count);
    }

    [Fact]
    public void Navigation_filter_values_are_parameters_and_users_with_same_shape_share_compilation()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:carl", "1", "employees.read", nameof(Employee), AccessRule.ForScope("department", "Salary")));
        using var bea = env.As("bea", "1");
        using var carl = env.As("carl", "1");

        IQueryable<string> Q(TestDb d) => d.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Employee.Name);
        var sql = Q(bea).ToQueryString();
        output.WriteLine(sql);
        var body = TestProvider.SqlBody(sql);
        // MySQL (Pomelo/Microting): ToQueryString() inlines strings when printing, but the executed command is
        // parameterized (checked with the CommandExecuted log). Other providers are checked on the SQL.
        if (TestProvider.Name != "mysql")
        {
            Assert.Contains("'bea'", sql);        // it is among the parameter values...
            Assert.DoesNotContain("'bea'", body); // ...and not a literal in the SQL
        }

        var c0 = env.CompileCount;
        Assert.Equal(new[] { "Ana", "Ana", "Bea" }, Q(bea).ToList().ToArray());
        var c1 = env.CompileCount;
        Assert.Equal(new[] { "Carl" }, Q(carl).ToList().ToArray());
        Assert.Equal(c1, env.CompileCount); // same shape: no recompilation, different values
        Assert.Equal(1, c1 - c0);
    }

    [Fact]
    public void Bypass_can_navigate_without_restrictions()
    {
        using var env = new TestEnv();
        using var sys = env.AsBypass();
        Assert.Equal(6, sys.Vacations.ApplyAccessFilter().Select(v => v.Employee.Name).Count(n => n != null));
    }

    [Fact]
    public void Other_company_navigation_respects_tenant_of_target()
    {
        using var env = new TestEnv();
        using var payroll = env.As("payroll", "1", kind: SubjectKind.Machine); // Vacation: All; Employee: no grants
        var names = payroll.Vacations.ApplyAccessFilter().Select(v => v.Employee.Name).ToList();
        Assert.Equal(4, names.Count);
        Assert.All(names, n => Assert.Null(n));
    }
}
