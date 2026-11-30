using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Domain;
using RowAccess.Sample.Api.Infrastructure;

namespace RowAccess.Sample.Api.Data;

/// <summary>
/// Recreates a tenant database with known data, so every request in <c>requests.http</c> has a predictable result.
/// </summary>
public static class SeedData
{
    public static async Task ResetAsync(SampleDb db, string tenant, CancellationToken cancellationToken = default)
    {
        await db.Database.EnsureDeletedAsync(cancellationToken);
        await db.Database.EnsureCreatedAsync(cancellationToken);

        // Explicit keys keep the ids stable across providers. SQL Server needs IDENTITY_INSERT for that, on the same
        // connection as the insert.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            if (tenant == Tenants.Branch)
            {
                await SeedBranchAsync(db, cancellationToken);
            }
            else
            {
                await SeedMainAsync(db, cancellationToken);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task SeedMainAsync(SampleDb db, CancellationToken ct)
    {
        await InsertAsync(db, ct,
            new Department { Id = 1, CompanyId = 1, Name = "Engineering" },
            new Department { Id = 2, CompanyId = 1, Name = "Operations" },
            new Department { Id = 3, CompanyId = 2, Name = "Sales" });

        await InsertAsync(db, ct,
            new Employee { Id = 1, CompanyId = 1, UserId = "ana", DepartmentId = 1, Name = "Ana", Salary = 3000 },
            new Employee { Id = 2, CompanyId = 1, UserId = "bea", DepartmentId = 1, Name = "Bea", Salary = 2800 },
            new Employee { Id = 3, CompanyId = 1, UserId = "carl", DepartmentId = 2, Name = "Carl", Salary = 2500 },
            new Employee { Id = 4, CompanyId = 2, UserId = "dani", DepartmentId = 3, Name = "Dani", Salary = 2700 },
            new Employee { Id = 5, CompanyId = 2, UserId = "ana", DepartmentId = 3, Name = "Ana (Sales)", Salary = 3100 });

        await InsertAsync(db, ct,
            new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Wedding", IsPublic = false },
            new Vacation { Id = 2, CompanyId = 1, EmployeeId = 1, Reason = "Trip", IsPublic = true },
            new Vacation { Id = 3, CompanyId = 1, EmployeeId = 2, Reason = "Sick leave", IsPublic = false },
            new Vacation { Id = 4, CompanyId = 1, EmployeeId = 3, Reason = "Holiday", IsPublic = false },
            new Vacation { Id = 5, CompanyId = 2, EmployeeId = 4, Reason = "Surgery", IsPublic = false },
            new Vacation { Id = 6, CompanyId = 2, EmployeeId = 5, Reason = "Summer", IsPublic = true });

        await InsertAsync(db, ct,
            new Expense { Id = 1, CompanyId = 1, EmployeeId = 1, Description = "Laptop", Amount = 1500, Status = "Approved" },
            new Expense { Id = 2, CompanyId = 1, EmployeeId = 1, Description = "Taxi", Amount = 40, Status = "Open" },
            new Expense { Id = 3, CompanyId = 1, EmployeeId = 2, Description = "Conference", Amount = 900, Status = "Approved" },
            new Expense { Id = 4, CompanyId = 1, EmployeeId = 3, Description = "Hotel", Amount = 300, Status = "Rejected" },
            new Expense { Id = 5, CompanyId = 1, EmployeeId = 3, Description = "Train", Amount = 120, Status = "Open" },
            new Expense { Id = 6, CompanyId = 2, EmployeeId = 4, Description = "Dinner", Amount = 80, Status = "Open" });

        const string c1 = "1", c2 = "2";
        await InsertAsync(db, ct,
            // Ana, company 1: reads her department's vacations without the Reason column; manages her own vacations.
            Grant("u:ana", c1, "vacation.read", "vacation", AccessRule.ForScope("department", nameof(Vacation.Reason))),
            Grant("u:ana", c1, "vacation.create", "vacation", AccessRule.ForScope("own")),
            Grant("u:ana", c1, "vacation.update", "vacation", AccessRule.ForScope("own")),
            Grant("u:ana", c1, "vacation.delete", "vacation", AccessRule.ForScope("own")),
            Grant("u:ana", c1, "employee.read", "employee", AccessRule.ForScope("own")),
            Grant("u:ana", c1, "expense.read", "expense", AccessRule.ForScope("own")),
            // Ana, company 2: a different permission set in a different context. Only her own vacations, Reason visible.
            Grant("u:ana", c2, "vacation.read", "vacation", AccessRule.ForScope("own")),

            // Bea, company 1: her department's employees without Salary, her department's vacations, and expenses
            // of department 1 through the named path "DepartmentId".
            Grant("u:bea", c1, "employee.read", "employee", AccessRule.ForScope("department", nameof(Employee.Salary))),
            Grant("u:bea", c1, "vacation.read", "vacation", AccessRule.ForScope("department")),
            Grant("u:bea", c1, "expense.read", "expense", AccessRule.ForValues("DepartmentId", new[] { 1 })),
            Grant("u:bea", c1, "department.read", "department", AccessRule.ForScope("department")),

            // Carl, company 1: only his own vacations.
            Grant("u:carl", c1, "vacation.read", "vacation", AccessRule.ForScope("own")),

            // Dani, company 2 only.
            Grant("u:dani", c2, "vacation.read", "vacation", AccessRule.ForScope("department")),

            // Luis: an explicit list of vacation ids (Values rule).
            Grant("u:luis", c1, "vacation.read", "vacation", AccessRule.ForValues(nameof(Vacation.Id), new[] { 1, 3, 4 })),

            // Eva: expenses that match conditions (Fields rule): 0..1000 and Open or Approved.
            Grant("u:eva", c1, "expense.read", "expense", AccessRule.ForFields(
                FieldCondition.Of(nameof(Expense.Amount), FieldOperator.Between, 0, 1000),
                FieldCondition.Of(nameof(Expense.Status), FieldOperator.In, "Open", "Approved"))),

            // Role "hr", company 1 only: everything on vacations, employees, departments and expenses.
            Grant("r:hr", c1, "vacation.read", "vacation", AccessRule.All()),
            Grant("r:hr", c1, "vacation.create", "vacation", AccessRule.All()),
            Grant("r:hr", c1, "vacation.update", "vacation", AccessRule.All()),
            Grant("r:hr", c1, "vacation.delete", "vacation", AccessRule.All()),
            Grant("r:hr", c1, "employee.read", "employee", AccessRule.All()),
            Grant("r:hr", c1, "department.read", "department", AccessRule.All()),
            Grant("r:hr", c1, "expense.read", "expense", AccessRule.All()),

            // Machine client "payroll": a null context means every company.
            Grant("m:payroll", null, "vacation.read", "vacation", AccessRule.All()),
            Grant("m:payroll", null, "employee.read", "employee", AccessRule.All()));
    }

    private static async Task SeedBranchAsync(SampleDb db, CancellationToken ct)
    {
        // A second tenant database where the same subject key "u:ana" has different grants. With a partitioned
        // grant cache, each tenant keeps its own cache entry.
        await InsertAsync(db, ct, new Department { Id = 1, CompanyId = 1, Name = "Branch office" });
        await InsertAsync(db, ct,
            new Employee { Id = 1, CompanyId = 1, UserId = "ana", DepartmentId = 1, Name = "Ana (branch)", Salary = 2000 },
            new Employee { Id = 2, CompanyId = 1, UserId = "zoe", DepartmentId = 1, Name = "Zoe", Salary = 2100 });
        await InsertAsync(db, ct,
            new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Branch trip", IsPublic = false },
            new Vacation { Id = 2, CompanyId = 1, EmployeeId = 2, Reason = "Branch holiday", IsPublic = false });
        await InsertAsync(db, ct,
            Grant("u:ana", "1", "vacation.read", "vacation", AccessRule.All()));
    }

    private static AccessGrant Grant(string subject, string? context, string permission, string entity, AccessRule rule)
        => AccessGrant.Create(subject, context, permission, entity, rule);

    private static async Task InsertAsync<T>(SampleDb db, CancellationToken ct, params T[] rows)
        where T : class
    {
        db.Set<T>().AddRange(rows);
        // Grants are inserted without explicit keys; only the domain rows need IDENTITY_INSERT.
        var sqlServer = db.Database.IsSqlServer() && typeof(T) != typeof(AccessGrant);
        // The table name comes from the EF model, never from user input.
        var table = db.Model.FindEntityType(typeof(T))!.GetTableName();
        if (sqlServer)
        {
#pragma warning disable EF1003
            await db.Database.ExecuteSqlRawAsync("SET IDENTITY_INSERT [" + table + "] ON", ct);
        }

        await db.SaveChangesAsync(ct);
        if (sqlServer)
        {
            await db.Database.ExecuteSqlRawAsync("SET IDENTITY_INSERT [" + table + "] OFF", ct);
#pragma warning restore EF1003
        }
    }
}
