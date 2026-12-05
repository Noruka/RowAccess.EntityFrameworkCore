using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The access configuration: protected entities, scopes, events and global behaviors.
/// </summary>
/// <remarks>
/// Build it once at startup and share it (it is registered as a singleton). Do not change it after the first query.
/// </remarks>
public sealed class AccessOptions
{
    private static readonly MethodInfo ApplyConfigurationMethod = typeof(AccessOptions).GetMethod(nameof(ApplyConfiguration))!;

    private readonly Lock _sync = new();
    private readonly HashSet<IModel> _models = [];
    private Dictionary<Type, EntityAccessConfig> _entities = [];

    // Derived entity types of the applied models mapped to the config of their nearest registered ancestor. Kept apart
    // from _entities so that names and grants only see explicit registrations.
    private Dictionary<Type, EntityAccessConfig> _inherited = [];
    private readonly Dictionary<string, ScopeDefinition> _scopes = [];
    private IModel? _lastModel;
    private Func<Type, string> _naming = type => Format(type.Name, EntityNameStyle.LowerCase);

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
    /// Gets or sets what happens when a compiled query (<c>EF.CompileQuery</c>, <c>EF.CompileAsyncQuery</c>) reads a protected
    /// entity. The default is <see cref="CompiledQueryBehavior.Filter"/>.
    /// </summary>
    public CompiledQueryBehavior CompiledQueries { get; set; } = CompiledQueryBehavior.Filter;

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
        lock (_sync)
        {
            _scopes[name] = new ScopeDefinition
            {
                SourceType = typeof(TSource),
                SubjectProperty = subjectProperty,
                ValueProperty = valueProperty,
                ContextProperty = contextProperty,
            };
            InvalidateModels();
        }

        return this;
    }

    /// <summary>
    /// Registers a named scope using property selectors instead of property names.
    /// </summary>
    /// <typeparam name="TSource">The linking entity, for example <c>Employee</c>.</typeparam>
    /// <param name="name">The scope name used in rules, for example <c>department</c>.</param>
    /// <param name="subject">The property that holds the subject id, for example <c>e => e.UserId</c>.</param>
    /// <param name="value">The property whose value is compared, for example <c>e => e.DepartmentId</c>.</param>
    /// <param name="context">The property that must match the active context, if any.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="ArgumentException">A selector is not a direct property of <typeparamref name="TSource"/>.</exception>
    public AccessOptions Scope<TSource>(
        string name,
        Expression<Func<TSource, object?>> subject,
        Expression<Func<TSource, object?>> value,
        Expression<Func<TSource, object?>>? context = null)
        => Scope<TSource>(
            name,
            PropertySelector.Name(subject, nameof(subject)),
            PropertySelector.Name(value, nameof(value)),
            context is null ? null : PropertySelector.Name(context, nameof(context)));

    /// <summary>
    /// Binds every protected entity that has a property with this name to the active context, unless the entity binds
    /// its context explicitly, marks a property with <see cref="RowAccessContextAttribute"/> or calls
    /// <see cref="EntityAccessBuilder{T}.WithoutContext"/>.
    /// </summary>
    /// <param name="propertyName">The property name, for example <c>CompanyId</c>.</param>
    /// <returns>This instance.</returns>
    public AccessOptions BindContextByConvention(string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        lock (_sync)
        {
            ContextConvention = propertyName;
            foreach (var config in _entities.Values)
            {
                ResolveContext(config);
            }

            InvalidateModels();
        }

        return this;
    }

    /// <summary>
    /// Sets how the stable name of an entity is derived from its type name when no name is given with
    /// <see cref="EntityAccessBuilder{T}.Named"/>, <see cref="Entity{T}(string, Action{EntityAccessBuilder{T}})"/> or
    /// <see cref="RowAccessAttribute"/>. The default is <see cref="EntityNameStyle.LowerCase"/>.
    /// </summary>
    /// <remarks>Default names change when the class is renamed; give explicit names to entities with grants in production.</remarks>
    /// <param name="style">The naming style.</param>
    /// <returns>This instance.</returns>
    public AccessOptions EntityNames(EntityNameStyle style) => EntityNames(type => Format(type.Name, style));

    /// <summary>
    /// Sets a custom function that derives the default stable name of an entity from its type.
    /// </summary>
    /// <param name="naming">The naming function.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="InvalidOperationException">Two entities end up with the same name.</exception>
    public AccessOptions EntityNames(Func<Type, string> naming)
    {
        ArgumentNullException.ThrowIfNull(naming);
        lock (_sync)
        {
            _naming = naming;
            var renamed = _entities.Values.Where(c => !c.NameExplicit).ToList();
            foreach (var config in renamed)
            {
                config.Name = DefaultName(config.EntityType);
            }

            var clash = _entities.Values.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1);
            if (clash is not null)
            {
                throw new InvalidOperationException(
                    $"The name '{clash.Key}' is used by {string.Join(" and ", clash.Select(c => c.EntityType.FullName))}. Give one of them an explicit name.");
            }

            InvalidateModels();
        }

        return this;
    }

    private string DefaultName(Type type)
    {
        var name = _naming(type);
        return string.IsNullOrWhiteSpace(name)
            ? throw new InvalidOperationException($"The entity naming function returned no name for {type.FullName}.")
            : name;
    }

    private static string Format(string name, EntityNameStyle style) => style switch
    {
        EntityNameStyle.LowerCase => name.ToLowerInvariant(),
        EntityNameStyle.TypeName => name,
        EntityNameStyle.CamelCase => JsonNamingPolicy.CamelCase.ConvertName(name),
        EntityNameStyle.KebabCase => JsonNamingPolicy.KebabCaseLower.ConvertName(name),
        EntityNameStyle.SnakeCase => JsonNamingPolicy.SnakeCaseLower.ConvertName(name),
        _ => throw new ArgumentOutOfRangeException(nameof(style)),
    };

    /// <summary>Gets the property name set with <see cref="BindContextByConvention"/>, if any.</summary>
    public string? ContextConvention { get; private set; }

    /// <summary>
    /// Protects an entity. The stable name is the one given with <see cref="EntityAccessBuilder{T}.Named"/>, else the one
    /// of <see cref="RowAccessAttribute"/>, else the type name formatted with <see cref="EntityNames(EntityNameStyle)"/>
    /// (lowercase by default).
    /// </summary>
    /// <remarks>
    /// Entity types derived from <typeparamref name="T"/> in the EF model (TPH, TPT, TPC) use its rules and name;
    /// registering a derived type is a validation error. Register the root of the hierarchy.
    /// </remarks>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="configure">Configures the entity.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="InvalidOperationException">Another entity type already uses the resulting name.</exception>
    public AccessOptions Entity<T>(Action<EntityAccessBuilder<T>>? configure = null)
        where T : class
    {
        var builder = new EntityAccessBuilder<T>();
        ApplyAttributes(builder.Config);
        configure?.Invoke(builder);
        Register(builder.Config);
        return this;
    }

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
        return Entity<T>(b =>
        {
            b.Named(name);
            configure(b);
        });
    }

    /// <summary>
    /// Protects an entity with a configuration class.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="configuration">The configuration.</param>
    /// <returns>This instance.</returns>
    public AccessOptions ApplyConfiguration<T>(IEntityAccessConfiguration<T> configuration)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Entity<T>(configuration.Configure);
    }

    /// <summary>
    /// Applies every <see cref="IEntityAccessConfiguration{T}"/> found in an assembly. Configuration types need a
    /// parameterless constructor, public or not. The order in which they are applied is not defined.
    /// </summary>
    /// <param name="assembly">The assembly to scan.</param>
    /// <returns>This instance.</returns>
    public AccessOptions ApplyConfigurationsFromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes().Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }))
        {
            foreach (var contract in type.GetInterfaces()
                         .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityAccessConfiguration<>)))
            {
                var instance = Activator.CreateInstance(type, nonPublic: true)
                    ?? throw new InvalidOperationException($"Cannot create {type.FullName}.");
                ApplyConfigurationMethod.MakeGenericMethod(contract.GetGenericArguments()[0]).Invoke(this, [instance]);
            }
        }

        return this;
    }

    /// <summary>
    /// Protects the entities of an EF model marked with <see cref="RowAccessAttribute"/> and checks the configuration
    /// against the model. RowAccess calls it the first time a DbContext uses these options; call it at startup to find
    /// configuration errors early.
    /// </summary>
    /// <param name="model">The EF model.</param>
    /// <exception cref="InvalidOperationException">The configuration does not match the model.</exception>
    public void ApplyModel(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (ReferenceEquals(Volatile.Read(ref _lastModel), model))
        {
            return;
        }

        lock (_sync)
        {
            if (_models.Contains(model))
            {
                Volatile.Write(ref _lastModel, model);
                return;
            }

            foreach (var entityType in model.GetEntityTypes())
            {
                var clr = entityType.ClrType;
                if (entityType.IsOwned() || entityType.HasSharedClrType || clr == typeof(AccessGrant)
                    || _entities.ContainsKey(clr) || clr.GetCustomAttribute<RowAccessAttribute>(inherit: false) is null)
                {
                    continue;
                }

                var config = new EntityAccessConfig { EntityType = clr };
                ApplyAttributes(config);
                Register(config);
            }

            InheritConfigs(model);
            var errors = Validate(model);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(
                    "RowAccess configuration does not match the EF model:" + Environment.NewLine + "- "
                    + string.Join(Environment.NewLine + "- ", errors));
            }

            _models.Add(model);
            Volatile.Write(ref _lastModel, model);
        }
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

    internal bool IsProtected(Type type) => _entities.ContainsKey(type) || _inherited.ContainsKey(type);

    /// <summary>Whether rows of <paramref name="type"/> may be protected: the type or one of its derived types is.</summary>
    internal bool IsProtectedEntity(IEntityType type) => type.GetDerivedTypesInclusive().Any(t => IsProtected(t.ClrType));

    internal EntityAccessConfig? GetConfig(Type type) => _entities.GetValueOrDefault(type) ?? _inherited.GetValueOrDefault(type);

    /// <summary>
    /// Maps every derived entity type of <paramref name="model"/> that is not registered to the config of its nearest
    /// registered ancestor, so that <c>Set&lt;Derived&gt;()</c>, its bulk operations and its writes use the ancestor's rules.
    /// </summary>
    private void InheritConfigs(IModel model)
    {
        var inherited = new Dictionary<Type, EntityAccessConfig>(_inherited);
        foreach (var entityType in model.GetEntityTypes())
        {
            if (entityType.BaseType is null || entityType.IsOwned() || entityType.HasSharedClrType
                || _entities.ContainsKey(entityType.ClrType))
            {
                continue;
            }

            for (var ancestor = entityType.BaseType; ancestor is not null; ancestor = ancestor.BaseType)
            {
                if (_entities.TryGetValue(ancestor.ClrType, out var config))
                {
                    inherited[entityType.ClrType] = config;
                    break;
                }
            }
        }

        // Copy on write: readers never see a dictionary being modified. New protected types (from another model) are published
        // first, then the models already accepted are validated again and the caches keyed by Generation are dropped.
        var grown = inherited.Count != _inherited.Count;
        _inherited = inherited;
        if (grown)
        {
            InvalidateModels();
        }
    }

    /// <summary>Replaced whenever the configuration changes; caches derived from the configuration are keyed by it.</summary>
    internal object Generation { get; private set; } = new();

    /// <summary>Forces the next <see cref="ApplyModel"/> to recompute the inherited configs and validate again.</summary>
    private void InvalidateModels()
    {
        _models.Clear();
        Volatile.Write(ref _lastModel, null);
        Generation = new object();
    }

    private void Register(EntityAccessConfig config)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(config.Name))
            {
                config.Name = DefaultName(config.EntityType);
                config.NameExplicit = false;
            }

            var clash = _entities.Values.FirstOrDefault(c => c.Name == config.Name && c.EntityType != config.EntityType);
            if (clash is not null)
            {
                throw new InvalidOperationException(
                    $"The name '{config.Name}' is already used by {clash.EntityType.FullName}. Give {config.EntityType.FullName} "
                    + "another name with Named(...), Entity<T>(\"name\", ...) or [RowAccess(\"name\")].");
            }

            ResolveContext(config);

            // Copy on write: readers never see a dictionary being modified.
            _entities = new Dictionary<Type, EntityAccessConfig>(_entities) { [config.EntityType] = config };
            InvalidateModels();
        }
    }

    private static void ApplyAttributes(EntityAccessConfig config)
    {
        if (config.EntityType.GetCustomAttribute<RowAccessAttribute>(inherit: false) is not { } attribute)
        {
            return;
        }

        if (attribute.Name is { } name)
        {
            config.Name = name;
            config.NameExplicit = true;
        }

        if (attribute.ReadOnly)
        {
            config.DisabledActions.UnionWith([AccessAction.Create, AccessAction.Update, AccessAction.Delete]);
        }
    }

    private void ResolveContext(EntityAccessConfig config)
    {
        if (config.ContextExplicit || config.NoContext)
        {
            return;
        }

        var properties = config.EntityType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var marked = properties.Where(p => p.IsDefined(typeof(RowAccessContextAttribute), inherit: true)).ToList();
        if (marked.Count > 1)
        {
            throw new InvalidOperationException(
                $"{config.EntityType.FullName} has more than one property marked with [RowAccessContext].");
        }

        config.ContextProperty = marked.Count == 1
            ? marked[0].Name
            : ContextConvention is { } convention && properties.Any(p => p.Name == convention) ? convention : null;
    }

    private List<string> Validate(IModel model)
    {
        var errors = new List<string>();
        foreach (var config in _entities.Values)
        {
            if (model.FindEntityType(config.EntityType) is not { } entityType)
            {
                continue;
            }

            var root = entityType.GetRootType().ClrType;
            if (root != config.EntityType && !_entities.ContainsKey(root))
            {
                errors.Add($"{config.EntityType.Name} derives from {root.Name}, which is not protected: reading {root.Name} "
                           + $"would return its rows unfiltered. Protect {root.Name}; derived types inherit its rules.");
            }
            else if (root != config.EntityType)
            {
                // Its rows are also read and written through the root set, where only the root's rules apply.
                errors.Add($"{config.EntityType.Name} derives from protected {root.Name}, so it cannot have rules of its own: "
                           + $"its rows are also reached through {root.Name}. Remove its registration; it inherits the rules of {root.Name}.");
            }

            if (config.ContextProperty is { } contextProperty && config.EntityType.GetProperty(contextProperty) is null)
            {
                errors.Add($"{config.EntityType.Name}: context property '{contextProperty}' does not exist.");
            }

            foreach (var scope in config.ScopePaths.Keys)
            {
                if (!_scopes.TryGetValue(scope, out var definition))
                {
                    errors.Add($"{config.EntityType.Name}: scope '{scope}' is not registered with AccessOptions.Scope<TSource>(...).");
                    continue;
                }

                if (model.FindEntityType(definition.SourceType) is null)
                {
                    errors.Add($"Scope '{scope}': {definition.SourceType.Name} is not part of the model.");
                }
            }
        }

        foreach (var (name, definition) in _scopes)
        {
            foreach (var property in new[] { definition.SubjectProperty, definition.ValueProperty, definition.ContextProperty })
            {
                if (property is not null && definition.SourceType.GetProperty(property) is null)
                {
                    errors.Add($"Scope '{name}': {definition.SourceType.Name}.{property} does not exist.");
                }
            }
        }

        foreach (var nav in model.GetEntityTypes().SelectMany(t => t.GetDeclaredNavigations().Concat<INavigationBase>(t.GetDeclaredSkipNavigations())))
        {
            if (nav.IsEagerLoaded && IsProtectedEntity(nav.TargetEntityType))
            {
                errors.Add($"{nav.DeclaringEntityType.ClrType.Name}.{nav.Name} auto-includes {nav.TargetEntityType.ClrType.Name}, which is protected: "
                           + $"auto-included rows cannot be filtered. Configure Navigation(x => x.{nav.Name}).AutoInclude(false) and Include it "
                           + "explicitly where needed, which RowAccess filters.");
            }
        }

        return errors;
    }

    internal bool HasScope(string name) => _scopes.ContainsKey(name);

    internal ScopeDefinition GetScope(string name) => _scopes.TryGetValue(name, out var scope)
        ? scope
        : throw new InvalidOperationException($"Scope '{name}' is not registered.");
}
