using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Several active contexts: each context applies its own grants (OR of context AND rule).</summary>
public class MultiContextTests
{
    private static int[] Ids(TestDb db) => db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray();

    [Fact]
    public void Each_active_context_applies_its_own_rules()
    {
        using var env = new TestEnv();
        using var ana = env.AsMany("ana", ["1", "2"]);
        // company 1: her department (1, 2, 3); company 2: only her own (6)
        Assert.Equal(new[] { 1, 2, 3, 6 }, Ids(ana));
    }

    [Fact]
    public void Context_specific_and_any_context_grants_combine_per_context()
    {
        using var env = new TestEnv();
        using var hr = env.AsMany("hrstaff", ["1", "2"], roles: ["hr"]);              // All only in company 1
        Assert.Equal(new[] { 1, 2, 3, 4 }, Ids(hr));
        using var pay = env.AsMany("payroll", ["1", "2"], kind: SubjectKind.Machine); // All in any context
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, Ids(pay));
        using var payOne = env.AsMany("payroll", ["2"], kind: SubjectKind.Machine);  // the active one still limits
        Assert.Equal(new[] { 5, 6 }, Ids(payOne));
    }

    [Fact]
    public void Scopes_are_resolved_in_each_context_with_the_subject_record_of_that_context()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:ana", "2", "employees.read", nameof(Employee), AccessRule.ForScope("department")));
        using var ana = env.AsMany("ana", ["1", "2"]);
        var names = ana.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => e.Name).ToList();
        // company 1: own gives Ana; company 2: department (Sales) with Ana's record there gives Dani and Ana (Sales)
        Assert.Equal(new[] { "Ana", "Dani", "Ana (Sales)" }, names.ToArray());
    }

    [Fact]
    public void Writes_with_several_contexts_need_a_grant_in_the_row_context()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:ana", "2", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")));
        using (var ana = env.AsMany("ana", ["1", "2"]))
        {
            var v6 = ana.Vacations.Attach(new Vacation { Id = 6, CompanyId = 2, EmployeeId = 5, Reason = "Summer" }).Entity;
            v6.IsPublic = true;
            ana.SaveChanges(); // company 2: she has Update own
        }
        using (var ana = env.AsMany("ana", ["1", "2"]))
        {
            var v1 = ana.Vacations.Attach(new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Wedding" }).Entity;
            v1.IsPublic = true;
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges()); // company 1: no Update
        }
    }

    [Fact]
    public void No_active_context_with_bound_entity_follows_missing_context_behavior()
    {
        using var env = new TestEnv();
        using var ana = env.AsMany("ana", []);
        Assert.Empty(Ids(ana)); // Deny by default
    }
}
