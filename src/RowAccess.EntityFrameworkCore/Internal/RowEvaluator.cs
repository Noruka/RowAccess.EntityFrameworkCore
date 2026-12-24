using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Evaluates an access predicate against the in-memory values of an entity (a new or modified row).
/// </summary>
/// <remarks>
/// <c>x.Prop</c> takes the current value of the entry; <c>x.Nav.Prop</c> (a reference whose foreign key is on <c>x</c>)
/// takes the value of a tracked principal added or modified in the same save, otherwise queries the database by that key
/// (deeper paths always query); <c>string.Compare</c> compares ordinally; subqueries such as scopes run in the database;
/// <c>EF.Parameter(v)</c> becomes <c>v</c>. Anything else (collections of <c>x</c>, <c>x</c> as a whole) throws <see cref="NotSupportedException"/>.
/// Navigations are resolved first, then subqueries, which may depend on them.
/// </remarks>
internal static partial class RowEvaluator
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

    /// <summary>The maximum number of values per batched subquery, to stay within provider parameter limits.</summary>
    private const int BatchSize = 500;

    /// <summary>The maximum number of existence checks per query when they cannot be merged into one <c>IN</c>.</summary>
    private const int ExistsBatchSize = 100;

    /// <summary>
    /// Evaluates the predicate against the current values of several entries. Navigations with the same foreign key and
    /// identical subqueries run once, and scope subqueries that only differ in the value they compare
    /// (<c>Any(s =&gt; ... &amp;&amp; s.Value == v)</c>) run as one query per batch of values. Other existence checks on the same
    /// source run as columns of one query.
    /// </summary>
    public static async ValueTask<bool[]> MatchesManyAsync(DbContext db, IReadOnlyList<EntityEntry> entries, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var navigations = new Dictionary<NavigationKey, object?>();
        var bodies = new Expression[entries.Count];
        var subqueries = new List<(ParameterExpression Slot, Expression Query)>();
        for (var i = 0; i < entries.Count; i++)
        {
            var sub = new Substitute(db, predicate.Parameters[0], entries[i]);
            var body = sub.Visit(predicate.Body);
            if (sub.Pending.Count > 0)
            {
                var values = new Dictionary<ParameterExpression, Expression>();
                foreach (var (slot, query, key) in sub.Pending)
                {
                    if (!navigations.TryGetValue(key, out var value))
                    {
                        value = await QueryExec.Scalar(db, query, slot.Type, isAsync, ct).ConfigureAwait(false);
                        navigations[key] = value;
                    }

                    values[slot] = Expression.Constant(value, slot.Type);
                }

                body = new ReplaceSlots(values).Visit(body);
            }

            var subs = new CollectSubqueries();
            bodies[i] = subs.Visit(body);
            subqueries.AddRange(subs.Pending);
        }

        var replace = new ReplaceSlots(await EvaluateSubqueries(db, subqueries, isAsync, ct).ConfigureAwait(false));
        var ordinal = new OrdinalCompare();
        var matches = new bool[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            // Evaluated once, so interpreting is much cheaper than compiling to IL.
            matches[i] = Expression.Lambda<Func<bool>>(ordinal.Visit(replace.Visit(bodies[i]))).Compile(preferInterpretation: true)();
        }

        return matches;
    }

    /// <summary>Runs the subqueries of every entry: batched when they only differ in one compared value, otherwise once per distinct query.</summary>
    private static async ValueTask<Dictionary<ParameterExpression, Expression>> EvaluateSubqueries(DbContext db,
        List<(ParameterExpression Slot, Expression Query)> pending, bool isAsync, CancellationToken ct)
    {
        var results = new Dictionary<ParameterExpression, Expression>();
        var batches = new Dictionary<Expression, Batch>(ExpressionEqualityComparer.Instance);
        var singles = new Dictionary<Expression, List<ParameterExpression>>(ExpressionEqualityComparer.Instance);
        foreach (var (slot, query) in pending)
        {
            if (Batch.TryDecompose(query, out var template, out var value, out var batch))
            {
                if (!batches.TryGetValue(template, out var existing))
                {
                    batches[template] = existing = batch;
                }

                existing.Slots.Add((slot, value, query));
            }
            else
            {
                if (!singles.TryGetValue(query, out var slots))
                {
                    singles[query] = slots = [];
                }

                slots.Add(slot);
            }
        }

        foreach (var batch in batches.Values)
        {
            var distinct = batch.Slots.Select(s => s.Value).Distinct().ToArray();
            if (distinct.Length == 1)
            {
                // Nothing to batch: one query with the value, as written.
                var value = await QueryExec.Scalar(db, batch.Slots[0].Query, typeof(bool), isAsync, ct).ConfigureAwait(false);
                foreach (var (slot, _, _) in batch.Slots)
                {
                    results[slot] = Expression.Constant(value, typeof(bool));
                }

                continue;
            }

            var found = new HashSet<object?>();
            foreach (var chunk in distinct.Chunk(BatchSize))
            {
                found.UnionWith(await batch.MatchingValuesAsync(db, chunk, isAsync, ct).ConfigureAwait(false));
            }

            foreach (var (slot, value, _) in batch.Slots)
            {
                results[slot] = Expression.Constant(found.Contains(value), typeof(bool));
            }
        }

        // Existence checks over the same source (scopes compared on strings, decimals, dates...) run together, each one
        // exactly as written, as columns of one query.
        var groups = singles.Keys.Where(IsAny)
            .GroupBy(q => ((MethodCallExpression)q).Arguments[0], ExpressionEqualityComparer.Instance)
            .Where(g => g.Skip(1).Any())
            .ToList();
        foreach (var group in groups)
        {
            foreach (var chunk in group.Chunk(ExistsBatchSize))
            {
                if (await AnyManyAsync(db, group.Key, chunk, isAsync, ct).ConfigureAwait(false) is not { } answers)
                {
                    break;
                }

                for (var i = 0; i < chunk.Length; i++)
                {
                    foreach (var slot in singles[chunk[i]])
                    {
                        results[slot] = Expression.Constant(answers[i], typeof(bool));
                    }

                    singles.Remove(chunk[i]);
                }
            }
        }

        foreach (var (query, slots) in singles)
        {
            var type = slots[0].Type;
            var value = await QueryExec.Scalar(db, query, type, isAsync, ct).ConfigureAwait(false);
            foreach (var slot in slots)
            {
                results[slot] = Expression.Constant(value, type);
            }
        }

        return results;
    }

    private static bool IsAny(Expression query)
        => query is MethodCallExpression { Method: { Name: nameof(Queryable.Any), IsGenericMethod: true } m }
           && m.DeclaringType == typeof(Queryable);

    /// <summary>
    /// Runs several <c>source.Any(...)</c> checks as <c>source.OrderBy(key).Select(_ =&gt; new[] { check1, check2, ... })
    /// .FirstOrDefault()</c>. Each check is the original expression, so the database compares values (collation,
    /// precision, padding) exactly as it would in the query of one row. An empty source means that every check is false.
    /// Returns null when the source is not an entity with a key (the order avoids EF's warning on First without OrderBy).
    /// </summary>
    private static async ValueTask<bool[]?> AnyManyAsync(DbContext db, Expression source, Expression[] checks, bool isAsync,
        CancellationToken ct)
    {
        var elementType = ((MethodCallExpression)checks[0]).Method.GetGenericArguments()[0];
        if (db.Model.FindEntityType(elementType)?.FindPrimaryKey()?.Properties[0] is not { PropertyInfo: { } keyProperty })
        {
            return null;
        }

        var row = Expression.Parameter(elementType, "_");
        var ordered = Expression.Call(typeof(Queryable), nameof(Queryable.OrderBy), [elementType, keyProperty.PropertyType], source,
            Expression.Quote(Expression.Lambda(Expression.Property(row, keyProperty), row)));
        var select = Expression.Call(typeof(Queryable), nameof(Queryable.Select), [elementType, typeof(bool[])], ordered,
            Expression.Quote(Expression.Lambda(Expression.NewArrayInit(typeof(bool), checks), row)));
        var first = Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(typeof(bool[])), select);
        var answers = (bool[]?)await QueryExec.Scalar(db, first, typeof(bool[]), isAsync, ct).ConfigureAwait(false);
        return answers ?? new bool[checks.Length];
    }

    /// <summary>Returns <c>k =&gt; k.Key1 == v1 &amp;&amp; ...</c> with the given primary key values.</summary>
    public static LambdaExpression KeyPredicate(IEntityType type, IReadOnlyList<object?> values)
    {
        var x = Expression.Parameter(type.ClrType, "k");
        var properties = type.FindPrimaryKey()!.Properties;
        Expression? body = null;
        for (var i = 0; i < properties.Count; i++)
        {
            var eq = Expression.Equal(KeyExpressions.Property(x, properties[i]), Captured(values[i], properties[i].ClrType));
            body = body is null ? eq : Expression.AndAlso(body, eq);
        }
        return Expression.Lambda(body!, x);
    }

    /// <summary>A value as a query parameter: <c>box.Value</c>.</summary>
    public static Expression Captured(object? value, Type type)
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
        public List<(ParameterExpression Slot, Expression Query, NavigationKey Key)> Pending { get; } = new();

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

            // A principal added or modified in the same SaveChanges is not in the database yet, or not as it will be saved.
            if (chain.Count == 2
                && entry.Reference(nav.Name).TargetEntry is { State: EntityState.Added or EntityState.Modified } target
                && target.Metadata.FindProperty(chain[1].Name) is { } tracked
                && KeyExpressions.Comparer.Equals([.. fk.PrincipalKey.Properties.Select(k => target.CurrentValues[k])], fkValues))
            {
                return Expression.Constant(target.CurrentValues[tracked], node.Type);
            }

            // Trusted query: Set<Principal>().Where(p => p.Key == fk).Select(p => p.Rest).FirstOrDefault()
            var principal = fk.PrincipalEntityType.ClrType;
            var p = Expression.Parameter(principal, "p");
            Expression? keyEq = null;
            for (var i = 0; i < fk.PrincipalKey.Properties.Count; i++)
            {
                var pk = fk.PrincipalKey.Properties[i];
                var eq = Expression.Equal(KeyExpressions.Property(p, pk), Captured(fkValues[i], pk.ClrType));
                keyEq = keyEq is null ? eq : Expression.AndAlso(keyEq, eq);
            }
            Expression selector = p;
            foreach (var member in chain.Skip(1))
            {
                selector = Expression.MakeMemberAccess(selector, member);
            }

            var set = (IQueryable)SetMethod.MakeGenericMethod(principal).InvokeDirect(db)!;
            Expression q = Expression.Call(WhereMethod.MakeGenericMethod(principal), set.Expression, Expression.Quote(Expression.Lambda(keyEq!, p)));
            q = Expression.Call(SelectMethod.MakeGenericMethod(principal, node.Type), q, Expression.Quote(Expression.Lambda(selector, p)));
            q = Expression.Call(AccessMarkers.TrustedMethod.MakeGenericMethod(node.Type), q);
            var first = Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(node.Type), q);

            var slot = Expression.Parameter(node.Type, "nav" + Pending.Count);
            Pending.Add((slot, first, new NavigationKey(string.Join('.', chain.Select(m => m.Name)), fkValues)));
            return slot;
        }

        protected override Expression VisitParameter(ParameterExpression node)
            => node == x
                ? throw new NotSupportedException($"RowAccess: the rule uses the whole {x.Type.Name} entity, which cannot be evaluated on write.")
                : node;

        private static object? DefaultOf(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;
    }

    /// <summary>
    /// <c>string.Compare(a, b)</c> (string range rules) compares by the current culture in memory, so in memory it becomes
    /// <c>string.CompareOrdinal(a, b)</c>: independent of the culture, and equal to the database under binary collations only.
    /// A range comparison with null is false, as in SQL; in memory null would sort before any string.
    /// </summary>
    private sealed class OrdinalCompare : ExpressionVisitor
    {
        private static readonly MethodInfo Compare = AccessFilterBuilder.StringCompare;
        private static readonly MethodInfo CompareOrdinal = typeof(string).GetMethod(nameof(string.CompareOrdinal), [typeof(string), typeof(string)])!;

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var visited = base.VisitBinary(node);
            return node.NodeType is ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                       or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                   && (node.Left as MethodCallExpression ?? node.Right as MethodCallExpression) is { } call && call.Method == Compare
                ? Expression.AndAlso(Expression.AndAlso(NotNull(call.Arguments[0]), NotNull(call.Arguments[1])), visited)
                : visited;
        }

        private static BinaryExpression NotNull(Expression value) => Expression.NotEqual(value, Expression.Constant(null, typeof(string)));

        protected override Expression VisitMethodCall(MethodCallExpression node)
            => node.Method == Compare
                ? Expression.Call(CompareOrdinal, Visit(node.Arguments[0]), Visit(node.Arguments[1]))
                : base.VisitMethodCall(node);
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

    /// <summary>A navigation read with given foreign key values, so that entries with the same key share one query.</summary>
    private sealed class NavigationKey(string path, object?[] values) : IEquatable<NavigationKey>
    {
        private readonly string _path = path;
        private readonly object?[] _values = values;

        public bool Equals(NavigationKey? other)
            => other is not null && _path == other._path && KeyExpressions.Comparer.Equals(_values, other._values);

        public override bool Equals(object? obj) => Equals(obj as NavigationKey);

        public override int GetHashCode()
        {
            return HashCode.Combine(_path, KeyExpressions.Comparer.GetHashCode(_values));
        }
    }
}
