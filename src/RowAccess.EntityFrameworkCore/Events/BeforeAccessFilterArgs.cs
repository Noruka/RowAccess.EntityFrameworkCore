using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Arguments of <see cref="AccessEvents.OnBeforeAccessFilter"/>, raised before the filter of an entity is built.
/// </summary>
public sealed class BeforeAccessFilterArgs
{
    internal BeforeAccessFilterArgs(Type entityType, IAccessContext access, Type? navigatedFrom, AccessAction action)
    {
        EntityType = entityType;
        Access = access;
        NavigatedFrom = navigatedFrom;
        Action = action;
    }

    /// <summary>Gets the entity being filtered.</summary>
    public Type EntityType { get; }

    /// <summary>Gets the current access context.</summary>
    public IAccessContext Access { get; }

    /// <summary>Gets the entity the query navigates from, or <see langword="null"/> for the query root.</summary>
    public Type? NavigatedFrom { get; }

    /// <summary>Gets the action being filtered.</summary>
    public AccessAction Action { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the filter is skipped. The decision is reported as
    /// <see cref="AccessDecisions.EventBypass"/>.
    /// </summary>
    public bool Bypass { get; set; }

    internal List<LambdaExpression> ExtraPredicates { get; } = [];

    /// <summary>
    /// Adds a predicate that is combined with AND with the computed filter.
    /// </summary>
    /// <typeparam name="T">The entity type. It must match <see cref="EntityType"/>.</typeparam>
    /// <param name="predicate">The predicate.</param>
    public void AddPredicate<T>(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (typeof(T) != EntityType)
        {
            throw new ArgumentException($"The predicate is for {typeof(T).Name} but the filter is for {EntityType.Name}.", nameof(predicate));
        }

        ExtraPredicates.Add(predicate);
    }
}
