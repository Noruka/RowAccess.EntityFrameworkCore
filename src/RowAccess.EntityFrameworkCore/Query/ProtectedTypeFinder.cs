using System.Linq.Expressions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Collects the protected entity types a query mentions: the types of its nodes (lambda parameters and members included),
/// their generic arguments and element types, also inside captured queries. A type missed here is never a leak: the
/// interceptor throws <see cref="UnguardedQueryException"/> on reading it unfiltered.
/// </summary>
internal sealed class ProtectedTypeFinder : ExpressionVisitor
{
    private readonly AccessOptions _options;
    private readonly HashSet<Type> _seen = [];
    private readonly HashSet<Type> _protected = [];
    private readonly Dictionary<Expression, IQueryable>? _captured;

    private ProtectedTypeFinder(AccessOptions options, Dictionary<Expression, IQueryable>? captured)
    {
        _options = options;
        _captured = captured;
    }

    /// <summary>
    /// Finds the protected types of <paramref name="query"/>. Captured queries are evaluated once and, if
    /// <paramref name="captured"/> is given, recorded there so the caller does not evaluate them again.
    /// </summary>
    public static IReadOnlySet<Type> Find(Expression query, AccessOptions options, Dictionary<Expression, IQueryable>? captured = null)
    {
        var finder = new ProtectedTypeFinder(options, captured);
        finder.Visit(query);
        return finder._protected;
    }

    public override Expression? Visit(Expression? node)
    {
        if (node is not null)
        {
            Add(node.Type);
            if (node is MemberExpression && typeof(IQueryable).IsAssignableFrom(node.Type)
                && AccessQueryProvider.TryEvaluate(node, out var value) && value is IQueryable query)
            {
                _captured?.TryAdd(node, query);
                Visit(query.Expression);
            }
        }

        return base.Visit(node);
    }

    private void Add(Type type)
    {
        if (!_seen.Add(type))
        {
            return;
        }

        if (_options.IsProtected(type))
        {
            _protected.Add(type);
        }

        if (type.HasElementType)
        {
            Add(type.GetElementType()!);
        }

        foreach (var argument in type.GenericTypeArguments)
        {
            Add(argument);
        }
    }
}
