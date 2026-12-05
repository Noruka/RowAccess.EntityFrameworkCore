using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit.Abstractions;

#pragma warning disable EF1001 // These tests pin down the internal EF Core APIs that RowAccess builds on.

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// Guards the EF Core internals that RowAccess depends on, so that a new EF Core version that changes them fails here
/// with a message that names what changed, instead of somewhere deep in the rest of the suite.
/// </summary>
/// <remarks>
/// <para>
/// The automatic filter replaces <see cref="IAsyncQueryProvider"/> with <see cref="AccessQueryProvider"/>, a subclass of
/// the internal <see cref="EntityQueryProvider"/>. Compiled queries are handled by <see cref="AccessQueryCompiler"/>, a
/// subclass of the internal <see cref="QueryCompiler"/> registered as <see cref="IQueryCompiler"/>. Neither is covered by
/// EF Core's compatibility guarantees (warning EF1001).
/// </para>
/// <para>
/// The tests come in three groups: the shape of those types (signatures and constructors), the EF Core behavior the
/// library assumes (checked with probes that record what EF Core does, without RowAccess), and an end-to-end check that the
/// automatic filter and compiled queries are still applied. Run the suite against another EF Core version with
/// <c>-p:EfCoreVersion=...</c> (see CONTRIBUTING.md).
/// </para>
/// </remarks>
public class EfCoreCompatibilityTests(ITestOutputHelper output)
{
    // ---------------------------------------------------------------------------------------------------------------
    // Version under test
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Runs_against_the_requested_EF_Core_version()
    {
        var actual = typeof(DbContext).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var requested = typeof(EfCoreCompatibilityTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "EfCoreVersion").Value!;
        output.WriteLine($"EF Core requested: {requested}, loaded: {actual}, runtime: {Environment.Version}");

        var prefix = requested.Split('*')[0];
        Assert.True(
            actual.StartsWith(prefix, StringComparison.Ordinal),
            $"The tests were built for EF Core {requested} but EF Core {actual} is loaded. Check the package references.");
    }

    [Fact]
    public void RowAccess_types_load_on_this_EF_Core_version()
    {
        // Resolving every member signature and running every static constructor (which look up EF Core and LINQ methods by
        // reflection) surfaces missing types and methods as one list, instead of a TypeLoadException in a random test.
        var failures = new List<string>();
        foreach (var assembly in new[] { typeof(AccessOptions).Assembly, typeof(AspNetCore.RowAccessBuilder).Assembly })
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                failures.AddRange(ex.LoaderExceptions.Select(e => $"{assembly.GetName().Name}: {e?.Message}"));
                types = ex.Types.Where(t => t is not null).ToArray()!;
            }

            foreach (var type in types.Where(t => !t.ContainsGenericParameters))
            {
                try
                {
                    _ = type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Select(m => m switch
                        {
                            MethodBase method => method.GetParameters().Length,
                            FieldInfo field => field.FieldType.GetHashCode(),
                            PropertyInfo property => property.PropertyType.GetHashCode(),
                            _ => 0,
                        })
                        .Sum();
                    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                }
                catch (Exception ex)
                {
                    failures.Add($"{type.FullName}: {(ex as TypeInitializationException)?.InnerException?.Message ?? ex.Message}");
                }
            }
        }

        Assert.True(failures.Count == 0, "RowAccess types that do not load on this EF Core version:\n" + string.Join("\n", failures));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Shape of the internal types RowAccess subclasses
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void StateManager_can_still_cascade_without_forcing()
        => Assert.NotNull(typeof(IStateManager).GetMethod(nameof(IStateManager.CascadeChanges), [typeof(bool)]));

    [Fact]
    public void EntityQueryProvider_can_still_be_subclassed_by_AccessQueryProvider()
    {
        var type = typeof(EntityQueryProvider);
        Assert.False(type.IsSealed, "EntityQueryProvider is sealed: AccessQueryProvider can no longer derive from it.");
        AssertConstructor(type, typeof(IQueryCompiler));
        AssertOverridable(type, nameof(EntityQueryProvider.Execute), 1, typeof(Expression));
        AssertOverridable(type, nameof(EntityQueryProvider.Execute), 0, typeof(Expression));
        AssertOverridable(type, nameof(EntityQueryProvider.ExecuteAsync), 1, typeof(Expression), typeof(CancellationToken));
        Assert.True(typeof(IAsyncQueryProvider).IsAssignableFrom(type), "EntityQueryProvider no longer implements IAsyncQueryProvider.");
    }

    [Fact]
    public void QueryCompiler_can_still_be_subclassed_by_AccessQueryCompiler()
    {
        var type = typeof(QueryCompiler);
        Assert.False(type.IsSealed, "QueryCompiler is sealed: AccessQueryCompiler can no longer derive from it.");

        // AccessQueryCompiler passes its constructor parameters straight to the base constructor.
        AssertConstructor(type, typeof(AccessQueryCompiler).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray());
        AssertOverridable(type, nameof(QueryCompiler.CreateCompiledQuery), 1, typeof(Expression));
        AssertOverridable(type, nameof(QueryCompiler.CreateCompiledAsyncQuery), 1, typeof(Expression));
        Assert.True(typeof(IQueryCompiler).IsAssignableFrom(type), "QueryCompiler no longer implements IQueryCompiler.");
    }

    [Fact]
    public void Low_level_EF_Core_members_used_by_RowAccess_still_exist()
    {
        // AccessResolution and AccessDbContextExtensions read the interceptors and the application service provider.
        AssertProperty(typeof(CoreOptionsExtension), nameof(CoreOptionsExtension.Interceptors), typeof(IEnumerable<IInterceptor>));
        AssertProperty(typeof(CoreOptionsExtension), nameof(CoreOptionsExtension.ApplicationServiceProvider), typeof(IServiceProvider));

        // AccessQueryCompiler rebinds the parameters of compiled queries from QueryContext.Parameters.
        AssertProperty(typeof(QueryParameterExpression), nameof(QueryParameterExpression.Name), typeof(string));
        var parameters = typeof(QueryContext).GetProperty(nameof(QueryContext.Parameters))?.PropertyType;
        Assert.True(
            parameters is not null && typeof(IReadOnlyDictionary<string, object?>).IsAssignableFrom(parameters),
            $"QueryContext.Parameters is no longer a dictionary of parameter values (found {parameters?.FullName ?? "nothing"}).");

        // AccessQueryProvider recognizes ExecuteUpdate and ExecuteDelete by name.
        var bulk = typeof(EntityFrameworkQueryableExtensions).GetMethods().Select(m => m.Name).ToHashSet();
        foreach (var name in new[] { "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteUpdate", "ExecuteUpdateAsync" })
        {
            Assert.True(bulk.Contains(name), $"EntityFrameworkQueryableExtensions.{name} no longer exists; AccessQueryProvider matches it by name.");
        }

        // AccessModelBuilderExtensions sets the table name annotation without referencing EF Core Relational.
        Assert.Equal("Relational:TableName", RelationalAnnotationNames.TableName);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // EF Core behavior RowAccess assumes, observed with probes (no RowAccess involved)
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void DbSet_queries_go_through_the_replaced_IAsyncQueryProvider()
    {
        using var env = new TestEnv(registerInterceptor: false);
        using var db = ProbeDb(env);
        var probe = Assert.IsType<ProbeQueryProvider>(db.GetService<IAsyncQueryProvider>());
        Assert.Same(probe, ((IQueryable)db.Vacations).Provider);
        Assert.Same(probe, db.Set<Vacation>().Where(v => v.Id > 0).Provider);

        _ = db.Vacations.ToList();
        _ = db.Vacations.Count();
        _ = db.Vacations.ToListAsync().GetAwaiter().GetResult();
        _ = db.Vacations.CountAsync().GetAwaiter().GetResult();

        Assert.Equal(
            new[] { "Execute<IEnumerable`1>", "Execute<Int32>", "ExecuteAsync<IAsyncEnumerable`1>", "ExecuteAsync<Task`1>" },
            probe.Calls.Select(c => c.Method).ToArray());
    }

    [Fact]
    public void Provider_receives_the_query_before_EF_Core_processes_it()
    {
        // AccessQueryProvider must see the expression as the application wrote it, before parameter extraction and the
        // query cache lookup: query roots unexpanded and captured queries not yet inlined.
        using var env = new TestEnv(registerInterceptor: false);
        using var db = ProbeDb(env);
        var probe = (ProbeQueryProvider)db.GetService<IAsyncQueryProvider>();
        var employees = db.Employees;

        _ = db.Vacations.Where(v => employees.Any(e => e.Id == v.EmployeeId)).ToList();

        var expression = probe.Calls.Single().Expression;
        Assert.True(Find<QueryRootExpression>(expression).Any(r => r.ElementType == typeof(Vacation)),
            "The query provider no longer receives the DbSet as a QueryRootExpression.");
        Assert.True(Find<MemberExpression>(expression).Any(m => typeof(IQueryable<Employee>).IsAssignableFrom(m.Type)),
            "EF Core now inlines captured queries before calling the query provider.");
        Assert.Empty(Find<QueryParameterExpression>(expression));
    }

    [Fact]
    public void ExecuteUpdate_and_ExecuteDelete_reach_the_provider_as_calls_on_the_query_root()
    {
        using var env = new TestEnv(registerInterceptor: false);
        using var db = ProbeDb(env);
        var probe = (ProbeQueryProvider)db.GetService<IAsyncQueryProvider>();

        Assert.Equal(0, db.Vacations.Where(v => v.Id < 0).ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
        Assert.Equal(0, db.Vacations.Where(v => v.Id < 0).ExecuteDeleteAsync().GetAwaiter().GetResult());

        Assert.Collection(
            probe.Calls,
            c => AssertBulk(c, "Execute<Int32>", "ExecuteUpdate"),
            c => AssertBulk(c, "ExecuteAsync<Task`1>", "ExecuteDelete")); // the async version is ExecuteDelete run through ExecuteAsync

        static void AssertBulk(ProbeCall call, string execute, string method)
        {
            Assert.Equal(execute, call.Method);
            var top = Assert.IsAssignableFrom<MethodCallExpression>(call.Expression);
            Assert.True(top.Method.Name == method, $"Expected a call to {method} on top of the query, found {top.Method.Name}.");
            Expression source = top.Arguments[0];
            while (source is MethodCallExpression { Arguments.Count: > 0 } mc)
            {
                source = mc.Arguments[0];
            }

            Assert.IsAssignableFrom<QueryRootExpression>(source);
        }
    }

    [Fact]
    public void Compiled_queries_bypass_the_provider_and_go_through_IQueryCompiler()
    {
        using var env = new TestEnv(registerInterceptor: false);
        using var db = ProbeDb(env);
        var provider = (ProbeQueryProvider)db.GetService<IAsyncQueryProvider>();
        var compiler = Assert.IsType<ProbeQueryCompiler>(db.GetService<IQueryCompiler>());

        var byId = EF.CompileQuery((TestDb d, int id) => d.Vacations.Where(v => v.Id == id).Select(v => v.Id).FirstOrDefault());
        var all = EF.CompileAsyncQuery((TestDb d, int min) => d.Vacations.Where(v => v.Id >= min));
        Assert.Equal(3, byId(db, 3));
        Assert.Equal(5, all(db, 2).ToBlockingEnumerable().Count());

        Assert.Empty(provider.Calls);
        Assert.Equal(new[] { "CreateCompiledQuery", "CreateCompiledAsyncQuery" }, compiler.Compiled.Select(c => c.Method).ToArray());

        // AccessQueryCompiler replaces each parameter of the compiled query with its value in QueryContext.Parameters.
        foreach (var (_, expression, parameterNames) in compiler.Compiled)
        {
            var parameter = Assert.Single(Find<QueryParameterExpression>(expression));
            Assert.Contains(parameter.Name, parameterNames);
            Assert.True(Find<ConstantExpression>(expression).Any(c => c.Value is TestDb),
                "Compiled queries no longer reference the DbContext of their first execution as a constant.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // End to end: RowAccess is still in the pipeline and still filters
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void UseRowAccess_replaces_the_query_provider_and_the_query_compiler()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        Assert.IsType<AccessQueryProvider>(ana.GetService<IAsyncQueryProvider>());
        Assert.IsType<AccessQueryCompiler>(ana.GetService<IQueryCompiler>());
        Assert.IsType<AccessQueryProvider>(((IQueryable)ana.Vacations).Provider);
    }

    [Fact]
    public void Automatic_filter_applies_on_every_execution_path()
    {
        using var env = new TestEnv(automatic: true);
        env.AddGrants(AccessGrant.Create("u:ana", "2", "vacations.delete", nameof(Vacation), AccessRule.ForScope("own")));
        using var ana = env.As("ana", "1");
        using var outsider = env.As("zoe", "1");
        using var bypass = env.AsBypass();

        Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Equal(3, ana.Vacations.Count());
        Assert.Equal(new[] { 1, 2, 3 }, ana.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync().GetAwaiter().GetResult());
        Assert.Equal(3, ana.Vacations.CountAsync().GetAwaiter().GetResult());
        Assert.Empty(outsider.Vacations.ToList());

        Assert.Equal(0, outsider.Vacations.ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
        Assert.Equal(new[] { 2 }, bypass.Vacations.Where(v => v.IsPublic).Select(v => v.Id).ToArray());

        using var anaInCompany2 = env.As("ana", "2");
        Assert.Equal(1, anaInCompany2.Vacations.ExecuteDeleteAsync().GetAwaiter().GetResult());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, bypass.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
    }

    [Fact]
    public void Automatic_filter_keeps_the_EF_Core_query_cache_working()
    {
        using var env = new TestEnv(automatic: true);
        using (var ana = env.As("ana", "1"))
        {
            _ = ana.Vacations.Select(v => v.Id).ToList();
        }

        var compiled = env.CompileCount;
        using (var ana = env.As("ana", "1"))
        {
            _ = ana.Vacations.Select(v => v.Id).ToList();
        }

        Assert.True(compiled == env.CompileCount,
            "The same filtered query was compiled again: the automatic filter no longer runs before EF Core's query cache lookup, or its values became constants.");
    }

    [Fact]
    public void Compiled_queries_are_still_filtered()
    {
        using var env = new TestEnv(automatic: true);
        using var ana = env.As("ana", "1");
        using var outsider = env.As("zoe", "1");
        var ids = EF.CompileQuery((TestDb db, int min) => db.Vacations.Where(v => v.Id >= min).OrderBy(v => v.Id).Select(v => v.Id));
        var asyncIds = EF.CompileAsyncQuery((TestDb db, int min) => db.Vacations.Where(v => v.Id >= min).OrderBy(v => v.Id).Select(v => v.Id));

        Assert.Equal(new[] { 2, 3 }, ids(ana, 2).ToArray());
        Assert.Empty(ids(outsider, 0));
        Assert.Equal(new[] { 2, 3 }, asyncIds(ana, 2).ToBlockingEnumerable().ToArray());
        Assert.Empty(asyncIds(outsider, 0).ToBlockingEnumerable());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static TestDb ProbeDb(TestEnv env)
    {
        var builder = new DbContextOptionsBuilder<TestDb>();
        env.UseDatabase(builder);
        builder.ReplaceService<IAsyncQueryProvider, ProbeQueryProvider>()
            .ReplaceService<IQueryCompiler, ProbeQueryCompiler>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return new TestDb(builder.Options, new AccessContext { Bypass = true }, env.Options);
    }

    private static void AssertConstructor(Type type, params Type[] parameters)
    {
        var found = type.GetConstructor(parameters);
        Assert.True(
            found is not null && (found.IsPublic || found.IsFamily),
            $"{type.Name} no longer has the constructor ({string.Join(", ", parameters.Select(p => p.Name))}). Found: " +
            string.Join("; ", type.GetConstructors().Select(c => "(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name)) + ")")));
    }

    private static void AssertOverridable(Type type, string name, int genericArity, params Type[] parameters)
    {
        var method = type.GetMethods(BindingFlags.Public | BindingFlags.Instance).SingleOrDefault(m =>
            m.Name == name
            && m.GetGenericArguments().Length == genericArity
            && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters));
        var signature = $"{type.Name}.{name}{(genericArity > 0 ? "<T>" : "")}({string.Join(", ", parameters.Select(p => p.Name))})";
        Assert.True(method is not null, $"{signature} no longer exists.");
        Assert.True(method!.IsVirtual && !method.IsFinal, $"{signature} is no longer virtual.");
    }

    private static void AssertProperty(Type type, string name, Type propertyType)
    {
        var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(
            property is not null && propertyType.IsAssignableFrom(property.PropertyType),
            $"{type.Name}.{name} of type {propertyType.Name} no longer exists (found {property?.PropertyType.Name ?? "nothing"}).");
    }

    private static List<T> Find<T>(Expression expression)
        where T : Expression
    {
        var finder = new Finder<T>();
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class Finder<T> : ExpressionVisitor
        where T : Expression
    {
        public List<T> Found { get; } = [];

        public override Expression? Visit(Expression? node)
        {
            if (node is T match)
            {
                Found.Add(match);
            }

            return base.Visit(node);
        }

        // QueryRootExpression and QueryParameterExpression are leaves; the base visitor would try to reduce them.
        protected override Expression VisitExtension(Expression node) => node;
    }

    public sealed record ProbeCall(string Method, Expression Expression);

    /// <summary>Records how EF Core calls the query provider, the way <see cref="AccessQueryProvider"/> is called.</summary>
    public sealed class ProbeQueryProvider(IQueryCompiler queryCompiler) : EntityQueryProvider(queryCompiler)
    {
        public List<ProbeCall> Calls { get; } = [];

        public override TResult Execute<TResult>(Expression expression)
        {
            Calls.Add(new($"Execute<{typeof(TResult).Name}>", expression));
            return base.Execute<TResult>(expression);
        }

        public override object Execute(Expression expression)
        {
            Calls.Add(new("Execute", expression));
            return base.Execute(expression);
        }

        public override TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
        {
            Calls.Add(new($"ExecuteAsync<{typeof(TResult).Name}>", expression));
            return base.ExecuteAsync<TResult>(expression, cancellationToken);
        }
    }

    /// <summary>Records how EF Core compiles compiled queries, the way <see cref="AccessQueryCompiler"/> sees them.</summary>
    public sealed class ProbeQueryCompiler(
        IQueryContextFactory queryContextFactory,
        ICompiledQueryCache compiledQueryCache,
        ICompiledQueryCacheKeyGenerator compiledQueryCacheKeyGenerator,
        IDatabase database,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger,
        ICurrentDbContext currentContext,
        IEvaluatableExpressionFilter evaluatableExpressionFilter,
        IModel model)
        : QueryCompiler(queryContextFactory, compiledQueryCache, compiledQueryCacheKeyGenerator, database, logger, currentContext,
            evaluatableExpressionFilter, model)
    {
        public List<(string Method, Expression Expression, HashSet<string> ParameterNames)> Compiled { get; } = [];

        public override Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
            => Record(nameof(CreateCompiledQuery), query, base.CreateCompiledQuery<TResult>(query));

        public override Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
            => Record(nameof(CreateCompiledAsyncQuery), query, base.CreateCompiledAsyncQuery<TResult>(query));

        private Func<QueryContext, TResult> Record<TResult>(string method, Expression query, Func<QueryContext, TResult> executor)
        {
            var names = new HashSet<string>();
            Compiled.Add((method, query, names));
            return queryContext =>
            {
                names.UnionWith(queryContext.Parameters.Keys);
                return executor(queryContext);
            };
        }
    }
}
#pragma warning restore EF1001
