namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The access configuration: protected entities, scopes, events and global behaviors.
/// </summary>
/// <remarks>
/// Build it once at startup and share it (it is registered as a singleton). Do not change it after the first query.
/// </remarks>
public sealed class AccessOptions
{
    private readonly Dictionary<Type, EntityAccessConfig> _entities = [];
    private readonly Dictionary<string, ScopeDefinition> _scopes = [];

    /// <summary>Gets or sets what happens when there is no subject. The default is <see cref="MissingIdentityBehavior.Deny"/>.</summary>
    public MissingIdentityBehavior MissingIdentity { get; set; } = MissingIdentityBehavior.Deny;

    /// <summary>
    /// Gets or sets what happens when an entity is bound to a context and there is no active context. The default is
    /// <see cref="MissingIdentityBehavior.Deny"/>.
    /// </summary>
    public MissingIdentityBehavior MissingContext { get; set; } = MissingIdentityBehavior.Deny;

    /// <summary>Gets the events raised while filters are built.</summary>
    public AccessEvents Events { get; } = new();

    /// <summary>
    /// Gets or sets who may use <c>IgnoreAccessFilter()</c> for a given entity type. Nobody may by default. Every use is
    /// reported through <see cref="AccessEvents.OnAfterAccessFilter"/> with <see cref="AccessDecisions.Ignored"/> so it
    /// can be audited.
    /// </summary>
    public Func<IAccessContext, Type, bool> CanIgnoreAccessFilter { get; set; } = (_, _) => false;

    /// <summary>
    /// Gets or sets what happens when a write is denied. Entities can override it. The default is
    /// <see cref="WriteDeniedBehavior.Throw"/>.
    /// </summary>
    public Func<WriteDeniedContext, WriteDeniedBehavior> OnWriteDenied { get; set; } = _ => WriteDeniedBehavior.Throw;

    /// <summary>
    /// Registers a named scope: rows of <typeparamref name="TSource"/> link a subject to a value, and a
    /// <see cref="RuleKind.Scope"/> rule allows the entity rows whose scope path matches one of those values.
    /// </summary>
    /// <typeparam name="TSource">The linking entity, for example <c>Employee</c>.</typeparam>
    /// <param name="name">The scope name used in rules, for example <c>department</c>.</param>
    /// <param name="subjectProperty">The property that holds the subject id, for example <c>UserId</c>.</param>
    /// <param name="valueProperty">The property whose value is compared, for example <c>DepartmentId</c>.</param>
    /// <param name="contextProperty">The property that must match the active context, if any.</param>
    /// <returns>This instance.</returns>
    public AccessOptions Scope<TSource>(string name, string subjectProperty, string valueProperty, string? contextProperty = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectProperty);
        ArgumentException.ThrowIfNullOrWhiteSpace(valueProperty);
        _scopes[name] = new ScopeDefinition
        {
            SourceType = typeof(TSource),
            SubjectProperty = subjectProperty,
            ValueProperty = valueProperty,
            ContextProperty = contextProperty,
        };
        return this;
    }

    /// <summary>
    /// Protects an entity, using its type name as the stable name.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="configure">Configures the entity.</param>
    /// <returns>This instance.</returns>
    public AccessOptions Entity<T>(Action<EntityAccessBuilder<T>> configure)
        where T : class
        => Entity(typeof(T).Name, configure);

    /// <summary>
    /// Protects an entity.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="name">The stable name stored in <see cref="AccessGrant.Entity"/>. It must be unique.</param>
    /// <param name="configure">Configures the entity.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="InvalidOperationException">Another entity type already uses <paramref name="name"/>.</exception>
    public AccessOptions Entity<T>(string name, Action<EntityAccessBuilder<T>> configure)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        var clash = _entities.Values.FirstOrDefault(c => c.Name == name && c.EntityType != typeof(T));
        if (clash is not null)
        {
            throw new InvalidOperationException(
                $"The name '{name}' is already used by {clash.EntityType.FullName}. Use Entity<{typeof(T).Name}>(\"otherName\", ...).");
        }

        var builder = new EntityAccessBuilder<T>();
        builder.Config.Name = name;
        configure(builder);
        _entities[typeof(T)] = builder.Config;
        return this;
    }

    /// <summary>
    /// Returns the stable name registered for an entity type.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <returns>The name used in <see cref="AccessGrant.Entity"/>.</returns>
    /// <exception cref="InvalidOperationException">The type is not registered.</exception>
    public string EntityName<T>() => GetConfig(typeof(T))?.Name
        ?? throw new InvalidOperationException($"{typeof(T).Name} is not registered in AccessOptions.");

    /// <summary>
    /// Returns the configuration of an entity by its stable name.
    /// </summary>
    /// <param name="name">The stable name.</param>
    /// <returns>The configuration, or <see langword="null"/> if no entity uses that name.</returns>
    public EntityAccessConfig? GetConfigByName(string name) => _entities.Values.FirstOrDefault(c => c.Name == name);

    internal bool IsProtected(Type type) => _entities.ContainsKey(type);

    internal EntityAccessConfig? GetConfig(Type type) => _entities.GetValueOrDefault(type);

    internal bool HasScope(string name) => _scopes.ContainsKey(name);

    internal ScopeDefinition GetScope(string name) => _scopes.TryGetValue(name, out var scope)
        ? scope
        : throw new InvalidOperationException($"Scope '{name}' is not registered.");
}
