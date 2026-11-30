using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Varias reglas activas con columnas denegadas distintas: si alguna oculta una columna, se oculta en toda la
/// consulta (unión, fail-closed). Antes se intersecaban y la columna se veía en filas de la regla que la ocultaba.</summary>
public class ColumnMergeTests
{
    private static AccessGrant G(string ctx, AccessRule rule)
        => AccessGrant.Create("u:zoe", ctx, "vacations.read", nameof(Vacation), rule);

    [Fact]
    public void A_column_denied_by_any_active_rule_is_hidden_on_every_row()
    {
        using var env = new TestEnv();
        env.AddGrants(G("1", AccessRule.ForValues("EmployeeId", new[] { 1 })),            // Ana: todo
                      G("1", AccessRule.ForValues("EmployeeId", new[] { 3 }, "Reason")));  // Carl: sin Reason
        using var zoe = env.As("zoe", "1");
        var rows = zoe.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason }).ToList();

        Assert.Equal(new[] { 1, 2, 4 }, rows.Select(r => r.Id));
        Assert.All(rows, r => Assert.Null(r.Reason)); // tampoco en las filas de Ana
        Assert.Throws<DeniedColumnException>(() => zoe.Vacations.ApplyAccessFilter().Where(v => v.Reason == "Boda").Select(v => v.Id).ToList());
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
