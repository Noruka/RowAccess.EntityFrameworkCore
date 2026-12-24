using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// Raw SQL. FromSql, FromSqlRaw and FromSqlInterpolated on a protected entity are query roots: the access filter wraps them
/// as a subquery. Database.SqlQuery and Database.ExecuteSql* are outside the library's reach.
/// </summary>
public class RawSqlTests
{
    private static string Q(string identifier) => TestProvider.Name switch
    {
        "sqlserver" => $"[{identifier}]",
        "mysql" => $"`{identifier}`",
        _ => $"\"{identifier}\"",
    };

    private static string AllVacations => $"SELECT * FROM {Q("Vacations")}";

    [Fact]
    public void FromSqlRaw_is_filtered_automatically()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        using var nobody = env.As("zoe", "1");

        Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.FromSqlRaw(AllVacations).Select(v => v.Id).OrderBy(i => i).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4 }, hr.Vacations.FromSqlRaw(AllVacations).Select(v => v.Id).OrderBy(i => i).ToArray());
        Assert.Empty(nobody.Vacations.FromSqlRaw(AllVacations).Select(v => v.Id).ToArray());
    }

    [Fact]
    public void FromSqlRaw_without_composition_returns_only_allowed_entities()
    {
        using var env = new TestEnv(automatic: true);
        using var hr = env.As("rosa", "1", roles: ["hr"]); // no denied columns
        using var ana = env.As("ana", "1");               // Reason denied

        Assert.Equal(new[] { 1, 2, 3, 4 }, hr.Vacations.FromSqlRaw(AllVacations).ToList().Select(v => v.Id).Order());
        // Materializing whole entities with denied columns throws, as with any other query.
        Assert.Throws<DeniedColumnException>(() => ana.Vacations.FromSqlRaw(AllVacations).ToList());
    }

    [Fact]
    public void FromSqlInterpolated_and_FromSql_keep_their_parameters_and_are_filtered()
    {
        using var env = new TestEnv(automatic: true);
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        using var ana2 = env.As("ana", "2");
        var min = 2;

        Assert.Equal(new[] { 2, 3, 4 }, hr.Vacations
            .FromSqlInterpolated(FormattableStringFactory($"SELECT * FROM {Q("Vacations")} WHERE {Q("Id")} >= ", min))
            .Select(v => v.Id).OrderBy(i => i).ToArray());
        Assert.Equal(new[] { 6 }, ana2.Vacations
            .FromSql(FormattableStringFactory($"SELECT * FROM {Q("Vacations")} WHERE {Q("Id")} >= ", min))
            .Select(v => v.Id).ToArray());
    }

    /// <summary>Builds "{sql}{0}" with the identifiers of the current provider and one parameter.</summary>
    private static FormattableString FormattableStringFactory(string sql, object value)
        => System.Runtime.CompilerServices.FormattableStringFactory.Create(sql.Replace("{", "{{").Replace("}", "}}") + "{0}", value);

    [Fact]
    public void FromSqlRaw_composed_with_linq_and_navigations()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        var rows = ana.Vacations.FromSqlRaw(AllVacations)
            .Where(v => v.IsPublic || v.EmployeeId == 2)
            .OrderBy(v => v.Id)
            .Select(v => new { v.Id, Employee = v.Employee.Name })
            .ToList();
        Assert.Equal(new[] { 2, 3 }, rows.Select(r => r.Id));
        Assert.Equal(new[] { "Ana", null }, rows.Select(r => r.Employee)); // Ana may not read Bea's employee record
    }

    [Fact]
    public void ExecuteUpdate_and_ExecuteDelete_over_FromSql_use_the_rules_of_their_action()
    {
        using var env = new TestEnv(automatic: true);
        env.AddGrants(
            AccessGrant.Create("u:ana", "1", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")),
            AccessGrant.Create("u:ana", "2", "vacations.delete", nameof(Vacation), AccessRule.ForScope("own")));

        using (var ana = env.As("ana", "1"))
        {
            Assert.Equal(2, ana.Vacations.FromSqlRaw(AllVacations).ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
            Assert.Equal(0, ana.Vacations.FromSqlRaw(AllVacations).ExecuteDelete());
        }

        using (var ana = env.As("ana", "2"))
        {
            Assert.Equal(1, ana.Vacations.FromSqlRaw(AllVacations).ExecuteDelete());
        }

        using var bypass = env.AsBypass();
        Assert.Equal(new[] { 1, 2 }, bypass.Vacations.Where(v => v.IsPublic).Select(v => v.Id).OrderBy(i => i).ToArray());
        Assert.Equal(5, bypass.Vacations.Count());
    }

    [Fact]
    public void In_explicit_mode_FromSqlRaw_without_a_filter_fails_closed()
    {
        using var env = new TestEnv(automatic: false);
        using var hr = env.As("rosa", "1", roles: ["hr"]);
        Assert.Throws<UnguardedQueryException>(() => hr.Vacations.FromSqlRaw(AllVacations).Select(v => v.Id).ToList());
        Assert.Equal(new[] { 1, 2, 3, 4 }, hr.Vacations.FromSqlRaw(AllVacations)
            .ApplyAccessFilter(hr, hr.AccessContext, hr.AccessOptions).Select(v => v.Id).OrderBy(i => i).ToArray());
    }

    [Fact]
    public void Database_SqlQuery_and_ExecuteSql_are_out_of_scope_and_not_filtered()
    {
        using var env = new TestEnv(automatic: true);
        using var nobody = env.As("zoe", "1"); // may not read any vacation

#pragma warning disable EF1002 // Only quoted identifiers are interpolated.
        // SqlQuery maps to an unmapped type (here a scalar), not to the protected entity: nothing to filter.
        var ids = nobody.Database.SqlQueryRaw<int>($"SELECT {Q("Id")} AS {Q("Value")} FROM {Q("Vacations")}").ToList();
        Assert.Equal(6, ids.Count);

        // ExecuteSql sends the statement as is.
        Assert.Equal(6, nobody.Database.ExecuteSqlRaw($"UPDATE {Q("Vacations")} SET {Q("IsPublic")} = {Q("IsPublic")}"));
#pragma warning restore EF1002
    }
}
