using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Arguments of <see cref="AccessEvents.OnAfterAccessFilter"/>, raised after the filter of an entity is built. Use it
/// for auditing.
/// </summary>
public sealed class AfterAccessFilterArgs
{
    internal AfterAccessFilterArgs(
        Type entityType,
        IAccessContext access,
        string decision,
        Expression? predicate,
        IReadOnlyList<string> deniedColumns,
        Type? navigatedFrom,
        AccessAction action)
    {
        EntityType = entityType;
        Access = access;
        Decision = decision;
        Predicate = predicate;
        DeniedColumns = deniedColumns;
        NavigatedFrom = navigatedFrom;
        Action = action;
    }

    /// <summary>Gets the entity that was filtered.</summary>
    public Type EntityType { get; }

    /// <summary>Gets the current access context.</summary>
    public IAccessContext Access { get; }

    /// <summary>Gets how the filter was decided. One of the <see cref="AccessDecisions"/> values.</summary>
    public string Decision { get; }

    /// <summary>Gets the filter body, or <see langword="null"/> when no restriction applies.</summary>
    public Expression? Predicate { get; }

    /// <summary>Gets the columns that may not be read.</summary>
    public IReadOnlyList<string> DeniedColumns { get; }

    /// <summary>Gets the entity the query navigates from, or <see langword="null"/> for the query root.</summary>
    public Type? NavigatedFrom { get; }

    /// <summary>Gets the action that was filtered.</summary>
    public AccessAction Action { get; }
}
