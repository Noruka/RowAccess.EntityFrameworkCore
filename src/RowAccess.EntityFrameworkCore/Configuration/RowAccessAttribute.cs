namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Marks an entity as protected by RowAccess. Equivalent to <see cref="AccessOptions.Entity{T}(Action{EntityAccessBuilder{T}}?)"/>
/// with no further configuration; fluent configuration of the same entity takes precedence.
/// </summary>
/// <remarks>
/// Marked entities are found in the EF model the first time a DbContext uses the options (or when
/// <see cref="AccessOptions.ApplyModel"/> is called). Mark only the root of an entity hierarchy: derived entity types use its rules and name, and marking them is a validation error.
/// </remarks>
/// <param name="name">The stable name stored in <see cref="AccessGrant.Entity"/>. When omitted, the type name formatted with <see cref="AccessOptions.EntityNames(EntityNameStyle)"/> (lowercase by default).</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class RowAccessAttribute(string? name = null) : Attribute
{
    /// <summary>Gets the stable name, or <see langword="null"/> to derive it from the type name.</summary>
    public string? Name { get; } = name;

    /// <summary>Gets or sets a value indicating whether create, update and delete are disabled whatever the grants say.</summary>
    public bool ReadOnly { get; set; }
}
