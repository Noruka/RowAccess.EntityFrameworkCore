namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// A row of the grant table: a subject, a context, a permission and an entity, plus the rule that applies.
/// </summary>
/// <remarks>
/// Several grants with the same subject, context, permission and entity are combined with OR.
/// </remarks>
public class AccessGrant
{
    private AccessRule? _rule;
    private string? _ruleSource;

    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the subject key: <c>u:{user}</c>, <c>m:{machine}</c> or <c>r:{role}</c>.</summary>
    public string SubjectKey { get; set; } = "";

    /// <summary>Gets or sets the context key, or <see langword="null"/> when the grant applies in any context.</summary>
    public string? ContextKey { get; set; }

    /// <summary>Gets or sets the permission, for example <c>order.read</c>.</summary>
    public string Permission { get; set; } = "";

    /// <summary>Gets or sets the stable entity name (see <see cref="AccessOptions.Entity{T}(string, Action{EntityAccessBuilder{T}})"/>).</summary>
    public string Entity { get; set; } = "";

    /// <summary>Gets or sets the rule as JSON.</summary>
    public string RuleJson { get; set; } = "{}";

    /// <summary>
    /// Creates a grant.
    /// </summary>
    /// <param name="subjectKey">The subject key.</param>
    /// <param name="contextKey">The context key, or <see langword="null"/> for any context.</param>
    /// <param name="permission">The permission.</param>
    /// <param name="entity">The stable entity name.</param>
    /// <param name="rule">The rule.</param>
    /// <returns>The grant.</returns>
    public static AccessGrant Create(string subjectKey, string? contextKey, string permission, string entity, AccessRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new()
        {
            SubjectKey = subjectKey,
            ContextKey = contextKey,
            Permission = permission,
            Entity = entity,
            RuleJson = rule.ToJson(),
        };
    }

    /// <summary>
    /// Returns the parsed rule. The result is cached until <see cref="RuleJson"/> changes.
    /// </summary>
    /// <returns>The rule.</returns>
    public AccessRule GetRule()
    {
        if (_rule is null || !ReferenceEquals(_ruleSource, RuleJson))
        {
            _rule = AccessRule.Parse(RuleJson);
            _ruleSource = RuleJson;
        }

        return _rule;
    }
}
