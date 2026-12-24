using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RowAccess.EntityFrameworkCore;

/// <content>The protected rows that deleting a row reaches through the cascades of the database.</content>
public sealed partial class AccessSaveChangesInterceptor
{
    /// <summary>
    /// A non-owned relationship that the database applies when the principal is deleted (ON DELETE CASCADE / SET NULL),
    /// including to rows that are not tracked. The key that links a TPT derived table to its base table is the same row,
    /// not a dependent.
    /// </summary>
    internal static bool DbCascades(IForeignKey fk)
        => fk.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull && !fk.IsOwnership && !fk.DeclaringEntityType.IsOwned()
           && !(fk.IsBaseLinking() && fk.PrincipalEntityType.IsAssignableFrom(fk.DeclaringEntityType));

    /// <summary>The cascading relationships of rows of <paramref name="type"/>, which may also be rows of a derived type.</summary>
    internal static IEnumerable<IForeignKey> CascadesFrom(IEntityType type)
        => type.GetDerivedTypesInclusive().SelectMany(t => t.GetReferencingForeignKeys()).Distinct().Where(DbCascades);

    /// <summary>The cascading relationships of a deleted row of <paramref name="type"/> that can reach a protected entity type.</summary>
    private IEnumerable<IForeignKey> ProtectedCascades(IEntityType type)
        => type.GetReferencingForeignKeys().Where(fk => DbCascades(fk) && ProtectedReached(_options, fk, []) is not null);

    /// <summary>A protected entity type the cascade of <paramref name="fk"/> can reach, or null.</summary>
    internal static IEntityType? ProtectedReached(AccessOptions options, IForeignKey fk, HashSet<IForeignKey> seen)
        => fk.DeclaringEntityType.GetDerivedTypesInclusive().FirstOrDefault(t => options.IsProtected(t.ClrType))
           ?? (fk.DeleteBehavior == DeleteBehavior.Cascade
               ? CascadesFrom(fk.DeclaringEntityType).Where(seen.Add).Select(next => ProtectedReached(options, next, seen)).FirstOrDefault(t => t is not null)
               : null);

    /// <summary>
    /// Returns why deleting <paramref name="principals"/> (of one entity type) would make the database delete or update
    /// protected rows the subject may not delete or update, or null. One query per relationship and level.
    /// </summary>
    private async ValueTask<string?> CascadeReason(DbContext db, EntityEntry[] principals,
        Func<Type, AccessAction, (LambdaExpression? Predicate, string Decision)> rule, bool isAsync, CancellationToken ct)
    {
        foreach (var fk in ProtectedCascades(principals[0].Metadata))
        {
            var keys = principals.Select(e => fk.PrincipalKey.Properties.Select(p => e.OriginalValues[p]).ToArray())
                .Where(k => k.All(v => v is not null))
                .ToList();
            if (keys.Count > 0
                && await CascadeLevel(db, fk, x => KeyIn(x, fk.Properties, keys), 1, [fk], rule, isAsync, ct).ConfigureAwait(false) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary>
    /// Checks the rows of <paramref name="fk"/>'s dependent that <paramref name="reached"/> selects, then the levels below
    /// them, each one a subquery over the previous level.
    /// </summary>
    private async ValueTask<string?> CascadeLevel(DbContext db, IForeignKey fk, Func<Expression, Expression> reached, int depth,
        IReadOnlyList<IForeignKey> path, Func<Type, AccessAction, (LambdaExpression? Predicate, string Decision)> rule,
        bool isAsync, CancellationToken ct)
    {
        var setNull = fk.DeleteBehavior == DeleteBehavior.SetNull;
        foreach (var type in fk.DeclaringEntityType.GetDerivedTypesInclusive().Where(t => _options.IsProtected(t.ClrType)))
        {
            var (predicate, decision) = rule(type.ClrType, setNull ? AccessAction.Update : AccessAction.Delete);
            if (predicate is null)
            {
                continue;
            }

            var x = predicate.Parameters[0];
            var denied = Expression.Lambda(Expression.AndAlso(reached(x), Expression.Not(predicate.Body)), x);
            if (await Exists(db, type.ClrType, RootFiltered(db, type.ClrType, denied, out _), isAsync, ct).ConfigureAwait(false))
            {
                return setNull
                    ? $"deleting it would set to null the reference of {type.ClrType.Name} rows the subject may not update ({decision})"
                    : $"deleting it would cascade to {type.ClrType.Name} rows the subject may not delete ({decision})";
            }
        }

        if (setNull)
        {
            return null;
        }

        var dependent = fk.DeclaringEntityType;
        foreach (var next in CascadesFrom(dependent).Where(n => ProtectedReached(_options, n, []) is not null))
        {
            Expression Below(Expression e) => References(db, dependent, reached, next, e);
            if (depth == MaxCascadeDepth || path.Contains(next))
            {
                // LINQ has no recursive queries, so a cycle (a self-reference) is followed level by level while rows exist, up to
                // MaxCascadeDepth; deeper rows are denied.
                var y = Expression.Parameter(next.DeclaringEntityType.ClrType, "y");
                if (!await Exists(db, y.Type, RootFiltered(db, y.Type, Expression.Lambda(Below(y), y), out _), isAsync, ct).ConfigureAwait(false))
                {
                    continue;
                }

                if (depth == MaxCascadeDepth)
                {
                    return $"deleting it would cascade more than {MaxCascadeDepth} levels deep to {y.Type.Name} rows";
                }
            }

            if (await CascadeLevel(db, next, Below, depth + 1, [.. path, next], rule, isAsync, ct).ConfigureAwait(false) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary><c>Set&lt;T&gt;().Any(d =&gt; reached(d) &amp;&amp; d.Key == e.ForeignKey)</c>: <paramref name="e"/> references a reached row.</summary>
    private static Expression References(DbContext db, IEntityType type, Func<Expression, Expression> reached, IForeignKey fk, Expression e)
    {
        var d = Expression.Parameter(type.ClrType, "d");
        Expression match = reached(d);
        for (var i = 0; i < fk.Properties.Count; i++)
        {
            match = Expression.AndAlso(match, Equal(KeyExpressions.Property(d, fk.PrincipalKey.Properties[i]), KeyExpressions.Property(e, fk.Properties[i])));
        }

        return Expression.Call(typeof(Queryable), nameof(Queryable.Any), [type.ClrType],
            InternalRoot(db, type.ClrType, out _), Expression.Quote(Expression.Lambda(match, d)));
    }

    /// <summary>The foreign key of <paramref name="x"/> is one of <paramref name="keys"/>.</summary>
    private static Expression KeyIn(Expression x, IReadOnlyList<IProperty> fk, List<object?[]> keys)
    {
        if (fk.Count == 1)
        {
            var values = Array.CreateInstance(fk[0].ClrType, keys.Count);
            for (var i = 0; i < keys.Count; i++)
            {
                values.SetValue(keys[i][0], i);
            }

            return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [fk[0].ClrType],
                RowEvaluator.Captured(values, values.GetType()), KeyExpressions.Property(x, fk[0]));
        }

        return keys.Select(k => fk.Select((p, i) => (Expression)Expression.Equal(KeyExpressions.Property(x, p), RowEvaluator.Captured(k[i], p.ClrType)))
                .Aggregate(Expression.AndAlso))
            .Aggregate(Expression.OrElse);
    }

    /// <summary><c>a == b</c>, lifting the non-nullable side when only one of them is nullable.</summary>
    private static BinaryExpression Equal(Expression a, Expression b)
        => a.Type == b.Type ? Expression.Equal(a, b)
            : Nullable.GetUnderlyingType(a.Type) is null ? Expression.Equal(Expression.Convert(a, b.Type), b)
            : Expression.Equal(a, Expression.Convert(b, a.Type));
}
