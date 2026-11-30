using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

public enum RuleKind { All, Values, Scope, Fields }

/// <summary>Operadores cerrados de las reglas por campo (al estilo de los filtros de seguridad de Navision).</summary>
public enum FieldOperator { Eq, Ne, In, NotIn, Between, Gt, Ge, Lt, Le, IsNull, IsNotNull }

/// <summary>Condición sobre una propiedad: {"property":"Amount","op":"Between","values":[0,1000]}.</summary>
public sealed class FieldCondition
{
    public string Property { get; set; } = "";
    public FieldOperator Op { get; set; }
    public List<JsonElement> Values { get; set; } = new();

    public static FieldCondition Of<T>(string property, FieldOperator op, params T[] values) => new()
    {
        Property = property, Op = op, Values = values.Select(v => JsonSerializer.SerializeToElement(v)).ToList()
    };

    /// <summary>Número de valores que exige el operador (null = uno o más).</summary>
    internal static int? Arity(FieldOperator op) => op switch
    {
        FieldOperator.IsNull or FieldOperator.IsNotNull => 0,
        FieldOperator.Between => 2,
        FieldOperator.In or FieldOperator.NotIn => null,
        _ => 1
    };
}

/// <summary>Documento de regla (JSON dentro de AccessGrant.RuleJson). Estructurado, sin expresiones en texto.</summary>
public sealed class AccessRule
{
    public int Version { get; set; } = 1;
    public RuleKind Kind { get; set; }
    /// <summary>Values: propiedad de la entidad (clave primaria u otra).</summary>
    public string? Property { get; set; }
    public List<JsonElement>? Values { get; set; }
    /// <summary>Scope: nombre del scope registrado en código ("own", "department"...).</summary>
    public string? Scope { get; set; }
    /// <summary>Fields: condiciones combinadas con AND (varias reglas siguen combinándose con OR).</summary>
    public List<FieldCondition>? Conditions { get; set; }
    /// <summary>Columnas que esta concesión NO permite leer.</summary>
    public List<string> DeniedColumns { get; set; } = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,          // contrato publicado en schema/access-rule.schema.json
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static AccessRule Parse(string json) => JsonSerializer.Deserialize<AccessRule>(json, Json)
        ?? throw new InvalidOperationException("RuleJson vacío");

    public static AccessRule All(params string[] denied) => new() { Kind = RuleKind.All, DeniedColumns = denied.ToList() };
    public static AccessRule ForScope(string scope, params string[] denied) => new() { Kind = RuleKind.Scope, Scope = scope, DeniedColumns = denied.ToList() };
    public static AccessRule ForFields(params FieldCondition[] conditions) => new() { Kind = RuleKind.Fields, Conditions = conditions.ToList() };
    public static AccessRule ForValues<T>(string property, IEnumerable<T> values, params string[] denied) => new()
    {
        Kind = RuleKind.Values,
        Property = property,
        Values = values.Select(v => JsonSerializer.SerializeToElement(v)).ToList(),
        DeniedColumns = denied.ToList()
    };
}

/// <summary>Fila de la tabla de acceso: (sujeto, contexto, permiso, entidad) + regla JSON.</summary>
public class AccessGrant
{
    public int Id { get; set; }
    /// <summary>"u:ana", "m:payroll", "r:hr".</summary>
    public string SubjectKey { get; set; } = "";
    /// <summary>Null = aplica a cualquier contexto.</summary>
    public string? ContextKey { get; set; }
    public string Permission { get; set; } = "";
    public string Entity { get; set; } = "";
    public string RuleJson { get; set; } = "{}";

    private AccessRule? _rule;
    public AccessRule GetRule() => _rule ??= AccessRule.Parse(RuleJson);

    public static AccessGrant Create(string subjectKey, string? contextKey, string permission, string entity, AccessRule rule)
        => new() { SubjectKey = subjectKey, ContextKey = contextKey, Permission = permission, Entity = entity, RuleJson = rule.ToJson() };
}

public interface IAccessGrantStore
{
    /// <summary>Grants de los sujetos para los contextos dados, más los de contexto null (cualquier contexto).</summary>
    Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> subjectKeys, IReadOnlyList<string> contextKeys, CancellationToken ct = default);
}

public sealed class InMemoryAccessGrantStore(IEnumerable<AccessGrant> grants) : IAccessGrantStore
{
    private readonly List<AccessGrant> _grants = grants.ToList();
    public Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> subjectKeys, IReadOnlyList<string> contextKeys, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccessGrant>>(_grants
            .Where(g => subjectKeys.Contains(g.SubjectKey) && (g.ContextKey == null || contextKeys.Contains(g.ContextKey)))
            .ToList());
}

/// <summary>Store sobre EF: la tabla AccessGrant vive en la base de datos de la app.</summary>
public sealed class EfAccessGrantStore(DbContext db) : IAccessGrantStore
{
    public async Task<IReadOnlyList<AccessGrant>> LoadAsync(IReadOnlyList<string> subjectKeys, IReadOnlyList<string> contextKeys, CancellationToken ct = default)
        => await db.Set<AccessGrant>().AsNoTracking()
            .Where(g => subjectKeys.Contains(g.SubjectKey) && (g.ContextKey == null || contextKeys.Contains(g.ContextKey)))
            .ToListAsync(ct);
}
