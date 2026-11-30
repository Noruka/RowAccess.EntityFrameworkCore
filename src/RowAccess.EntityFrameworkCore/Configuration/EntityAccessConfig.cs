using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The access configuration of one entity type. Built with <see cref="EntityAccessBuilder{T}"/>.
/// </summary>
public sealed class EntityAccessConfig
{
    /// <summary>Gets the entity CLR type.</summary>
    public required Type EntityType { get; init; }

    /// <summary>
    /// Gets or sets the stable name stored in <see cref="AccessGrant.Entity"/>. It defaults to the type name and does not
    /// change when the class is renamed.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Gets the permissions that were renamed explicitly. Actions not listed here use
    /// <see cref="DefaultPermission(string, AccessAction)"/>.
    /// </summary>
    public Dictionary<AccessAction, string> Permissions { get; } = [];

    /// <summary>Gets the disabled actions. They are always denied, whatever grants exist.</summary>
    public HashSet<AccessAction> DisabledActions { get; } = [];

    /// <summary>Gets the effective permission of every enabled action.</summary>
    public IReadOnlyDictionary<AccessAction, string> EffectivePermissions
        => Enum.GetValues<AccessAction>()
            .Select(a => (Action: a, Permission: PermissionFor(a)))
            .Where(x => x.Permission is not null)
            .ToDictionary(x => x.Action, x => x.Permission!);

    /// <summary>Gets or sets the handler for denied writes of this entity. Overrides <see cref="AccessOptions.OnWriteDenied"/>.</summary>
    public Func<WriteDeniedContext, WriteDeniedBehavior>? OnWriteDenied { get; set; }

    /// <summary>Gets or sets the entity property that must match the active context, if the entity is bound to one.</summary>
    public string? ContextProperty { get; set; }

    internal bool ContextExplicit { get; set; }

    internal bool NameExplicit { get; set; }

    internal bool NoContext { get; set; }

    /// <summary>Gets the path from the entity to the value of each scope, keyed by scope name.</summary>
    public Dictionary<string, LambdaExpression> ScopePaths { get; } = [];

    /// <summary>
    /// Gets the named paths that <see cref="RuleKind.Values"/> and <see cref="RuleKind.Fields"/> rules can use as if they
    /// were properties, keyed by name.
    /// </summary>
    public Dictionary<string, LambdaExpression> FieldPaths { get; } = [];

    /// <summary>Gets or sets the handler used when there is no subject or context. Overrides the global behavior.</summary>
    public Func<MissingIdentityContext, MissingDecision>? MissingHandler { get; set; }

    /// <summary>
    /// Returns the default permission of an action: <c>{entityName}.read</c>, <c>.create</c>, <c>.update</c> or <c>.delete</c>.
    /// </summary>
    /// <param name="entityName">The stable entity name.</param>
    /// <param name="action">The action.</param>
    /// <returns>The permission.</returns>
    public static string DefaultPermission(string entityName, AccessAction action)
        => $"{entityName}.{action.ToString().ToLowerInvariant()}";

    /// <summary>
    /// Returns the effective permission of an action.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <returns>The permission, or <see langword="null"/> if the action is disabled.</returns>
    public string? PermissionFor(AccessAction action)
        => DisabledActions.Contains(action) ? null
         : Permissions.TryGetValue(action, out var permission) ? permission
         : DefaultPermission(Name, action);

    /// <summary>
    /// Returns the type of a field that a rule can reference: a named path or a direct property.
    /// </summary>
    /// <param name="name">The path or property name.</param>
    /// <returns>The field type, or <see langword="null"/> if it does not exist.</returns>
    public Type? FieldType(string? name)
        => name is null ? null
         : FieldPaths.TryGetValue(name, out var path) ? path.ReturnType
         : EntityType.GetProperty(name)?.PropertyType;
}
