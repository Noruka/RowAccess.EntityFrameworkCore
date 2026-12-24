using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Values grants on the same property become one IN, and write checks that need the database run in batches.</summary>
public class GrantMergingAndBatchingTests
{
    private const string Read = "vacations.read", Create = "vacations.create", Update = "vacations.update";

    private static AccessGrant G(string subject, string permission, AccessRule rule)
        => AccessGrant.Create(subject, "1", permission, nameof(Vacation), rule);

    [Fact]
    public void Values_grants_on_the_same_property_merge_into_one_IN_with_the_union_of_values()
    {
        using var env = new TestEnv();
        env.AddGrants(
            G("u:zoe", Read, AccessRule.ForValues("Id", new[] { 1 })),
            G("u:zoe", Read, AccessRule.ForValues("Id", new[] { 3, 1 })),
            G("u:zoe", Read, AccessRule.ForValues("EmployeeId", new[] { 3 })));

        Expression? predicate = null;
        env.Options.Events.OnAfterAccessFilter += e =>
        {
            if (e.EntityType == typeof(Vacation) && e.NavigatedFrom is null)
            {
                predicate = e.Predicate;
            }
        };

        using var zoe = env.As("zoe", "1");
        Assert.Equal([1, 3, 4], zoe.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList().Order());

        // One Contains per property: Id IN (1, 3) OR EmployeeId IN (3).
        var contains = new List<MethodCallExpression>();
        new ContainsFinder(contains).Visit(predicate);
        Assert.Equal(2, contains.Count);
    }

    private sealed class ContainsFinder(List<MethodCallExpression> found) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(Enumerable.Contains))
            {
                found.Add(node);
            }

            return base.VisitMethodCall(node);
        }
    }

    [Fact]
    public void The_number_of_values_grants_does_not_change_the_compiled_query()
    {
        using var env = new TestEnv();
        env.AddGrants(
            G("u:one", Read, AccessRule.ForValues("Id", new[] { 1 })),
            G("u:many", Read, AccessRule.ForValues("Id", new[] { 1 })),
            G("u:many", Read, AccessRule.ForValues("Id", new[] { 3 })),
            G("u:many", Read, AccessRule.ForValues("Id", new[] { 4 })));

        using (var one = env.As("one", "1"))
        {
            Assert.Equal([1], one.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList());
        }

        var compiled = env.CompileCount;
        using (var many = env.As("many", "1"))
        {
            Assert.Equal([1, 3, 4], many.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList().Order());
        }

        Assert.Equal(compiled, env.CompileCount);
    }

    [Fact]
    public void Replacing_the_grants_of_an_access_context_rebuilds_its_index()
    {
        using var env = new TestEnv();
        var access = new AccessContext { Subject = new AccessSubject("zoe"), ContextKey = "1" };
        access.SetGrants([G("u:zoe", Read, AccessRule.ForValues("Id", new[] { 1 }))]);
        using (var db = new TestDb(env.DbOptions, access, env.Options))
        {
            Assert.Equal([1], db.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList());
        }

        access.SetGrants([G("u:zoe", Read, AccessRule.ForValues("Id", new[] { 4 }))]);
        using (var db = new TestDb(env.DbOptions, access, env.Options))
        {
            Assert.Equal([4], db.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scope_checks_of_new_rows_run_once_per_distinct_value(bool isAsync)
    {
        using var env = new TestEnv(vacationExtra: e => e.OnWriteDenied(_ => WriteDeniedBehavior.Skip));
        using (var seed = env.AsBypass())
        {
            // Department 1 (Bea's) gets employees 10-14, department 2 gets 15-19.
            seed.Employees.AddRange(Enumerable.Range(10, 10).Select(i => new Employee
            {
                Id = i,
                CompanyId = 1,
                UserId = "e" + i,
                DepartmentId = i < 15 ? 1 : 2,
                Name = "E" + i,
            }));
            seed.SaveChanges();
        }

        env.AddGrants(G("u:bea", Create, AccessRule.ForScope("department")));
        using var bea = env.As("bea", "1");
        var commandsBefore = env.Commands.Count;
        bea.Vacations.AddRange(Enumerable.Range(0, 20).Select(i => new Vacation
        {
            Id = 100 + i,
            CompanyId = 1,
            EmployeeId = 10 + i % 10,
            Reason = "batch",
        }));
        var saved = isAsync ? await bea.SaveChangesAsync() : bea.SaveChanges();

        Assert.Equal(10, saved);
        var selects = env.Commands.Skip(commandsBefore).Count(c => !c.Contains("INSERT", StringComparison.OrdinalIgnoreCase));

        // One query per distinct employee (the navigation to the department) and one for the scope of both departments,
        // instead of two queries per row.
        Assert.True(selects <= 11, $"{selects} queries");
        using var hr = env.As("hrstaff", "1", roles: ["hr"]);
        var ids = hr.Vacations.ApplyAccessFilter().Where(v => v.Reason == "batch").Select(v => v.EmployeeId).ToList();
        Assert.All(ids, e => Assert.InRange(e, 10, 14));
    }

    [Fact]
    public void Batched_update_checks_still_deny_rows_moved_out_of_scope()
    {
        using var env = new TestEnv();
        env.AddGrants(G("u:bea", Update, AccessRule.ForScope("department")));
        using var bea = env.As("bea", "1");
        var mine = bea.Vacations.Attach(new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Wedding" }).Entity;
        var hers = bea.Vacations.Attach(new Vacation { Id = 3, CompanyId = 1, EmployeeId = 2, Reason = "Sick leave" }).Entity;
        mine.IsPublic = true;
        hers.EmployeeId = 3; // Carl is in another department
        Assert.Throws<AccessDeniedException>(() => bea.SaveChanges());
    }
}
