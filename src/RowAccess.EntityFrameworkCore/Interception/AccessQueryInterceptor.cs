using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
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
    [EditorBrowsable(EditorBrowsableState.Never)]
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
            return new Rewriter(_options, new MarkerCollector(), null, null).RewriteTrusted(queryExpression);
        }

        try
        {
            var model = eventData.Context?.Model;
            var collector = new MarkerCollector();
            collector.Visit(queryExpression);
            CheckDeleteCascades(queryExpression, model);
            var writeGuard = AllowedWriteGuard(queryExpression);
            if (writeGuard is not null && IsMarker(writeGuard, AccessMarkers.GuardUpdateMethod))
            {
                CheckUpdateSetters((MethodCallExpression)queryExpression, writeGuard, model);
            }

            return new Rewriter(_options, collector, writeGuard, model).Rewrite(queryExpression);
        }
        catch (AccessControlException ex)
        {
            RowAccessTelemetry.QueryRejected(ex, eventData.Context is { } db ? RowAccessLog.For(db) : NullLogger.Instance);
            throw;
        }
    }

    /// <summary>
    /// ExecuteUpdate and ExecuteDelete require their source to carry the guard of that action. Any other use of a write
    /// guard, such as reading with the delete rules, is rejected. Protected rows must be the guard's own rows: only operators
    /// that keep them (filters, ordering, paging, tags) may stand between the guard and the bulk operation.
    /// </summary>
    private MethodCallExpression? AllowedWriteGuard(Expression query)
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

        var action = required == AccessMarkers.GuardDeleteMethod ? nameof(AccessAction.Delete) : nameof(AccessAction.Update);
        var written = ElementType(top.Arguments[0].Type);
        for (var e = top.Arguments[0]; e is MethodCallExpression mc && mc.Arguments.Count > 0; e = mc.Arguments[0])
        {
            if (IsMarker(mc, required))
            {
                return mc;
            }

            if (IsAnyGuard(mc))
            {
                throw new AccessDeniedException($"{top.Method.Name} requires ApplyAccessFilter(AccessAction.{action}) as its source.");
            }

            if (_options.IsProtected(written) && !KeepsRows(mc))
            {
                throw new AccessDeniedException(
                    $"{top.Method.Name} on {written.Name} must run on the rows of ApplyAccessFilter(AccessAction.{action}) on {written.Name}; " +
                    $"{mc.Method.Name} does not keep them.");
            }
        }

        // No guard at all: if the entity is protected, the rewriter throws UnguardedQueryException.
        return null;
    }

    /// <summary>
    /// Operators that return rows of the entity their source reads, as its type or a derived one, without projecting or joining
    /// them. IgnoreQueryFilters can return more rows than its source, but only EF Core query filters are dropped, not the guard's.
    /// </summary>
    private static bool KeepsRows(MethodCallExpression mc)
        => (mc.Method.DeclaringType == typeof(Queryable)
                ? mc.Method.Name is nameof(Queryable.Where) or nameof(Queryable.OfType) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                    or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take)
                : mc.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                  && mc.Method.Name is nameof(EntityFrameworkQueryableExtensions.TagWith) or nameof(EntityFrameworkQueryableExtensions.TagWithCallSite)
                    or nameof(EntityFrameworkQueryableExtensions.AsNoTracking) or nameof(EntityFrameworkQueryableExtensions.AsTracking)
                    or nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters) or nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes))
           && ElementType(mc.Arguments[0].Type).IsAssignableFrom(ElementType(mc.Type));

    /// <summary>
    /// ExecuteUpdate does not validate the new values row by row, so it may not set any property the update rule depends
    /// on; otherwise it could move rows out of the subject's reach. SaveChanges validates the resulting row instead.
    /// Setters that cannot be read as a member of the entity are rejected.
    /// </summary>
    private static void CheckUpdateSetters(MethodCallExpression executeUpdate, MethodCallExpression guard, IModel? model)
    {
        var entity = guard.Method.GetGenericArguments()[0];
        var cannotVerify = new AccessDeniedException(
            $"ExecuteUpdate on {entity.Name} cannot verify its setters against the update rule. Use SaveChanges, which validates the resulting row.");
        if (executeUpdate.Arguments is not [_, NewArrayExpression setters])
        {
            throw cannotVerify;
        }

        var targets = setters.Expressions
            .Select(s => s is NewExpression { Arguments: [LambdaExpression selector, ..] } && RootMember(selector.Body, selector.Parameters[0]) is { } name
                ? name
                : throw cannotVerify)
            .ToList();

        if (guard.Arguments[0] is not MethodCallExpression filter || !IsMarker(filter, AccessMarkers.FilterMethod))
        {
            return;
        }

        var predicate = Unquote(filter.Arguments[1])!;
        var x = predicate.Parameters[0];
        var used = new HashSet<string>();
        var entityType = model?.FindEntityType(x.Type);
        new ChainFinder(e =>
        {
            if (RootMember(e, x) is not { } name)
            {
                return;
            }

            used.Add(name);
            foreach (var p in entityType?.FindNavigation(name)?.ForeignKey.Properties ?? [])
            {
                used.Add(p.Name);
            }
        }).Visit(predicate.Body);

        if (targets.FirstOrDefault(used.Contains) is { } target)
        {
            throw new AccessDeniedException(
                $"ExecuteUpdate cannot set {entity.Name}.{target} because the update rule depends on it. Use SaveChanges, which validates the resulting row.");
        }
    }

    private sealed class ChainFinder(Action<Expression> onChain) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) { onChain(node); return base.VisitMember(node); }
        protected override Expression VisitMethodCall(MethodCallExpression node) { onChain(node); return base.VisitMethodCall(node); }
    }

    /// <summary>
    /// The member of <paramref name="x"/> at the root of a chain such as <c>x.Address.City</c> or <c>EF.Property(x, "Name")</c>,
    /// or <see langword="null"/> if <paramref name="e"/> is not such a chain.
    /// </summary>
    private static string? RootMember(Expression e, ParameterExpression x) => StripConvert(e) switch
    {
        MemberExpression { Expression: { } source } m => StripConvert(source) == x ? m.Member.Name : RootMember(source, x),
        MethodCallExpression mc when EfPropertyName(mc) is { } name => StripConvert(mc.Arguments[0]) == x ? name : RootMember(mc.Arguments[0], x),
        _ => null,
    };

    private static string? EfPropertyName(MethodCallExpression mc)
        => mc.Method.DeclaringType == typeof(EF) && mc.Method.Name == nameof(EF.Property) && mc.Arguments[1] is ConstantExpression { Value: string name }
            ? name
            : null;

    private static Expression StripConvert(Expression e)
        => e is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } u ? StripConvert(u.Operand) : e;

    /// <summary>
    /// ExecuteDelete runs in the database, where Cascade and SetNull foreign keys change dependent rows that RowAccess never
    /// sees. SaveChanges loads and validates those dependents instead.
    /// </summary>
    private void CheckDeleteCascades(Expression query, IModel? model)
    {
        if (model is null
            || query is not MethodCallExpression { Method.Name: "ExecuteDelete" or "ExecuteDeleteAsync", Arguments: [var source, ..] } top
            || model.FindEntityType(ElementType(source.Type)) is not { } root)
        {
            return;
        }

        foreach (var fk in AccessSaveChangesInterceptor.CascadesFrom(root))
        {
            if (AccessSaveChangesInterceptor.ProtectedReached(_options, fk, []) is { } dependent)
            {
                throw new AccessDeniedException(
                    $"{top.Method.Name} on {root.ClrType.Name} would cascade in the database to protected {dependent.ClrType.Name}; " +
                    "delete through SaveChanges, which validates dependents.");
            }
        }
    }

    /// <summary>The entities reached from <paramref name="type"/>, or from its derived types, through the navigation <paramref name="name"/>.</summary>
    private static IEnumerable<IEntityType> NavigationTargets(IEntityType type, string name)
        => type.GetDerivedTypesInclusive()
            .Select(t => (INavigationBase?)t.FindNavigation(name) ?? t.FindSkipNavigation(name))
            .OfType<INavigationBase>()
            .Select(n => n.TargetEntityType)
            .Distinct();

    /// <summary>
    /// The entities each segment of <c>Include("A.B")</c> reaches, in order. EF Core resolves each segment on the entity
    /// types reached so far, including their derived types.
    /// </summary>
    private static IEnumerable<IEntityType> IncludePathTargets(IModel model, Type root, string path)
    {
        IEnumerable<IEntityType> types = model.FindEntityType(root) is { } entityType ? [entityType] : [];
        foreach (var segment in path.Split('.'))
        {
            types = types.SelectMany(t => NavigationTargets(t, segment)).ToList();
            foreach (var type in types)
            {
                yield return type;
            }
        }
    }

    /// <summary>
    /// The types a query result is made of: the type itself, the members of anonymous types, collection elements, grouping
    /// keys and the type arguments of other generic types (tuples, KeyValuePair, Nullable, wrappers). Lambdas, such as the
    /// setters of ExecuteUpdate, are not materialized.
    /// </summary>
    private static IEnumerable<Type> ResultTypes(Type type, HashSet<Type>? seen = null)
    {
        seen ??= [];
        if (typeof(Delegate).IsAssignableFrom(type) || typeof(Expression).IsAssignableFrom(type) || !seen.Add(type))
        {
            yield break;
        }

        yield return type;
        IEnumerable<Type> parts = IsAnonymous(type) ? type.GetProperties().Select(p => p.PropertyType)
            : CollectionElement(type) is { } element ? [element]
            : type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type) ? [typeof(object)] // (IEnumerable)c.Orders
            : type.GetGenericArguments();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IGrouping<,>))
        {
            parts = parts.Append(type.GetGenericArguments()[0]);
        }

        foreach (var part in parts.SelectMany(p => ResultTypes(p, seen)))
        {
            yield return part;
        }
    }

    private static LambdaExpression? Unquote(Expression e)
        => (e is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : e) as LambdaExpression;

    /// <summary>
    /// Anonymous types carry whole entities between operators, for example the transparent identifiers the compiler
    /// generates for query syntax (<c>new { v, e }</c>). Their members are not navigations.
    /// </summary>
    private static bool IsAnonymous(Type type)
        => type.IsGenericType && type.IsSealed && type.Name.Contains("AnonymousType", StringComparison.Ordinal)
           && Attribute.IsDefined(type, typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute));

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

    private static bool IsAnyGuard(MethodCallExpression mc)
        => IsMarker(mc, AccessMarkers.GuardMethod) || IsMarker(mc, AccessMarkers.GuardUpdateMethod) || IsMarker(mc, AccessMarkers.GuardDeleteMethod);

    private sealed class MarkerCollector : ExpressionVisitor
    {
        private readonly Dictionary<Type, HashSet<string>> _denied = new();

        public HashSet<Expression> GuardedRoots { get; } = new(ReferenceEqualityComparer.Instance);
        /// <summary>The filter of each navigation target, by type. Within one query the subject is the same.</summary>
        public Dictionary<Type, LambdaExpression> Navs { get; } = new();
        /// <summary>
        /// The types bound into DTOs or handed to client code: member assignments, constructor arguments of types that are not
        /// anonymous, and the arguments and instance of methods that are not LINQ or EF Core operators.
        /// </summary>
        public List<Type> Bound { get; } = [];

        /// <summary>
        /// The denied columns of every guarded type that <paramref name="t"/> can hold or be held by (its hierarchy, its
        /// interfaces, object), matched by name; <see langword="null"/> if no guarded type is related.
        /// </summary>
        public IReadOnlySet<string>? DeniedFor(Type t)
        {
            HashSet<string>? result = null;
            foreach (var (type, set) in _denied)
            {
                if (type.IsAssignableFrom(t) || t.IsAssignableFrom(type))
                {
                    (result ??= []).UnionWith(set);
                }
            }

            return result;
        }

        private static LambdaExpression Unquote(Expression arg)
            => (LambdaExpression)(arg is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : arg);

        private void AddDenied(Type t, LambdaExpression lambda)
        {
            if (!_denied.TryGetValue(t, out var set))
            {
                _denied[t] = set = new HashSet<string>();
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
            if (IsAnyGuard(node))
            {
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
            else if (IsClientMethod(node.Method))
            {
                node.Arguments.ToList().ForEach(AddBound);
                if (node.Object is { } instance)
                {
                    AddBound(instance);
                }
            }

            return base.VisitMethodCall(node);
        }

        // User-defined operators and conversions run on the client like any other client method.
        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (IsClientMethod(node.Method))
            {
                AddBound(node.Operand);
            }

            return base.VisitUnary(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (IsClientMethod(node.Method))
            {
                AddBound(node.Left);
                AddBound(node.Right);
            }

            return base.VisitBinary(node);
        }

        /// <summary>
        /// A method that may run on the client with whole entities. Translatable methods (string, Math...) only receive
        /// columns, so binding their arguments costs nothing.
        /// </summary>
        private static bool IsClientMethod(MethodInfo? method)
            => method?.DeclaringType is { } declaring && declaring != typeof(Queryable) && declaring != typeof(Enumerable)
               && declaring != typeof(AccessMarkers) && !IsEfCoreAssembly(declaring.Assembly.GetName().Name);

        // EF Core's own assemblies, not namespaces: any library can declare a type in a Microsoft.EntityFrameworkCore namespace.
        private static bool IsEfCoreAssembly(string? name)
            => name is "Microsoft.EntityFrameworkCore"
               || name?.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal) == true;

        // A delegate invoked in the query, for example a captured Func<Order, string>, runs on the client with its arguments.
        protected override Expression VisitInvocation(InvocationExpression node)
        {
            node.Arguments.ToList().ForEach(AddBound);
            return base.VisitInvocation(node);
        }

        protected override MemberAssignment VisitMemberAssignment(MemberAssignment node)
        {
            AddBound(node.Expression);
            return base.VisitMemberAssignment(node);
        }

        protected override Expression VisitNew(NewExpression node)
        {
            if (!IsAnonymous(node.Type))
            {
                node.Arguments.ToList().ForEach(AddBound);
            }

            return base.VisitNew(node);
        }

        /// <summary>
        /// Binds a value with its own type, also when boxed to object, and each branch of a conditional or coalesce. What is
        /// still typed as object is bound as object, which <see cref="DeniedFor"/> relates to every guarded type.
        /// </summary>
        private void AddBound(Expression e)
        {
            switch (StripConvert(e))
            {
                case ConditionalExpression c:
                    AddBound(c.IfTrue);
                    AddBound(c.IfFalse);
                    break;
                case BinaryExpression { NodeType: ExpressionType.Coalesce } b:
                    AddBound(b.Left);
                    AddBound(b.Right);
                    break;
                case NewArrayExpression array: // params object[], for example string.Format with four or more values
                    array.Expressions.ToList().ForEach(AddBound);
                    break;
                case ConstantExpression:
                    break;
                case var value:
                    Bound.Add(value.Type);
                    break;
            }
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

    private sealed class Rewriter(AccessOptions options, MarkerCollector collector, MethodCallExpression? allowedWriteGuard, IModel? model) : ExpressionVisitor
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
            foreach (var type in collector.Bound.Prepend(ElementType(root.Type)))
            {
                CheckMaterialized(type);
            }

            return result;
        }

        public Expression RewriteTrusted(Expression root) => Trusted(root);

        /// <summary>
        /// Throws if the query result, or a value bound into a DTO, materializes a whole entity with denied columns, directly
        /// or inside an anonymous type, a collection, a grouping or another generic type.
        /// </summary>
        private void CheckMaterialized(Type result)
        {
            foreach (var type in ResultTypes(result))
            {
                if (collector.DeniedFor(type) is { Count: > 0 } d)
                {
                    throw new DeniedColumnException(
                        $"The query returns whole {type.Name} entities but some columns are denied ({string.Join(", ", d)}). Use Select.");
                }
            }
        }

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

            if (m.DeclaringType == typeof(EntityFrameworkQueryableExtensions) && m.Name == nameof(EntityFrameworkQueryableExtensions.Include)
                && node.Arguments[1].Type == typeof(string))
            {
                CheckStringInclude(node);
            }

            // Include(e => e.Items) becomes Include(e => e.Items.Where(filter)), which changes the lambda return type.
            if (m.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                && m.Name is nameof(EntityFrameworkQueryableExtensions.Include) or nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                && node.Arguments.Count == 2 && Unquote(node.Arguments[1]) is { } include)
            {
                // Included entities are materialized whole, so their denied columns would be loaded.
                var included = CollectionElement(include.Body.Type) ?? include.Body.Type;
                if (collector.DeniedFor(included) is { Count: > 0 } deniedIncluded)
                {
                    throw new DeniedColumnException(
                        $"Include of {included.Name} loads whole entities but some columns are denied ({string.Join(", ", deniedIncluded)}). Use Select.");
                }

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

            // EF.Property(x, "Column") must not bypass denied columns, nor EF.Property(x, "Navigation") the navigation filters.
            if (m.DeclaringType == typeof(EF) && m.Name == nameof(EF.Property))
            {
                var name = EfPropertyName(node) ?? throw new DeniedColumnException("EF.Property requires a constant property name.");
                var instance = StripConvert(node.Arguments[0]).Type;
                if (collector.DeniedFor(instance)?.Contains(name) == true)
                {
                    return DeniedMember(instance, name, node.Type);
                }

                if (LeadsToProtected(instance, name, node.Type))
                {
                    throw new DeniedColumnException(
                        $"EF.Property({instance.Name}, \"{name}\") leads to a protected entity. Use the navigation property (x.{name}) so its access filter applies.");
                }
            }

            // Projections (Select/SelectMany, the result selector of joins, the element and result selectors of GroupBy) replace
            // denied columns with their default value. Any other lambda (filters, ordering, keys, aggregates) uses the column,
            // also inside a projection.
            if (m.DeclaringType == typeof(Queryable) || m.DeclaringType == typeof(Enumerable))
            {
                var depth = _projection;
                var args = node.Arguments.ToArray();
                for (var i = 0; i < args.Length; i++)
                {
                    if (IsProjectionArgument(m.Name, i))
                    {
                        _projection = m.DeclaringType == typeof(Queryable) ? depth + 1 : depth;
                    }
                    else if (Unquote(args[i]) is not null)
                    {
                        _projection = 0;
                    }

                    try { args[i] = Visit(args[i]); }
                    finally { _projection = depth; }
                }
                return node.Update(null, args);
            }
            return base.VisitMethodCall(node);
        }

        /// <summary>
        /// <c>Include("Path")</c> cannot be rewritten with a filter, so it may not reach a protected entity. EF Core resolves
        /// each segment on the entity types reached so far, including their derived types.
        /// </summary>
        private void CheckStringInclude(MethodCallExpression node)
        {
            var root = node.Method.GetGenericArguments()[0];
            if (model is null || node.Arguments[1] is not ConstantExpression { Value: string path })
            {
                throw new UnguardedQueryException($"Include on {root.Name} with a string path cannot be verified. Use the lambda Include.");
            }

            if (IncludePathTargets(model, root, path).FirstOrDefault(options.IsProtectedEntity) is { } target)
            {
                throw new UnguardedQueryException(
                    $"Include(\"{path}\") on {root.Name} reaches {target.ClrType.Name}, which is protected. " +
                    "Use the lambda Include (collections are filtered) or project its columns.");
            }
        }

        private bool LeadsToProtected(Type instance, string name, Type propertyType)
            => options.IsProtected(propertyType)
               || (CollectionElement(propertyType) is { } element && options.IsProtected(element))
               || (model?.FindEntityType(instance) is { } entityType && NavigationTargets(entityType, name).Any(options.IsProtectedEntity));

        protected override Expression VisitMember(MemberExpression node)
        {
            if (_trusted > 0)
            {
                return base.VisitMember(node);
            }

            // v.Employee.Name becomes filter(v.Employee) ? v.Employee.Name : default
            if (node.Expression is MemberExpression nav && IsReferenceNavigation(nav))
            {
                if (DeniedColumn(nav.Type, node) is { } column)
                {
                    return column;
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

            if (node.Expression is { } e && DeniedColumn(e.Type, node) is { } denied)
            {
                return denied;
            }

            // An allowed, mapped member of the parameter: not a use of the whole entity.
            return node.Expression is ParameterExpression ? node : base.VisitMember(node);
        }

        /// <summary>
        /// The replacement of <paramref name="node"/> if it reads a denied column of <paramref name="entity"/>, else null.
        /// EF Core evaluates an unmapped member on the client by loading the whole entity, so it is rejected when columns are denied.
        /// </summary>
        private Expression? DeniedColumn(Type entity, MemberExpression node)
        {
            if (collector.DeniedFor(entity) is not { Count: > 0 } denied)
            {
                return null;
            }

            if (denied.Contains(node.Member.Name))
            {
                return DeniedMember(entity, node.Member.Name, node.Type);
            }

            return model?.FindEntityType(entity) is not { } entityType || entityType.FindMember(node.Member.Name) is not null
                ? null
                : throw new DeniedColumnException(
                    $"{entity.Name}.{node.Member.Name} is not mapped, so EF Core would load whole {entity.Name} entities to evaluate it, " +
                    $"but some columns are denied ({string.Join(", ", denied)}). Use mapped columns only.");
        }

        private static bool IsProjectionArgument(string method, int index) => method switch
        {
            nameof(Queryable.Select) or nameof(Queryable.SelectMany) => index >= 1,
            nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or "LeftJoin" or "RightJoin" => index >= 4,
            nameof(Queryable.GroupBy) => index >= 2,
            _ => false,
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

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (_trusted == 0 && _projection > 0 && collector.DeniedFor(node.Type) is { Count: > 0 } d)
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
    }

    private static bool IsMarker(MethodCallExpression node, MethodInfo def)
        => node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == def;
}
