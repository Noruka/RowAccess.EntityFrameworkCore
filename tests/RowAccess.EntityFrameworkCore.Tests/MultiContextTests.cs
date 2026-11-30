using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Varios contextos activos: cada contexto aplica sus propios grants (OR de contexto AND regla).</summary>
public class MultiContextTests
{
    private static int[] Ids(TestDb db) => db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray();

    [Fact]
    public void Each_active_context_applies_its_own_rules()
    {
        using var env = new TestEnv();
        using var ana = env.AsMany("ana", ["1", "2"]);
        // empresa 1: su departamento (1, 2, 3) · empresa 2: solo lo suyo (6)
        Assert.Equal(new[] { 1, 2, 3, 6 }, Ids(ana));
    }

    [Fact]
    public void Context_specific_and_any_context_grants_combine_per_context()
    {
        using var env = new TestEnv();
        using var hr = env.AsMany("rrhh", ["1", "2"], roles: ["hr"]);              // All solo en la 1
        Assert.Equal(new[] { 1, 2, 3, 4 }, Ids(hr));
        using var pay = env.AsMany("payroll", ["1", "2"], kind: SubjectKind.Machine); // All en cualquier contexto
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, Ids(pay));
        using var payOne = env.AsMany("payroll", ["2"], kind: SubjectKind.Machine);  // el activo sigue limitando
        Assert.Equal(new[] { 5, 6 }, Ids(payOne));
    }

    [Fact]
    public void Scopes_are_resolved_in_each_context_with_the_subject_record_of_that_context()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:ana", "2", "employees.read", nameof(Employee), AccessRule.ForScope("department")));
        using var ana = env.AsMany("ana", ["1", "2"]);
        var names = ana.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => e.Name).ToList();
        // empresa 1: own → Ana · empresa 2: department (Sales) con la ficha de Ana en la 2 → Dani y Ana (Sales)
        Assert.Equal(new[] { "Ana", "Dani", "Ana (Sales)" }, names.ToArray());
    }

    [Fact]
    public void Writes_with_several_contexts_need_a_grant_in_the_row_context()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:ana", "2", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")));
        using (var ana = env.AsMany("ana", ["1", "2"]))
        {
            var v6 = ana.Vacations.Attach(new Vacation { Id = 6, CompanyId = 2, EmployeeId = 5, Reason = "Verano" }).Entity;
            v6.IsPublic = true;
            ana.SaveChanges(); // empresa 2: tiene Update own
        }
        using (var ana = env.AsMany("ana", ["1", "2"]))
        {
            var v1 = ana.Vacations.Attach(new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Boda" }).Entity;
            v1.IsPublic = true;
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges()); // empresa 1: sin Update
        }
    }

    [Fact]
    public void No_active_context_with_bound_entity_follows_missing_context_behavior()
    {
        using var env = new TestEnv();
        using var ana = env.AsMany("ana", []);
        Assert.Empty(Ids(ana)); // Deny por defecto
    }
}
