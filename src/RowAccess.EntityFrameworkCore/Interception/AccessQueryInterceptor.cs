using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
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
public sealed partial class AccessQueryInterceptor : IQueryExpressionInterceptor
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

    private static bool IsMarker(MethodCallExpression node, MethodInfo def)
        => node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == def;
}
