using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Evaluates an access predicate against the in-memory values of an entity (a new or modified row).
/// </summary>
/// <remarks>
/// <c>x.Prop</c> takes the current value of the entry; <c>x.Nav.Prop</c> (a reference whose foreign key is on <c>x</c>)
/// queries the database by that key; subqueries such as scopes run in the database; <c>EF.Parameter(v)</c> becomes
/// <c>v</c>. Anything else (collections of <c>x</c>, <c>x</c> as a whole) throws <see cref="NotSupportedException"/>.
/// Navigations are resolved first, then subqueries, which may depend on them.
/// </remarks>
internal static class RowEvaluator
{
    private static readonly MethodInfo FirstOrDefaultMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.FirstOrDefault) && m.GetParameters().Length == 1);
    private static readonly MethodInfo SelectMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Select)
                     && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);
    private static readonly MethodInfo WhereMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Where)
                     && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);
    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    public static async ValueTask<bool> MatchesAsync(DbContext db, EntityEntry entry, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var sub = new Substitute(db, predicate.Parameters[0], entry);
        var body = sub.Visit(predicate.Body);
        body = await Resolve(db, body, sub.Pending, isAsync, ct).ConfigureAwait(false);

        var subs = new CollectSubqueries();
        body = subs.Visit(body);
        body = await Resolve(db, body, subs.Pending, isAsync, ct).ConfigureAwait(false);

        // Evaluated once, so interpreting is much cheaper than compiling to IL.
        return Expression.Lambda<Func<bool>>(body).Compile(preferInterpretation: true)();
    }

    /// <summary>Runs the pending queries and replaces each slot with its value.</summary>
    private static async ValueTask<Expression> Resolve(DbContext db, Expression body,
        List<(ParameterExpression Slot, Expression Query)> pending, bool isAsync, CancellationToken ct)
    {
        if (pending.Count == 0)
        {
            return body;
        }

        var values = new Dictionary<ParameterExpression, Expression>();
        foreach (var (slot, query) in pending)
        {
            values[slot] = Expression.Constant(await QueryExec.Scalar(db, query, slot.Type, isAsync, ct).ConfigureAwait(false), slot.Type);
        }

        return new ReplaceSlots(values).Visit(body);
    }

    /// <summary>Returns <c>k =&gt; k.Key1 == v1 &amp;&amp; ...</c> with the values of the entry.</summary>
    public static LambdaExpression KeyPredicate(EntityEntry entry, bool original)
    {
        var x = Expression.Parameter(entry.Metadata.ClrType, "k");
        Expression? body = null;
        foreach (var p in entry.Metadata.FindPrimaryKey()!.Properties)
        {
            var value = original ? entry.OriginalValues[p] : entry.CurrentValues[p];
            var eq = Expression.Equal(Expression.Property(x, p.PropertyInfo!), Captured(value, p.ClrType));
            body = body is null ? eq : Expression.AndAlso(body, eq);
        }
        return Expression.Lambda(body!, x);
    }

    private static Expression Captured(object? value, Type type)
    {
        var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(type), value)!;
        return Expression.Property(Expression.Constant(box), "Value");
    }

    private sealed class ReplaceSlots(Dictionary<ParameterExpression, Expression> values) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => values.TryGetValue(node, out var v) ? v : node;
    }

    private sealed class Substitute(DbContext db, ParameterExpression x, EntityEntry entry) : ExpressionVisitor
    {
        public List<(ParameterExpression Slot, Expression Query)> Pending { get; } = new();

        protected override Expression VisitMember(MemberExpression node)
        {
            var chain = new List<MemberInfo>();
            Expression? e = node;
            while (e is MemberExpression m) { chain.Insert(0, m.Member); e = m.Expression; }
            if (e != x)
            {
                return base.VisitMember(node);
            }

            if (chain.Count == 1)
            {
                return Expression.Constant(entry.Property(chain[0].Name).CurrentValue, node.Type);
            }

            var nav = entry.Metadata.FindNavigation(chain[0].Name);
            if (nav is null || nav.IsCollection || !nav.IsOnDependent)
            {
                throw new NotSupportedException(
                    $"RowAccess: the rule uses {x.Type.Name}.{chain[0].Name}, which cannot be evaluated on write (only properties and references with a foreign key).");
            }

            var fk = nav.ForeignKey;
            var fkValues = fk.Properties.Select(p => entry.Property(p.Name).CurrentValue).ToArray();
            if (fkValues.Any(v => v is null))
            {
                return Expression.Constant(DefaultOf(node.Type), node.Type);
            }

            // Trusted query: Set<Principal>().Where(p => p.Key == fk).Select(p => p.Rest).FirstOrDefault()
            var principal = fk.PrincipalEntityType.ClrType;
            var p = Expression.Parameter(principal, "p");
            Expression? keyEq = null;
            for (var i = 0; i < fk.PrincipalKey.Properties.Count; i++)
            {
                var pk = fk.PrincipalKey.Properties[i];
                var eq = Expression.Equal(Expression.Property(p, pk.PropertyInfo!), Captured(fkValues[i], pk.ClrType));
                keyEq = keyEq is null ? eq : Expression.AndAlso(keyEq, eq);
            }
            Expression selector = p;
            foreach (var member in chain.Skip(1))
            {
                selector = Expression.MakeMemberAccess(selector, member);
            }

            var set = (IQueryable)SetMethod.MakeGenericMethod(principal).Invoke(db, null)!;
            Expression q = Expression.Call(WhereMethod.MakeGenericMethod(principal), set.Expression, Expression.Quote(Expression.Lambda(keyEq!, p)));
            q = Expression.Call(SelectMethod.MakeGenericMethod(principal, node.Type), q, Expression.Quote(Expression.Lambda(selector, p)));
            q = Expression.Call(AccessMarkers.TrustedMethod.MakeGenericMethod(node.Type), q);
            var first = Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(node.Type), q);

            var slot = Expression.Parameter(node.Type, "nav" + Pending.Count);
            Pending.Add((slot, first));
            return slot;
        }

        protected override Expression VisitParameter(ParameterExpression node)
            => node == x
                ? throw new NotSupportedException($"RowAccess: the rule uses the whole {x.Type.Name} entity, which cannot be evaluated on write.")
                : node;

        private static object? DefaultOf(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;
    }

    private sealed class CollectSubqueries : ExpressionVisitor
    {
        public List<(ParameterExpression Slot, Expression Query)> Pending { get; } = new();

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // EF.Parameter(v) only matters inside a query; in memory it is just v.
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Parameter))
            {
                return Visit(node.Arguments[0]);
            }

            // Any/Count/... over a DbSet (scopes) no longer depends on x, so it runs in the database.
            if (node.Method.DeclaringType == typeof(Queryable) && !typeof(IQueryable).IsAssignableFrom(node.Type))
            {
                var slot = Expression.Parameter(node.Type, "sub" + Pending.Count);
                Pending.Add((slot, node));
                return slot;
            }
            return base.VisitMethodCall(node);
        }
    }
}
