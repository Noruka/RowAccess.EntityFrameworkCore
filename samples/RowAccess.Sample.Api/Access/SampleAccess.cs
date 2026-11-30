using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Domain;

namespace RowAccess.Sample.Api.Access;

/// <summary>
/// The shape of the access rules: which entities are protected, how they bind to the context (the company) and how they
/// reach each scope. Who can do what is data: see <see cref="Data.SeedData"/> and the grant administration endpoints.
/// </summary>
public static class SampleAccess
{
    public static AccessOptions Build()
    {
        var options = new AccessOptions()
            // "own": the employee records of the current user in the active company.
            .Scope<Employee>("own", nameof(Employee.UserId), nameof(Employee.Id), nameof(Employee.CompanyId))
            // "department": the departments of the current user in the active company.
            .Scope<Employee>("department", nameof(Employee.UserId), nameof(Employee.DepartmentId), nameof(Employee.CompanyId))

            .Entity<Department>("department", e => e
                .BindContext(d => d.CompanyId)
                .Scope("department", d => d.Id)
                .ReadOnly())

            .Entity<Employee>("employee", e => e
                .BindContext(x => x.CompanyId)
                .Scope("own", x => x.Id)
                .Scope("department", x => x.DepartmentId)
                .ReadOnly())

            .Entity<Vacation>("vacation", e => e
                .BindContext(v => v.CompanyId)
                .Scope("own", v => v.EmployeeId)
                .Scope("department", v => v.Employee.DepartmentId)
                // Anonymous callers only see the public vacations of the requested companies.
                .OnMissingIdentity(PublicVacationsForAnonymousCallers)
                // A denied delete is skipped instead of failing the whole SaveChanges.
                .OnWriteDenied(ctx => ctx.Action == AccessAction.Delete ? WriteDeniedBehavior.Skip : WriteDeniedBehavior.Throw))

            .Entity<Expense>("expense", e => e
                .BindContext(x => x.CompanyId)
                .Scope("own", x => x.EmployeeId)
                // Named path: Values and Fields rules can use "DepartmentId" although Expense has no such column.
                .Path("DepartmentId", x => x.Employee.DepartmentId)
                .Disable(AccessAction.Delete));

        // Only callers with the "auditor" role may skip the filter with IgnoreAccessFilter().
        options.CanIgnoreAccessFilter = (ctx, _) => ctx.Subject?.Roles?.Contains("auditor") == true;
        return options;
    }

    // A Filter decision replaces the whole rule, context binding included, so the predicate restricts the companies
    // itself. Without a context there is nothing to show.
    private static MissingDecision PublicVacationsForAnonymousCallers(MissingIdentityContext ctx)
    {
        var companies = ctx.Access.ContextKeys
            .Select(k => int.TryParse(k, out var id) ? id : (int?)null)
            .OfType<int>()
            .ToList();

        return ctx.Reason == MissingReason.NoSubject && companies.Count > 0
            ? MissingDecision.Filter<Vacation>(v => v.IsPublic && companies.Contains(v.CompanyId))
            : MissingDecision.Deny;
    }
}
