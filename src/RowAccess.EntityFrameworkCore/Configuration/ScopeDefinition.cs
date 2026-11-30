namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// A named scope: what the subject is or belongs to, resolved as a correlated subquery.
/// </summary>
/// <remarks>Register scopes with <see cref="AccessOptions.Scope{TSource}(string, string, string, string?)"/>.</remarks>
public sealed class ScopeDefinition
{
    /// <summary>Gets the entity that links subjects to values, for example <c>Employee</c>.</summary>
    public required Type SourceType { get; init; }

    /// <summary>Gets the property of the source that holds the subject id, for example <c>Employee.UserId</c>.</summary>
    public required string SubjectProperty { get; init; }

    /// <summary>Gets the property of the source whose value is compared, for example <c>Employee.DepartmentId</c>.</summary>
    public required string ValueProperty { get; init; }

    /// <summary>Gets the property of the source that must match the active context, if any.</summary>
    public string? ContextProperty { get; init; }
}
