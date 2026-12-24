using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Default permissions are "{entity}.{action}"; Read()/Create()/... only rename them; Disable()/ReadOnly() close actions.</summary>
public class DefaultPermissionTests
{
    [Fact]
    public void Each_action_gets_entity_dot_action_by_default_and_the_builder_only_renames()
    {
        var o = new AccessOptions()
            .Entity<Vacation>("order", e => { })
            .Entity<Document>("invoice", e => e.Read("billing.view"))
            .Entity<Employee>(e => e.ReadOnly());

        Assert.Equal(new Dictionary<AccessAction, string>
        {
            [AccessAction.Read] = "order.read",
            [AccessAction.Create] = "order.create",
            [AccessAction.Update] = "order.update",
            [AccessAction.Delete] = "order.delete",
        }, o.GetConfigByName("order")!.EffectivePermissions);

        var invoice = o.GetConfigByName("invoice")!;
        Assert.Equal("billing.view", invoice.PermissionFor(AccessAction.Read));
        Assert.Equal("invoice.update", invoice.PermissionFor(AccessAction.Update));

        var employee = o.GetConfigByName("employee")!; // no name: lowercase type name
        Assert.Equal(new[] { "employee.read" }, employee.EffectivePermissions.Values);
        Assert.Null(employee.PermissionFor(AccessAction.Delete));
    }

    [Fact]
    public void Renaming_a_disabled_action_is_a_configuration_error()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new AccessOptions().Entity<Vacation>(e => e.ReadOnly().Create("vacations.create")));
    }

    [Fact]
    public void A_grant_of_the_default_permission_enables_the_action()
    {
        using var env = new TestEnv(); // Employee only renames Read ("employees.read"); Create stays "Employee.create"
        using (var bea = env.As("bea", "1"))
        {
            bea.Employees.Add(new Employee { Id = 98, CompanyId = 1, UserId = "zoe", DepartmentId = 1, Name = "Zoe" });
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges()); // no grant
        }
        env.AddGrants(AccessGrant.Create("u:bea", "1", "Employee.create", nameof(Employee), AccessRule.All()));
        using (var bea = env.As("bea", "1"))
        {
            bea.Employees.Add(new Employee { Id = 98, CompanyId = 1, UserId = "zoe", DepartmentId = 1, Name = "Zoe" });
            bea.SaveChanges();
        }
        using (var bea = env.As("bea", "1"))
        {
            bea.Employees.Add(new Employee { Id = 97, CompanyId = 2, UserId = "zoe", DepartmentId = 1, Name = "Zoe" });
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges()); // the context still applies
        }
    }

    [Fact]
    public void A_disabled_action_is_denied_even_with_grants_and_its_grants_are_rejected()
    {
        using var env = new TestEnv(vacationExtra: e => e.Disable(AccessAction.Delete));
        // Grant inserted straight into the table, bypassing the validator.
        env.AddGrants(AccessGrant.Create("u:hr", "1", "vacations.delete", nameof(Vacation), AccessRule.All()),
                      AccessGrant.Create("u:hr", "1", "Vacation.delete", nameof(Vacation), AccessRule.All()));
        using (var hr = env.As("hr", "1"))
        {
            hr.Vacations.Remove(hr.Vacations.Attach(new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Wedding" }).Entity);
            Assert.Throws<AccessDeniedException>(() => hr.SaveChanges());
        }
        using (var hr = env.As("hr", "1")) // bulk delete: the filter is false, nothing is deleted
            Assert.Equal(0, hr.Vacations.ApplyAccessFilter(AccessAction.Delete).Where(v => v.Id == 1).ExecuteDelete());
        using (var check = env.AsBypass())
            Assert.True(check.Vacations.ApplyAccessFilter().Any(v => v.Id == 1));

        foreach (var permission in new[] { "vacations.delete", "Vacation.delete" })
            Assert.NotEmpty(AccessGrantValidator.Validate(env.Options,
                new AccessGrantKey("u:hr", "1", permission, nameof(Vacation)), AccessRule.All()));
    }
}
