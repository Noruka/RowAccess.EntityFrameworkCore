using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Applies <see cref="AccessOptions.CompiledQueries"/> to compiled queries (<c>EF.CompileQuery</c> and
/// <c>EF.CompileAsyncQuery</c>) that read protected entities. Registered by
/// <see cref="AccessDbContextOptionsExtensions.UseRowAccess(DbContextOptionsBuilder, AccessOptions)"/>.
/// </summary>
/// <remarks>
/// EF Core compiles these queries once, with the DbContext of the first execution, and reuses the result for every later
/// DbContext, so they never go through <see cref="AccessQueryProvider"/>. Compiled queries that touch no protected entity
/// are compiled by EF Core as usual.
/// </remarks>
#pragma warning disable EF1001 // QueryCompiler is an internal EF Core API.
internal sealed class AccessQueryCompiler : QueryCompiler
{
    [ThreadStatic]
    private static bool s_compilingUnfiltered;

    private readonly ICurrentDbContext _currentContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessQueryCompiler"/> class. Created by EF Core's internal service
    /// provider.
    /// </summary>
    /// <param name="queryContextFactory">The query context factory.</param>
    /// <param name="compiledQueryCache">The compiled query cache.</param>
    /// <param name="compiledQueryCacheKeyGenerator">The cache key generator.</param>
    /// <param name="database">The database.</param>
    /// <param name="logger">The query logger.</param>
    /// <param name="currentContext">The DbContext this compiler belongs to.</param>
    /// <param name="evaluatableExpressionFilter">The evaluatable expression filter.</param>
    /// <param name="model">The model.</param>
    public AccessQueryCompiler(
        IQueryContextFactory queryContextFactory,
        ICompiledQueryCache compiledQueryCache,
        ICompiledQueryCacheKeyGenerator compiledQueryCacheKeyGenerator,
        IDatabase database,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger,
        ICurrentDbContext currentContext,
        IEvaluatableExpressionFilter evaluatableExpressionFilter,
        IModel model)
        : base(queryContextFactory, compiledQueryCache, compiledQueryCacheKeyGenerator, database, logger, currentContext,
            evaluatableExpressionFilter, model)
    {
        _currentContext = currentContext;
    }

    /// <summary>
    /// Gets a value indicating whether the current thread is compiling a compiled query allowed by
    /// <see cref="CompiledQueryBehavior.AllowUnfiltered"/>, which <see cref="AccessQueryInterceptor"/> must not check.
    /// </summary>
    internal static bool CompilingUnfiltered => s_compilingUnfiltered;

    /// <inheritdoc />
    public override Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
        => Create(query, base.CreateCompiledQuery<TResult>, (provider, expression, _) => provider.Execute<TResult>(expression));

    /// <inheritdoc />
    public override Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
        => Create(query, base.CreateCompiledAsyncQuery<TResult>, (provider, expression, ct) => provider.ExecuteAsync<TResult>(expression, ct));

    private Func<QueryContext, TResult> Create<TResult>(
        Expression query,
        Func<Expression, Func<QueryContext, TResult>> compile,
        Func<IAsyncQueryProvider, Expression, CancellationToken, TResult> execute)
    {
        var (_, options) = AccessResolution.Resolve(_currentContext.Context);
        var protectedTypes = ProtectedTypeFinder.Find(query, options);
        if (protectedTypes.Count == 0)
        {
            return compile(query);
        }

        switch (options.CompiledQueries)
        {
            case CompiledQueryBehavior.Filter:
                // Each execution rebinds the query to its own DbContext and parameter values and runs it through the regular
                // pipeline, where AccessQueryProvider adds the filter of that DbContext's subject.
                return queryContext => execute(
                    queryContext.Context.GetService<IAsyncQueryProvider>(),
                    new CompiledQueryRebinder(queryContext).Visit(query),
                    queryContext.CancellationToken);

            case CompiledQueryBehavior.AllowUnfiltered:
                Func<QueryContext, TResult> executor;
                s_compilingUnfiltered = true;
                try
                {
                    executor = compile(query);
                }
                finally
                {
                    s_compilingUnfiltered = false;
                }

                return queryContext =>
                {
                    var (access, current) = AccessResolution.Resolve(queryContext.Context);
                    foreach (var type in protectedTypes)
                    {
                        current.Events.RaiseAfter(new AfterAccessFilterArgs(
                            type, access, AccessDecisions.CompiledUnfiltered, null, [], null, AccessAction.Read));
                        if (RowAccessTelemetry.FilterDecisions.Enabled)
                        {
                            RowAccessTelemetry.FilterDecisions.Add(
                                1,
                                new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, current.GetConfig(type)?.Name ?? type.Name),
                                new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(AccessAction.Read)),
                                new KeyValuePair<string, object?>(RowAccessTelemetry.DecisionTag, RowAccessTelemetry.DecisionName(AccessDecisions.CompiledUnfiltered)),
                                new KeyValuePair<string, object?>(RowAccessTelemetry.NavigationTag, false));
                        }
                    }

                    return executor(queryContext);
                };

            default:
                throw new UnguardedQueryException(
                    $"The compiled query reads {protectedTypes[0].Name}, which is protected. Compiled queries cannot carry the " +
                    "filter of each subject. Set AccessOptions.CompiledQueries to CompiledQueryBehavior.Filter to filter them, " +
                    "or to CompiledQueryBehavior.AllowUnfiltered to run them without access control.");
        }
    }

    /// <summary>Finds the protected entity types a query reads, directly, through a captured query or by navigation.</summary>
    private sealed class ProtectedTypeFinder(AccessOptions options) : ExpressionVisitor
    {
        private readonly List<Type> _types = [];

        public static IReadOnlyList<Type> Find(Expression query, AccessOptions options)
        {
            var finder = new ProtectedTypeFinder(options);
            finder.Visit(query);
            return finder._types;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is not null)
            {
                Add(node.Type);
                if (node is MemberExpression && typeof(IQueryable).IsAssignableFrom(node.Type)
                    && AccessQueryProvider.TryEvaluate(node, out var value) && value is IQueryable captured)
                {
                    Visit(captured.Expression);
                }
            }

            return base.Visit(node);
        }

        private void Add(Type type)
        {
            Add1(type);
            if (type.IsGenericType && type.GetGenericArguments() is [var element]
                && typeof(IEnumerable<>).MakeGenericType(element).IsAssignableFrom(type))
            {
                Add1(element);
            }
        }

        private void Add1(Type type)
        {
            if (type.IsClass && options.IsProtected(type) && !_types.Contains(type))
            {
                _types.Add(type);
            }
        }
    }

    /// <summary>
    /// Replaces the DbContext of the first execution with the one of the current execution, and the parameters of the
    /// compiled query with captured values, which EF Core extracts again as query parameters.
    /// </summary>
    private sealed class CompiledQueryRebinder(QueryContext queryContext) : ExpressionVisitor
    {
        protected override Expression VisitConstant(ConstantExpression node)
            => node.Value is DbContext && node.Type.IsInstanceOfType(queryContext.Context)
                ? Expression.Constant(queryContext.Context, node.Type)
                : node;

        protected override Expression VisitExtension(Expression node)
        {
            if (node is not QueryParameterExpression parameter || !queryContext.Parameters.TryGetValue(parameter.Name, out var value))
            {
                return base.VisitExtension(node);
            }

            var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(parameter.Type), [value])!;
            return Expression.Property(Expression.Constant(box), nameof(Box<object>.Value));
        }
    }
}
#pragma warning restore EF1001
