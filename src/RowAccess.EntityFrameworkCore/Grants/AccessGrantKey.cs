namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Identifies a set of grants: subject, context, permission and entity.
/// </summary>
/// <param name="SubjectKey">The subject key: <c>u:{user}</c>, <c>m:{machine}</c> or <c>r:{role}</c>.</param>
/// <param name="ContextKey">The context key, or <see langword="null"/> for any context.</param>
/// <param name="Permission">The permission.</param>
/// <param name="Entity">The stable entity name.</param>
public readonly record struct AccessGrantKey(string SubjectKey, string? ContextKey, string Permission, string Entity);
