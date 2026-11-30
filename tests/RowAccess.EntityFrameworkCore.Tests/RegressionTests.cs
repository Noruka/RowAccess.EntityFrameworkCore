using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Regressions found while running the sample API.</summary>
public class RegressionTests
{
    private static int[] Ids(IQueryable<Vacation> q) => q.Select(v => v.Id).OrderBy(i => i).ToArray();

    /// <summary>Adds a public vacation of company 2 (id 7).</summary>
    private static void AddPublicVacationInCompany2(TestEnv env)
    {
        using var db = env.AsBypass();
        db.Vacations.Add(new Vacation { Id = 7, CompanyId = 2, EmployeeId = 4, Reason = "Fair", IsPublic = true });
        db.SaveChanges();
    }

    [Fact]
    public void Missing_identity_filter_keeps_the_context_filter()
    {
        using var env = new TestEnv(vacationExtra: v =>
            v.OnMissingIdentity(_ => MissingDecision.Filter<Vacation>(x => x.IsPublic)));
        AddPublicVacationInCompany2(env);

        using var company1 = env.As(null, "1");
        Assert.Equal(new[] { 2 }, Ids(company1.Vacations.ApplyAccessFilter()));

        using var company2 = env.As(null, "2");
        Assert.Equal(new[] { 7 }, Ids(company2.Vacations.ApplyAccessFilter()));

        using var both = new TestDb(env.DbOptions, new AccessContext { ContextKeys = ["1", "2"] }, env.Options);
        Assert.Equal(new[] { 2, 7 }, Ids(both.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Missing_identity_allow_keeps_the_context_filter()
    {
        using var env = new TestEnv(o => o.MissingIdentity = MissingIdentityBehavior.Allow);
        using var anon = env.As(null, "2");
        Assert.Equal(new[] { 5, 6 }, Ids(anon.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Missing_identity_and_context_also_applies_the_missing_context_decision()
    {
        using (var env = new TestEnv(vacationExtra: v =>
                   v.OnMissingIdentity(c => c.Reason == MissingReason.NoSubject
                       ? MissingDecision.Filter<Vacation>(x => x.IsPublic)
                       : MissingDecision.Deny)))
        {
            AddPublicVacationInCompany2(env);
            using var anon = env.As(null, null);
            Assert.Empty(Ids(anon.Vacations.ApplyAccessFilter()));
        }

        using (var env = new TestEnv(vacationExtra: v =>
                   v.OnMissingIdentity(c => c.Reason == MissingReason.NoSubject
                       ? MissingDecision.Filter<Vacation>(x => x.IsPublic)
                       : MissingDecision.Allow)))
        {
            AddPublicVacationInCompany2(env);
            using var anon = env.As(null, null);
            Assert.Equal(new[] { 2, 7 }, Ids(anon.Vacations.ApplyAccessFilter()));
        }

        using (var env = new TestEnv(o => o.MissingContext = MissingIdentityBehavior.Throw))
        {
            env.Options.MissingIdentity = MissingIdentityBehavior.Allow;
            using var anon = env.As(null, null);
            Assert.Throws<AccessContextMissingException>(() => anon.Vacations.ApplyAccessFilter());
        }
    }

    [Fact]
    public void Query_syntax_join_works_with_denied_columns()
    {
        using var env = new TestEnv();
        using var bea = env.As("bea", "1");

        var rows = (from v in bea.Vacations.ApplyAccessFilter()
                    join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
                    where e.Name != ""
                    orderby v.Id
                    select new { v.Id, e.Name, v.Reason, e.Salary }).ToList();
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(r => r.Id).ToArray());
        Assert.All(rows, r => { Assert.Null(r.Reason); Assert.Equal(0m, r.Salary); });

        var twoJoins = (from v in bea.Vacations.ApplyAccessFilter()
                        join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
                        join d in bea.Departments on e.DepartmentId equals d.Id
                        select new { v.Id, Department = d.Name }).ToList();
        Assert.Equal(3, twoJoins.Count);
    }

    [Fact]
    public void Query_syntax_join_still_rejects_denied_columns_and_whole_entities()
    {
        using var env = new TestEnv();
        using var bea = env.As("bea", "1");

        Assert.Throws<DeniedColumnException>(() =>
            (from v in bea.Vacations.ApplyAccessFilter()
             join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
             where v.Reason != ""
             select v.Id).ToList());

        Assert.Throws<DeniedColumnException>(() =>
            (from v in bea.Vacations.ApplyAccessFilter()
             join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
             orderby e.Salary
             select v.Id).ToList());

        Assert.Throws<DeniedColumnException>(() =>
            (from v in bea.Vacations.ApplyAccessFilter()
             join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
             select new { v, e.Name }).ToList());

        Assert.Throws<DeniedColumnException>(() =>
            (from v in bea.Vacations.ApplyAccessFilter()
             join e in bea.Employees.ApplyAccessFilter() on v.EmployeeId equals e.Id
             where e.Name != ""
             select v).ToList());

        Assert.Throws<DeniedColumnException>(() =>
            bea.Vacations.ApplyAccessFilter().Select(v => new { Vacation = v }).ToList());
    }
}
