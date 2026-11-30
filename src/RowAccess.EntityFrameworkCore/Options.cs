using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

public enum MissingIdentityBehavior { Deny, Throw, Allow }

/// <summary>Acciones controladas. Cada una tiene su propio permiso y sus propios grants.</summary>
public enum AccessAction { Read, Create, Update, Delete }

/// <summary>Qué hacer cuando una escritura no cumple la regla de su acción. Lo decide el integrador.</summary>
public enum WriteDeniedBehavior
{
    /// <summary>Lanza AccessDeniedException y no se guarda nada (por defecto).</summary>
    Throw,
    /// <summary>Descarta solo esa fila (Added se desasocia; Modified/Deleted vuelven a Unchanged) y guarda el resto.</summary>
    Skip
}

/// <summary>Datos de una escritura denegada, para el handler del integrador.</summary>
public sealed record WriteDeniedContext(
    Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry, AccessAction Action, string Reason, IAccessContext Access);
public enum MissingReason { NoSubject, NoContext }

/// <summary>Decisión ante falta de identidad o contexto. Filter aplica un predicado propio (va al SQL).</summary>
public sealed class MissingDecision
{
    public enum DecisionKind { Deny, Throw, Allow, Filter }
    public DecisionKind Kind { get; }
    public LambdaExpression? Predicate { get; }
    private MissingDecision(DecisionKind kind, LambdaExpression? predicate = null) { Kind = kind; Predicate = predicate; }

    public static MissingDecision Deny { get; } = new(DecisionKind.Deny);
    public static MissingDecision Throw { get; } = new(DecisionKind.Throw);
    public static MissingDecision Allow { get; } = new(DecisionKind.Allow);
    public static MissingDecision Filter<T>(Expression<Func<T, bool>> predicate) => new(DecisionKind.Filter, predicate);
}

public sealed record MissingIdentityContext(Type EntityType, MissingReason Reason, IAccessContext Access);

/// <summary>Definición de un scope con nombre: "lo que el sujeto es/pertenece". Se resuelve como subquery.</summary>
public sealed class ScopeDefinition
{
    public required Type SourceType { get; init; }
    /// <summary>Propiedad de la fuente que contiene el id del sujeto (p. ej. Employee.UserId).</summary>
    public required string SubjectProperty { get; init; }
    /// <summary>Propiedad de la fuente cuyo valor se devuelve (p. ej. Employee.DepartmentId).</summary>
    public required string ValueProperty { get; init; }
    /// <summary>Propiedad de la fuente que debe coincidir con el contexto activo (empresa), si aplica.</summary>
    public string? ContextProperty { get; init; }
}

public sealed class EntityAccessConfig
{
    public required Type EntityType { get; init; }
    /// <summary>Nombre estable con el que se guarda en AccessGrant.Entity (por defecto Type.Name). No cambia al renombrar la clase.</summary>
    public string Name { get; set; } = "";
    /// <summary>Permisos cambiados a mano. Sin cambio, cada acción usa "{Name}.{acción}" (order.read, order.create...).</summary>
    public Dictionary<AccessAction, string> Permissions { get; } = new();
    /// <summary>Acciones desactivadas: se deniegan siempre, haya o no grants.</summary>
    public HashSet<AccessAction> DisabledActions { get; } = new();

    /// <summary>Permiso por defecto de una acción: "{Name}.read", "{Name}.create", "{Name}.update", "{Name}.delete".</summary>
    public static string DefaultPermission(string entityName, AccessAction action)
        => $"{entityName}.{action.ToString().ToLowerInvariant()}";

    /// <summary>Permiso efectivo de la acción, o null si está desactivada.</summary>
    public string? PermissionFor(AccessAction action)
        => DisabledActions.Contains(action) ? null
         : Permissions.TryGetValue(action, out var p) ? p
         : DefaultPermission(Name, action);

    /// <summary>Permisos efectivos de las acciones activas (para validar grants).</summary>
    public IReadOnlyDictionary<AccessAction, string> EffectivePermissions
        => Enum.GetValues<AccessAction>().Select(a => (a, p: PermissionFor(a)))
               .Where(x => x.p is not null).ToDictionary(x => x.a, x => x.p!);
    public Func<WriteDeniedContext, WriteDeniedBehavior>? OnWriteDenied { get; set; }
    /// <summary>Propiedad de la entidad que debe coincidir con el contexto activo (lo que el integrador entienda por contexto).</summary>
    public string? ContextProperty { get; set; }
    public Dictionary<string, LambdaExpression> ScopePaths { get; } = new();
    /// <summary>Rutas con nombre para reglas Values/Fields: "WorkCenterId" → p =&gt; p.Employee.WorkCenterId.</summary>
    public Dictionary<string, LambdaExpression> FieldPaths { get; } = new();

    /// <summary>Tipo del campo que una regla puede usar: ruta con nombre o propiedad directa. Null si no existe.</summary>
    public Type? FieldType(string? name)
        => name is null ? null
         : FieldPaths.TryGetValue(name, out var path) ? path.ReturnType
         : EntityType.GetProperty(name)?.PropertyType;
    public Func<MissingIdentityContext, MissingDecision>? MissingHandler { get; set; }
}

public sealed class EntityAccessBuilder<T> where T : class
{
    internal EntityAccessConfig Config { get; } = new() { EntityType = typeof(T) };

    /// <summary>Equivale a Read(permission).</summary>
    public EntityAccessBuilder<T> Permission(string permission) => Read(permission);
    /// <summary>Cambia el permiso de lectura (por defecto "{nombre}.read").</summary>
    public EntityAccessBuilder<T> Read(string permission) => Set(AccessAction.Read, permission);
    /// <summary>Cambia el permiso de creación (por defecto "{nombre}.create").</summary>
    public EntityAccessBuilder<T> Create(string permission) => Set(AccessAction.Create, permission);
    /// <summary>Cambia el permiso de modificación (por defecto "{nombre}.update").</summary>
    public EntityAccessBuilder<T> Update(string permission) => Set(AccessAction.Update, permission);
    /// <summary>Cambia el permiso de borrado (por defecto "{nombre}.delete").</summary>
    public EntityAccessBuilder<T> Delete(string permission) => Set(AccessAction.Delete, permission);

    /// <summary>Desactiva acciones: se deniegan siempre, aunque alguien asigne grants de ese permiso.</summary>
    public EntityAccessBuilder<T> Disable(params AccessAction[] actions)
    {
        foreach (var a in actions) { Config.DisabledActions.Add(a); Config.Permissions.Remove(a); }
        return this;
    }

    /// <summary>Solo lectura: desactiva Create, Update y Delete.</summary>
    public EntityAccessBuilder<T> ReadOnly() => Disable(AccessAction.Create, AccessAction.Update, AccessAction.Delete);

    private EntityAccessBuilder<T> Set(AccessAction action, string permission)
    {
        if (string.IsNullOrWhiteSpace(permission)) throw new ArgumentException("El permiso no puede estar vacío.", nameof(permission));
        if (Config.DisabledActions.Contains(action))
            throw new InvalidOperationException($"La acción {action} de {typeof(T).Name} está desactivada.");
        Config.Permissions[action] = permission;
        return this;
    }

    /// <summary>Qué hacer si una escritura de esta entidad se deniega (por defecto, el global de AccessOptions).</summary>
    public EntityAccessBuilder<T> OnWriteDenied(Func<WriteDeniedContext, WriteDeniedBehavior> handler)
    {
        Config.OnWriteDenied = handler;
        return this;
    }

    /// <summary>Ata la entidad al contexto activo (empresa, tienda, proyecto... lo que defina el integrador): siempre se
    /// aplica como AND duro. La clave del contexto se convierte al tipo de la propiedad (IParsable: int, Guid, string, enum...).</summary>
    public EntityAccessBuilder<T> BindContext<TKey>(Expression<Func<T, TKey>> property)
    {
        Config.ContextProperty = ((MemberExpression)property.Body).Member.Name;
        return this;
    }

    /// <summary>Cómo llega esta entidad al valor del scope (p. ej. v =&gt; v.Employee.DepartmentId).</summary>
    public EntityAccessBuilder<T> Scope<TValue>(string scope, Expression<Func<T, TValue>> path)
    {
        Config.ScopePaths[scope] = path;
        return this;
    }

    /// <summary>Ruta con nombre que las reglas Values y Fields pueden usar como si fuera una propiedad, para filtrar por un
    /// nivel superior de la jerarquía sin desnormalizar: .Path("WorkCenterId", p =&gt; p.Employee.WorkCenterId).
    /// Solo propiedades y referencias (no colecciones).</summary>
    public EntityAccessBuilder<T> Path<TValue>(string name, Expression<Func<T, TValue>> path)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("El nombre de la ruta no puede estar vacío.", nameof(name));
        if (typeof(T).GetProperty(name) is not null)
            throw new InvalidOperationException($"{typeof(T).Name} ya tiene una propiedad '{name}': usa otro nombre para la ruta.");
        Expression? e = path.Body;
        if (e is UnaryExpression { NodeType: ExpressionType.Convert } u) e = u.Operand;
        while (e is MemberExpression m) e = m.Expression;
        if (e != path.Parameters[0] || path.Body is not (MemberExpression or UnaryExpression))
            throw new InvalidOperationException($"La ruta '{name}' debe ser una cadena de propiedades (p =&gt; p.Nav.Prop).");
        Config.FieldPaths[name] = path;
        return this;
    }

    public EntityAccessBuilder<T> OnMissingIdentity(Func<MissingIdentityContext, MissingDecision> handler)
    {
        Config.MissingHandler = handler;
        return this;
    }
}

public sealed class BeforeAccessFilterArgs(Type entityType, IAccessContext access, Type? navigatedFrom = null, AccessAction action = AccessAction.Read)
{
    public AccessAction Action { get; } = action;
    /// <summary>No null cuando el filtro se calcula para aplicarlo al navegar desde otra entidad protegida.</summary>
    public Type? NavigatedFrom { get; } = navigatedFrom;
    public Type EntityType { get; } = entityType;
    public IAccessContext Access { get; } = access;
    /// <summary>Saltarse el filtro por completo (se anota en After).</summary>
    public bool Bypass { get; set; }
    internal List<LambdaExpression> Extra { get; } = new();
    /// <summary>Añade un predicado propio (AND) al filtro calculado.</summary>
    public void AddPredicate<T>(Expression<Func<T, bool>> predicate) => Extra.Add(predicate);
}

public sealed class AfterAccessFilterArgs(Type entityType, IAccessContext access, string decision, Expression? predicate, IReadOnlyList<string> deniedColumns, Type? navigatedFrom = null, AccessAction action = AccessAction.Read)
{
    public AccessAction Action { get; } = action;
    /// <summary>No null cuando el filtro se calcula para aplicarlo al navegar desde otra entidad protegida.</summary>
    public Type? NavigatedFrom { get; } = navigatedFrom;
    public Type EntityType { get; } = entityType;
    public IAccessContext Access { get; } = access;
    /// <summary>Rules, Bypass, EventBypass, Deny, MissingAllow, MissingFilter...</summary>
    public string Decision { get; } = decision;
    public Expression? Predicate { get; } = predicate;
    public IReadOnlyList<string> DeniedColumns { get; } = deniedColumns;
}

public sealed class AccessEvents
{
    public event Action<BeforeAccessFilterArgs>? OnBeforeAccessFilter;
    public event Action<AfterAccessFilterArgs>? OnAfterAccessFilter;
    internal void RaiseBefore(BeforeAccessFilterArgs a) => OnBeforeAccessFilter?.Invoke(a);
    internal void RaiseAfter(AfterAccessFilterArgs a) => OnAfterAccessFilter?.Invoke(a);
}

public sealed class AccessOptions
{
    private readonly Dictionary<Type, EntityAccessConfig> _entities = new();
    private readonly Dictionary<string, ScopeDefinition> _scopes = new();

    public MissingIdentityBehavior MissingIdentity { get; set; } = MissingIdentityBehavior.Deny;
    public MissingIdentityBehavior MissingContext { get; set; } = MissingIdentityBehavior.Deny;
    public AccessEvents Events { get; } = new();
    /// <summary>Quién puede usar IgnoreAccessFilter() (por defecto, nadie). Cada uso se notifica en OnAfterAccessFilter con
    /// Decision = "Ignored" para auditarlo.</summary>
    public Func<IAccessContext, Type, bool> CanIgnoreAccessFilter { get; set; } = (_, _) => false;

    /// <summary>Comportamiento global ante una escritura denegada (cada entidad puede sobrescribirlo).</summary>
    public Func<WriteDeniedContext, WriteDeniedBehavior> OnWriteDenied { get; set; } = _ => WriteDeniedBehavior.Throw;

    public AccessOptions Scope<TSource>(string name, string subjectProperty, string valueProperty, string? contextProperty = null)
    {
        _scopes[name] = new ScopeDefinition
        {
            SourceType = typeof(TSource),
            SubjectProperty = subjectProperty,
            ValueProperty = valueProperty,
            ContextProperty = contextProperty
        };
        return this;
    }

    public AccessOptions Entity<T>(Action<EntityAccessBuilder<T>> configure) where T : class
        => Entity(typeof(T).Name, configure);

    /// <param name="name">Nombre estable de la entidad en la tabla de grants. Debe ser único.</param>
    public AccessOptions Entity<T>(string name, Action<EntityAccessBuilder<T>> configure) where T : class
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("El nombre de la entidad no puede estar vacío.", nameof(name));
        var clash = _entities.Values.FirstOrDefault(c => c.Name == name && c.EntityType != typeof(T));
        if (clash is not null)
            throw new InvalidOperationException(
                $"El nombre '{name}' ya lo usa {clash.EntityType.FullName}. Usa Entity<{typeof(T).Name}>(\"otroNombre\", ...).");
        var b = new EntityAccessBuilder<T>();
        b.Config.Name = name;
        configure(b);
        _entities[typeof(T)] = b.Config;
        return this;
    }

    /// <summary>Nombre estable registrado para el tipo (el que se usa en AccessGrant.Entity).</summary>
    public string EntityName<T>() => GetConfig(typeof(T))?.Name
        ?? throw new InvalidOperationException($"{typeof(T).Name} no está registrada en AccessOptions.");

    internal bool IsProtected(Type t) => _entities.ContainsKey(t);
    internal EntityAccessConfig? GetConfig(Type t) => _entities.GetValueOrDefault(t);
    /// <summary>Configuración de una entidad por su nombre estable (el de los grants).</summary>
    public EntityAccessConfig? GetConfigByName(string name) => _entities.Values.FirstOrDefault(c => c.Name == name);
    internal bool HasScope(string name) => _scopes.ContainsKey(name);
    internal ScopeDefinition GetScope(string name) => _scopes.TryGetValue(name, out var s)
        ? s : throw new InvalidOperationException($"Scope '{name}' no registrado");
}

/// <summary>Marcadores que el interceptor elimina antes de que EF vea la consulta.
/// Si el interceptor no está registrado, EF falla al traducirlos: fail-closed.</summary>
public static class AccessMarkers
{
    internal static readonly System.Reflection.MethodInfo GuardMethod =
        typeof(AccessMarkers).GetMethod(nameof(Guard))!;
    internal static readonly System.Reflection.MethodInfo InternalMethod =
        typeof(AccessMarkers).GetMethod(nameof(Internal))!;
    internal static readonly System.Reflection.MethodInfo GuardUpdateMethod =
        typeof(AccessMarkers).GetMethod(nameof(GuardUpdate))!;
    internal static readonly System.Reflection.MethodInfo GuardDeleteMethod =
        typeof(AccessMarkers).GetMethod(nameof(GuardDelete))!;
    internal static readonly System.Reflection.MethodInfo TrustedMethod =
        typeof(AccessMarkers).GetMethod(nameof(Trusted))!;
    internal static readonly System.Reflection.MethodInfo FilterMethod =
        typeof(AccessMarkers).GetMethod(nameof(Filter))!;
    internal static readonly System.Reflection.MethodInfo NavMethod =
        typeof(AccessMarkers).GetMethod(nameof(Nav))!;

    /// <summary>Marca la consulta como protegida. Las columnas denegadas viajan como ESTRUCTURA del árbol
    /// (x =&gt; new object[]{ x, x.Reason }), no como constante: EF parametriza las constantes, y un parámetro no
    /// se puede leer al compilar. Así además entran en la clave de la caché de consultas.</summary>
    /// <param name="navigations">x =&gt; new object[]{ x, Nav(x, e =&gt; filtro, e =&gt; new object[]{ e, e.Salary }), ... }: filtro y columnas
    /// denegadas de cada entidad protegida alcanzable por navegación. También viaja como estructura (entra en la caché).</param>
    public static IQueryable<T> Guard<T>(IQueryable<T> source, Expression<Func<T, object?>> denied, Expression<Func<T, object?>> navigations)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Como Guard, pero con las reglas de Update: solo vale como origen de ExecuteUpdate.</summary>
    public static IQueryable<T> GuardUpdate<T>(IQueryable<T> source, Expression<Func<T, object?>> denied, Expression<Func<T, object?>> navigations)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Como Guard, pero con las reglas de Delete: solo vale como origen de ExecuteDelete.</summary>
    public static IQueryable<T> GuardDelete<T>(IQueryable<T> source, Expression<Func<T, object?>> denied, Expression<Func<T, object?>> navigations)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Consulta interna de la librería (validación de escrituras): ni se reescribe ni se comprueba.</summary>
    public static IQueryable<T> Trusted<T>(IQueryable<T> source)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Filtro generado por la librería (Where de confianza): el interceptor no reescribe navegaciones dentro.</summary>
    public static IQueryable<T> Filter<T>(IQueryable<T> source, Expression<Func<T, bool>> predicate)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Entrada de navegación dentro de Guard. El primer argumento ata la llamada al parámetro para que EF no la evalúe.</summary>
    public static object Nav<TSource, TTarget>(TSource source, Expression<Func<TTarget, bool>> predicate, Expression<Func<TTarget, object?>> denied)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");

    /// <summary>Marca una subquery interna de la librería (no pasa por el guard).</summary>
    public static IQueryable<T> Internal<T>(IQueryable<T> source)
        => throw new NotSupportedException("RowAccess: falta registrar AccessQueryInterceptor en el DbContext.");
}
