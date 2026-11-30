using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RowAccess.EntityFrameworkCore;

public sealed class AccessRuleValidationException(IReadOnlyList<string> errors)
    : AccessControlException("Grant no válido: " + string.Join(" · ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>Valida un grant contra la configuración antes de guardarlo: entidad, permiso, contexto, scope, propiedades,
/// operadores y valores. Así un error de administración no se descubre al consultar.</summary>
public static class AccessGrantValidator
{
    public static IReadOnlyList<string> Validate(AccessOptions options, AccessGrantKey key, AccessRule rule, IModel? model = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(key.SubjectKey) || key.SubjectKey.Length < 3 || key.SubjectKey[1] != ':' || "umr".IndexOf(key.SubjectKey[0]) < 0)
            errors.Add($"Sujeto '{key.SubjectKey}' no válido: usa u:id, m:id o r:rol.");

        var cfg = options.GetConfigByName(key.Entity);
        if (cfg is null) { errors.Add($"Entidad '{key.Entity}' no registrada."); return errors; }
        var t = cfg.EntityType;

        var permissions = cfg.EffectivePermissions;
        if (!permissions.Values.Contains(key.Permission))
            errors.Add($"El permiso '{key.Permission}' no existe en {key.Entity} o su acción está desactivada (válidos: {string.Join(", ", permissions.Values)}).");

        if (key.ContextKey is not null && cfg.ContextProperty is not null)
        {
            try { AccessFilterBuilder.ConvertKey(key.ContextKey, t.GetProperty(cfg.ContextProperty)!.PropertyType); }
            catch (AccessControlException e) { errors.Add(e.Message); }
        }

        if (rule.Version != 1) errors.Add($"Versión de regla {rule.Version} no soportada.");

        switch (rule.Kind)
        {
            case RuleKind.All: break;
            case RuleKind.Values:
                if (Prop(cfg, rule.Property, errors) is { } vp)
                {
                    if (rule.Values is not { Count: > 0 }) errors.Add("Values sin valores.");
                    else CheckValues(vp, rule.Property!, rule.Values, errors);
                }
                break;
            case RuleKind.Scope:
                if (rule.Scope is null || !options.HasScope(rule.Scope)) errors.Add($"Scope '{rule.Scope}' no registrado.");
                else if (!cfg.ScopePaths.ContainsKey(rule.Scope)) errors.Add($"{key.Entity} no define la ruta del scope '{rule.Scope}'.");
                break;
            case RuleKind.Fields:
                if (rule.Conditions is not { Count: > 0 }) { errors.Add("Fields sin condiciones."); break; }
                foreach (var c in rule.Conditions)
                {
                    if (Prop(cfg, c.Property, errors) is not { } fp) continue;
                    var arity = FieldCondition.Arity(c.Op);
                    if (arity is { } n && c.Values.Count != n) errors.Add($"{c.Property} {c.Op}: necesita {n} valor(es).");
                    if (arity is null && c.Values.Count == 0) errors.Add($"{c.Property} {c.Op}: necesita al menos un valor.");
                    var type = Nullable.GetUnderlyingType(fp) ?? fp;
                    if (c.Op is FieldOperator.IsNull or FieldOperator.IsNotNull && fp.IsValueType && Nullable.GetUnderlyingType(fp) is null)
                        errors.Add($"{c.Property} no admite nulos: {c.Op} no tiene sentido.");
                    if (c.Op is FieldOperator.Between or FieldOperator.Gt or FieldOperator.Ge or FieldOperator.Lt or FieldOperator.Le
                        && type != typeof(string) && !typeof(IComparable).IsAssignableFrom(type))
                        errors.Add($"{c.Property} ({type.Name}) no es ordenable: {c.Op} no vale.");
                    CheckValues(fp, c.Property, c.Values, errors);
                }
                break;
        }

        var pk = model?.FindEntityType(t)?.FindPrimaryKey()?.Properties.Select(p => p.Name).ToHashSet() ?? [];
        foreach (var col in rule.DeniedColumns)
        {
            if (t.GetProperty(col) is null) errors.Add($"Columna denegada '{col}' no existe en {t.Name}.");
            else if (col == cfg.ContextProperty || pk.Contains(col)) errors.Add($"La columna '{col}' (clave o contexto) no se puede denegar.");
        }
        return errors;
    }

    public static void EnsureValid(AccessOptions options, AccessGrantKey key, AccessRule rule, IModel? model = null)
    {
        var errors = Validate(options, key, rule, model);
        if (errors.Count > 0) throw new AccessRuleValidationException(errors);
    }

    private static Type? Prop(EntityAccessConfig cfg, string? name, List<string> errors)
    {
        var type = cfg.FieldType(name);
        if (type is null) errors.Add($"Propiedad o ruta '{name}' no existe en {cfg.EntityType.Name}.");
        return type;
    }

    private static void CheckValues(Type fieldType, string name, List<JsonElement> values, List<string> errors)
    {
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        foreach (var v in values)
        {
            try { _ = JsonSerializer.Deserialize(v.GetRawText(), type); }
            catch (JsonException) { errors.Add($"Valor {v.GetRawText()} no es un {type.Name} válido para {name}."); }
        }
    }
}
