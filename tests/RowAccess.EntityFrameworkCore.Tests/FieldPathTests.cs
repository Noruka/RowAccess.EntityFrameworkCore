using System.Text.Json;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Rutas con nombre (.Path): reglas Values/Fields sobre un nivel superior de la jerarquía sin desnormalizar.</summary>
public class FieldPathTests
{
    private static TestEnv Env() => new(vacationExtra: e => e
        .Path("DepartmentId", v => v.Employee.DepartmentId)
        .Path("EmployeeSalary", v => v.Employee.Salary));

    private static AccessGrant G(string permission, AccessRule rule, string entity = nameof(Vacation))
        => AccessGrant.Create("u:zoe", "1", permission, entity, rule);

    [Fact]
    public void Values_on_a_path_filter_by_the_parent_and_the_same_grant_shape_works_on_the_parent_entity()
    {
        using var env = Env();
        env.AddGrants(G("vacations.read", AccessRule.ForValues("DepartmentId", new[] { 1 })),
                      G("employees.read", AccessRule.ForValues("DepartmentId", new[] { 1 }), nameof(Employee)));
        using var zoe = env.As("zoe", "1");

        Assert.Equal(new[] { 1, 2, 3 }, zoe.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList());
        Assert.Equal(new[] { 1, 2 }, zoe.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => e.Id).ToList());
    }

    [Fact]
    public void Field_rules_on_a_path()
    {
        using var env = Env();
        env.AddGrants(G("vacations.read", AccessRule.ForFields(FieldCondition.Of("EmployeeSalary", FieldOperator.Ge, 2800m))));
        using var zoe = env.As("zoe", "1");
        Assert.Equal(new[] { 1, 2, 3 }, zoe.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList());
    }

    [Fact]
    public void Writes_resolve_the_path_through_the_foreign_key()
    {
        using var env = Env();
        env.AddGrants(G("vacations.create", AccessRule.ForValues("DepartmentId", new[] { 1 })));
        using (var zoe = env.As("zoe", "1"))
        {
            zoe.Vacations.Add(new Vacation { Id = 20, CompanyId = 1, EmployeeId = 2, Reason = "ok" }); // Bea, dpto 1
            zoe.SaveChanges();
        }
        using (var zoe = env.As("zoe", "1"))
        {
            zoe.Vacations.Add(new Vacation { Id = 21, CompanyId = 1, EmployeeId = 3, Reason = "no" }); // Carl, dpto 2
            Assert.Throws<AccessDeniedException>(() => zoe.SaveChanges());
        }
    }

    [Fact]
    public void Validator_knows_paths_and_their_types()
    {
        using var env = Env();
        IReadOnlyList<string> V(AccessRule rule)
            => AccessGrantValidator.Validate(env.Options, new AccessGrantKey("u:zoe", "1", "vacations.read", nameof(Vacation)), rule);

        Assert.Empty(V(AccessRule.ForValues("DepartmentId", new[] { 1, 2 })));
        Assert.Empty(V(AccessRule.ForFields(FieldCondition.Of("EmployeeSalary", FieldOperator.Between, 1000m, 3000m))));
        Assert.NotEmpty(V(AccessRule.ForValues("DepartmentId", new[] { "uno" })));   // tipo de la ruta: int
        Assert.NotEmpty(V(AccessRule.ForValues("WorkCenterId", new[] { 1 })));      // ni propiedad ni ruta
    }

    [Fact]
    public void Path_configuration_errors()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new AccessOptions().Entity<Vacation>(e => e.Path("Reason", v => v.Employee.Name)));        // choca con una propiedad
        Assert.Throws<InvalidOperationException>(() =>
            new AccessOptions().Entity<Vacation>(e => e.Path("Upper", v => v.Employee.Name.ToUpper()))); // no es una ruta
    }
}
