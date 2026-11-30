namespace RowAccess.EntityFrameworkCore;

public enum SubjectKind { User, Machine }

/// <summary>Quién pide: un usuario o una app M2M. Roles opcionales (se mapean a claves de concesión "r:rol").</summary>
public sealed record AccessSubject(string Id, SubjectKind Kind = SubjectKind.User, IReadOnlyList<string>? Roles = null)
{
    public IReadOnlyList<string> GrantKeys()
    {
        var keys = new List<string> { (Kind == SubjectKind.Machine ? "m:" : "u:") + Id };
        if (Roles is not null) keys.AddRange(Roles.Select(r => "r:" + r));
        return keys;
    }
}

/// <summary>Contexto de acceso de la petición (scoped). Lo rellena el middleware o <c>Use(...)</c> fuera de HTTP.</summary>
public interface IAccessContext
{
    AccessSubject? Subject { get; }
    /// <summary>Contexto activo principal (lo que el integrador defina: empresa, tienda...). Null = sin contexto.</summary>
    string? ContextKey { get; }
    /// <summary>Contextos activos a la vez (p. ej. "todas mis empresas"). Cada uno aplica sus propios grants: OR de (contexto AND regla).</summary>
    IReadOnlyList<string> ContextKeys => ContextKey is null ? [] : [ContextKey];
    /// <summary>Bypass explícito (superadmin / sistema). Se anota en el evento After.</summary>
    bool Bypass { get; }
    IReadOnlyList<AccessGrant> Grants { get; }
}

public sealed class AccessContext : IAccessContext
{
    public AccessSubject? Subject { get; set; }
    private IReadOnlyList<string> _contextKeys = [];
    /// <summary>Asignar un único contexto. Con varios activos devuelve el primero.</summary>
    public string? ContextKey
    {
        get => _contextKeys.Count > 0 ? _contextKeys[0] : null;
        set => _contextKeys = value is null ? [] : [value];
    }
    public IReadOnlyList<string> ContextKeys
    {
        get => _contextKeys;
        set => _contextKeys = value.Distinct(StringComparer.Ordinal).ToList();
    }
    public bool Bypass { get; set; }
    public IReadOnlyList<AccessGrant> Grants { get; private set; } = Array.Empty<AccessGrant>();

    public void SetGrants(IEnumerable<AccessGrant> grants) => Grants = grants.ToList();

    /// <summary>Carga las concesiones del sujeto en el contexto activo (async, una vez por petición).</summary>
    public async Task LoadGrantsAsync(IAccessGrantStore store, CancellationToken ct = default)
        => Grants = Subject is null
            ? Array.Empty<AccessGrant>()
            : await store.LoadAsync(Subject.GrantKeys(), ContextKeys, ct);
}

/// <summary>El DbContext de la app lo implementa para que <c>db.Set.ApplyAccessFilter()</c> no necesite argumentos.</summary>
public interface IAccessDbContext
{
    IAccessContext AccessContext { get; }
    AccessOptions AccessOptions { get; }
}

/// <summary>Para DbContext con pooling (AddPooledDbContextFactory/AddDbContextPool): el contexto de acceso no puede ir en el
/// constructor. Lo asigna <see cref="AccessDbContextFactory{TContext}"/> al prestar la instancia, y la instancia debe
/// limpiarlo al devolverse al pool (en Dispose/DisposeAsync). Sin contexto asignado se comporta como "sin identidad".</summary>
public interface IPoolableAccessDbContext : IAccessDbContext
{
    void SetAccessContext(IAccessContext? access);
}

/// <summary>Contexto vacío: sin sujeto ni contexto (aplica MissingIdentity, Deny por defecto).</summary>
public sealed class EmptyAccessContext : IAccessContext
{
    public static EmptyAccessContext Instance { get; } = new();
    public AccessSubject? Subject => null;
    public string? ContextKey => null;
    public bool Bypass => false;
    public IReadOnlyList<AccessGrant> Grants => [];
}

public class AccessControlException(string message) : Exception(message);
public sealed class AccessContextMissingException(string message) : AccessControlException(message);
public sealed class UnguardedQueryException(string message) : AccessControlException(message);
public sealed class DeniedColumnException(string message) : AccessControlException(message);
public sealed class AccessDeniedException(string message) : AccessControlException(message);
