using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

/// <summary>Identifica un conjunto de asignaciones: sujeto + contexto + permiso + entidad. ContextKey null = "cualquier contexto".</summary>
public readonly record struct AccessGrantKey(string SubjectKey, string? ContextKey, string Permission, string Entity);

/// <summary>
/// Gestión de asignaciones. Varias reglas bajo la misma clave se combinan con OR al filtrar.
/// Los cambios no afectan a un AccessContext ya cargado: hay que volver a llamar a LoadGrantsAsync.
/// </summary>
public interface IAccessGrantAdmin
{
    /// <summary>Añade una asignación. Es idempotente: si ya existe la misma regla bajo esa clave, devuelve la existente.</summary>
    Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken ct = default);

    /// <summary>Quita una asignación concreta por Id. Devuelve true si existía.</summary>
    Task<bool> RevokeAsync(int grantId, CancellationToken ct = default);

    /// <summary>Quita todas las asignaciones de esa clave exacta. Devuelve cuántas quitó.</summary>
    Task<int> RevokeAsync(AccessGrantKey key, CancellationToken ct = default);

    /// <summary>Quita todas las asignaciones de un sujeto en cualquier contexto (baja de usuario). Devuelve cuántas quitó.</summary>
    Task<int> RevokeAllAsync(string subjectKey, CancellationToken ct = default);

    /// <summary>Sustituye todo lo que hubiera bajo la clave por las reglas dadas (ninguna = equivale a revocar). Atómico.</summary>
    Task<IReadOnlyList<AccessGrant>> ReplaceAsync(AccessGrantKey key, IEnumerable<AccessRule> rules, CancellationToken ct = default);
}

/// <param name="options">Si se pasa, cada grant se valida contra la configuración antes de guardarse.</param>
public sealed class EfAccessGrantAdmin(DbContext db, AccessOptions? options = null) : IAccessGrantAdmin
{
    private void Validate(AccessGrantKey key, AccessRule rule)
    {
        if (options is not null) AccessGrantValidator.EnsureValid(options, key, rule, db.Model);
    }

    private IQueryable<AccessGrant> ByKey(AccessGrantKey k) => db.Set<AccessGrant>()
        .Where(g => g.SubjectKey == k.SubjectKey && g.ContextKey == k.ContextKey && g.Permission == k.Permission && g.Entity == k.Entity);

    public async Task<AccessGrant> GrantAsync(AccessGrantKey key, AccessRule rule, CancellationToken ct = default)
    {
        Validate(key, rule);
        var json = rule.ToJson();
        var existing = await ByKey(key).FirstOrDefaultAsync(g => g.RuleJson == json, ct);
        if (existing is not null) return existing;
        var grant = AccessGrant.Create(key.SubjectKey, key.ContextKey, key.Permission, key.Entity, rule);
        db.Set<AccessGrant>().Add(grant);
        await db.SaveChangesAsync(ct);
        return grant;
    }

    public async Task<bool> RevokeAsync(int grantId, CancellationToken ct = default)
    {
        var g = await db.Set<AccessGrant>().FindAsync([grantId], ct);
        if (g is null) return false;
        db.Remove(g);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> RevokeAsync(AccessGrantKey key, CancellationToken ct = default)
    {
        var list = await ByKey(key).ToListAsync(ct);
        db.RemoveRange(list);
        await db.SaveChangesAsync(ct);
        return list.Count;
    }

    public async Task<int> RevokeAllAsync(string subjectKey, CancellationToken ct = default)
    {
        var list = await db.Set<AccessGrant>().Where(g => g.SubjectKey == subjectKey).ToListAsync(ct);
        db.RemoveRange(list);
        await db.SaveChangesAsync(ct);
        return list.Count;
    }

    public async Task<IReadOnlyList<AccessGrant>> ReplaceAsync(AccessGrantKey key, IEnumerable<AccessRule> rules, CancellationToken ct = default)
    {
        rules = rules.ToList();
        foreach (var r in rules) Validate(key, r);
        db.RemoveRange(await ByKey(key).ToListAsync(ct));
        var added = new List<AccessGrant>();
        foreach (var json in rules.Select(r => r.ToJson()).Distinct())
        {
            var g = new AccessGrant { SubjectKey = key.SubjectKey, ContextKey = key.ContextKey, Permission = key.Permission, Entity = key.Entity, RuleJson = json };
            added.Add(g);
            db.Set<AccessGrant>().Add(g);
        }
        await db.SaveChangesAsync(ct); // una sola SaveChanges = una transacción
        return added;
    }
}
