using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// Scope checks on strings, decimals and dates are compared by the database with its own rules (collation, trailing
/// spaces, precision). When many rows are saved together, the answer for each row must be the same as when it is saved
/// alone.
/// </summary>
public class ValueComparisonBatchingTests
{
    private const string Create = "vacations.create";

    private static readonly string[] Names = ["Ana", "alpha", "trail", "Straße", "École"];
    private static readonly decimal[] Salaries = [3000m, 2800.5m, 0.01m];
    private static readonly DateOnly[] Hired = [new(2020, 1, 1), new(2024, 2, 29)];

    public static TheoryData<string, bool> Cases => new()
    {
        { "by-name", false }, { "by-name", true },
        { "by-salary", false }, { "by-salary", true },
        { "by-hire", false }, { "by-hire", true },
    };

    private static object[] Candidates(string scope) => scope switch
    {
        "by-name" => ["Ana", "ana", "ANA", "alpha", "Alpha", "trail", "trail ", " trail", "Strasse", "Straße", "école", "École", "nobody"],
        "by-salary" => [3000m, 3000.00m, 2999.999m, 2800.5m, 2800.50m, 2800.499m, 0.01m, 0.010m, 0.001m, 1m],
        _ => [new DateOnly(2020, 1, 1), new DateOnly(2020, 1, 2), new DateOnly(2024, 2, 29), new DateOnly(2024, 3, 1)],
    };

    private static void Set(Vacation v, string scope, object value)
    {
        switch (scope)
        {
            case "by-name": v.Reason = (string)value; break;
            case "by-salary": v.Days = (decimal)value; break;
            default: v.StartsOn = (DateOnly)value; break;
        }
    }

    private static TestEnv Env(string scope)
    {
        var env = new TestEnv(
            tweak: o => o
                .Scope<Employee>("by-name", nameof(Employee.UserId), nameof(Employee.Name), nameof(Employee.CompanyId))
                .Scope<Employee>("by-salary", nameof(Employee.UserId), nameof(Employee.Salary), nameof(Employee.CompanyId))
                .Scope<Employee>("by-hire", nameof(Employee.UserId), nameof(Employee.HiredOn), nameof(Employee.CompanyId)),
            vacationExtra: e => e.OnWriteDenied(_ => WriteDeniedBehavior.Skip)
                .Scope("by-name", v => v.Reason)
                .Scope("by-salary", v => v.Days)
                .Scope("by-hire", v => v.StartsOn));
        using (var seed = env.AsBypass())
        {
            var id = 50;
            seed.Employees.AddRange(Names.Select(n => new Employee { Id = id++, CompanyId = 1, UserId = "zed", DepartmentId = 1, Name = n }));
            seed.Employees.AddRange(Salaries.Select(s => new Employee { Id = id++, CompanyId = 1, UserId = "zed", DepartmentId = 1, Name = "S", Salary = s }));
            seed.Employees.AddRange(Hired.Select(h => new Employee { Id = id++, CompanyId = 1, UserId = "zed", DepartmentId = 1, Name = "H", HiredOn = h }));
            // Another user's employee: never a match for zed.
            seed.Employees.Add(new Employee { Id = id, CompanyId = 1, UserId = "other", DepartmentId = 1, Name = "nobody", Salary = 1m, HiredOn = new(2024, 3, 1) });
            seed.SaveChanges();
        }

        env.AddGrants(AccessGrant.Create("u:zed", "1", Create, nameof(Vacation), AccessRule.ForScope(scope)));
        return env;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Saving_many_rows_allows_the_same_rows_as_saving_each_one_alone(string scope, bool isAsync)
    {
        using var env = Env(scope);
        var candidates = Candidates(scope);

        // One row per SaveChanges: the check of one row, as the database answers it.
        var alone = new List<int>();
        for (var i = 0; i < candidates.Length; i++)
        {
            using var db = env.As("zed", "1");
            var v = new Vacation { Id = 1000 + i, CompanyId = 1, EmployeeId = 1 };
            Set(v, scope, candidates[i]);
            db.Vacations.Add(v);
            if ((isAsync ? await db.SaveChangesAsync() : db.SaveChanges()) == 1)
            {
                alone.Add(i);
            }
        }

        // Every row in one SaveChanges.
        int selects;
        using (var db = env.As("zed", "1"))
        {
            for (var i = 0; i < candidates.Length; i++)
            {
                var v = new Vacation { Id = 2000 + i, CompanyId = 1, EmployeeId = 1 };
                Set(v, scope, candidates[i]);
                db.Vacations.Add(v);
            }

            var before = env.Commands.Count;
            _ = isAsync ? await db.SaveChangesAsync() : db.SaveChanges();
            selects = env.Commands.Skip(before).Count(c => !c.Contains("INSERT", StringComparison.OrdinalIgnoreCase));
        }

        using var bypass = env.AsBypass();
        var together = bypass.Vacations.ApplyAccessFilter().Where(v => v.Id >= 2000).Select(v => v.Id - 2000).ToList().Order().ToList();
        Assert.Equal(alone, together);
        Assert.NotEmpty(alone);
        Assert.NotEqual(candidates.Length, alone.Count);
        Assert.Equal(1, selects);
    }

    [Fact]
    public void Checks_of_more_rows_than_one_query_holds_are_split()
    {
        using var env = Env("by-name");
        using var db = env.As("zed", "1");
        for (var i = 0; i < 250; i++)
        {
            db.Vacations.Add(new Vacation { Id = 3000 + i, CompanyId = 1, EmployeeId = 1, Reason = i % 2 == 0 ? "alpha" : "x" + i });
        }

        var before = env.Commands.Count;
        Assert.Equal(125, db.SaveChanges()); // only the "alpha" rows are in scope
        var selects = env.Commands.Skip(before).Count(c => !c.Contains("INSERT", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, selects); // 126 distinct checks, 100 per query
    }
}
