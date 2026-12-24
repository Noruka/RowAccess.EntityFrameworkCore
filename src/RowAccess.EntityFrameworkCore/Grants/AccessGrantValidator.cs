using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Validates a grant against the access configuration before it is stored, so that an administration mistake is not
/// discovered at query time.
/// </summary>
/// <remarks>
/// Checks the subject key format, entity, permission, context key type, scope, properties, operators, values and denied
/// columns.
/// </remarks>
public static class AccessGrantValidator
{
    /// <summary>
    /// Validates a grant.
    /// </summary>
    /// <param name="options">The access configuration.</param>
    /// <param name="key">The grant key.</param>
    /// <param name="rule">The rule.</param>
    /// <param name="model">The EF model, used to detect primary key columns and entities marked with <see cref="RowAccessAttribute"/>. Optional.</param>
    /// <returns>The validation errors. Empty when the grant is valid.</returns>
    public static IReadOnlyList<string> Validate(AccessOptions options, AccessGrantKey key, AccessRule rule, IModel? model = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(rule);
        if (model is not null)
        {
            options.ApplyModel(model);
        }

        var errors = new List<string>();
        if (!IsValidSubjectKey(key.SubjectKey))
        {
            errors.Add($"Subject '{key.SubjectKey}' is not valid: use u:{{id}}, m:{{id}} or r:{{role}}.");
        }

        var config = options.GetConfigByName(key.Entity);
        if (config is null)
        {
            errors.Add($"Entity '{key.Entity}' is not registered.");
            return errors;
        }

        var entityType = config.EntityType;
        var permissions = config.EffectivePermissions;
        if (!permissions.Values.Contains(key.Permission))
        {
            errors.Add(
                $"Permission '{key.Permission}' does not exist on '{key.Entity}' or its action is disabled " +
                $"(valid: {string.Join(", ", permissions.Values)}).");
        }

        if (key.ContextKey is not null && config.ContextProperty is not null)
        {
            try
            {
                ContextKeyConverter.Convert(key.ContextKey, entityType.GetProperty(config.ContextProperty)!.PropertyType);
            }
            catch (AccessControlException e)
            {
                errors.Add(e.Message);
            }
        }

        if (rule.Version != AccessRule.SupportedVersion)
        {
            errors.Add($"Rule version {rule.Version} is not supported.");
        }

        switch (rule.Kind)
        {
            case RuleKind.All:
                break;
            case RuleKind.Values:
                ValidateValuesRule(config, rule, errors);
                break;
            case RuleKind.Scope:
                if (rule.Scope is null || !options.HasScope(rule.Scope))
                {
                    errors.Add($"Scope '{rule.Scope}' is not registered.");
                }
                else if (!config.ScopePaths.ContainsKey(rule.Scope))
                {
                    errors.Add($"'{key.Entity}' does not define a path for scope '{rule.Scope}'.");
                }

                break;
            case RuleKind.Fields:
                ValidateFieldsRule(config, rule, errors);
                break;
        }

        var primaryKey = model?.FindEntityType(entityType)?.FindPrimaryKey()?.Properties.Select(p => p.Name).ToHashSet() ?? [];
        foreach (var column in rule.DeniedColumns)
        {
            if (entityType.GetProperty(column) is null)
            {
                errors.Add($"Denied column '{column}' does not exist on {entityType.Name}.");
            }
            else if (column == config.ContextProperty || primaryKey.Contains(column))
            {
                errors.Add($"Column '{column}' is a key or context column and cannot be denied.");
            }
        }

        return errors;
    }

    /// <summary>
    /// Validates a grant and throws if it is not valid.
    /// </summary>
    /// <param name="options">The access configuration.</param>
    /// <param name="key">The grant key.</param>
    /// <param name="rule">The rule.</param>
    /// <param name="model">The EF model, used to detect primary key columns and entities marked with <see cref="RowAccessAttribute"/>. Optional.</param>
    /// <exception cref="AccessRuleValidationException">The grant is not valid.</exception>
    public static void EnsureValid(AccessOptions options, AccessGrantKey key, AccessRule rule, IModel? model = null)
    {
        var errors = Validate(options, key, rule, model);
        if (errors.Count > 0)
        {
            throw new AccessRuleValidationException(errors);
        }
    }

    private static bool IsValidSubjectKey(string? subjectKey)
        => subjectKey is { Length: >= 3 }
           && subjectKey[1] == ':'
           && subjectKey[0] is 'u' or 'm' or 'r'
           && !string.IsNullOrWhiteSpace(subjectKey[2..]);

    private static void ValidateValuesRule(EntityAccessConfig config, AccessRule rule, List<string> errors)
    {
        if (FieldType(config, rule.Property, errors) is not { } type)
        {
            return;
        }

        if (rule.Values is not { Count: > 0 })
        {
            errors.Add("A Values rule needs at least one value.");
        }
        else
        {
            CheckValues(type, rule.Property!, rule.Values, errors);
        }
    }

    private static void ValidateFieldsRule(EntityAccessConfig config, AccessRule rule, List<string> errors)
    {
        if (rule.Conditions is not { Count: > 0 })
        {
            errors.Add("A Fields rule needs at least one condition.");
            return;
        }

        foreach (var condition in rule.Conditions)
        {
            if (FieldType(config, condition.Property, errors) is not { } fieldType)
            {
                continue;
            }

            var arity = FieldCondition.Arity(condition.Op);
            if (arity is { } count && condition.Values.Count != count)
            {
                errors.Add($"{condition.Property} {condition.Op}: requires {count} value(s).");
            }

            if (arity is null && condition.Values.Count == 0)
            {
                errors.Add($"{condition.Property} {condition.Op}: requires at least one value.");
            }

            var underlying = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
            if (condition.Op is FieldOperator.IsNull or FieldOperator.IsNotNull
                && fieldType.IsValueType
                && Nullable.GetUnderlyingType(fieldType) is null)
            {
                errors.Add($"{condition.Property} is not nullable, so {condition.Op} is meaningless.");
            }

            if (condition.Op is FieldOperator.Between or FieldOperator.Gt or FieldOperator.Ge or FieldOperator.Lt or FieldOperator.Le
                && underlying != typeof(string)
                && !typeof(IComparable).IsAssignableFrom(underlying))
            {
                errors.Add($"{condition.Property} ({underlying.Name}) is not comparable, so {condition.Op} is not allowed.");
            }

            CheckValues(fieldType, condition.Property, condition.Values, errors);
        }
    }

    private static Type? FieldType(EntityAccessConfig config, string? name, List<string> errors)
    {
        var type = config.FieldType(name);
        if (type is null)
        {
            errors.Add($"Property or path '{name}' does not exist on {config.EntityType.Name}.");
        }

        return type;
    }

    private static void CheckValues(Type fieldType, string name, List<JsonElement> values, List<string> errors)
    {
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        foreach (var value in values)
        {
            try
            {
                _ = value.Deserialize(type);
            }
            catch (JsonException)
            {
                errors.Add($"Value {value.GetRawText()} is not a valid {type.Name} for {name}.");
            }
        }
    }
}
