namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The kind of an <see cref="AccessRule"/>.
/// </summary>
public enum RuleKind
{
    /// <summary>Every row is allowed.</summary>
    All,

    /// <summary>Rows whose property (or named path) value is in <see cref="AccessRule.Values"/>.</summary>
    Values,

    /// <summary>Rows that belong to the subject through a named scope registered with <see cref="AccessOptions.Scope{TSource}(string, string, string, string?)"/>.</summary>
    Scope,

    /// <summary>Rows that satisfy every condition in <see cref="AccessRule.Conditions"/>.</summary>
    Fields,
}
