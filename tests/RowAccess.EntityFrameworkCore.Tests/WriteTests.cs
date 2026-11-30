using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Separate actions: Read, Create, Update and Delete, each with its own grants. Writes are validated in
/// SaveChanges (and ExecuteUpdate/ExecuteDelete with ApplyAccessFilter(action)).</summary>
public class WriteTests(ITestOutputHelper output)
{
    private const string Create = "vacations.create", Update = "vacations.update", Delete = "vacations.delete";
    private static AccessGrant G(string subject, string? ctx, string permission, AccessRule rule)
        => AccessGrant.Create(subject, ctx, permission, nameof(Vacation), rule);

    private static Vacation NewVacation(int id, int company, int employee) =>
        new() { Id = id, CompanyId = company, EmployeeId = employee, Reason = "new" };

    [Fact]
    public void Create_requires_the_create_rule_including_scope_through_navigation_and_context()
    {
        using var env = new TestEnv();
        env.AddGrants(G("u:bea", "1", Create, AccessRule.ForScope("department")));

        using (var bea = env.As("bea", "1"))
        {
            bea.Vacations.Add(NewVacation(10, 1, 1)); // Ana: same department (v.Employee.DepartmentId through the FK)
            bea.SaveChanges();
        }
        using (var bea = env.As("bea", "1"))
        {
            bea.Vacations.Add(NewVacation(11, 1, 3)); // Carl: another department
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges());
        }
        using (var bea = env.As("bea", "1"))
        {
            bea.Vacations.Add(NewVacation(12, 2, 4)); // a company other than the active context
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges());
        }
        using var check = env.As("hr", "1", roles: ["hr"]);
        Assert.Contains(10, check.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList());
    }

    [Fact]
    public void Update_checks_the_stored_row_and_the_new_values()
    {
        using var env = new TestEnv();
        env.AddGrants(G("u:ana", "2", Update, AccessRule.ForScope("own")));

        using (var ana = env.As("ana", "2")) // company 2: reads her own with no hidden columns
        {
            var mine = ana.Vacations.ApplyAccessFilter().Single(v => v.Id == 6);
            mine.Reason = "Long summer";
            ana.SaveChanges();
        }
        using (var ana = env.As("ana", "2"))
        {
            var mine = ana.Vacations.ApplyAccessFilter().Single(v => v.Id == 6);
            mine.EmployeeId = 4; // handing it to Dani would move the row out of her reach
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = env.As("ana", "2"))
        {
            var dani = ana.Vacations.Attach(new Vacation { Id = 5, CompanyId = 2, EmployeeId = 5, Reason = "Surgery" }).Entity;
            dani.Reason = "x"; // Dani's row disguised as hers: the stored row is not Ana's
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
    }

    [Fact]
    public void Read_without_update_is_denied_and_action_without_permission_is_denied()
    {
        using var env = new TestEnv();
        using (var bea = env.As("bea", "1")) // reads her department, no Update grants
        {
            var v = bea.Vacations.Attach(new Vacation { Id = 3, CompanyId = 1, EmployeeId = 2, Reason = "Sick leave" }).Entity;
            v.IsPublic = true;
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges());
        }
        using (var bea = env.As("bea", "1")) // Employee: default permission "Employee.create", no grants, so denied
        {
            bea.Employees.Add(new Employee { Id = 99, CompanyId = 1, UserId = "zoe", DepartmentId = 1, Name = "Zoe" });
            Assert.Throws<AccessDeniedException>(() => bea.SaveChanges());
        }
    }

    [Fact]
    public void Delete_uses_its_own_rule()
    {
        using var env = new TestEnv();
        env.AddGrants(G("u:ana", "2", Delete, AccessRule.ForScope("own")));
        using (var ana = env.As("ana", "2"))
        {
            ana.Vacations.Remove(ana.Vacations.ApplyAccessFilter().Single(v => v.Id == 6));
            ana.SaveChanges();
        }
        using (var ana = env.As("ana", "2"))
        {
            ana.Vacations.Remove(new Vacation { Id = 5, CompanyId = 2, EmployeeId = 4 });
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
    }

    [Fact]
    public void Integrator_can_choose_to_skip_denied_rows()
    {
        using var env = new TestEnv(vacationExtra: e => e.OnWriteDenied(_ => WriteDeniedBehavior.Skip));
        env.AddGrants(G("u:bea", "1", Create, AccessRule.ForScope("department")));
        using (var bea = env.As("bea", "1"))
        {
            bea.Vacations.Add(NewVacation(20, 1, 2)); // hers: saved
            bea.Vacations.Add(NewVacation(21, 1, 3)); // Carl's: discarded
            Assert.Equal(1, bea.SaveChanges());
        }
        using var hr = env.As("hrstaff", "1", roles: ["hr"]);
        var ids = hr.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList();
        Assert.Contains(20, ids);
        Assert.DoesNotContain(21, ids);
    }

    [Fact]
    public void Combinations_roles_context_and_any_context_grants()
    {
        using var env = new TestEnv();
        env.AddGrants(
            G("r:hr", "1", Update, AccessRule.All()),        // HR: updates everything, company 1 only
            G("m:payroll", null, Update, AccessRule.All()));  // payroll: any company

        void Touch(TestDb db, int id, int company, int employee)
        {
            var v = db.Vacations.Attach(new Vacation { Id = id, CompanyId = company, EmployeeId = employee }).Entity;
            v.IsPublic = true;
            db.SaveChanges();
        }

        using (var hr = env.As("hrstaff", "1", roles: ["hr"])) Touch(hr, 4, 1, 3);
        using (var hr = env.As("hrstaff", "2", roles: ["hr"])) Assert.Throws<AccessDeniedException>(() => Touch(hr, 5, 2, 4));
        using (var pay = env.As("payroll", "2", kind: SubjectKind.Machine)) Touch(pay, 5, 2, 4);
        // the active context still applies: payroll in company 1 cannot touch a row of company 2
        using (var pay = env.As("payroll", "1", kind: SubjectKind.Machine)) Assert.Throws<AccessDeniedException>(() => Touch(pay, 6, 2, 5));
    }

    [Fact]
    public void Bypass_skips_write_validation()
    {
        using var env = new TestEnv();
        using var sys = env.AsBypass();
        sys.Vacations.Add(NewVacation(30, 1, 3));
        Assert.Equal(1, sys.SaveChanges());
    }

    [Fact]
    public void ExecuteDelete_and_ExecuteUpdate_need_the_filter_of_their_action()
    {
        using var env = new TestEnv(automatic: false);
        env.AddGrants(
            G("u:ana", "2", Delete, AccessRule.ForScope("own")),
            G("u:ana", "1", Update, AccessRule.ForScope("own")));

        using (var ana = env.As("ana", "1"))
        {
            var n = ana.Vacations.ApplyAccessFilter(AccessAction.Update).ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true));
            Assert.Equal(2, n); // only hers (1 and 2), not Bea's even though she can read them
            // Changing the column the rule depends on would move rows out of reach: not allowed through ExecuteUpdate.
            Assert.Throws<AccessDeniedException>(() =>
                ana.Vacations.ApplyAccessFilter(AccessAction.Update).ExecuteUpdate(s => s.SetProperty(v => v.EmployeeId, 2)));
            Assert.Throws<AccessDeniedException>(() =>
                ana.Vacations.ApplyAccessFilter(AccessAction.Update).ExecuteUpdate(s => s.SetProperty(v => v.CompanyId, 2)));
        }
        using (var ana = env.As("ana", "2"))
        {
            Assert.Throws<AccessDeniedException>(() => ana.Vacations.ApplyAccessFilter().ExecuteDelete()); // read filter
            Assert.Throws<AccessDeniedException>(() => ana.Vacations.ApplyAccessFilter(AccessAction.Delete).Select(v => v.Id).ToList()); // reading with the Delete rules
            Assert.Throws<UnguardedQueryException>(() => ana.Vacations.ExecuteDelete());
            Assert.Equal(1, ana.Vacations.ApplyAccessFilter(AccessAction.Delete).ExecuteDelete());
        }
        using var hr = env.As("hrstaff", "1", roles: ["hr"]);
        Assert.Equal(2, hr.Vacations.ApplyAccessFilter().Count(v => v.IsPublic && (v.Id == 1 || v.Id == 2)));
    }
}
