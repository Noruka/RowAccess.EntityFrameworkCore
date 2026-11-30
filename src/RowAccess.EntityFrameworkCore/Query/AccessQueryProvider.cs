using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Applies the access filter automatically to every query on a protected entity, so that <c>db.Orders</c> behaves as
/// <c>db.Orders.ApplyAccessFilter()</c>. Registered by <see cref="AccessDbContextOptionsExtensions.UseRowAccess(DbContextOptionsBuilder, AccessOptions)"/>.
/// </summary>
/// <remarks>
/// <para>
/// The filter is added before EF Core extracts parameters and looks up its query cache, exactly as if the application had
/// called <see cref="AccessQueryableExtensions.ApplyAccessFilter{T}(DbSet{T})"/>: the shape of the subject's rules is part
/// of the expression tree, and therefore of the cache key, while their values are captured variables that EF Core sends as
/// parameters. Two subjects never share a compiled query unless their filters have the same shape, and then they only
/// differ in parameter values.
/// </para>
/// <para>
/// Queries already marked by <c>ApplyAccessFilter(action)</c> or <c>IgnoreAccessFilter()</c> are left as they are. The source
/// of <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> is filtered with the update and delete rules; any other protected root is
/// filtered with the read rules. Anything this provider cannot see, such as compiled queries (<c>EF.CompileQuery</c>), is
/// still checked by <see cref="AccessQueryInterceptor"/>, which throws <see cref="UnguardedQueryException"/>.
/// </para>
/// </remarks>
#pragma warning disable EF1001 // EntityQueryProvider and IQueryCompiler are internal EF Core APIs.
public sealed class AccessQueryProvider : EntityQueryProvider
{
    private static readonly MethodInfo ApplyMethod = typeof(AccessQueryProvider)
        .GetMethod(nameof(ApplyTyped), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo SetMethod = typeof(DbContext).GetMethods()
        .Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    private readonly ICurrentDbContext _currentContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessQueryProvider"/> class. Created by EF Core's internal service
    /// provider.
    /// </summary>
    /// <param name="queryCompiler">The query compiler.</param>
    /// <param name="currentContext">The DbContext this provider belongs to.</param>
    public AccessQueryProvider(IQueryCompiler queryCompiler, ICurrentDbContext currentContext)
        : base(queryCompiler)
    {
        ArgumentNullException.ThrowIfNull(currentContext);
        _currentContext = currentContext;
    }

    /// <inheritdoc />
    public override TResult Execute<TResult>(Expression expression)
        => base.Execute<TResult>(Prepare(expression));

    /// <inheritdoc />
    public override object Execute(Expression expression)
        => base.Execute(Prepare(expression));

    /// <inheritdoc />
    public override TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
        => base.ExecuteAsync<TResult>(Prepare(expression), cancellationToken);

    /// <summary>Adds the access filter to every unmarked protected root of <paramref name="expression"/>.</summary>
    /// <param name="expression">The query.</param>
    /// <returns>The query with the access filters.</returns>
    internal Expression Prepare(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (_currentContext.Context is not IAccessDbContext accessDb)
        {
            // Without access state there is nothing to apply; the interceptor still fails closed on protected roots.
            return expression;
        }

        var options = accessDb.AccessOptions;
        return new AutoFilter(this, _currentContext.Context, accessDb, options, WriteSource(expression)).Visit(expression);
    }

    /// <summary>
    /// The root at the end of the source chain of ExecuteUpdate/ExecuteDelete, with the action its filter must use.
    /// </summary>
    private static (Expression Root, AccessAction Action)? WriteSource(Expression expression)
    {
        if (expression is not MethodCallExpression { Arguments.Count: > 0 } top)
        {
            return null;
        }

        AccessAction? action = top.Method.Name switch
        {
            "ExecuteDelete" or "ExecuteDeleteAsync" => AccessAction.Delete,
            "ExecuteUpdate" or "ExecuteUpdateAsync" => AccessAction.Update,
            _ => null,
        };
        if (action is null)
        {
            return null;
        }

        var e = top.Arguments[0];
        while (e is MethodCallExpression { Arguments.Count: > 0 } mc && !IsMarker(mc))
        {
            e = mc.Arguments[0];
        }

        return e is QueryRootExpression ? (e, action.Value) : null;
    }

    private static bool IsMarker(MethodCallExpression node) => node.Method.DeclaringType == typeof(AccessMarkers);

    private static Expression ApplyTyped<T>(IAsyncQueryProvider provider, Expression root, DbContext db, IAccessDbContext accessDb, AccessAction action)
        where T : class
        => AccessFilterBuilder.Apply(
            provider.CreateQuery<T>(root),
            db,
            accessDb.AccessContext ?? EmptyAccessContext.Instance,
            accessDb.AccessOptions,
            action).Expression;

    private sealed class AutoFilter(
        AccessQueryProvider provider,
        DbContext db,
        IAccessDbContext accessDb,
        AccessOptions options,
        (Expression Root, AccessAction Action)? writeSource) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // Code generated by RowAccess (explicit filters, IgnoreAccessFilter, scope subqueries, write validation) is
            // already guarded or trusted.
            if (IsMarker(node))
            {
                return node;
            }

            // db.Set<T>() captured in a lambda, for example Where(o => db.Set<Customer>().Any(...)).
            if (node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == SetMethod
                && TryEvaluate(node.Object, out var target) && target is DbContext context)
            {
                return VisitCaptured((IQueryable)SetMethod.MakeGenericMethod(node.Method.GetGenericArguments()[0]).Invoke(context, null)!, node);
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is QueryRootExpression root && options.IsProtected(root.ElementType))
            {
                var action = writeSource is { } w && ReferenceEquals(w.Root, node) ? w.Action : AccessAction.Read;
                return (Expression)ApplyMethod.MakeGenericMethod(root.ElementType).Invoke(null, [provider, node, db, accessDb, action])!;
            }

            return base.VisitExtension(node);
        }

        // A query captured in a closure, for example Where(o => db.Customers.Any(...)). EF Core would inline its expression
        // later; it is inlined here so that its protected roots are filtered too.
        protected override Expression VisitMember(MemberExpression node)
        {
            if (typeof(IQueryable).IsAssignableFrom(node.Type) && TryEvaluate(node, out var value) && value is IQueryable query)
            {
                return VisitCaptured(query, node);
            }

            return base.VisitMember(node);
        }

        private Expression VisitCaptured(IQueryable query, Expression original)
        {
            var inner = query.Provider is AccessQueryProvider other && !ReferenceEquals(other, provider)
                ? other.Prepare(query.Expression)
                : Visit(query.Expression);
            return ReferenceEquals(inner, query.Expression) ? original : inner;
        }

        /// <summary>Evaluates a chain of fields and properties over a constant, as EF Core's funcletizer does.</summary>
        private static bool TryEvaluate(Expression? expression, out object? value)
        {
            switch (expression)
            {
                case ConstantExpression c:
                    value = c.Value;
                    return true;
                case MemberExpression { Member: FieldInfo or PropertyInfo } m:
                    object? instance = null;
                    if (m.Expression is not null && (!TryEvaluate(m.Expression, out instance) || instance is null))
                    {
                        break;
                    }

                    value = m.Member is FieldInfo f ? f.GetValue(instance) : ((PropertyInfo)m.Member).GetValue(instance);
                    return true;
            }

            value = null;
            return false;
        }
    }
}
#pragma warning restore EF1001
