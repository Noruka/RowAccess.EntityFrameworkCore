using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Data;
using RowAccess.Sample.Api.Domain;

namespace RowAccess.Sample.Api.Endpoints;

public sealed record VacationDto(int Id, int CompanyId, int EmployeeId, string? Reason, bool IsPublic);

public sealed record VacationInput(int CompanyId, int EmployeeId, string Reason, bool IsPublic);

public static class VacationEndpoints
{
    public static void MapVacationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/vacations").WithTags("Vacations");

        // Filtered read. Denied columns come back as null.
        group.MapGet("/", async (SampleDb db) =>
            await db.Vacations.ApplyAccessFilter()
                .OrderBy(v => v.Id)
                .Select(v => new VacationDto(v.Id, v.CompanyId, v.EmployeeId, v.Reason, v.IsPublic))
                .ToListAsync());

        // Materialises whole entities: fails with DeniedColumnException when a column is denied.
        group.MapGet("/entities", async (SampleDb db) =>
            await db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).ToListAsync());

        // Forgets the filter: always fails closed with UnguardedQueryException.
        group.MapGet("/unfiltered", async (SampleDb db) =>
            await db.Vacations.OrderBy(v => v.Id).ToListAsync());

        // Explicit, authorised opt-out: only the "auditor" role (AccessOptions.CanIgnoreAccessFilter).
        group.MapGet("/ignore-filter", async (SampleDb db) =>
            await db.Vacations.IgnoreAccessFilter()
                .OrderBy(v => v.Id)
                .Select(v => new VacationDto(v.Id, v.CompanyId, v.EmployeeId, v.Reason, v.IsPublic))
                .ToListAsync());

        // Filtering on a denied column throws instead of silently dropping the condition.
        group.MapGet("/search", async (SampleDb db, string reason) =>
            await db.Vacations.ApplyAccessFilter()
                .Where(v => v.Reason.Contains(reason))
                .OrderBy(v => v.Id)
                .Select(v => new VacationDto(v.Id, v.CompanyId, v.EmployeeId, v.Reason, v.IsPublic))
                .ToListAsync());

        // Reference navigation: the vacation stays visible, the employee's data is null when the caller cannot read it.
        group.MapGet("/with-employee", async (SampleDb db) =>
            await db.Vacations.ApplyAccessFilter()
                .OrderBy(v => v.Id)
                .Select(v => new { v.Id, v.EmployeeId, EmployeeName = v.Employee.Name })
                .ToListAsync());

        // Join of two protected sets: each side keeps its own rules.
        group.MapGet("/join-employees", async (SampleDb db) =>
            await db.Vacations.ApplyAccessFilter()
                .Join(db.Employees.ApplyAccessFilter(), v => v.EmployeeId, e => e.Id, (v, e) => new { VacationId = v.Id, EmployeeName = e.Name })
                .OrderBy(x => x.VacationId)
                .ToListAsync());

        // GroupBy over the filtered rows.
        group.MapGet("/count-by-employee", async (SampleDb db) =>
            await db.Vacations.ApplyAccessFilter()
                .GroupBy(v => v.EmployeeId)
                .OrderBy(g => g.Key)
                .Select(g => new { EmployeeId = g.Key, Count = g.Count() })
                .ToListAsync());

        // Create: the new row must satisfy the Create rule.
        group.MapPost("/", async (SampleDb db, VacationInput input) =>
        {
            var vacation = new Vacation
            {
                CompanyId = input.CompanyId,
                EmployeeId = input.EmployeeId,
                Reason = input.Reason,
                IsPublic = input.IsPublic,
            };
            db.Vacations.Add(vacation);
            await db.SaveChangesAsync();
            return Results.Created($"/vacations/{vacation.Id}", new VacationDto(vacation.Id, vacation.CompanyId, vacation.EmployeeId, vacation.Reason, vacation.IsPublic));
        });

        // Update: the stored row must satisfy the Update rule before the change, and the new values after it.
        group.MapPut("/{id:int}", async (SampleDb db, int id, VacationInput input) =>
        {
            db.Vacations.Update(new Vacation
            {
                Id = id,
                CompanyId = input.CompanyId,
                EmployeeId = input.EmployeeId,
                Reason = input.Reason,
                IsPublic = input.IsPublic,
            });
            await db.SaveChangesAsync();
            return Results.Ok(new VacationDto(id, input.CompanyId, input.EmployeeId, input.Reason, input.IsPublic));
        });

        // Delete several rows with SaveChanges. Vacation is configured with OnWriteDenied = Skip for deletes, so the
        // denied rows are skipped and the rest are deleted.
        group.MapDelete("/", async (SampleDb db, string ids) =>
        {
            var stubs = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse)
                .Select(id => new Vacation { Id = id })
                .ToList();
            db.Vacations.RemoveRange(stubs);
            await db.SaveChangesAsync();
            return Results.Ok(new
            {
                Deleted = stubs.Where(v => db.Entry(v).State == EntityState.Detached).Select(v => v.Id),
                Skipped = stubs.Where(v => db.Entry(v).State != EntityState.Detached).Select(v => v.Id),
            });
        });

        // Bulk update: ExecuteUpdate must start from the Update filter and only touches the rows it allows.
        group.MapPost("/make-public", async (SampleDb db) =>
        {
            var affected = await db.Vacations.ApplyAccessFilter(AccessAction.Update)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.IsPublic, true));
            return Results.Ok(new { Affected = affected });
        });

        // Bulk delete with the wrong filter (Read instead of Delete): rejected.
        group.MapPost("/bulk-delete-with-read-filter", async (SampleDb db) =>
        {
            var affected = await db.Vacations.ApplyAccessFilter().ExecuteDeleteAsync();
            return Results.Ok(new { Affected = affected });
        });
    }
}
