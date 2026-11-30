namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// How the default stable name of an entity is derived from its type name when no name is given.
/// </summary>
public enum EntityNameStyle
{
    /// <summary>All lowercase: <c>VacationRequest</c> becomes <c>vacationrequest</c>. The default.</summary>
    LowerCase,

    /// <summary>The type name as is: <c>VacationRequest</c>.</summary>
    TypeName,

    /// <summary>Camel case: <c>vacationRequest</c>.</summary>
    CamelCase,

    /// <summary>Lowercase words separated by hyphens: <c>vacation-request</c>.</summary>
    KebabCase,

    /// <summary>Lowercase words separated by underscores: <c>vacation_request</c>.</summary>
    SnakeCase,
}
