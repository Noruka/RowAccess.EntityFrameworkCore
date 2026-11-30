using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging.Abstractions;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Enforces, in the LINQ expression tree, what <see cref="AccessQueryableExtensions.ApplyAccessFilter{T}(DbSet{T})"/>
/// declares through its markers.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Fail closed: reading a protected entity without an access filter throws <see cref="UnguardedQueryException"/>.</description></item>
/// <item><description>Navigations to protected entities are filtered with the target's rules.</description></item>
/// <item><description>Denied columns are replaced with their default value in projections, so they never reach the SQL. Using them
/// in filters, ordering or joins, or materializing the whole entity, throws <see cref="DeniedColumnException"/>.</description></item>
/// </list>
/// The interceptor only reads <see cref="AccessOptions"/>, never the current user, so it can be a singleton.
/// </remarks>
public sealed class AccessQueryInterceptor : IQueryExpressionInterceptor
{
    private readonly AccessOptions _options;
    private int _invocations;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessQueryInterceptor"/> class.
    /// </summary>
    /// <param name="options">The access configuration.</param>
    public AccessQueryInterceptor(AccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>Gets the access configuration.</summary>
    public AccessOptions Options => _options;

    /// <summary>Gets how many queries this interceptor has processed. EF Core only calls it when it compiles a query.</summary>
    public int Invocations => Volatile.Read(ref _invocations);

    /// <inheritdoc />
    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(queryExpression);
        ArgumentNullException.ThrowIfNull(eventData);
        Interlocked.Increment(ref _invocations);
        if (eventData.Context is { } context)
        {
            _options.ApplyModel(context.Model);
        }

        if (AccessQueryCompiler.CompilingUnfiltered)
        {
            // A compiled query allowed by CompiledQueryBehavior.AllowUnfiltered: only the markers are removed.
            return new Rewriter(_options, new MarkerCollector(), null).RewriteTrusted(queryExpression);
        }

        try
        {
            var collector = new MarkerCollector();
            collector.Visit(queryExpression);
            CheckAutoIncludes(queryExpression, collector, eventData.Context?.Model);
            var writeGuard = AllowedWriteGuard(queryExpression);
            if (writeGuard is not null && IsMarker(writeGuard, AccessMarkers.GuardUpdateMethod))
            {
                CheckUpdateSetters((MethodCallExpression)queryExpression, writeGuard, eventData.Context?.Model);
            }

            return new Rewriter(_options, collector, writeGuard).Rewrite(queryExpression);
        }
        catch (AccessControlException ex)
        {
            RowAccessTelemetry.QueryRejected(ex, eventData.Context is { } db ? RowAccessLog.For(db) : NullLogger.Instance);
            throw;
        }
    }

    /// <summary>
    /// ExecuteUpdate and ExecuteDelete require their source to carry the guard of that action. Any other use of a write
    /// guard, such as reading with the delete rules, is rejected.
    /// </summary>
    private static MethodCallExpression? AllowedWriteGuard(Expression query)
    {
        if (query is not MethodCallExpression top || top.Arguments.Count == 0)
        {
            return null;
        }

        var required = top.Method.Name switch
        {
            "ExecuteDelete" or "ExecuteDeleteAsync" => AccessMarkers.GuardDeleteMethod,
            "ExecuteUpdate" or "ExecuteUpdateAsync" => AccessMarkers.GuardUpdateMethod,
            _ => null
        };
        if (required is null)
        {
            return null;
        }

        for (var e = top.Arguments[0]; e is MethodCallExpression mc && mc.Arguments.Count > 0; e = mc.Arguments[0])
        {
            if (IsMarker(mc, required))
            {
                return mc;
            }

            if (IsAnyGuard(mc))
            {
                var action = required == AccessMarkers.GuardDeleteMethod ? nameof(AccessAction.Delete) : nameof(AccessAction.Update);
                throw new AccessDeniedException($"{top.Method.Name} requires ApplyAccessFilter(AccessAction.{action}) as its source.");
            }
        }

        // No guard at all: if the entity is protected, the rewriter throws UnguardedQueryException.
        return null;
    }

    /// <summary>
    /// ExecuteUpdate does not validate the new values row by row, so it may not set any property the update rule depends
    /// on; otherwise it could move rows out of the subject's reach. SaveChanges validates the resulting row instead.
    /// </summary>
    private static void CheckUpdateSetters(MethodCallExpression executeUpdate, MethodCallExpression guard, Microsoft.EntityFrameworkCore.Metadata.IModel? model)
    {
        if (guard.Arguments[0] is not MethodCallExpression filter || !IsMarker(filter, AccessMarkers.FilterMethod))
        {
            return;
        }

        var predicate = (LambdaExpression)(filter.Arguments[1] is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : filter.Arguments[1]);
        var x = predicate.Parameters[0];
        var used = new HashSet<string>();
        var entityType = model?.FindEntityType(x.Type);
        new MemberFinder(m =>
        {
            if (m.Expression != x)
            {
                return;
            }

            var nav = entityType?.FindNavigation(m.Member.Name);
            if (nav is null)
            {
                used.Add(m.Member.Name);
            }
            else
            {
                foreach (var p in nav.ForeignKey.Properties)
                {
                    used.Add(p.Name);
                }
            }
        }).Visit(predicate.Body);

        if (executeUpdate.Arguments.Count < 2 || executeUpdate.Arguments[1] is not NewArrayExpression setters)
        {
            return;
        }

        foreach (var setter in setters.Expressions.OfType<NewExpression>())
        {
            if (setter.Arguments[0] is LambdaExpression { Body: MemberExpression target } && used.Contains(target.Member.Name))
            {
                throw new AccessDeniedException(
                    $"ExecuteUpdate cannot set {x.Type.Name}.{target.Member.Name} because the update rule depends on it. Use SaveChanges, which validates the resulting row.");
            }
        }
    }

    private sealed class MemberFinder(Action<MemberExpression> onMember) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) { onMember(node); return base.VisitMember(node); }
    }

    /// <summary>
    /// AutoInclude is not part of the tree (EF Core adds it later) and cannot be filtered. If a queried protected entity
    /// auto-includes another protected entity, IgnoreAutoIncludes() is required.
    /// </summary>
    private void CheckAutoIncludes(Expression query, MarkerCollector collector, Microsoft.EntityFrameworkCore.Metadata.IModel? model)
    {
        if (model is null || collector.IgnoresAutoIncludes)
        {
            return;
        }

        foreach (var root in collector.GuardedTypes)
        {
            foreach (var nav in model.FindEntityType(root)?.GetNavigations() ?? [])
            {
                if (nav.IsEagerLoaded && _options.IsProtected(nav.TargetEntityType.ClrType))
                {
                    throw new UnguardedQueryException(
                        $"{root.Name}.{nav.Name} auto-includes {nav.TargetEntityType.ClrType.Name}, which is protected. " +
                        "Use IgnoreAutoIncludes() and an explicit Include (collections are filtered).");
                }
            }
        }
    }

    private static bool IsAnyGuard(MethodCallExpression mc)
        => IsMarker(mc, AccessMarkers.GuardMethod) || IsMarker(mc, AccessMarkers.GuardUpdateMethod) || IsMarker(mc, AccessMarkers.GuardDeleteMethod);

    private sealed class MarkerCollector : ExpressionVisitor
    {
        public HashSet<Expression> GuardedRoots { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<Type, HashSet<string>> Denied { get; } = new();
        /// <summary>The filter of each navigation target, by type. Within one query the subject is the same.</summary>
        public Dictionary<Type, LambdaExpression> Navs { get; } = new();
        public HashSet<Type> GuardedTypes { get; } = new();
        public bool IgnoresAutoIncludes { get; private set; }

        private static LambdaExpression Unquote(Expression arg)
            => (LambdaExpression)(arg is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : arg);

        private void AddDenied(Type t, LambdaExpression lambda)
        {
            if (!Denied.TryGetValue(t, out var set))
            {
                Denied[t] = set = new HashSet<string>();
            }

            if (lambda.Body is NewArrayExpression arr)
            {
                foreach (var item in arr.Expressions)
                {
                    var e = item is UnaryExpression { NodeType: ExpressionType.Convert } c ? c.Operand : item;
                    if (e is MemberExpression m)
                    {
                        set.Add(m.Member.Name);
                    }
                }
            }
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes))
            {
                IgnoresAutoIncludes = true;
            }

            if (IsAnyGuard(node))
            {
                GuardedTypes.Add(node.Method.GetGenericArguments()[0]);
                AddDenied(node.Method.GetGenericArguments()[0], Unquote(node.Arguments[1]));
                if (Unquote(node.Arguments[2]).Body is NewArrayExpression navs)
                {
                    foreach (var item in navs.Expressions)
                    {
                        if (item is MethodCallExpression nav && IsMarker(nav, AccessMarkers.NavMethod))
                        {
                            var target = nav.Method.GetGenericArguments()[1];
                            Navs.TryAdd(target, Unquote(nav.Arguments[1]));
                            AddDenied(target, Unquote(nav.Arguments[2]));
                        }
                    }
                }

                MarkRoot(node.Arguments[0]);
            }
            else if (IsMarker(node, AccessMarkers.InternalMethod))
            {
                MarkRoot(node.Arguments[0]);
            }
            return base.VisitMethodCall(node);
        }

        private void MarkRoot(Expression e)
        {
            while (e is MethodCallExpression mc && mc.Arguments.Count > 0)
            {
                e = mc.Arguments[0];
            }

            GuardedRoots.Add(e);
        }
    }

    private sealed class Rewriter(AccessOptions options, MarkerCollector collector, MethodCallExpression? allowedWriteGuard) : ExpressionVisitor
    {
        private static readonly MethodInfo QueryableWhere = typeof(Queryable).GetMethods()
            .Single(m => m.Name == nameof(Queryable.Where) && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);
        private static readonly MethodInfo EnumerableWhere = typeof(Enumerable).GetMethods()
            .Single(m => m.Name == nameof(Enumerable.Where) && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);
        private static readonly MethodInfo EnumerableCount = typeof(Enumerable).GetMethods()
            .Single(m => m.Name == nameof(Enumerable.Count) && m.GetParameters().Length == 1);
        private static readonly MethodInfo ThenIncludeCollection = typeof(EntityFrameworkQueryableExtensions).GetMethods()
            .Single(m => m.Name == nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                         && m.GetParameters()[0].ParameterType.GetGenericArguments()[1].IsGenericType);
        private static readonly MethodInfo ThenIncludeReference = typeof(EntityFrameworkQueryableExtensions).GetMethods()
            .Single(m => m.Name == nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                         && !m.GetParameters()[0].ParameterType.GetGenericArguments()[1].IsGenericType);
        private static readonly MethodInfo IncludeMethod = typeof(EntityFrameworkQueryableExtensions).GetMethods()
            .Single(m => m.Name == nameof(EntityFrameworkQueryableExtensions.Include) && m.GetGenericArguments().Length == 2);

        private int _projection;
        /// <summary>
        /// Greater than zero inside code generated by RowAccess (root and navigation filters), where navigations are not
        /// rewritten and columns are not checked. This keeps scope paths such as <c>v =&gt; v.Employee.DepartmentId</c> working.
        /// </summary>
        private int _trusted;

        public Expression Rewrite(Expression root)
        {
            var result = Visit(root);
            CheckMaterialized(ElementType(root.Type), new HashSet<Type>());
            return result;
        }

        public Expression RewriteTrusted(Expression root) => Trusted(root);

        /// <summary>
        /// Throws if the query result materializes a whole entity with denied columns, directly or inside an anonymous type,
        /// a collection or a grouping.
        /// </summary>
        private void CheckMaterialized(Type type, HashSet<Type> seen)
        {
            if (!seen.Add(type))
            {
                return;
            }

            if (collector.Denied.TryGetValue(type, out var d) && d.Count > 0)
            {
                throw new DeniedColumnException(
                    $"The query returns whole {type.Name} entities but some columns are denied ({string.Join(", ", d)}). Use Select.");
            }

            if (IsAnonymous(type))
            {
                foreach (var property in type.GetProperties())
                {
                    CheckMaterialized(property.PropertyType, seen);
                }
            }
            else if (CollectionElement(type) is { } element)
            {
                CheckMaterialized(element, seen);
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IGrouping<,>))
            {
                CheckMaterialized(type.GetGenericArguments()[0], seen);
            }
        }

        /// <summary>
        /// Anonymous types carry whole entities between operators, for example the transparent identifiers the compiler
        /// generates for query syntax (<c>new { v, e }</c>). Their members are not navigations.
        /// </summary>
        private static bool IsAnonymous(Type type)
            => type.IsGenericType && type.IsSealed && type.Name.Contains("AnonymousType", StringComparison.Ordinal)
               && Attribute.IsDefined(type, typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute));

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var m = node.Method;
            if (IsMarker(node, AccessMarkers.GuardUpdateMethod) || IsMarker(node, AccessMarkers.GuardDeleteMethod))
            {
                if (!ReferenceEquals(node, allowedWriteGuard))
                {
                    throw new AccessDeniedException(
                        "ApplyAccessFilter(Update/Delete) is only valid as the source of ExecuteUpdate/ExecuteDelete. Use ApplyAccessFilter() to read.");
                }

                return Visit(node.Arguments[0]);
            }
            if (IsMarker(node, AccessMarkers.GuardMethod) || IsMarker(node, AccessMarkers.InternalMethod))
            {
                return Visit(node.Arguments[0]);
            }

            if (IsMarker(node, AccessMarkers.TrustedMethod))
            {
                return Trusted(node.Arguments[0]);
            }

            if (IsMarker(node, AccessMarkers.FilterMethod))
            {
                var source = Visit(node.Arguments[0]);
                var predicate = Trusted(node.Arguments[1]);
                return Expression.Call(QueryableWhere.MakeGenericMethod(m.GetGenericArguments()[0]), source, predicate);
            }

            if (_trusted > 0)
            {
                return base.VisitMethodCall(node);
            }

            // Include(e => e.Items) becomes Include(e => e.Items.Where(filter)), which changes the lambda return type.
            if (m.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                && m.Name is nameof(EntityFrameworkQueryableExtensions.Include) or nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                && node.Arguments.Count == 2 && Unquote(node.Arguments[1]) is { } include)
            {
                var source = Visit(node.Arguments[0]);
                var body = Visit(include.Body);
                if (body.Type == include.Body.Type && source.Type == node.Arguments[0].Type)
                {
                    return node.Update(null, [source, Expression.Quote(Expression.Lambda(body, include.Parameters))]);
                }

                var lambda = Expression.Quote(Expression.Lambda(body, include.Parameters));
                if (m.Name == nameof(EntityFrameworkQueryableExtensions.Include))
                {
                    return Expression.Call(IncludeMethod.MakeGenericMethod(m.GetGenericArguments()[0], body.Type), source, lambda);
                }
                // The previous Include may have changed from List<T> to IEnumerable<T> (filtered collection): pick the matching overload.
                var previous = source.Type.GetGenericArguments()[1];
                var previousElement = previous.IsGenericType && previous.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    ? previous.GetGenericArguments()[0] : null;
                var thenInclude = (previousElement is null ? ThenIncludeReference : ThenIncludeCollection)
                    .MakeGenericMethod(m.GetGenericArguments()[0], previousElement ?? previous, body.Type);
                return Expression.Call(thenInclude, source, lambda);
            }

            // EF.Property(x, "Column") must not bypass denied columns.
            if (m.DeclaringType == typeof(EF) && m.Name == nameof(EF.Property)
                && node.Arguments[1] is ConstantExpression { Value: string name }
                && collector.Denied.TryGetValue(node.Arguments[0].Type, out var dn) && dn.Contains(name))
            {
                return DeniedMember(node.Arguments[0].Type, name, node.Type);
            }

            // Projections: all of Select/SelectMany; only the result selector of Join/GroupJoin/LeftJoin/RightJoin (keys are a
            // use of the column); everything but the key of GroupBy.
            if (m.DeclaringType == typeof(Queryable) && ProjectionArgsFrom(m) is { } firstProjection)
            {
                var args = node.Arguments.ToArray();
                for (var i = 0; i < args.Length; i++)
                {
                    var projection = i >= firstProjection && !(m.Name == nameof(Queryable.GroupBy) && i == 1);
                    if (projection)
                    {
                        _projection++;
                    }

                    try { args[i] = Visit(args[i]); }
                    finally
                    {
                        if (projection)
                        {
                            _projection--;
                        }
                    }
                }
                return node.Update(null, args);
            }
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (_trusted > 0)
            {
                return base.VisitMember(node);
            }

            // v.Employee.Name becomes filter(v.Employee) ? v.Employee.Name : default
            if (node.Expression is MemberExpression nav && IsReferenceNavigation(nav))
            {
                if (collector.Denied.TryGetValue(nav.Type, out var dnav) && dnav.Contains(node.Member.Name))
                {
                    return DeniedMember(nav.Type, node.Member.Name, node.Type);
                }

                var (navExpr, cond) = GuardNavigation(nav);
                return Expression.Condition(cond, Expression.MakeMemberAccess(navExpr, node.Member), DefaultConstant(node.Type));
            }

            // v.Employee used as a whole (projection, Include, comparison...) cannot be filtered without losing the row.
            if (IsReferenceNavigation(node))
            {
                RequireNavigationFilter(node.Type);
                throw new DeniedColumnException(
                    $"Navigation {node.Member.DeclaringType?.Name}.{node.Member.Name} leads to {node.Type.Name}, which is protected. " +
                    $"Project its columns (x => x.{node.Member.Name}.Column). Including protected references is not supported.");
            }

            // d.Employees.Count (property) becomes Enumerable.Count(d.Employees.Where(filter))
            if (node.Member.Name == nameof(ICollection<object>.Count) && node.Expression is MemberExpression coll
                && coll.Expression is not null && CollectionElement(coll.Type) is { } ce && options.IsProtected(ce))
            {
                return Expression.Call(EnumerableCount.MakeGenericMethod(ce), FilterCollection(coll, ce));
            }

            // d.Employees becomes d.Employees.Where(filter)
            if (node.Expression is not null && CollectionElement(node.Type) is { } element && options.IsProtected(element))
            {
                return FilterCollection(node, element);
            }

            if (node.Expression is { } e && collector.Denied.TryGetValue(e.Type, out var denied))
            {
                if (denied.Contains(node.Member.Name))
                {
                    return DeniedMember(e.Type, node.Member.Name, node.Type);
                }

                if (e is ParameterExpression)
                {
                    // An allowed member of the parameter: not a use of the whole entity.
                    return node;
                }
            }
            return base.VisitMember(node);
        }

        private static int? ProjectionArgsFrom(MethodInfo m) => m.Name switch
        {
            nameof(Queryable.Select) or nameof(Queryable.SelectMany) => 1,
            nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or "LeftJoin" or "RightJoin" => 4,
            nameof(Queryable.GroupBy) => 1,
            _ => null
        };

        private bool IsReferenceNavigation(MemberExpression m)
            => m.Expression is not null && options.IsProtected(m.Type) && !IsAnonymous(m.Member.DeclaringType!);

        /// <summary>Returns the rewritten navigation and the accumulated condition, including earlier navigations in the chain.</summary>
        private (Expression Nav, Expression Condition) GuardNavigation(MemberExpression nav)
        {
            Expression source;
            Expression? cond = null;
            if (nav.Expression is MemberExpression inner && IsReferenceNavigation(inner))
            {
                (source, cond) = GuardNavigation(inner);
            }
            else
            {
                source = VisitSource(nav.Expression!);
            }

            var navExpr = Expression.MakeMemberAccess(source, nav.Member);
            var pred = Inline(RequireNavigationFilter(nav.Type), navExpr);
            return (navExpr, cond is null ? pred : Expression.AndAlso(cond, pred));
        }

        private Expression FilterCollection(MemberExpression node, Type element)
        {
            var filter = RequireNavigationFilter(element);
            var collection = Expression.MakeMemberAccess(VisitSource(node.Expression!), node.Member);
            var p = Expression.Parameter(element, "n");
            var lambda = Expression.Lambda(Inline(filter, p), p);
            // Returns IEnumerable<T>. LINQ operators accept it; code that requires the concrete type (List<T>) fails when rebuilt.
            return Expression.Call(EnumerableWhere.MakeGenericMethod(element), collection, lambda);
        }

        private LambdaExpression RequireNavigationFilter(Type target)
            => collector.Navs.TryGetValue(target, out var f)
                ? f
                : throw new UnguardedQueryException(
                    $"Navigation to {target.Name} has no filter and the entity is protected. Start the query with ApplyAccessFilter() " +
                    "on a protected entity from which it is reachable.");

        /// <summary>Does not visit a lambda parameter, which is not a use of the whole entity.</summary>
        private Expression VisitSource(Expression e) => e is ParameterExpression ? e : Visit(e);

        private Expression Inline(LambdaExpression filter, Expression target)
            => Trusted(new ParameterReplacer(filter.Parameters[0], target).Visit(filter.Body));

        private Expression Trusted(Expression e)
        {
            _trusted++;
            try { return Visit(e); }
            finally { _trusted--; }
        }

        // Only the body: the declared lambda parameters are not uses of the entity.
        protected override Expression VisitLambda<TDelegate>(Expression<TDelegate> node)
        {
            var body = Visit(node.Body);
            if (ReferenceEquals(body, node.Body))
            {
                return node;
            }

            if (!node.ReturnType.IsAssignableFrom(body.Type))
            {
                throw new NotSupportedException(
                    $"RowAccess: a protected collection is used directly as {node.ReturnType.Name}. Project it with Select(...) or use Include.");
            }

            return Expression.Lambda<TDelegate>(body, node.Parameters);
        }

        protected override Expression VisitNew(NewExpression node)
        {
            // An entity passed whole into an anonymous type is carried, not materialized; CheckMaterialized covers the result.
            var carrier = IsAnonymous(node.Type);
            var args = node.Arguments.Select(a => carrier && a is ParameterExpression ? a : Visit(a)).ToArray();
            for (var i = 0; i < args.Length; i++)
            {
                if (!node.Constructor!.GetParameters()[i].ParameterType.IsAssignableFrom(args[i]!.Type))
                {
                    throw new NotSupportedException(
                        "RowAccess: a protected collection is projected as a whole. Use Select(...) on it, for example e.Items.Select(i => i.Name).ToList().");
                }
            }

            return node.Update(args!);
        }

        private static LambdaExpression? Unquote(Expression e)
            => (e is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : e) as LambdaExpression;

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (_trusted == 0 && _projection > 0 && collector.Denied.TryGetValue(node.Type, out var d) && d.Count > 0)
            {
                throw new DeniedColumnException(
                    $"The whole {node.Type.Name} entity is projected but some columns are denied ({string.Join(", ", d)}). Project columns only.");
            }

            return node;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is QueryRootExpression qr)
            {
                CheckRoot(node, qr.ElementType);
            }

            return base.VisitExtension(node);
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable q)
            {
                CheckRoot(node, q.ElementType);
            }

            return node;
        }

        private void CheckRoot(Expression node, Type t)
        {
            if (_trusted == 0 && options.IsProtected(t) && !collector.GuardedRoots.Contains(node))
            {
                throw new UnguardedQueryException(
                    $"{t.Name} is protected and is read without ApplyAccessFilter().");
            }
        }

        private Expression DeniedMember(Type entity, string member, Type memberType)
        {
            if (_projection > 0)
            {
                // The column does not enter the SELECT.
                return Expression.Default(memberType);
            }

            throw new DeniedColumnException(
                $"Column {entity.Name}.{member} is denied and cannot be used in filters, ordering or joins.");
        }

        /// <summary>A constant default value. EF Core translates a constant better than a DefaultExpression in predicates.</summary>
        private static ConstantExpression DefaultConstant(Type t)
            => Expression.Constant(t.IsValueType ? Activator.CreateInstance(t) : null, t);

        private static Type? CollectionElement(Type t)
        {
            if (t == typeof(string) || !typeof(System.Collections.IEnumerable).IsAssignableFrom(t))
            {
                return null;
            }

            var e = t.GetInterfaces().Prepend(t)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return e?.GetGenericArguments()[0];
        }

        private static Type ElementType(Type t)
        {
            var q = t.GetInterfaces().Prepend(t)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IQueryable<>));
            return q?.GetGenericArguments()[0] ?? t;
        }
    }

    private static bool IsMarker(MethodCallExpression node, MethodInfo def)
        => node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == def;
}
