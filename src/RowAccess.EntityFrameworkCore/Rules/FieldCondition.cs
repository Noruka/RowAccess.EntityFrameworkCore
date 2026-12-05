using System.Text.Json;
using System.Text.Json.Serialization;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// A condition over a property or named path, used by <see cref="RuleKind.Fields"/> rules.
/// </summary>
/// <example>
/// JSON form: <c>{"property":"Amount","op":"Between","values":[0,1000]}</c>.
/// </example>
public sealed class FieldCondition
{
    /// <summary>Gets or sets the entity property or named path (see <see cref="EntityAccessBuilder{T}.Path{TValue}"/>).</summary>
    [JsonRequired]
    public string Property { get; set; } = "";

    /// <summary>Gets or sets the operator. It is required in JSON.</summary>
    [JsonRequired]
    public FieldOperator Op { get; set; }

    /// <summary>Gets or sets the operand values, as JSON. The number of values depends on <see cref="Op"/>.</summary>
    public List<JsonElement> Values { get; set; } = [];

    /// <summary>
    /// Creates a condition with typed values.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="property">The entity property or named path.</param>
    /// <param name="op">The operator.</param>
    /// <param name="values">The operand values.</param>
    /// <returns>The condition.</returns>
    public static FieldCondition Of<T>(string property, FieldOperator op, params T[] values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        ArgumentNullException.ThrowIfNull(values);
        return new FieldCondition
        {
            Property = property,
            Op = op,
            Values = values.Select(v => JsonSerializer.SerializeToElement(v)).ToList(),
        };
    }

    /// <summary>Returns the number of values the operator requires, or <see langword="null"/> for one or more.</summary>
    internal static int? Arity(FieldOperator op) => op switch
    {
        FieldOperator.IsNull or FieldOperator.IsNotNull => 0,
        FieldOperator.Between => 2,
        FieldOperator.In or FieldOperator.NotIn => null,
        _ => 1,
    };
}
