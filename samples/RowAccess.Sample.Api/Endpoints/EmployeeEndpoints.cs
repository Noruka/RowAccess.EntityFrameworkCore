using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Data;
using RowAccess.Sample.Api.Domain;

namespace RowAccess.Sample.Api.Endpoints;

public sealed record EmployeeInput(int CompanyId, int DepartmentId, string UserId, string Name, int Salary);

public static class EmployeeEndpoints
{
    public static void MapEmployeeEndpoints(this IEndpointRouteBuilder app)
    {
        var employees = app.MapGroup("/employees").WithTags("Employees");

        // Denied columns: Salary comes back as 0 (the default) when hidden.
        employees.MapGet("/", async (SampleDb db) =>
            await db.Employees.ApplyAccessFilter()
                .OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.CompanyId, e.DepartmentId, e.Name, e.Salary })
                .ToListAsync());

        // Collection navigation: each employee's vacations are filtered by the vacation rules.
        employees.MapGet("/with-vacations", async (SampleDb db) =>
            await db.Employees.ApplyAccessFilter()
                .OrderBy(e => e.Id)
                .Select(e => new
                {
                    e.Id,
                    e.Name,
                    VacationCount = e.Vacations.Count,
                    Vacations = e.Vacations.OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason }).ToList(),
                })
                .ToListAsync());

        // Include of a protected collection: filtered as well. Materialises entities, so a denied column on either
        // side fails with DeniedColumnException.
        employees.MapGet("/include-vacations", async (SampleDb db) =>
            (await db.Employees.ApplyAccessFilter().Include(e => e.Vacations).OrderBy(e => e.Id).ToListAsync())
                .Select(e => new { e.Id, e.Name, Vacations = e.Vacations.OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason }) }));

        // Employee is ReadOnly(): creating one is denied whatever the grants say.
        employees.MapPost("/", async (SampleDb db, EmployeeInput input) =>
        {
            db.Employees.Add(new Employee
            {
                CompanyId = input.CompanyId,
                DepartmentId = input.DepartmentId,
                UserId = input.UserId,
                Name = input.Name,
                Salary = input.Salary,
            });
            await db.SaveChangesAsync();
            return Results.Created();
        });

        // Nested collections: departments -> employees -> vacations, each level with its own rules.
        app.MapGet("/departments", async (SampleDb db) =>
            await db.Departments.ApplyAccessFilter()
                .OrderBy(d => d.Id)
                .Select(d => new
                {
                    d.Id,
                    d.Name,
                    Employees = d.Employees.OrderBy(e => e.Id).Select(e => new
                    {
                        e.Id,
                        e.Name,
                        Vacations = e.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToList(),
                    }).ToList(),
                })
                .ToListAsync())
            .WithTags("Departments");

        var expenses = app.MapGroup("/expenses").WithTags("Expenses");

        // Scope, Values through a named path, and Fields rules, depending on the caller.
        expenses.MapGet("/", async (SampleDb db) =>
            await db.Expenses.ApplyAccessFilter()
                .OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.EmployeeId, x.Description, x.Amount, x.Status })
                .ToListAsync());

        // Delete is disabled on Expense: denied even for callers with an "All" read grant.
        expenses.MapDelete("/{id:int}", async (SampleDb db, int id) =>
        {
            db.Expenses.Remove(new Expense { Id = id });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
