using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Configures how one entity type is protected. Obtained from <see cref="AccessOptions.Entity{T}(string, Action{EntityAccessBuilder{T}})"/>.
/// </summary>
/// <typeparam name="T">The entity type.</typeparam>
public sealed class EntityAccessBuilder<T>
    where T : class
{
    internal EntityAccessBuilder()
    {
    }

    internal EntityAccessConfig Config { get; } = new() { EntityType = typeof(T) };

    /// <summary>
    /// Sets the stable name stored in <see cref="AccessGrant.Entity"/>. Renaming the class later does not break grants.
    /// </summary>
    /// <param name="name">The name. It must be unique.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Named(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Config.Name = name;
        Config.NameExplicit = true;
        return this;
    }

    /// <summary>
    /// Keeps the entity out of any context: neither <see cref="RowAccessContextAttribute"/> nor
    /// <see cref="AccessOptions.BindContextByConvention"/> bind it.
    /// </summary>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> WithoutContext()
    {
        Config.ContextProperty = null;
        Config.ContextExplicit = false;
        Config.NoContext = true;
        return this;
    }

    /// <summary>
    /// Renames the read permission. Equivalent to <see cref="Read(string)"/>.
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Permission(string permission) => Read(permission);

    /// <summary>
    /// Renames the read permission (default <c>{name}.read</c>).
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Read(string permission) => SetPermission(AccessAction.Read, permission);

    /// <summary>
    /// Renames the create permission (default <c>{name}.create</c>).
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Create(string permission) => SetPermission(AccessAction.Create, permission);

    /// <summary>
    /// Renames the update permission (default <c>{name}.update</c>).
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Update(string permission) => SetPermission(AccessAction.Update, permission);

    /// <summary>
    /// Renames the delete permission (default <c>{name}.delete</c>).
    /// </summary>
    /// <param name="permission">The permission.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Delete(string permission) => SetPermission(AccessAction.Delete, permission);

    /// <summary>
    /// Disables actions. A disabled action is always denied, even if someone assigns grants for it.
    /// </summary>
    /// <param name="actions">The actions to disable.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Disable(params AccessAction[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        foreach (var action in actions)
        {
            Config.DisabledActions.Add(action);
            Config.Permissions.Remove(action);
        }

        return this;
    }

    /// <summary>
    /// Makes the entity read-only by disabling <see cref="AccessAction.Create"/>, <see cref="AccessAction.Update"/> and
    /// <see cref="AccessAction.Delete"/>.
    /// </summary>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> ReadOnly() => Disable(AccessAction.Create, AccessAction.Update, AccessAction.Delete);

    /// <summary>
    /// Sets what happens when a write of this entity is denied. Overrides <see cref="AccessOptions.OnWriteDenied"/>.
    /// </summary>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> OnWriteDenied(Func<WriteDeniedContext, WriteDeniedBehavior> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Config.OnWriteDenied = handler;
        return this;
    }

    /// <summary>
    /// Binds the entity to the active context (a company, a store, a project... whatever the integrator defines). The
    /// condition is always applied with AND.
    /// </summary>
    /// <typeparam name="TKey">The property type. The context key is converted to it: any <see cref="IParsable{TSelf}"/>
    /// type (<see cref="int"/>, <see cref="Guid"/>...), an enum or <see cref="string"/>.</typeparam>
    /// <param name="property">The property, for example <c>x =&gt; x.CompanyId</c>.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> BindContext<TKey>(Expression<Func<T, TKey>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        Config.ContextProperty = PropertySelector.Name(property, nameof(property));
        Config.ContextExplicit = true;
        Config.NoContext = false;
        return this;
    }

    /// <summary>
    /// Defines how this entity reaches the value of a scope.
    /// </summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="scope">The scope name registered with <see cref="AccessOptions.Scope{TSource}(string, string, string, string?)"/>.</param>
    /// <param name="path">The path, for example <c>v =&gt; v.Employee.DepartmentId</c>.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Scope<TValue>(string scope, Expression<Func<T, TValue>> path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(path);
        Config.ScopePaths[scope] = path;
        return this;
    }

    /// <summary>
    /// Defines a named path that <see cref="RuleKind.Values"/> and <see cref="RuleKind.Fields"/> rules can use as if it
    /// were a property. Use it to filter by a higher level of a hierarchy without denormalizing.
    /// </summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="name">The path name. It must not clash with a property of the entity.</param>
    /// <param name="path">A chain of properties and references (no collections), for example <c>p =&gt; p.Employee.WorkCenterId</c>.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> Path<TValue>(string name, Expression<Func<T, TValue>> path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(path);
        if (typeof(T).GetProperty(name) is not null)
        {
            throw new ArgumentException($"{typeof(T).Name} already has a property named '{name}'. Use another name for the path.", nameof(name));
        }

        Expression? current = path.Body;
        if (current is UnaryExpression { NodeType: ExpressionType.Convert } convert)
        {
            current = convert.Operand;
        }

        while (current is MemberExpression member)
        {
            current = member.Expression;
        }

        if (current != path.Parameters[0] || path.Body is not (MemberExpression or UnaryExpression))
        {
            throw new ArgumentException($"Path '{name}' must be a chain of properties (p => p.Navigation.Property).", nameof(path));
        }

        Config.FieldPaths[name] = path;
        return this;
    }

    /// <summary>
    /// Sets what happens for this entity when there is no subject or no context. Overrides
    /// <see cref="AccessOptions.MissingIdentity"/> and <see cref="AccessOptions.MissingContext"/>.
    /// </summary>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    public EntityAccessBuilder<T> OnMissingIdentity(Func<MissingIdentityContext, MissingDecision> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Config.MissingHandler = handler;
        return this;
    }

    private EntityAccessBuilder<T> SetPermission(AccessAction action, string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        if (Config.DisabledActions.Contains(action))
        {
            throw new InvalidOperationException($"Action {action} of {typeof(T).Name} is disabled.");
        }

        Config.Permissions[action] = permission;
        return this;
    }
}
