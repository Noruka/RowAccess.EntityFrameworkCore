using System.Text.Json;
using System.Text.Json.Serialization;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The rule stored in a grant (<see cref="AccessGrant.RuleJson"/>). It is structured data, never a text expression.
/// </summary>
/// <remarks>
/// The JSON contract is published in <c>schema/access-rule.schema.json</c>.
/// </remarks>
public sealed class AccessRule
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },

        // A misspelled member (for example "deniedColums") fails instead of silently dropping a restriction.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal const int SupportedVersion = 1;

    /// <summary>Gets or sets the rule format version. Only version 1 is supported.</summary>
    public int Version { get; set; } = SupportedVersion;

    /// <summary>Gets or sets the rule kind. It is required in JSON, so a missing kind never means <see cref="RuleKind.All"/>.</summary>
    [JsonRequired]
    public RuleKind Kind { get; set; }

    /// <summary>Gets or sets the property or named path compared by a <see cref="RuleKind.Values"/> rule.</summary>
    public string? Property { get; set; }

    /// <summary>Gets or sets the allowed values of a <see cref="RuleKind.Values"/> rule.</summary>
    public List<JsonElement>? Values { get; set; }

    /// <summary>Gets or sets the scope name of a <see cref="RuleKind.Scope"/> rule.</summary>
    public string? Scope { get; set; }

    /// <summary>
    /// Gets or sets the conditions of a <see cref="RuleKind.Fields"/> rule. Conditions are combined with AND; separate
    /// rules are combined with OR.
    /// </summary>
    public List<FieldCondition>? Conditions { get; set; }

    /// <summary>Gets or sets the columns this grant does not allow to read.</summary>
    public List<string> DeniedColumns { get; set; } = [];

    /// <summary>
    /// Creates a rule that allows every row.
    /// </summary>
    /// <param name="denied">Columns that may not be read.</param>
    /// <returns>The rule.</returns>
    public static AccessRule All(params string[] denied)
        => new() { Kind = RuleKind.All, DeniedColumns = [.. denied] };

    /// <summary>
    /// Creates a rule that allows the rows reachable through a named scope.
    /// </summary>
    /// <param name="scope">The scope name registered with <see cref="AccessOptions.Scope{TSource}(string, string, string, string?)"/>.</param>
    /// <param name="denied">Columns that may not be read.</param>
    /// <returns>The rule.</returns>
    public static AccessRule ForScope(string scope, params string[] denied)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return new() { Kind = RuleKind.Scope, Scope = scope, DeniedColumns = [.. denied] };
    }

    /// <summary>
    /// Creates a rule that allows the rows matching all the given conditions.
    /// </summary>
    /// <param name="conditions">The conditions, combined with AND.</param>
    /// <returns>The rule.</returns>
    public static AccessRule ForFields(params FieldCondition[] conditions)
        => new() { Kind = RuleKind.Fields, Conditions = [.. conditions] };

    /// <summary>
    /// Creates a rule that allows the rows whose property value is one of <paramref name="values"/>.
    /// </summary>
    /// <typeparam name="T">The property type.</typeparam>
    /// <param name="property">The entity property or named path.</param>
    /// <param name="values">The allowed values.</param>
    /// <param name="denied">Columns that may not be read.</param>
    /// <returns>The rule.</returns>
    public static AccessRule ForValues<T>(string property, IEnumerable<T> values, params string[] denied)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        ArgumentNullException.ThrowIfNull(values);
        return new()
        {
            Kind = RuleKind.Values,
            Property = property,
            Values = values.Select(v => JsonSerializer.SerializeToElement(v)).ToList(),
            DeniedColumns = [.. denied],
        };
    }

    /// <summary>
    /// Parses a rule from JSON.
    /// </summary>
    /// <param name="json">The JSON document.</param>
    /// <returns>The rule.</returns>
    /// <exception cref="JsonException">The JSON is not a valid rule.</exception>
    public static AccessRule Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize<AccessRule>(json, Json)
            ?? throw new JsonException("The rule JSON is empty.");
    }

    /// <summary>
    /// Serializes the rule to JSON.
    /// </summary>
    /// <returns>The JSON document.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
