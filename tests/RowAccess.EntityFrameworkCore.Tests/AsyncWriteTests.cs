using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Validación de escrituras en la ruta async y comprobación de "fila guardada" por lotes.</summary>
public class AsyncWriteTests(ITestOutputHelper output)
{
    private const string Update = "vacations.update", Delete = "vacations.delete";
    private static AccessGrant G(string subject, string? ctx, string permission, AccessRule rule)
        => AccessGrant.Create(subject, ctx, permission, nameof(Vacation), rule);

    private static int StoredChecks(TestEnv env, int from) => env.Commands.Skip(from)
        .Count(c => c.Contains("FROM", StringComparison.OrdinalIgnoreCase)
                    && c.Contains("Vacations", StringComparison.OrdinalIgnoreCase)
                    && !c.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                    && !c.Contains("DELETE", StringComparison.OrdinalIgnoreCase));

    private static Vacation Stub(int id, int company, int employee, string reason)
        => new() { Id = id, CompanyId = company, EmployeeId = employee, Reason = reason };

    [Fact]
    public async Task Async_update_checks_all_stored_rows_in_one_query_and_skips_the_denied_one()
    {
        using var env = new TestEnv(vacationExtra: e => e.OnWriteDenied(_ => WriteDeniedBehavior.Skip));
        env.AddGrants(G("u:bea", "1", Update, AccessRule.ForScope("department")));

        await using (var bea = env.As("bea", "1"))
        {
            // 1, 2, 3: su departamento. 4: Carl, otro departamento → se descarta (Skip).
            foreach (var v in new[] { Stub(1, 1, 1, "Boda"), Stub(2, 1, 1, "Viaje"), Stub(3, 1, 2, "Baja médica"), Stub(4, 1, 3, "Vacaciones") })
                bea.Vacations.Attach(v).Entity.IsPublic = true;

            var before = env.Commands.Count;
            await bea.SaveChangesAsync();
            var stored = StoredChecks(env, before);
            output.WriteLine($"consultas de fila guardada: {stored}");
            Assert.Equal(1, stored); // 4 filas, 1 consulta
        }

        await using var check = env.AsBypass();
        var pub = await check.Vacations.ApplyAccessFilter().Where(v => v.CompanyId == 1).OrderBy(v => v.Id)
            .Select(v => new { v.Id, v.IsPublic }).ToListAsync();
        Assert.Equal([true, true, true, false], pub.Select(p => p.IsPublic));
    }

    [Fact]
    public async Task Async_path_denies_like_the_sync_path()
    {
        using var env = new TestEnv();
        env.AddGrants(G("u:ana", "2", Update, AccessRule.ForScope("own")),
                      G("u:ana", "2", Delete, AccessRule.ForScope("own")));

        await using (var ana = env.As("ana", "2"))
        {
            ana.Vacations.Attach(Stub(5, 2, 4, "Operación")).Entity.Reason = "x"; // fila de otro
            await Assert.ThrowsAsync<AccessDeniedException>(() => ana.SaveChangesAsync());
        }
        await using (var ana = env.As("ana", "2"))
        {
            var mine = await ana.Vacations.ApplyAccessFilter().SingleAsync(v => v.Id == 6);
            mine.EmployeeId = 4; // la sacaría de su ámbito (regla con navegación, consulta async por FK)
            await Assert.ThrowsAsync<AccessDeniedException>(() => ana.SaveChangesAsync());
        }
        await using (var ana = env.As("ana", "2"))
        {
            ana.Vacations.Remove(ana.Vacations.Attach(Stub(6, 2, 5, "Verano")).Entity);
            await ana.SaveChangesAsync(); // la suya: se borra
        }
        await using var check = env.AsBypass();
        Assert.False(await check.Vacations.ApplyAccessFilter().AnyAsync(v => v.Id == 6));
    }

    [Fact]
    public async Task Large_batches_are_split_into_chunks()
    {
        using var env = new TestEnv(vacationExtra: e => e.OnWriteDenied(_ => WriteDeniedBehavior.Skip));
        env.AddGrants(G("u:hr", "1", Delete, AccessRule.All()));
        const int n = AccessSaveChangesInterceptor.BatchSize + 20;

        await using (var seed = env.AsBypass())
        {
            for (var i = 0; i < n; i++) seed.Vacations.Add(Stub(1000 + i, 1, 1, "lote"));
            await seed.SaveChangesAsync();
        }
        await using (var hr = env.As("hr", "1"))
        {
            for (var i = 0; i < n; i++) hr.Vacations.Remove(hr.Vacations.Attach(Stub(1000 + i, 1, 1, "lote")).Entity);
            var before = env.Commands.Count;
            await hr.SaveChangesAsync();
            Assert.Equal(2, StoredChecks(env, before)); // 520 claves → 2 lotes
        }
        await using var check = env.AsBypass();
        Assert.Equal(0, await check.Vacations.ApplyAccessFilter().CountAsync(v => v.Reason == "lote"));
    }
}
