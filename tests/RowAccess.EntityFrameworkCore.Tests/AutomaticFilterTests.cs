using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// UseRowAccess applies the access filter to every query on a protected entity. These tests check that the subject of
/// one DbContext never sees the rows of another, even though they share EF Core's compiled query cache.
/// </summary>
public class AutomaticFilterTests
{
    private static int[] Ids(TestDb db) => db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray();

    [Fact]
    public void Protected_entities_are_filtered_without_ApplyAccessFilter()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        using var outsider = env.As("zoe", "1");

        Assert.Equal(new[] { 1, 2, 3 }, Ids(ana));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Ids(hr));
        Assert.Empty(Ids(outsider));
        Assert.Equal(new[] { 1 }, ana.Employees.Select(e => e.Id).ToArray());
        Assert.Equal(3, ana.Departments.Count()); // unprotected entity: unrestricted
    }

    [Fact]
    public void Automatic_and_explicit_filters_return_the_same_rows_and_share_the_compiled_query()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        Assert.Equal(Ids(ana), ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, ana.VisibleVacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
    }

    [Fact]
    public void Denied_columns_still_apply()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        Assert.Throws<DeniedColumnException>(() => ana.Vacations.ToList()); // Reason is denied in company 1
        Assert.All(ana.Vacations.Select(v => new { v.Id, v.Reason }).ToList(), v => Assert.Equal("", v.Reason ?? ""));
        Assert.Throws<DeniedColumnException>(() => ana.Vacations.Where(v => v.Reason == "Trip").Select(v => v.Id).ToList());
    }

    [Fact]
    public async Task Interleaved_subjects_with_different_rule_shapes_never_share_rows()
    {
        using var env = new TestEnv(automatic: true);
        using var ana1 = env.As("ana", "1");           // department scope
        using var ana2 = env.As("ana", "2");           // own scope
        using var hr = env.As("rosa", "1", roles: ["hr"]); // All
        using var luis = env.As("luis", "1");          // Values
        using var payroll = env.As("payroll", "2", kind: SubjectKind.Machine); // All, every context
        using var nobody = env.As("zoe", "1");         // no grants

        var expected = new (TestDb Db, int[] Ids)[]
        {
            (ana1, [1, 2, 3]), (ana2, [6]), (hr, [1, 2, 3, 4]), (luis, [1, 3, 4]), (payroll, [5, 6]), (nobody, []),
        };

        for (var round = 0; round < 3; round++)
        {
            foreach (var (db, ids) in expected)
            {
                Assert.Equal(ids, Ids(db));
                Assert.Equal(ids, await db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync());
                Assert.Equal(ids.Length, await db.Vacations.CountAsync());
                Assert.Equal(ids.Length > 0, db.Vacations.Any());
                Assert.Equal(ids.FirstOrDefault(), await db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).FirstOrDefaultAsync());
            }

            // Reverse order: whoever compiles first must not decide what the others see.
            Array.Reverse(expected);
        }
    }

    [Fact]
    public void Subjects_with_the_same_rule_shape_reuse_the_compiled_query_with_their_own_values()
    {
        using var env = new TestEnv(automatic: true);
        // The shape also includes the rules of the entities the query navigates to (Employee): Carl gets Bea's Employee rule.
        env.AddGrants(AccessGrant.Create("u:carl", "1", "employees.read", nameof(Employee), AccessRule.ForScope("department", "Salary")));
        using var bea = env.As("bea", "1");
        using var carl = env.As("carl", "1");
        using var ana = env.As("ana", "1");
        static string Names(TestDb db) => string.Join(",", db.Vacations.OrderBy(v => v.Id).Select(v => v.Employee.Name));

        Assert.Equal("Ana,Ana,Bea", Names(bea));
        var compiled = env.CompileCount;
        Assert.Equal("Carl", Names(carl));
        Assert.Equal("Ana,Ana,Bea", Names(bea));
        Assert.Equal(compiled, env.CompileCount); // same shape: one compiled query, each with its own values

        Assert.Equal("Ana,Ana,", Names(ana)); // Ana's Employee rule (own) has another shape
        Assert.Equal(compiled + 1, env.CompileCount);
        Assert.Equal("Carl", Names(carl));
        Assert.Equal(compiled + 1, env.CompileCount);

        // Without the navigation, Ana's Employee rule is not part of the shape.
        Assert.Equal(new[] { 1, 2, 3 }, Ids(bea));
        compiled = env.CompileCount;
        Assert.Equal(new[] { 1, 2, 3 }, Ids(ana));
        Assert.Equal(compiled, env.CompileCount);
    }

    [Fact]
    public async Task Concurrent_subjects_on_the_same_options_stay_isolated()
    {
        using var env = new TestEnv(automatic: true);
        var cases = new (string User, string Ctx, string[]? Roles, int[] Ids)[]
        {
            ("ana", "1", null, [1, 2, 3]), ("carl", "1", null, [4]), ("ana", "2", null, [6]),
            ("rosa", "1", ["hr"], [1, 2, 3, 4]), ("luis", "1", null, [1, 3, 4]), ("zoe", "1", null, []),
        };
        // Load the grants up front: AccessContext loading uses the shared SQLite connection.
        var dbs = Enumerable.Range(0, 8).SelectMany(_ => cases).Select(c => (Db: env.As(c.User, c.Ctx, c.Roles), c.Ids)).ToList();
        try
        {
            if (TestProvider.IsSqlite)
            {
                // One in-memory SQLite connection cannot run commands in parallel; interleave instead.
                foreach (var (db, ids) in dbs.OrderBy(_ => Random.Shared.Next()))
                {
                    Assert.Equal(ids, await db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync());
                }
            }
            else
            {
                await Task.WhenAll(dbs.Select(async d =>
                    Assert.Equal(d.Ids, await d.Db.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync())));
            }
        }
        finally
        {
            dbs.ForEach(d => d.Db.Dispose());
        }
    }

    [Fact]
    public void Queries_captured_in_lambdas_are_filtered_with_the_same_subject()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1"); // sees only herself among employees
        using var bea = env.As("bea", "1"); // sees her whole department

        int[] Subquery(TestDb db) => db.Vacations
            .Where(v => db.Employees.Any(e => e.Id == v.EmployeeId))
            .OrderBy(v => v.Id).Select(v => v.Id).ToArray();
        int[] SetSubquery(TestDb db) => db.Vacations
            .Where(v => db.Set<Employee>().Any(e => e.Id == v.EmployeeId))
            .OrderBy(v => v.Id).Select(v => v.Id).ToArray();

        Assert.Equal(new[] { 1, 2 }, Subquery(ana));
        Assert.Equal(new[] { 1, 2, 3 }, Subquery(bea));
        Assert.Equal(new[] { 1, 2 }, Subquery(ana));
        Assert.Equal(new[] { 1, 2 }, SetSubquery(ana));
        Assert.Equal(new[] { 1, 2, 3 }, SetSubquery(bea));

        IQueryable<Employee> employees = ana.Employees;
        Assert.Equal(new[] { 1 }, employees.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { 1, 2 }, ana.Vacations.Where(v => employees.Any(e => e.Id == v.EmployeeId)).Select(v => v.Id).OrderBy(i => i).ToArray());
    }

    [Fact]
    public void Join_filters_both_sides()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        var rows = ana.Vacations
            .Join(ana.Employees, v => v.EmployeeId, e => e.Id, (v, e) => new { v.Id, e.Name })
            .OrderBy(r => r.Id)
            .ToList();
        Assert.Equal(new[] { 1, 2 }, rows.Select(r => r.Id));
    }

    [Fact]
    public void Query_syntax_join_filters_both_sides()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        var rows = (from v in ana.Vacations
                    join e in ana.Employees on v.EmployeeId equals e.Id
                    where v.Id > 0
                    select new { v.Id, e.Name }).ToList();
        Assert.Equal(new[] { 1, 2 }, rows.Select(r => r.Id).Order());
    }

    [Fact]
    public void Navigations_are_filtered_with_the_target_rules()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        var names = ana.Vacations.OrderBy(v => v.Id).Select(v => v.Employee.Name).ToList();
        Assert.Equal(new[] { "Ana", "Ana", null }, names); // Bea's vacation stays, Bea's data does not
    }

    [Fact]
    public void Find_only_returns_rows_the_subject_may_read()
    {
        using var env = new TestEnv(automatic: true);
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        Assert.NotNull(hr.Vacations.Find(1));
        Assert.Null(hr.Vacations.Find(5)); // company 2
    }

    [Fact]
    public void ExecuteUpdate_and_ExecuteDelete_use_the_rules_of_their_action()
    {
        using var env = new TestEnv(automatic: true);
        env.AddGrants(
            AccessGrant.Create("u:ana", "2", "vacations.delete", nameof(Vacation), AccessRule.ForScope("own")),
            AccessGrant.Create("u:ana", "1", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")));

        using (var ana = env.As("ana", "1"))
        {
            // Ana reads her department (1, 2, 3) but may only update her own (1, 2).
            Assert.Equal(2, ana.Vacations.ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
            Assert.Throws<AccessDeniedException>(() => ana.Vacations.ExecuteUpdate(s => s.SetProperty(v => v.EmployeeId, 2)));
            Assert.Equal(0, ana.Vacations.ExecuteDelete()); // no delete grant in company 1
        }

        using (var ana = env.As("ana", "2"))
        {
            Assert.Equal(1, ana.Vacations.Where(v => v.Id > 0).ExecuteDelete());
        }

        using var bypass = env.AsBypass();
        Assert.Equal(new[] { 1, 2 }, bypass.Vacations.Where(v => v.IsPublic).OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Equal(5, bypass.Vacations.Count());
    }

    [Fact]
    public void Explicit_action_and_IgnoreAccessFilter_keep_working()
    {
        using var env = new TestEnv(automatic: true, tweak: o => o.CanIgnoreAccessFilter = (a, _) => a.Subject?.Roles?.Contains("auditor") == true);
        using var ana = env.As("ana", "1");
        using var auditor = env.As("ines", "1", roles: ["auditor"]);

        Assert.Throws<AccessDeniedException>(() => ana.Set<Vacation>().IgnoreAccessFilter().Select(v => v.Id).ToList());
        Assert.Equal(6, auditor.Set<Vacation>().IgnoreAccessFilter().Count());
        Assert.Empty(auditor.Vacations.Select(v => v.Id).ToList()); // without IgnoreAccessFilter the auditor has no grants
        Assert.Throws<AccessDeniedException>(() => ana.Vacations.ApplyAccessFilter(AccessAction.Delete).Select(v => v.Id).ToList());
    }

    [Fact]
    public void Pooled_contexts_use_the_subject_of_each_lease()
    {
        using var env = new TestEnv(automatic: true);
        var ob = new DbContextOptionsBuilder<PooledTestDb>();
        env.UseDatabase(ob);
        var options = ob.UseRowAccess(env.Options)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var pool = new PooledDbContextFactory<PooledTestDb>(options, poolSize: 1);

        AccessContext Ctx(string user)
        {
            var ac = new AccessContext { Subject = new AccessSubject(user), ContextKey = "1" };
            using var loader = env.AsBypass();
            ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
            return ac;
        }

        for (var i = 0; i < 3; i++)
        {
            using (var ana = new AccessDbContextFactory<PooledTestDb>(pool, Ctx("ana")).CreateDbContext())
                Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
            using (var carl = new AccessDbContextFactory<PooledTestDb>(pool, Ctx("carl")).CreateDbContext())
                Assert.Equal(new[] { 4 }, carl.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
            using (var raw = pool.CreateDbContext())
                Assert.Empty(raw.Vacations.Select(v => v.Id).ToArray()); // no identity: denied, nothing inherited
        }
    }
}
