using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

internal sealed class Box<T>(T value)
{
    public T Value { get; } = value;
}

/// <summary>Envuelve el contexto real para IgnoreAccessFilter(): sin filtro, pero el sujeto sigue visible en los eventos.</summary>
internal sealed class IgnoredAccessContext(IAccessContext inner) : IAccessContext
{
    public AccessSubject? Subject => inner.Subject;
    public string? ContextKey => inner.ContextKey;
    public IReadOnlyList<string> ContextKeys => inner.ContextKeys;
    public bool Bypass => true;
    public IReadOnlyList<AccessGrant> Grants => inner.Grants;
}

internal static class AccessFilterBuilder
{
    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    private static readonly MethodInfo AnyWithPredicate =
        typeof(Queryable).GetMethods().Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 2);

    private static readonly MethodInfo EfParameter = typeof(EF).GetMethod(nameof(EF.Parameter))!;

    public static IQueryable<T> Apply<T>(IQueryable<T> query, DbContext db, IAccessContext access, AccessOptions options,
        AccessAction action = AccessAction.Read, bool ignore = false)
        where T : class
    {
        var realAccess = access;
        if (ignore)
        {
            if (!options.CanIgnoreAccessFilter(access, typeof(T)))
                throw new AccessDeniedException($"IgnoreAccessFilter() no está permitido para {typeof(T).Name} en este contexto.");
            access = new IgnoredAccessContext(access);
        }
        var guard = action switch
        {
            AccessAction.Read => AccessMarkers.GuardMethod,
            AccessAction.Update => AccessMarkers.GuardUpdateMethod,
            AccessAction.Delete => AccessMarkers.GuardDeleteMethod,
            _ => throw new ArgumentException("Create no filtra consultas: se valida en SaveChanges.", nameof(action))
        };
        if (options.GetConfig(typeof(T)) is null)
            throw new InvalidOperationException($"{typeof(T).Name} no está registrada en AccessOptions.Entity<T>().");

        var x = Expression.Parameter(typeof(T), "x");

        // 1) Reglas de cada entidad protegida alcanzable por navegación (se aplican si la consulta navega hasta ella).
        //    Se calculan antes que la raíz para que el evento After de la raíz sea el último.
        var navItems = new List<Expression> { Expression.Convert(x, typeof(object)) };
        foreach (var target in ReachableProtected(db, typeof(T), options))
        {
            var p = Expression.Parameter(target, "n");
            // Al ignorar, cada destino de navegación exige su propio permiso de ignorar.
            var navAccess = ignore && !options.CanIgnoreAccessFilter(realAccess, target) ? realAccess : access;
            var (navBody, _, navDenied) = Build(target, p, db, navAccess, options, navigatedFrom: typeof(T), AccessAction.Read);
            // Sin restricción (bypass/allow/ignored) también se registra: si no, navegar fallaría como "sin filtro".
            var predLambda = Expression.Lambda(navBody ?? Expression.Constant(true), p);
            var navCall = Expression.Call(
                AccessMarkers.NavMethod.MakeGenericMethod(typeof(T), target),
                x, Expression.Quote(predLambda), Expression.Quote(DeniedLambda(target, p, navDenied)));
            navItems.Add(navCall);
        }
        var navLambda = Expression.Lambda<Func<T, object?>>(Expression.NewArrayInit(typeof(object), navItems), x);

        // 2) Reglas de la propia entidad.
        var (body, _, denied) = Build(typeof(T), x, db, access, options, navigatedFrom: null, action);

        var source = body is null
            ? query.Expression
            : Expression.Call(AccessMarkers.FilterMethod.MakeGenericMethod(typeof(T)), query.Expression,
                Expression.Quote(Expression.Lambda<Func<T, bool>>(body, x)));

        var guardCall = Expression.Call(
            guard.MakeGenericMethod(typeof(T)),
            source,
            Expression.Quote(DeniedLambda(typeof(T), x, denied)),
            Expression.Quote(navLambda));
        return query.Provider.CreateQuery<T>(guardCall);
    }

    /// <summary>x =&gt; new object[]{ x, x.Col1, ... }. Siempre depende de x: EF no lo trata como evaluable ni lo parametriza.</summary>
    private static LambdaExpression DeniedLambda(Type t, ParameterExpression x, string[] denied)
    {
        var items = new List<Expression> { Expression.Convert(x, typeof(object)) };
        foreach (var column in denied)
            items.Add(Expression.Convert(Expression.Property(x, column), typeof(object)));
        return Expression.Lambda(typeof(Func<,>).MakeGenericType(t, typeof(object)),
            Expression.NewArrayInit(typeof(object), items), x);
    }

    /// <summary>Entidades protegidas alcanzables desde <paramref name="root"/> por navegaciones del modelo de EF
    /// (referencias, colecciones y skip navigations), atravesando también entidades no protegidas. Sin ciclos.</summary>
    internal static IReadOnlyList<Type> ReachableProtected(DbContext db, Type root, AccessOptions options)
    {
        var result = new List<Type>();
        var seen = new HashSet<Type> { root };
        var pending = new Queue<Type>([root]);
        var self = false;
        while (pending.Count > 0)
        {
            var et = db.Model.FindEntityType(pending.Dequeue());
            if (et is null) continue;
            var targets = et.GetNavigations().Select(n => n.TargetEntityType.ClrType)
                .Concat(et.GetSkipNavigations().Select(n => n.TargetEntityType.ClrType));
            foreach (var t in targets)
            {
                if (t == root) self = true;
                if (!seen.Add(t)) continue;
                if (options.IsProtected(t)) result.Add(t);
                pending.Enqueue(t);
            }
        }
        if (self && options.IsProtected(root)) result.Insert(0, root); // autorreferencia (p. ej. Employee.Manager)
        return result;
    }

    /// <summary>Predicado (null = sin restricción), decisión y columnas denegadas de una entidad para el contexto actual.</summary>
    /// <summary>Predicado de una acción para una entidad (null = sin restricción). Lo usa la validación de escrituras.</summary>
    internal static (LambdaExpression? Predicate, string Decision) BuildPredicate(Type t, DbContext db, IAccessContext access,
        AccessOptions options, AccessAction action)
    {
        var x = Expression.Parameter(t, "x");
        var (body, decision, _) = Build(t, x, db, access, options, navigatedFrom: null, action);
        return (body is null ? null : Expression.Lambda(body, x), decision);
    }

    private static (Expression? Body, string Decision, string[] Denied) Build(Type t, ParameterExpression x, DbContext db,
        IAccessContext access, AccessOptions options, Type? navigatedFrom, AccessAction action)
    {
        var cfg = options.GetConfig(t)!;
        var before = new BeforeAccessFilterArgs(t, access, navigatedFrom, action);
        options.Events.RaiseBefore(before);

        Expression? body;
        string decision;
        string[] denied = [];

        if (before.Bypass) { body = null; decision = "EventBypass"; }
        else if (access is IgnoredAccessContext) { body = null; decision = "Ignored"; }
        else if (access.Bypass) { body = null; decision = "Bypass"; }
        else if (access.Subject is null) (body, decision) = Missing(MissingReason.NoSubject);
        else if (cfg.ContextProperty is not null && access.ContextKeys.Count == 0) (body, decision) = Missing(MissingReason.NoContext);
        else if (cfg.PermissionFor(action) is not { } permission) { body = Expression.Constant(false); decision = "ActionDisabled"; }
        else
        {
            // Un grupo por contexto activo: cada contexto aplica sus grants (los suyos + los de contexto null).
            // Con varios contextos activos: OR de (contexto AND reglas de ese contexto).
            if (cfg.ContextProperty is not null) // clave mal formada: error claro aunque no haya grants
            {
                var ctype = t.GetProperty(cfg.ContextProperty)!.PropertyType;
                foreach (var k in access.ContextKeys) ConvertKey(k, ctype);
            }
            IReadOnlyList<string?> groups = access.ContextKeys.Count == 0 ? [null] : access.ContextKeys.Cast<string?>().ToList();
            var parts = new List<Expression?>();
            var deniedSets = new List<HashSet<string>>();
            foreach (var key in groups)
            {
                var grants = access.Grants
                    .Where(g => g.Entity == cfg.Name && g.Permission == permission
                                && (g.ContextKey is null || g.ContextKey == key))
                    .ToList();
                if (grants.Count == 0) continue;
                var rules = grants.Select(g => g.GetRule()).ToList();
                deniedSets.AddRange(rules.Select(r => r.DeniedColumns.ToHashSet()));
                Expression? rulesBody = rules.Any(r => r.Kind == RuleKind.All)
                    ? null
                    : rules.Select(r => RulePredicate(t, r, x, cfg, db, access, options, key)).Aggregate(Expression.OrElse);
                var context = cfg.ContextProperty is null || key is null ? null : ContextPredicate(x, cfg.ContextProperty, key);
                parts.Add(And(context, rulesBody));
            }

            if (parts.Count == 0)
            {
                body = Expression.Constant(false);
                decision = "NoGrants";
            }
            else
            {
                denied = deniedSets
                    .Aggregate((a, b) => { a.UnionWith(b); return a; })
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToArray();
                body = parts.Any(p => p is null) ? null : parts.Aggregate((a, b) => Expression.OrElse(a!, b!));
                decision = "Rules";
            }
        }

        foreach (var extra in before.Extra)
            body = And(body, Replace(extra.Body, extra.Parameters[0], x));

        options.Events.RaiseAfter(new AfterAccessFilterArgs(t, access, decision, body, denied, navigatedFrom, action));
        return (body, decision, denied);

        (Expression?, string) Missing(MissingReason reason)
        {
            var d = cfg.MissingHandler?.Invoke(new MissingIdentityContext(t, reason, access))
                    ?? FromBehavior(reason == MissingReason.NoSubject ? options.MissingIdentity : options.MissingContext);
            switch (d.Kind)
            {
                case MissingDecision.DecisionKind.Throw when navigatedFrom is null:
                    throw new AccessContextMissingException(
                        $"{reason} al {(action == AccessAction.Read ? "consultar" : "escribir en")} {t.Name}: no hay {(reason == MissingReason.NoSubject ? "identidad" : "contexto")} activo.");
                case MissingDecision.DecisionKind.Throw:
                    // Al navegar no se lanza por adelantado (la consulta puede no navegar): se deniega.
                    return (Expression.Constant(false), "MissingDeny");
                case MissingDecision.DecisionKind.Allow:
                    return (null, "MissingAllow");
                case MissingDecision.DecisionKind.Filter:
                    return (Replace(d.Predicate!.Body, d.Predicate.Parameters[0], x), "MissingFilter");
                default:
                    return (Expression.Constant(false), "MissingDeny");
            }
        }
    }

    private static MissingDecision FromBehavior(MissingIdentityBehavior b) => b switch
    {
        MissingIdentityBehavior.Throw => MissingDecision.Throw,
        MissingIdentityBehavior.Allow => MissingDecision.Allow,
        _ => MissingDecision.Deny
    };

    private static Expression RulePredicate(Type t, AccessRule rule, ParameterExpression x, EntityAccessConfig cfg,
        DbContext db, IAccessContext access, AccessOptions options, string? contextKey)
    {
        switch (rule.Kind)
        {
            case RuleKind.Values:
            {
                var member = Field(t, cfg, rule.Property, x);
                var elementType = Nullable.GetUnderlyingType(member.Type) ?? member.Type;
                var array = Array.CreateInstance(elementType, rule.Values!.Count);
                for (var i = 0; i < rule.Values.Count; i++)
                    array.SetValue(JsonSerializer.Deserialize(rule.Values[i].GetRawText(), elementType), i);

                // Sin EF.Parameter: EF parametriza el valor capturado igualmente y así se respeta el modo de colecciones
                // configurado (UseParameterizedCollectionMode; en EF10 por defecto IN (@p1, @p2, ...), sin JSON).
                var arrayExpr = Captured(array, array.GetType());
                Expression needle = member;
                if (member.Type != elementType) needle = Expression.Convert(member, elementType);
                return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), new[] { elementType }, arrayExpr, needle);
            }
            case RuleKind.Fields:
            {
                if (rule.Conditions is not { Count: > 0 })
                    throw new InvalidOperationException("Regla Fields sin condiciones.");
                return rule.Conditions.Select(c => FieldPredicate(t, cfg, c, x)).Aggregate(Expression.AndAlso);
            }
            case RuleKind.Scope:
            {
                var def = options.GetScope(rule.Scope!);
                if (!cfg.ScopePaths.TryGetValue(rule.Scope!, out var path))
                    throw new InvalidOperationException($"{t.Name} no define el scope '{rule.Scope}'.");
                var value = Replace(path.Body, path.Parameters[0], x);
                return ScopeExists(def, value, db, access, contextKey);
            }
            default:
                throw new InvalidOperationException("Regla All no genera predicado.");
        }
    }

    private static readonly MethodInfo StringCompare =
        typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    /// <summary>x.Prop, o la ruta con nombre (.Path) aplicada a x.</summary>
    private static Expression Field(Type t, EntityAccessConfig cfg, string? name, ParameterExpression x)
    {
        if (name is not null && cfg.FieldPaths.TryGetValue(name, out var path)) return Replace(path.Body, path.Parameters[0], x);
        var prop = t.GetProperty(name ?? "") ?? throw new InvalidOperationException($"Propiedad o ruta '{name}' no existe en {t.Name}");
        return Expression.Property(x, prop);
    }

    private static Expression FieldPredicate(Type t, EntityAccessConfig cfg, FieldCondition c, ParameterExpression x)
    {
        var member = Field(t, cfg, c.Property, x);
        var elementType = Nullable.GetUnderlyingType(member.Type) ?? member.Type;
        object? Value(int i) => JsonSerializer.Deserialize(c.Values[i].GetRawText(), elementType);
        Expression V(int i) => Captured(Value(i), member.Type); // tipo de la propiedad (nullable si lo es)

        Expression Cmp(ExpressionType op, Expression right)
        {
            if (member.Type != typeof(string)) return Expression.MakeBinary(op, member, right);
            // string: EF traduce string.Compare(a, b) op 0 a una comparación SQL
            return Expression.MakeBinary(op, Expression.Call(StringCompare, member, right), Expression.Constant(0));
        }

        Expression InList()
        {
            var array = Array.CreateInstance(elementType, c.Values.Count);
            for (var i = 0; i < c.Values.Count; i++) array.SetValue(Value(i), i);
            Expression needle = member.Type != elementType ? Expression.Convert(member, elementType) : member;
            return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [elementType], Captured(array, array.GetType()), needle);
        }

        return c.Op switch
        {
            FieldOperator.Eq => Expression.Equal(member, V(0)),
            FieldOperator.Ne => Expression.NotEqual(member, V(0)),
            FieldOperator.In => InList(),
            FieldOperator.NotIn => Expression.Not(InList()),
            FieldOperator.Between => Expression.AndAlso(Cmp(ExpressionType.GreaterThanOrEqual, V(0)), Cmp(ExpressionType.LessThanOrEqual, V(1))),
            FieldOperator.Gt => Cmp(ExpressionType.GreaterThan, V(0)),
            FieldOperator.Ge => Cmp(ExpressionType.GreaterThanOrEqual, V(0)),
            FieldOperator.Lt => Cmp(ExpressionType.LessThan, V(0)),
            FieldOperator.Le => Cmp(ExpressionType.LessThanOrEqual, V(0)),
            FieldOperator.IsNull => Expression.Equal(member, Expression.Constant(null, member.Type)),
            FieldOperator.IsNotNull => Expression.NotEqual(member, Expression.Constant(null, member.Type)),
            _ => throw new InvalidOperationException($"Operador {c.Op} no soportado")
        };
    }

    private static Expression ScopeExists(ScopeDefinition def, Expression value, DbContext db, IAccessContext access, string? contextKey)
    {
        // Scope relativo al contexto sin contexto activo: no se puede resolver, se deniega esa regla.
        if (def.ContextProperty is not null && contextKey is null) return Expression.Constant(false);
        var s = Expression.Parameter(def.SourceType, "s");
        Expression cond = Eq(Expression.Property(s, def.SubjectProperty), Param(access.Subject!.Id, typeof(string)));
        cond = Expression.AndAlso(cond, Eq(Expression.Property(s, def.ValueProperty), value));

        if (def.ContextProperty is not null)
        {
            var cp = Expression.Property(s, def.ContextProperty);
            cond = Expression.AndAlso(cond, Eq(cp, Param(ConvertKey(contextKey!, cp.Type), cp.Type)));
        }

        // Se usa la expresión raíz del propio DbSet (la que EF reconoce como query root), no una constante.
        var set = (IQueryable)SetMethod.MakeGenericMethod(def.SourceType).Invoke(db, null)!;
        var root = Expression.Call(AccessMarkers.InternalMethod.MakeGenericMethod(def.SourceType), set.Expression);
        var lambda = Expression.Lambda(cond, s);
        return Expression.Call(AnyWithPredicate.MakeGenericMethod(def.SourceType), root, Expression.Quote(lambda));
    }

    private static Expression ContextPredicate(ParameterExpression x, string property, string contextKey)
    {
        var member = Expression.Property(x, property);
        return Eq(member, Param(ConvertKey(contextKey, member.Type), member.Type));
    }

    /// <summary>Convierte la clave de contexto (texto) al tipo de la propiedad: IParsable (int, long, Guid, DateOnly...),
    /// enum o string. Si no se puede, falla con un mensaje claro: nunca se compara con un valor equivocado.</summary>
    internal static object ConvertKey(string key, Type target)
    {
        var t = Nullable.GetUnderlyingType(target) ?? target;
        if (t == typeof(string)) return key;
        if (t.IsEnum) return Enum.Parse(t, key, ignoreCase: false);
        var parsable = t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>)
                                                             && i.GetGenericArguments()[0] == t);
        if (parsable is not null)
        {
            var parse = t.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(IFormatProvider)])
                        ?? (MethodInfo)t.GetInterfaceMap(parsable).TargetMethods.First(m => m.Name.EndsWith("Parse") && m.GetParameters().Length == 2);
            try { return parse.Invoke(null, [key, CultureInfo.InvariantCulture])!; }
            catch (TargetInvocationException e) when (e.InnerException is FormatException or OverflowException)
            {
                throw new AccessControlException($"La clave de contexto '{key}' no es un {t.Name} válido.");
            }
        }
        throw new AccessControlException($"No se puede convertir la clave de contexto al tipo {t.Name}: debe implementar IParsable<{t.Name}>.");
    }

    /// <summary>Valor capturado (como una variable de closure): EF lo extrae como parámetro sin forzar su forma.</summary>
    private static Expression Captured(object? value, Type type)
    {
        var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(type), value)!;
        return Expression.Property(Expression.Constant(box), "Value");
    }

    /// <summary>Fuerza que el valor entre como parámetro SQL (EF.Parameter) y no como constante:
    /// la forma del árbol no cambia entre usuarios y la consulta compilada se reutiliza.</summary>
    private static Expression Param(object? value, Type type)
    {
        var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(type), value)!;
        var read = Expression.Property(Expression.Constant(box), "Value");
        return Expression.Call(EfParameter.MakeGenericMethod(type), read);
    }

    private static Expression Eq(Expression a, Expression b)
    {
        if (a.Type != b.Type)
        {
            var t = Nullable.GetUnderlyingType(a.Type) is not null ? a.Type
                  : Nullable.GetUnderlyingType(b.Type) is not null ? b.Type : a.Type;
            if (a.Type != t) a = Expression.Convert(a, t);
            if (b.Type != t) b = Expression.Convert(b, t);
        }
        return Expression.Equal(a, b);
    }

    private static Expression? And(Expression? a, Expression? b)
        => a is null ? b : b is null ? a : Expression.AndAlso(a, b);

    private static Expression Replace(Expression body, ParameterExpression from, ParameterExpression to)
        => new ReplaceVisitor(from, to).Visit(body);

    private sealed class ReplaceVisitor(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
