using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Builds the access filter of an entity from the current grants and wraps the query in the guard markers.
/// </summary>
internal static class AccessFilterBuilder
{
    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    private static readonly MethodInfo AnyWithPredicate =
        typeof(Queryable).GetMethods().Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 2);

    private static readonly MethodInfo EfParameter = typeof(EF).GetMethod(nameof(EF.Parameter))!;

    internal static readonly MethodInfo StringCompare =
        typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    // Keyed by AccessOptions.Generation, which changes on every registration, so entries never outlive the configuration
    // they were computed from.
    private static readonly ConditionalWeakTable<IModel, ConditionalWeakTable<object, ConcurrentDictionary<Type, IReadOnlyList<Type>>>> Reachable = new();

    // referenced: the protected entity types the query mentions (automatic mode); navigation filters are only built for
    // these. Null builds them for every reachable entity, because an explicit filter is composed later.
    public static IQueryable<T> Apply<T>(
        IQueryable<T> query,
        DbContext db,
        IAccessContext access,
        AccessOptions options,
        AccessAction action = AccessAction.Read,
        bool ignore = false,
        IReadOnlySet<Type>? referenced = null)
        where T : class
    {
        var logger = RowAccessLog.For(db);
        var start = RowAccessTelemetry.FilterDuration.Enabled ? Stopwatch.GetTimestamp() : 0;
        using var activity = RowAccessTelemetry.Source.StartActivity("rowaccess.filter");
        try
        {
            var (filtered, entity, decision) = ApplyCore(query, db, access, options, action, ignore, referenced, logger);
            if (activity is { IsAllDataRequested: true })
            {
                activity.SetTag(RowAccessTelemetry.EntityTag, entity);
                activity.SetTag(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(action));
                activity.SetTag(RowAccessTelemetry.DecisionTag, RowAccessTelemetry.DecisionName(decision));
            }

            if (start != 0)
            {
                RowAccessTelemetry.FilterDuration.Record(
                    RowAccessTelemetry.ElapsedSeconds(start),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, entity),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(action)));
            }

            return filtered;
        }
        catch (AccessControlException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.SetTag(RowAccessTelemetry.ErrorTypeTag, ex.GetType().FullName);
            RowAccessTelemetry.QueryRejected(ex, logger);
            throw;
        }
    }

    private static (IQueryable<T> Query, string Entity, string Decision) ApplyCore<T>(
        IQueryable<T> query,
        DbContext db,
        IAccessContext access,
        AccessOptions options,
        AccessAction action,
        bool ignore,
        IReadOnlySet<Type>? referenced,
        ILogger logger)
        where T : class
    {
        var realAccess = access;
        if (ignore)
        {
            if (!options.CanIgnoreAccessFilter(access, typeof(T)))
            {
                throw new AccessDeniedException($"IgnoreAccessFilter() is not allowed for {typeof(T).Name} in the current context.");
            }

            access = new IgnoredAccessContext(access);
        }

        var guard = action switch
        {
            AccessAction.Read => AccessMarkers.GuardMethod,
            AccessAction.Update => AccessMarkers.GuardUpdateMethod,
            AccessAction.Delete => AccessMarkers.GuardDeleteMethod,
            _ => throw new ArgumentException("Create does not filter queries; it is checked in SaveChanges.", nameof(action)),
        };
        if (options.GetConfig(typeof(T)) is not { } config)
        {
            throw new InvalidOperationException($"{typeof(T).Name} is not protected: register it with AccessOptions.Entity<T>() or mark it with [RowAccess].");
        }

        var x = Expression.Parameter(typeof(T), "x");

        // Navigation targets are built before the root so that the root's After event is raised last.
        var navItems = new List<Expression> { Expression.Convert(x, typeof(object)) };
        foreach (var target in ReachableProtected(db, typeof(T), options))
        {
            // A target the query never mentions needs no filter; if it is navigated anyway, the interceptor throws.
            if (referenced is not null && !referenced.Contains(target))
            {
                continue;
            }

            var n = Expression.Parameter(target, "n");

            // When ignoring, each navigation target needs its own permission to be ignored.
            var navAccess = ignore && !options.CanIgnoreAccessFilter(realAccess, target) ? realAccess : access;
            var (navBody, _, navDenied) = Build(target, n, db, navAccess, options, navigatedFrom: typeof(T), AccessAction.Read, logger);

            // Unrestricted targets are registered too; otherwise navigating to them would fail as unguarded.
            var predicate = Expression.Lambda(navBody ?? Expression.Constant(true), n);
            navItems.Add(Expression.Call(
                AccessMarkers.NavMethod.MakeGenericMethod(typeof(T), target),
                x,
                Expression.Quote(predicate),
                Expression.Quote(DeniedLambda(target, n, navDenied))));
        }

        var navLambda = Expression.Lambda<Func<T, object?>>(Expression.NewArrayInit(typeof(object), navItems), x);

        var (body, decision, denied) = Build(typeof(T), x, db, access, options, navigatedFrom: null, action, logger);
        if (action != AccessAction.Read)
        {
            // Writes must not reveal what the subject cannot read, through a predicate (affected row count) or a setter.
            denied = [.. denied.Union(ReadDenied(config, access)).Order(StringComparer.Ordinal)];
        }

        var source = body is null
            ? query.Expression
            : Expression.Call(
                AccessMarkers.FilterMethod.MakeGenericMethod(typeof(T)),
                query.Expression,
                Expression.Quote(Expression.Lambda<Func<T, bool>>(body, x)));

        var guardCall = Expression.Call(
            guard.MakeGenericMethod(typeof(T)),
            source,
            Expression.Quote(DeniedLambda(typeof(T), x, denied)),
            Expression.Quote(navLambda));
        return (query.Provider.CreateQuery<T>(guardCall), config.Name, decision);
    }

    /// <summary>
    /// Returns the protected entities reachable from <paramref name="root"/> through the EF model navigations (references,
    /// collections and skip navigations), also traversing unprotected entities. Cycles are visited once.
    /// </summary>
    internal static IReadOnlyList<Type> ReachableProtected(DbContext db, Type root, AccessOptions options)
        => Reachable.GetOrCreateValue(db.Model).GetOrCreateValue(options.Generation)
            .GetOrAdd(root, static (r, state) => FindReachableProtected(state.Model, r, state.Options), (db.Model, Options: options));

    private static List<Type> FindReachableProtected(IModel model, Type root, AccessOptions options)
    {
        var result = new List<Type>();
        var seen = new HashSet<Type> { root };
        var pending = new Queue<Type>([root]);
        var selfReference = false;
        while (pending.Count > 0)
        {
            var entityType = model.FindEntityType(pending.Dequeue());
            if (entityType is null)
            {
                continue;
            }

            var targets = entityType.GetNavigations().Select(n => n.TargetEntityType.ClrType)
                .Concat(entityType.GetSkipNavigations().Select(n => n.TargetEntityType.ClrType));
            foreach (var target in targets)
            {
                if (target == root)
                {
                    selfReference = true;
                }

                if (!seen.Add(target))
                {
                    continue;
                }

                if (options.IsProtected(target))
                {
                    result.Add(target);
                }

                pending.Enqueue(target);
            }
        }

        if (selfReference && options.IsProtected(root))
        {
            result.Insert(0, root);
        }

        return result;
    }

    /// <summary>
    /// Returns the predicate of an action for an entity (<see langword="null"/> means unrestricted) and how it was decided.
    /// Used to validate writes.
    /// </summary>
    internal static (LambdaExpression? Predicate, string Decision) BuildPredicate(
        Type entityType,
        DbContext db,
        IAccessContext access,
        AccessOptions options,
        AccessAction action,
        ILogger logger)
    {
        var x = Expression.Parameter(entityType, "x");
        var (body, decision, _) = Build(entityType, x, db, access, options, navigatedFrom: null, action, logger);
        return (body is null ? null : Expression.Lambda(body, x), decision);
    }

    /// <summary>
    /// Returns <c>x =&gt; new object[] { x, x.Column1, ... }</c>. It always depends on <c>x</c>, so EF Core neither
    /// evaluates nor parameterizes it.
    /// </summary>
    private static LambdaExpression DeniedLambda(Type entityType, ParameterExpression x, string[] denied)
    {
        var items = new List<Expression> { Expression.Convert(x, typeof(object)) };
        foreach (var column in denied)
        {
            items.Add(Expression.Convert(Expression.Property(x, column), typeof(object)));
        }

        return Expression.Lambda(
            typeof(Func<,>).MakeGenericType(entityType, typeof(object)),
            Expression.NewArrayInit(typeof(object), items),
            x);
    }

    private static (Expression? Body, string Decision, string[] Denied) Build(
        Type entityType,
        ParameterExpression x,
        DbContext db,
        IAccessContext access,
        AccessOptions options,
        Type? navigatedFrom,
        AccessAction action,
        ILogger logger)
    {
        var config = options.GetConfig(entityType)!;
        var before = new BeforeAccessFilterArgs(entityType, access, navigatedFrom, action);
        options.Events.RaiseBefore(before);

        Expression? body;
        string decision;
        string[] denied = [];

        if (before.Bypass)
        {
            (body, decision) = (null, AccessDecisions.EventBypass);
        }
        else if (access is IgnoredAccessContext)
        {
            (body, decision) = (null, AccessDecisions.Ignored);
        }
        else if (access.Bypass)
        {
            (body, decision) = (null, AccessDecisions.Bypass);
        }
        else if (access.Subject is null)
        {
            (body, decision) = Missing(MissingReason.NoSubject);
            if (config.ContextProperty is not null && !IsFalse(body))
            {
                // The context binding still applies: a missing identity never widens access beyond the active contexts.
                if (access.ContextKeys.Count == 0)
                {
                    var (contextBody, contextDecision) = Missing(MissingReason.NoContext);
                    body = And(body, contextBody);
                    if (IsFalse(contextBody))
                    {
                        (body, decision) = (contextBody, contextDecision);
                    }
                }
                else
                {
                    body = And(body, ContextsPredicate(entityType, x, config.ContextProperty, access.ContextKeys));
                }
            }
        }
        else if (config.ContextProperty is not null && access.ContextKeys.Count == 0)
        {
            (body, decision) = Missing(MissingReason.NoContext);
        }
        else if (config.PermissionFor(action) is not { } permission)
        {
            (body, decision) = (Expression.Constant(false), AccessDecisions.ActionDisabled);
        }
        else
        {
            (body, decision, denied) = FromGrants(entityType, x, config, permission, db, access, options);
        }

        foreach (var extra in before.ExtraPredicates)
        {
            body = And(body, Replace(extra.Body, extra.Parameters[0], x));
        }

        options.Events.RaiseAfter(new AfterAccessFilterArgs(entityType, access, decision, body, denied, navigatedFrom, action));
        Report(logger, config.Name, action, decision, denied.Length, navigatedFrom);
        return (body, decision, denied);

        (Expression?, string) Missing(MissingReason reason)
        {
            var missing = config.MissingHandler?.Invoke(new MissingIdentityContext(entityType, reason, access))
                          ?? FromBehavior(reason == MissingReason.NoSubject ? options.MissingIdentity : options.MissingContext);
            switch (missing.Kind)
            {
                case MissingDecisionKind.Throw when navigatedFrom is null:
                    var what = reason == MissingReason.NoSubject ? "identity" : "context";
                    var verb = action == AccessAction.Read ? "querying" : "writing to";
                    throw new AccessContextMissingException($"{reason} while {verb} {entityType.Name}: there is no active {what}.");
                case MissingDecisionKind.Throw:
                    // The query may never navigate to this entity, so do not throw up front: deny it instead.
                    return (Expression.Constant(false), AccessDecisions.MissingDeny);
                case MissingDecisionKind.Allow:
                    return (null, AccessDecisions.MissingAllow);
                case MissingDecisionKind.Filter:
                    return (Replace(missing.Predicate!.Body, missing.Predicate.Parameters[0], x), AccessDecisions.MissingFilter);
                default:
                    return (Expression.Constant(false), AccessDecisions.MissingDeny);
            }
        }
    }

    /// <summary>
    /// Builds the filter from the grants. Each active context applies its own grants (plus the context-free ones), and the
    /// contexts are combined with OR: (context1 AND rules1) OR (context2 AND rules2).
    /// </summary>
    private static (Expression? Body, string Decision, string[] Denied) FromGrants(
        Type entityType,
        ParameterExpression x,
        EntityAccessConfig config,
        string permission,
        DbContext db,
        IAccessContext access,
        AccessOptions options)
    {
        if (config.ContextProperty is not null)
        {
            // Fail on a malformed context key even when there are no grants.
            var contextType = entityType.GetProperty(config.ContextProperty)!.PropertyType;
            foreach (var key in access.ContextKeys)
            {
                ContextKeyConverter.Convert(key, contextType);
            }
        }

        var parts = new List<Expression?>();
        var deniedSets = new List<HashSet<string>>();
        foreach (var (key, rules) in RuleGroups(config, permission, access))
        {
            deniedSets.AddRange(rules.Select(r => r.DeniedColumns.ToHashSet()));
            var rulesBody = rules.Any(r => r.Kind == RuleKind.All)
                ? null
                : MergeValues(rules).Select(r => RulePredicate(entityType, r, x, config, db, access, options, key)).Aggregate(Expression.OrElse);
            var context = config.ContextProperty is null || key is null ? null : ContextPredicate(x, config.ContextProperty, key);
            parts.Add(And(context, rulesBody));
        }

        if (parts.Count == 0)
        {
            return (Expression.Constant(false), AccessDecisions.NoGrants, []);
        }

        // Denied columns are the union across the active rules.
        var denied = deniedSets
            .Aggregate((a, b) =>
            {
                a.UnionWith(b);
                return a;
            })
            .Order(StringComparer.Ordinal)
            .ToArray();
        var body = parts.Any(p => p is null) ? null : parts.Aggregate((a, b) => Expression.OrElse(a!, b!));
        return (body, AccessDecisions.Rules, denied);
    }

    /// <summary>
    /// The rules of each active context that has grants (its own plus the context-free ones), or of the context-free grants
    /// when no context is active.
    /// </summary>
    private static IEnumerable<(string? Key, List<AccessRule> Rules)> RuleGroups(EntityAccessConfig config, string permission, IAccessContext access)
    {
        IReadOnlyList<string?> groups = access.ContextKeys.Count == 0 ? [null] : access.ContextKeys.Cast<string?>().ToList();

        // The index only narrows the candidates; every grant is still checked below.
        var candidates = access is AccessContext indexed ? indexed.GrantsFor(config.Name, permission) : access.Grants;
        foreach (var key in groups)
        {
            var rules = candidates
                .Where(g => g.Entity == config.Name && g.Permission == permission && (g.ContextKey is null || g.ContextKey == key))
                .Select(SupportedRule)
                .ToList();
            if (rules.Count > 0)
            {
                yield return (key, rules);
            }
        }
    }

    /// <summary>The rule of a grant. A rule written for a later format could mean something else, so it is not evaluated.</summary>
    private static AccessRule SupportedRule(AccessGrant grant)
        => grant.GetRule() is { Version: AccessRule.SupportedVersion } rule
            ? rule
            : throw new InvalidOperationException($"The rule of a grant on '{grant.Entity}' uses a version that is not supported.");

    /// <summary>
    /// The columns the read filter denies to the subject, from the same grants as <see cref="FromGrants"/> but without
    /// raising events, logging or recording metrics.
    /// </summary>
    private static IEnumerable<string> ReadDenied(EntityAccessConfig config, IAccessContext access)
    {
        if (access is IgnoredAccessContext || access.Bypass || access.Subject is null
            || (config.ContextProperty is not null && access.ContextKeys.Count == 0)
            || config.PermissionFor(AccessAction.Read) is not { } permission)
        {
            return [];
        }

        return RuleGroups(config, permission, access).SelectMany(g => g.Rules).SelectMany(r => r.DeniedColumns);
    }

    private static void Report(ILogger logger, string entity, AccessAction action, string decision, int deniedColumns, Type? navigatedFrom)
    {
        if (RowAccessTelemetry.FilterDecisions.Enabled)
        {
            RowAccessTelemetry.FilterDecisions.Add(
                1,
                new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, entity),
                new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(action)),
                new KeyValuePair<string, object?>(RowAccessTelemetry.DecisionTag, RowAccessTelemetry.DecisionName(decision)),
                new KeyValuePair<string, object?>(RowAccessTelemetry.NavigationTag, navigatedFrom is not null));
        }

        if (navigatedFrom is null)
        {
            RowAccessLog.FilterBuilt(logger, entity, action, decision, deniedColumns);
        }
        else
        {
            RowAccessLog.NavigationFilterBuilt(logger, entity, action, navigatedFrom.Name, decision, deniedColumns);
        }
    }

    /// <summary>
    /// Combines the <see cref="RuleKind.Values"/> rules on the same property into one rule with the union of their values,
    /// so that N grants produce one IN instead of N OR branches, and the query shape does not depend on how many grants a
    /// subject has. Other rules are kept as they are, after the merged ones.
    /// </summary>
    private static IEnumerable<AccessRule> MergeValues(List<AccessRule> rules)
    {
        if (rules.Count(r => r.Kind == RuleKind.Values) < 2)
        {
            return rules;
        }

        var merged = rules
            .Where(r => r.Kind == RuleKind.Values)
            .GroupBy(r => r.Property, StringComparer.Ordinal)
            .Select(g => g.Count() == 1
                ? g.First()
                : new AccessRule
                {
                    Kind = RuleKind.Values,
                    Property = g.Key,
                    Values = g.SelectMany(r => r.Values ?? []).DistinctBy(v => v.GetRawText(), StringComparer.Ordinal).ToList(),
                });
        return merged.Concat(rules.Where(r => r.Kind != RuleKind.Values)).ToList();
    }

    private static MissingDecision FromBehavior(MissingIdentityBehavior behavior) => behavior switch
    {
        MissingIdentityBehavior.Throw => MissingDecision.Throw,
        MissingIdentityBehavior.Allow => MissingDecision.Allow,
        _ => MissingDecision.Deny,
    };

    private static Expression RulePredicate(
        Type entityType,
        AccessRule rule,
        ParameterExpression x,
        EntityAccessConfig config,
        DbContext db,
        IAccessContext access,
        AccessOptions options,
        string? contextKey)
    {
        switch (rule.Kind)
        {
            case RuleKind.Values:
                {
                    if (rule.Values is null)
                    {
                        throw new InvalidOperationException($"A Values rule on '{rule.Property}' has no values.");
                    }

                    var member = Field(entityType, config, rule.Property, x);
                    var elementType = Nullable.GetUnderlyingType(member.Type) ?? member.Type;

                    // Captured rather than wrapped in EF.Parameter: EF Core parameterizes it anyway and this respects the
                    // configured collection translation mode (UseParameterizedCollectionMode).
                    return Contains(member, elementType, rule.Values);
                }

            case RuleKind.Fields:
                {
                    if (rule.Conditions is not { Count: > 0 })
                    {
                        throw new InvalidOperationException("A Fields rule has no conditions.");
                    }

                    return rule.Conditions.Select(c => FieldPredicate(entityType, config, c, x)).Aggregate(Expression.AndAlso);
                }

            case RuleKind.Scope:
                {
                    var definition = options.GetScope(rule.Scope ?? throw new InvalidOperationException("A Scope rule has no scope name."));
                    if (!config.ScopePaths.TryGetValue(rule.Scope, out var path))
                    {
                        throw new InvalidOperationException($"{entityType.Name} does not define a path for scope '{rule.Scope}'.");
                    }

                    return ScopeExists(definition, Replace(path.Body, path.Parameters[0], x), db, access, contextKey);
                }

            default:
                throw new InvalidOperationException($"Rule kind {rule.Kind} does not produce a predicate.");
        }
    }

    /// <summary>Returns <c>x.Property</c>, or the named path applied to <c>x</c>.</summary>
    private static Expression Field(Type entityType, EntityAccessConfig config, string? name, ParameterExpression x)
    {
        if (name is not null && config.FieldPaths.TryGetValue(name, out var path))
        {
            return Replace(path.Body, path.Parameters[0], x);
        }

        var property = entityType.GetProperty(name ?? "")
                       ?? throw new InvalidOperationException($"Property or path '{name}' does not exist on {entityType.Name}.");
        return Expression.Property(x, property);
    }

    private static Expression FieldPredicate(Type entityType, EntityAccessConfig config, FieldCondition condition, ParameterExpression x)
    {
        var member = Field(entityType, config, condition.Property, x);
        var elementType = Nullable.GetUnderlyingType(member.Type) ?? member.Type;

        var arity = FieldCondition.Arity(condition.Op);
        if (arity is { } count ? condition.Values.Count != count : condition.Values.Count == 0)
        {
            throw new InvalidOperationException(
                $"{condition.Property} {condition.Op}: requires {arity?.ToString(CultureInfo.InvariantCulture) ?? "at least one"} value(s).");
        }

        Expression Value(int i) => Captured(condition.Values[i].Deserialize(elementType), member.Type);

        Expression Compare(ExpressionType op, Expression right)
        {
            if (member.Type != typeof(string))
            {
                return Expression.MakeBinary(op, member, right);
            }

            // EF Core translates string.Compare(a, b) <op> 0 to a SQL comparison.
            return Expression.MakeBinary(op, Expression.Call(StringCompare, member, right), Expression.Constant(0));
        }

        return condition.Op switch
        {
            FieldOperator.Eq => Expression.Equal(member, Value(0)),
            FieldOperator.Ne => Expression.NotEqual(member, Value(0)),
            FieldOperator.In => Contains(member, elementType, condition.Values),
            FieldOperator.NotIn => Expression.Not(Contains(member, elementType, condition.Values)),
            FieldOperator.Between => Expression.AndAlso(
                Compare(ExpressionType.GreaterThanOrEqual, Value(0)),
                Compare(ExpressionType.LessThanOrEqual, Value(1))),
            FieldOperator.Gt => Compare(ExpressionType.GreaterThan, Value(0)),
            FieldOperator.Ge => Compare(ExpressionType.GreaterThanOrEqual, Value(0)),
            FieldOperator.Lt => Compare(ExpressionType.LessThan, Value(0)),
            FieldOperator.Le => Compare(ExpressionType.LessThanOrEqual, Value(0)),
            FieldOperator.IsNull => Expression.Equal(member, Expression.Constant(null, member.Type)),
            FieldOperator.IsNotNull => Expression.NotEqual(member, Expression.Constant(null, member.Type)),
            _ => throw new InvalidOperationException($"Operator {condition.Op} is not supported."),
        };
    }

    private static Expression Contains(Expression member, Type elementType, List<JsonElement> values)
    {
        var array = Array.CreateInstance(elementType, values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            array.SetValue(values[i].Deserialize(elementType), i);
        }

        var needle = member.Type != elementType ? Expression.Convert(member, elementType) : member;
        return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [elementType], Captured(array, array.GetType()), needle);
    }

    private static Expression ScopeExists(ScopeDefinition definition, Expression value, DbContext db, IAccessContext access, string? contextKey)
    {
        // A context-relative scope cannot be resolved without an active context, so the rule denies.
        if (definition.ContextProperty is not null && contextKey is null)
        {
            return Expression.Constant(false);
        }

        var s = Expression.Parameter(definition.SourceType, "s");
        Expression condition = Equal(Expression.Property(s, definition.SubjectProperty), Parameter(access.Subject!.Id, typeof(string)));
        condition = Expression.AndAlso(condition, Equal(Expression.Property(s, definition.ValueProperty), value));

        if (definition.ContextProperty is not null)
        {
            var contextMember = Expression.Property(s, definition.ContextProperty);
            condition = Expression.AndAlso(
                condition,
                Equal(contextMember, Parameter(ContextKeyConverter.Convert(contextKey!, contextMember.Type), contextMember.Type)));
        }

        // Use the DbSet's own root expression, which EF Core recognizes as a query root.
        var set = (IQueryable)SetMethod.MakeGenericMethod(definition.SourceType).InvokeDirect(db)!;
        var root = Expression.Call(AccessMarkers.InternalMethod.MakeGenericMethod(definition.SourceType), set.Expression);
        return Expression.Call(
            AnyWithPredicate.MakeGenericMethod(definition.SourceType),
            root,
            Expression.Quote(Expression.Lambda(condition, s)));
    }

    /// <summary>Returns <c>x.Context == key1 || x.Context == key2 ...</c> for the active contexts.</summary>
    private static Expression ContextsPredicate(Type entityType, ParameterExpression x, string property, IReadOnlyCollection<string> contextKeys)
    {
        var contextType = entityType.GetProperty(property)!.PropertyType;
        foreach (var key in contextKeys)
        {
            ContextKeyConverter.Convert(key, contextType);
        }

        return contextKeys.Select(key => ContextPredicate(x, property, key)).Aggregate(Expression.OrElse);
    }

    private static bool IsFalse(Expression? body) => body is ConstantExpression { Value: false };

    private static Expression ContextPredicate(ParameterExpression x, string property, string contextKey)
    {
        var member = Expression.Property(x, property);
        return Equal(member, Parameter(ContextKeyConverter.Convert(contextKey, member.Type), member.Type));
    }

    /// <summary>A captured value: EF Core extracts it as a parameter without forcing its shape.</summary>
    private static Expression Captured(object? value, Type type)
    {
        var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(type), value)!;
        return Expression.Property(Expression.Constant(box), nameof(Box<object>.Value));
    }

    /// <summary>
    /// Forces the value to be a SQL parameter (EF.Parameter), so the tree shape does not change between subjects and the
    /// compiled query is reused.
    /// </summary>
    private static Expression Parameter(object? value, Type type)
        => Expression.Call(EfParameter.MakeGenericMethod(type), Captured(value, type));

    private static Expression Equal(Expression left, Expression right)
    {
        if (left.Type != right.Type)
        {
            var type = Nullable.GetUnderlyingType(left.Type) is not null ? left.Type
                     : Nullable.GetUnderlyingType(right.Type) is not null ? right.Type
                     : left.Type;
            if (left.Type != type)
            {
                left = Expression.Convert(left, type);
            }

            if (right.Type != type)
            {
                right = Expression.Convert(right, type);
            }
        }

        return Expression.Equal(left, right);
    }

    private static Expression? And(Expression? left, Expression? right)
        => left is null ? right : right is null ? left : Expression.AndAlso(left, right);

    private static Expression Replace(Expression body, ParameterExpression from, Expression to)
        => new ParameterReplacer(from, to).Visit(body);
}
