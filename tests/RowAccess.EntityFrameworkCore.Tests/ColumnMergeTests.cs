using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Several active rules with different denied columns: if any rule hides a column, it is hidden in the whole
/// query (union, fail closed).</summary>
public class ColumnMergeTests
{
    private static AccessGrant G(string ctx, AccessRule rule)
        => AccessGrant.Create("u:zoe", ctx, "vacations.read", nameof(Vacation), rule);

    [Fact]
    public void A_column_denied_by_any_active_rule_is_hidden_on_every_row()
    {
        using var env = new TestEnv();
        env.AddGrants(G("1", AccessRule.ForValues("EmployeeId", new[] { 1 })),            // Ana: everything
                      G("1", AccessRule.ForValues("EmployeeId", new[] { 3 }, "Reason")));  // Carl: without Reason
        using var zoe = env.As("zoe", "1");
        var rows = zoe.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason }).ToList();

        Assert.Equal(new[] { 1, 2, 4 }, rows.Select(r => r.Id));
        Assert.All(rows, r => Assert.Null(r.Reason)); // not on Ana's rows either
        Assert.Throws<DeniedColumnException>(() => zoe.Vacations.ApplyAccessFilter().Where(v => v.Reason == "Wedding").Select(v => v.Id).ToList());
    }

    [Fact]
    public void A_rule_of_another_active_context_also_hides_the_column()
    {
        using var env = new TestEnv();
        env.AddGrants(G("1", AccessRule.All()), G("2", AccessRule.All("Reason")));
        using var one = env.As("zoe", "1");
        Assert.Contains(one.Vacations.ApplyAccessFilter().Select(v => v.Reason).ToList(), r => r != null);

        using var both = env.AsMany("zoe", ["1", "2"]);
        Assert.All(both.Vacations.ApplyAccessFilter().Select(v => new { v.Id, v.Reason }).ToList(), r => Assert.Null(r.Reason));
    }
}
