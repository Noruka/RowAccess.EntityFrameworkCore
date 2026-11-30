using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The decision returned by a handler registered with <see cref="EntityAccessBuilder{T}.OnMissingIdentity"/>.
/// </summary>
public sealed class MissingDecision
{
    private MissingDecision(MissingDecisionKind kind, LambdaExpression? predicate = null)
    {
        Kind = kind;
        Predicate = predicate;
    }

    /// <summary>Gets a decision that denies every row.</summary>
    public static MissingDecision Deny { get; } = new(MissingDecisionKind.Deny);

    /// <summary>Gets a decision that throws <see cref="AccessContextMissingException"/>.</summary>
    public static MissingDecision Throw { get; } = new(MissingDecisionKind.Throw);

    /// <summary>Gets a decision that applies no restriction.</summary>
    public static MissingDecision Allow { get; } = new(MissingDecisionKind.Allow);

    /// <summary>Gets the decision kind.</summary>
    public MissingDecisionKind Kind { get; }

    /// <summary>Gets the predicate of a <see cref="MissingDecisionKind.Filter"/> decision.</summary>
    public LambdaExpression? Predicate { get; }

    /// <summary>
    /// Creates a decision that applies a predicate, translated to SQL like any other filter.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="predicate">The predicate, for example <c>x =&gt; x.IsPublic</c>.</param>
    /// <returns>The decision.</returns>
    public static MissingDecision Filter<T>(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new(MissingDecisionKind.Filter, predicate);
    }
}
