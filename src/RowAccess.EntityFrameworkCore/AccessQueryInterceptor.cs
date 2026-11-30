using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Hace cumplir en el árbol LINQ lo que ApplyAccessFilter anuncia con Guard():
/// - fail-closed: leer una entidad protegida sin ApplyAccessFilter lanza UnguardedQueryException.
/// - columnas denegadas: en proyecciones se sustituyen por default (la columna no llega al SQL);
///   en Where/OrderBy/joins o al materializar la entidad completa lanzan DeniedColumnException.
/// Es singleton: solo lee AccessOptions, nunca el usuario actual.
/// </summary>
public sealed class AccessQueryInterceptor(AccessOptions options) : IQueryExpressionInterceptor
{
    public AccessOptions Options { get; } = options;
    private int _invocations;
    public int Invocations => Volatile.Read(ref _invocations);

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        Interlocked.Increment(ref _invocations);
        var collector = new MarkerCollector();
        collector.Visit(queryExpression);
        CheckAutoIncludes(queryExpression, collector, eventData.Context?.Model);
        var writeGuard = AllowedWriteGuard(queryExpression);
        if (writeGuard is not null && IsMarker(writeGuard, AccessMarkers.GuardUpdateMethod))
            CheckUpdateSetters((MethodCallExpression)queryExpression, writeGuard, eventData.Context?.Model);
        return new Rewriter(options, collector, writeGuard).Rewrite(queryExpression);
    }

    /// <summary>ExecuteUpdate/ExecuteDelete exigen que su origen lleve el Guard de esa acción; cualquier otro uso de un
    /// Guard de escritura (p. ej. leer con las reglas de Delete) se rechaza.</summary>
    private static MethodCallExpression? AllowedWriteGuard(Expression query)
    {
        if (query is not MethodCallExpression top || top.Arguments.Count == 0) return null;
        var required = top.Method.Name switch
        {
            "ExecuteDelete" or "ExecuteDeleteAsync" => AccessMarkers.GuardDeleteMethod,
            "ExecuteUpdate" or "ExecuteUpdateAsync" => AccessMarkers.GuardUpdateMethod,
            _ => null
        };
        if (required is null) return null;
        for (var e = top.Arguments[0]; e is MethodCallExpression mc && mc.Arguments.Count > 0; e = mc.Arguments[0])
        {
            if (IsMarker(mc, required)) return mc;
            if (IsAnyGuard(mc))
                throw new AccessDeniedException(
                    $"{top.Method.Name} necesita ApplyAccessFilter(AccessAction.{(required == AccessAction_Delete ? "Delete" : "Update")}) como origen.");
        }
        return null; // sin Guard: si la entidad está protegida, CheckRoot lanza UnguardedQueryException
    }

    /// <summary>ExecuteUpdate no valida los valores nuevos fila a fila: por eso no puede tocar ninguna propiedad de la que
    /// dependa la regla de Update de esta forma de consulta (si no, podría sacar filas de su ámbito). Para eso, SaveChanges.</summary>
    private static void CheckUpdateSetters(MethodCallExpression executeUpdate, MethodCallExpression guard, Microsoft.EntityFrameworkCore.Metadata.IModel? model)
    {
        if (guard.Arguments[0] is not MethodCallExpression filter || !IsMarker(filter, AccessMarkers.FilterMethod)) return; // sin restricción
        var predicate = (LambdaExpression)(filter.Arguments[1] is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : filter.Arguments[1]);
        var x = predicate.Parameters[0];
        var used = new HashSet<string>();
        var entityType = model?.FindEntityType(x.Type);
        new MemberFinder(m =>
        {
            if (m.Expression != x) return;
            var nav = entityType?.FindNavigation(m.Member.Name);
            if (nav is null) used.Add(m.Member.Name);
            else foreach (var p in nav.ForeignKey.Properties) used.Add(p.Name);
        }).Visit(predicate.Body);

        if (executeUpdate.Arguments.Count < 2 || executeUpdate.Arguments[1] is not NewArrayExpression setters) return;
        foreach (var setter in setters.Expressions.OfType<NewExpression>())
            if (setter.Arguments[0] is LambdaExpression { Body: MemberExpression target } && used.Contains(target.Member.Name))
                throw new AccessDeniedException(
                    $"ExecuteUpdate no puede modificar {x.Type.Name}.{target.Member.Name}: la regla de Update depende de ella. Usa SaveChanges, que valida la fila resultante.");
    }

    private sealed class MemberFinder(Action<MemberExpression> onMember) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) { onMember(node); return base.VisitMember(node); }
    }

    /// <summary>AutoInclude no aparece en el árbol (EF lo añade después) y no se puede filtrar: si una entidad protegida
    /// consultada auto-incluye otra protegida, se exige IgnoreAutoIncludes() (fail-closed).</summary>
    private void CheckAutoIncludes(Expression query, MarkerCollector collector, Microsoft.EntityFrameworkCore.Metadata.IModel? model)
    {
        if (model is null || collector.IgnoresAutoIncludes) return;
        foreach (var root in collector.GuardedTypes)
            foreach (var nav in model.FindEntityType(root)?.GetNavigations() ?? [])
                if (nav.IsEagerLoaded && options.IsProtected(nav.TargetEntityType.ClrType))
                    throw new UnguardedQueryException(
                        $"{root.Name}.{nav.Name} tiene AutoInclude hacia {nav.TargetEntityType.ClrType.Name}, que está protegida: " +
                        "usa IgnoreAutoIncludes() y un Include explícito (las colecciones se filtran).");
    }

    private static readonly MethodInfo AccessAction_Delete = AccessMarkers.GuardDeleteMethod;

    private static bool IsAnyGuard(MethodCallExpression mc)
        => IsMarker(mc, AccessMarkers.GuardMethod) || IsMarker(mc, AccessMarkers.GuardUpdateMethod) || IsMarker(mc, AccessMarkers.GuardDeleteMethod);

    private sealed class MarkerCollector : ExpressionVisitor
    {
        public HashSet<Expression> GuardedRoots { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<Type, HashSet<string>> Denied { get; } = new();
        /// <summary>Filtro de la entidad destino al navegar (uno por tipo; en una misma consulta el usuario es el mismo).</summary>
        public Dictionary<Type, LambdaExpression> Navs { get; } = new();
        public HashSet<Type> GuardedTypes { get; } = new();
        public bool IgnoresAutoIncludes { get; private set; }

        private static LambdaExpression Unquote(Expression arg)
            => (LambdaExpression)(arg is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : arg);

        private void AddDenied(Type t, LambdaExpression lambda)
        {
            if (!Denied.TryGetValue(t, out var set)) Denied[t] = set = new HashSet<string>();
            if (lambda.Body is NewArrayExpression arr)
                foreach (var item in arr.Expressions)
                {
                    var e = item is UnaryExpression { NodeType: ExpressionType.Convert } c ? c.Operand : item;
                    if (e is MemberExpression m) set.Add(m.Member.Name);
                }
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes)) IgnoresAutoIncludes = true;
            if (IsAnyGuard(node))
            {
                GuardedTypes.Add(node.Method.GetGenericArguments()[0]);
                AddDenied(node.Method.GetGenericArguments()[0], Unquote(node.Arguments[1]));
                if (Unquote(node.Arguments[2]).Body is NewArrayExpression navs)
                    foreach (var item in navs.Expressions)
                        if (item is MethodCallExpression nav && IsMarker(nav, AccessMarkers.NavMethod))
                        {
                            var target = nav.Method.GetGenericArguments()[1];
                            Navs.TryAdd(target, Unquote(nav.Arguments[1]));
                            AddDenied(target, Unquote(nav.Arguments[2]));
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
            while (e is MethodCallExpression mc && mc.Arguments.Count > 0) e = mc.Arguments[0];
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
        /// <summary>&gt; 0 dentro de código generado por la librería (filtro raíz y filtros de navegación): ni se reescriben
        /// navegaciones ni se comprueban columnas. Así un scope como v =&gt; v.Employee.DepartmentId sigue funcionando.</summary>
        private int _trusted;

        public Expression Rewrite(Expression root)
        {
            var result = Visit(root);
            var elem = ElementType(root.Type);
            if (collector.Denied.TryGetValue(elem, out var d) && d.Count > 0)
                throw new DeniedColumnException(
                    $"La consulta devuelve {elem.Name} completa pero hay columnas denegadas ({string.Join(", ", d)}). Usa Select.");
            return result;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var m = node.Method;
            if (IsMarker(node, AccessMarkers.GuardUpdateMethod) || IsMarker(node, AccessMarkers.GuardDeleteMethod))
            {
                if (!ReferenceEquals(node, allowedWriteGuard))
                    throw new AccessDeniedException(
                        "ApplyAccessFilter(Update/Delete) solo vale como origen de ExecuteUpdate/ExecuteDelete; para leer usa ApplyAccessFilter().");
                return Visit(node.Arguments[0]);
            }
            if (IsMarker(node, AccessMarkers.GuardMethod) || IsMarker(node, AccessMarkers.InternalMethod))
                return Visit(node.Arguments[0]);
            if (IsMarker(node, AccessMarkers.TrustedMethod))
                return Trusted(node.Arguments[0]);

            if (IsMarker(node, AccessMarkers.FilterMethod))
            {
                var source = Visit(node.Arguments[0]);
                var predicate = Trusted(node.Arguments[1]);
                return Expression.Call(QueryableWhere.MakeGenericMethod(m.GetGenericArguments()[0]), source, predicate);
            }

            if (_trusted > 0) return base.VisitMethodCall(node);

            // Include(e => e.Vacations) pasa a Include(e => e.Vacations.Where(filtro)): el tipo de la propiedad cambia.
            if (m.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                && m.Name is nameof(EntityFrameworkQueryableExtensions.Include) or nameof(EntityFrameworkQueryableExtensions.ThenInclude)
                && node.Arguments.Count == 2 && Unquote(node.Arguments[1]) is { } include)
            {
                var source = Visit(node.Arguments[0]);
                var body = Visit(include.Body);
                if (body.Type == include.Body.Type && source.Type == node.Arguments[0].Type)
                    return node.Update(null, [source, Expression.Quote(Expression.Lambda(body, include.Parameters))]);
                var lambda = Expression.Quote(Expression.Lambda(body, include.Parameters));
                if (m.Name == nameof(EntityFrameworkQueryableExtensions.Include))
                    return Expression.Call(IncludeMethod.MakeGenericMethod(m.GetGenericArguments()[0], body.Type), source, lambda);
                // ThenInclude: el Include anterior pudo pasar de List<T> a IEnumerable<T> (colección filtrada); elegir la sobrecarga.
                var previous = source.Type.GetGenericArguments()[1];
                var previousElement = previous.IsGenericType && previous.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    ? previous.GetGenericArguments()[0] : null;
                var thenInclude = (previousElement is null ? ThenIncludeReference : ThenIncludeCollection)
                    .MakeGenericMethod(m.GetGenericArguments()[0], previousElement ?? previous, body.Type);
                return Expression.Call(thenInclude, source, lambda);
            }

            // EF.Property(x, "Reason") no debe ser una puerta trasera
            if (m.DeclaringType == typeof(EF) && m.Name == nameof(EF.Property)
                && node.Arguments[1] is ConstantExpression { Value: string name }
                && collector.Denied.TryGetValue(node.Arguments[0].Type, out var dn) && dn.Contains(name))
                return DeniedMember(node.Arguments[0].Type, name, node.Type);

            // Proyecciones: Select/SelectMany enteros; en Join/GroupJoin/LeftJoin/RightJoin solo el resultSelector (las claves son
            // "uso" de columna); en GroupBy, todo menos la clave.
            if (m.DeclaringType == typeof(Queryable) && ProjectionArgsFrom(m) is { } firstProjection)
            {
                var args = node.Arguments.ToArray();
                for (var i = 0; i < args.Length; i++)
                {
                    var projection = i >= firstProjection && !(m.Name == nameof(Queryable.GroupBy) && i == 1);
                    if (projection) _projection++;
                    try { args[i] = Visit(args[i]); }
                    finally { if (projection) _projection--; }
                }
                return node.Update(null, args);
            }
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (_trusted > 0) return base.VisitMember(node);

            // v.Employee.Name  ->  pred(v.Employee) ? v.Employee.Name : default
            if (node.Expression is MemberExpression nav && IsReferenceNavigation(nav))
            {
                if (collector.Denied.TryGetValue(nav.Type, out var dnav) && dnav.Contains(node.Member.Name))
                    return DeniedMember(nav.Type, node.Member.Name, node.Type);
                var (navExpr, cond) = GuardNavigation(nav);
                return Expression.Condition(cond, Expression.MakeMemberAccess(navExpr, node.Member), DefaultConstant(node.Type));
            }

            // v.Employee usada entera (proyección, Include, comparación...): no se puede filtrar sin perder la fila.
            if (IsReferenceNavigation(node))
            {
                RequireNavigationFilter(node.Type);
                throw new DeniedColumnException(
                    $"La navegación {node.Member.DeclaringType?.Name}.{node.Member.Name} lleva a {node.Type.Name}, que está protegida: " +
                    "proyecta sus columnas (v => v.{node.Member.Name}.Columna). Include de referencias protegidas no está soportado.");
            }

            // d.Employees.Count (propiedad)  ->  Enumerable.Count(d.Employees.Where(pred))
            if (node.Member.Name == nameof(ICollection<object>.Count) && node.Expression is MemberExpression coll
                && coll.Expression is not null && CollectionElement(coll.Type) is { } ce && options.IsProtected(ce))
                return Expression.Call(EnumerableCount.MakeGenericMethod(ce), FilterCollection(coll, ce));

            // d.Employees  ->  d.Employees.Where(pred)
            if (node.Expression is not null && CollectionElement(node.Type) is { } element && options.IsProtected(element))
                return FilterCollection(node, element);

            if (node.Expression is { } e && collector.Denied.TryGetValue(e.Type, out var denied))
            {
                if (denied.Contains(node.Member.Name)) return DeniedMember(e.Type, node.Member.Name, node.Type);
                if (e is ParameterExpression) return node; // acceso a un miembro permitido: no es "entidad completa"
            }
            return base.VisitMember(node);
        }

        private static int? ProjectionArgsFrom(MethodInfo m) => m.Name switch
        {
            nameof(Queryable.Select) or nameof(Queryable.SelectMany) => 1,
            nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or "LeftJoin" or "RightJoin" => 4,
            nameof(Queryable.GroupBy) => 1, // la clave (arg 1) se excluye arriba
            _ => null
        };

        private bool IsReferenceNavigation(MemberExpression m) => m.Expression is not null && options.IsProtected(m.Type);

        /// <summary>Devuelve la navegación reescrita y la condición acumulada (también la de navegaciones anteriores en la cadena).</summary>
        private (Expression Nav, Expression Condition) GuardNavigation(MemberExpression nav)
        {
            Expression source;
            Expression? cond = null;
            if (nav.Expression is MemberExpression inner && IsReferenceNavigation(inner))
                (source, cond) = GuardNavigation(inner);
            else
                source = VisitSource(nav.Expression!);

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
            // Devuelve IEnumerable<T>: los operadores LINQ lo aceptan; quien exija el tipo concreto (List<T>) falla al reconstruir.
            return Expression.Call(EnumerableWhere.MakeGenericMethod(element), collection, lambda);
        }

        private LambdaExpression RequireNavigationFilter(Type target)
            => collector.Navs.TryGetValue(target, out var f)
                ? f
                : throw new UnguardedQueryException(
                    $"Navegación hasta {target.Name} sin filtro: la entidad está protegida. Empieza la consulta con ApplyAccessFilter() " +
                    "en una entidad protegida desde la que se llegue a ella.");

        /// <summary>El parámetro de la lambda no se visita: no es "proyectar la entidad entera".</summary>
        private Expression VisitSource(Expression e) => e is ParameterExpression ? e : Visit(e);

        private Expression Inline(LambdaExpression filter, Expression target)
            => Trusted(new ReplaceVisitor(filter.Parameters[0], target).Visit(filter.Body));

        private Expression Trusted(Expression e)
        {
            _trusted++;
            try { return Visit(e); }
            finally { _trusted--; }
        }

        // Solo el cuerpo: los parámetros declarados de la lambda no son usos de la entidad.
        protected override Expression VisitLambda<TDelegate>(Expression<TDelegate> node)
        {
            var body = Visit(node.Body);
            if (ReferenceEquals(body, node.Body)) return node;
            if (!node.ReturnType.IsAssignableFrom(body.Type))
                throw new NotSupportedException(
                    $"RowAccess: una colección protegida se usa como {node.ReturnType.Name} directamente; proyéctala con Select(...) o usa Include.");
            return Expression.Lambda<TDelegate>(body, node.Parameters);
        }

        protected override Expression VisitNew(NewExpression node)
        {
            var args = node.Arguments.Select(Visit).ToArray();
            for (var i = 0; i < args.Length; i++)
                if (!node.Constructor!.GetParameters()[i].ParameterType.IsAssignableFrom(args[i]!.Type))
                    throw new NotSupportedException(
                        "RowAccess: una colección protegida se proyecta entera; usa Select(...) sobre ella (p. ej. e.Items.Select(i => i.Name).ToList()).");
            return node.Update(args!);
        }

        private static LambdaExpression? Unquote(Expression e)
            => (e is UnaryExpression { NodeType: ExpressionType.Quote } q ? q.Operand : e) as LambdaExpression;

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (_trusted == 0 && _projection > 0 && collector.Denied.TryGetValue(node.Type, out var d) && d.Count > 0)
                throw new DeniedColumnException(
                    $"Se proyecta {node.Type.Name} completa pero hay columnas denegadas ({string.Join(", ", d)}). Proyecta solo columnas.");
            return node;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is QueryRootExpression qr) CheckRoot(node, qr.ElementType);
            return base.VisitExtension(node);
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable q) CheckRoot(node, q.ElementType);
            return node;
        }

        private void CheckRoot(Expression node, Type t)
        {
            if (_trusted == 0 && options.IsProtected(t) && !collector.GuardedRoots.Contains(node))
                throw new UnguardedQueryException(
                    $"Lectura de {t.Name} sin ApplyAccessFilter(): la entidad está protegida.");
        }

        private Expression DeniedMember(Type entity, string member, Type memberType)
        {
            if (_projection > 0) return Expression.Default(memberType); // la columna no entra en el SELECT
            throw new DeniedColumnException(
                $"La columna {entity.Name}.{member} está denegada y no puede usarse en filtros, ordenación ni joins.");
        }

        /// <summary>Constante con el valor por defecto: EF traduce mejor una constante que DefaultExpression en predicados.</summary>
        private static ConstantExpression DefaultConstant(Type t)
            => Expression.Constant(t.IsValueType ? Activator.CreateInstance(t) : null, t);

        private static Type? CollectionElement(Type t)
        {
            if (t == typeof(string) || !typeof(System.Collections.IEnumerable).IsAssignableFrom(t)) return null;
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

    private sealed class ReplaceVisitor(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    private static bool IsMarker(MethodCallExpression node, MethodInfo def)
        => node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == def;
}
