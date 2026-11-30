using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Valida las escrituras de entidades protegidas antes de guardar:
/// - Added: la fila nueva debe cumplir la regla de Create.
/// - Modified: la fila tal como está en la BD y la fila tal como queda deben cumplir la regla de Update
///   (no se puede sacar una fila de tu ámbito ni meterla en el de otro).
/// - Deleted: la fila tal como está en la BD debe cumplir la regla de Delete.
/// Lo que pasa al denegar lo decide el integrador (OnWriteDenied): Throw (por defecto) o Skip.
/// La comprobación de "fila guardada" se hace por lotes: una consulta por tipo de entidad y acción (claves simples).
/// En SavingChangesAsync todas las consultas son async.
/// </summary>
public sealed class AccessSaveChangesInterceptor(AccessOptions options) : SaveChangesInterceptor
{
    /// <summary>Máximo de claves por consulta de comprobación (límite de parámetros de algunos proveedores).</summary>
    public const int BatchSize = 500;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ValidateAsync(eventData.Context, isAsync: false, default).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await ValidateAsync(eventData.Context, isAsync: true, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private sealed record Check(EntityEntry Entry, AccessAction Action, bool Stored, bool Current);

    private async ValueTask ValidateAsync(DbContext? db, bool isAsync, CancellationToken ct)
    {
        if (db is not IAccessDbContext adb) return;
        var access = adb.AccessContext ?? EmptyAccessContext.Instance;
        if (access.Bypass) return;

        var checks = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                        && options.IsProtected(e.Metadata.ClrType))
            .Select(e => e.State switch
            {
                EntityState.Added => new Check(e, AccessAction.Create, false, true),
                EntityState.Modified => new Check(e, AccessAction.Update, true, true),
                _ => new Check(e, AccessAction.Delete, true, false)
            })
            .ToList();
        if (checks.Count == 0) return;

        // Un predicado por (tipo, acción) para toda la operación.
        var predicates = new Dictionary<(Type, AccessAction), (LambdaExpression? Predicate, string Decision)>();
        foreach (var c in checks)
        {
            var k = (c.Entry.Metadata.ClrType, c.Action);
            if (!predicates.ContainsKey(k))
                predicates[k] = AccessFilterBuilder.BuildPredicate(k.ClrType, db, access, options, c.Action);
        }

        // Fila guardada, por lotes: claves que siguen cumpliendo la regla en la BD.
        var storedOk = new HashSet<EntityEntry>(ReferenceEqualityComparer.Instance);
        foreach (var group in checks.Where(c => c.Stored && predicates[(c.Entry.Metadata.ClrType, c.Action)].Predicate is not null)
                                    .GroupBy(c => (c.Entry.Metadata.ClrType, c.Action)))
        {
            var predicate = predicates[group.Key].Predicate!;
            var pk = group.First().Entry.Metadata.FindPrimaryKey()!;
            if (pk.Properties.Count == 1)
            {
                foreach (var chunk in group.Chunk(BatchSize))
                {
                    var matching = await StoredKeysMatching(db, group.Key.ClrType, pk.Properties[0], predicate,
                        chunk.Select(c => c.Entry.OriginalValues[pk.Properties[0]]).ToList(), isAsync, ct).ConfigureAwait(false);
                    foreach (var c in chunk)
                        if (matching.Contains(c.Entry.OriginalValues[pk.Properties[0]])) storedOk.Add(c.Entry);
                }
            }
            else
            {
                foreach (var c in group)
                    if (await StoredRowMatches(db, c.Entry, predicate, isAsync, ct).ConfigureAwait(false)) storedOk.Add(c.Entry);
            }
        }

        foreach (var c in checks)
        {
            var entry = c.Entry;
            var type = entry.Metadata.ClrType;
            var (predicate, decision) = predicates[(type, c.Action)];
            string? reason = null;
            if (predicate is not null)
            {
                if (c.Stored && !storedOk.Contains(entry))
                    reason = $"la fila guardada no cumple la regla de {c.Action} ({decision})";
                else if (c.Current && !await RowEvaluator.MatchesAsync(db, entry, predicate, isAsync, ct).ConfigureAwait(false))
                    reason = entry.State == EntityState.Added
                        ? $"la fila nueva no cumple la regla de {c.Action} ({decision})"
                        : $"la fila modificada quedaría fuera de la regla de {c.Action} ({decision})";
            }
            if (reason is null) continue;

            var ctx = new WriteDeniedContext(entry, c.Action, reason, access);
            var behavior = options.GetConfig(type)?.OnWriteDenied?.Invoke(ctx) ?? options.OnWriteDenied(ctx);
            switch (behavior)
            {
                case WriteDeniedBehavior.Skip:
                    Discard(entry);
                    break;
                default:
                    throw new AccessDeniedException($"{c.Action} denegado en {type.Name}: {reason}.");
            }
        }
    }

    private static void Discard(EntityEntry entry)
    {
        if (entry.State == EntityState.Added) { entry.State = EntityState.Detached; return; }
        if (entry.State == EntityState.Modified) entry.CurrentValues.SetValues(entry.OriginalValues);
        entry.State = EntityState.Unchanged;
    }

    private static readonly MethodInfo AnyMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 1);
    private static readonly MethodInfo WhereMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Where)
                     && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);
    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);
    private static readonly MethodInfo StoredKeysMethod =
        typeof(AccessSaveChangesInterceptor).GetMethod(nameof(StoredKeysMatchingCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static Expression RootFiltered(DbContext db, Type type, LambdaExpression predicate, out IQueryable set)
    {
        set = (IQueryable)SetMethod.MakeGenericMethod(type).Invoke(db, null)!;
        var root = Expression.Call(AccessMarkers.InternalMethod.MakeGenericMethod(type), set.Expression);
        return Expression.Call(AccessMarkers.FilterMethod.MakeGenericMethod(type), root, Expression.Quote(predicate));
    }

    /// <summary>¿La fila tal como está en la base de datos (por clave original) cumple el predicado? Una consulta.</summary>
    private static async ValueTask<bool> StoredRowMatches(DbContext db, EntityEntry entry, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var type = entry.Metadata.ClrType;
        var q = RootFiltered(db, type, predicate, out _);
        q = Expression.Call(WhereMethod.MakeGenericMethod(type), q, Expression.Quote(RowEvaluator.KeyPredicate(entry, original: true)));
        var any = Expression.Call(AnyMethod.MakeGenericMethod(type), q);
        return (bool)(await QueryExec.Scalar(db, any, typeof(bool), isAsync, ct).ConfigureAwait(false))!;
    }

    /// <summary>De estas claves (originales), ¿cuáles siguen cumpliendo el predicado en la BD? Una consulta por lote.</summary>
    private static Task<HashSet<object?>> StoredKeysMatching(DbContext db, Type type, IProperty pk, LambdaExpression predicate,
        List<object?> keys, bool isAsync, CancellationToken ct)
        => (Task<HashSet<object?>>)StoredKeysMethod.MakeGenericMethod(type, pk.ClrType)
            .Invoke(null, [db, pk, predicate, keys, isAsync, ct])!;

    private static async Task<HashSet<object?>> StoredKeysMatchingCore<T, TKey>(DbContext db, IProperty pk,
        LambdaExpression predicate, List<object?> keys, bool isAsync, CancellationToken ct) where T : class
    {
        var filtered = RootFiltered(db, typeof(T), predicate, out var set);
        var query = set.Provider.CreateQuery<T>(filtered);
        var k = Expression.Parameter(typeof(T), "k");
        var prop = Expression.Property(k, pk.PropertyInfo!);
        var values = keys.Select(v => (TKey)v!).ToList();
        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(TKey)],
            Expression.Property(Expression.Constant(new Box<List<TKey>>(values)), nameof(Box<object>.Value)), prop);
        var ids = query.Where(Expression.Lambda<Func<T, bool>>(contains, k)).Select(Expression.Lambda<Func<T, TKey>>(prop, k));
        var list = isAsync ? await ids.ToListAsync(ct).ConfigureAwait(false) : ids.ToList();
        return list.Select(v => (object?)v).ToHashSet();
    }
}

/// <summary>Ejecuta una consulta escalar (Any, FirstOrDefault...) de forma síncrona o async.</summary>
internal static class QueryExec
{
    private static readonly MethodInfo ExecuteSync = typeof(IQueryProvider).GetMethods()
        .Single(m => m.Name == nameof(IQueryProvider.Execute) && m.IsGenericMethod);
    private static readonly MethodInfo ExecuteAsyncMethod = typeof(IAsyncQueryProvider)
        .GetMethod(nameof(IAsyncQueryProvider.ExecuteAsync))!;

    public static async ValueTask<object?> Scalar(DbContext db, Expression query, Type type, bool isAsync, CancellationToken ct)
    {
        var provider = db.GetService<IAsyncQueryProvider>();
        if (!isAsync) return ExecuteSync.MakeGenericMethod(type).Invoke(provider, [query]);
        var task = (Task)ExecuteAsyncMethod.MakeGenericMethod(typeof(Task<>).MakeGenericType(type)).Invoke(provider, [query, ct])!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty(nameof(Task<object>.Result))!.GetValue(task);
    }
}

/// <summary>
/// Evalúa un predicado de acceso sobre los valores en memoria de una entidad (fila nueva o modificada):
/// - x.Prop                → valor actual de la entrada.
/// - x.Nav.Prop (referencia con FK en x) → consulta a la BD por la FK.
/// - Subconsultas (scopes, EXISTS)       → se ejecutan en la BD.
/// - EF.Parameter(v)                     → v.
/// Lo que no se puede evaluar así (colecciones de x, x entera) lanza NotSupportedException.
/// Dos rondas de consultas (primero navegaciones, luego subconsultas, que pueden depender de ellas), sync o async.
/// </summary>
internal static class RowEvaluator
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

    public static bool Matches(DbContext db, EntityEntry entry, LambdaExpression predicate)
        => MatchesAsync(db, entry, predicate, isAsync: false, default).GetAwaiter().GetResult();

    public static async ValueTask<bool> MatchesAsync(DbContext db, EntityEntry entry, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var sub = new Substitute(db, predicate.Parameters[0], entry);
        var body = sub.Visit(predicate.Body);
        body = await Resolve(db, body, sub.Pending, isAsync, ct).ConfigureAwait(false);

        var subs = new CollectSubqueries();
        body = subs.Visit(body);
        body = await Resolve(db, body, subs.Pending, isAsync, ct).ConfigureAwait(false);

        return Expression.Lambda<Func<bool>>(body).Compile()();
    }

    /// <summary>Ejecuta las consultas pendientes y sustituye cada marcador por su valor.</summary>
    private static async ValueTask<Expression> Resolve(DbContext db, Expression body,
        List<(ParameterExpression Slot, Expression Query)> pending, bool isAsync, CancellationToken ct)
    {
        if (pending.Count == 0) return body;
        var values = new Dictionary<ParameterExpression, Expression>();
        foreach (var (slot, query) in pending)
            values[slot] = Expression.Constant(await QueryExec.Scalar(db, query, slot.Type, isAsync, ct).ConfigureAwait(false), slot.Type);
        return new ReplaceSlots(values).Visit(body);
    }

    /// <summary>x =&gt; x.Pk1 == v1 &amp;&amp; ... con los valores de la entrada.</summary>
    public static LambdaExpression KeyPredicate(EntityEntry entry, bool original)
    {
        var x = Expression.Parameter(entry.Metadata.ClrType, "k");
        Expression? body = null;
        foreach (var p in entry.Metadata.FindPrimaryKey()!.Properties)
        {
            var value = original ? entry.OriginalValues[p] : entry.CurrentValues[p];
            var eq = Expression.Equal(Expression.Property(x, p.PropertyInfo!), Captured(value, p.ClrType));
            body = body is null ? eq : Expression.AndAlso(body, eq);
        }
        return Expression.Lambda(body!, x);
    }

    private static Expression Captured(object? value, Type type)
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
        public List<(ParameterExpression Slot, Expression Query)> Pending { get; } = new();

        protected override Expression VisitMember(MemberExpression node)
        {
            var chain = new List<MemberInfo>();
            Expression? e = node;
            while (e is MemberExpression m) { chain.Insert(0, m.Member); e = m.Expression; }
            if (e != x) return base.VisitMember(node);

            if (chain.Count == 1)
                return Expression.Constant(entry.Property(chain[0].Name).CurrentValue, node.Type);

            var nav = entry.Metadata.FindNavigation(chain[0].Name);
            if (nav is null || nav.IsCollection || !nav.IsOnDependent)
                throw new NotSupportedException(
                    $"RowAccess: la regla usa {x.Type.Name}.{chain[0].Name}, que no se puede evaluar al escribir (solo propiedades y referencias con FK).");

            var fk = nav.ForeignKey;
            var fkValues = fk.Properties.Select(p => entry.Property(p.Name).CurrentValue).ToArray();
            if (fkValues.Any(v => v is null)) return Expression.Constant(DefaultOf(node.Type), node.Type);

            // Consulta de confianza: Set<Principal>().Where(p => p.Key == fk).Select(p => p.Resto).FirstOrDefault()
            var principal = fk.PrincipalEntityType.ClrType;
            var p = Expression.Parameter(principal, "p");
            Expression? keyEq = null;
            for (var i = 0; i < fk.PrincipalKey.Properties.Count; i++)
            {
                var pk = fk.PrincipalKey.Properties[i];
                var eq = Expression.Equal(Expression.Property(p, pk.PropertyInfo!), Captured(fkValues[i], pk.ClrType));
                keyEq = keyEq is null ? eq : Expression.AndAlso(keyEq, eq);
            }
            Expression selector = p;
            foreach (var member in chain.Skip(1)) selector = Expression.MakeMemberAccess(selector, member);

            var set = (IQueryable)SetMethod.MakeGenericMethod(principal).Invoke(db, null)!;
            Expression q = Expression.Call(WhereMethod.MakeGenericMethod(principal), set.Expression, Expression.Quote(Expression.Lambda(keyEq!, p)));
            q = Expression.Call(SelectMethod.MakeGenericMethod(principal, node.Type), q, Expression.Quote(Expression.Lambda(selector, p)));
            q = Expression.Call(AccessMarkers.TrustedMethod.MakeGenericMethod(node.Type), q);
            var first = Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(node.Type), q);

            var slot = Expression.Parameter(node.Type, "nav" + Pending.Count);
            Pending.Add((slot, first));
            return slot;
        }

        protected override Expression VisitParameter(ParameterExpression node)
            => node == x
                ? throw new NotSupportedException($"RowAccess: la regla usa {x.Type.Name} entera; no se puede evaluar al escribir.")
                : node;

        private static object? DefaultOf(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;
    }

    private sealed class CollectSubqueries : ExpressionVisitor
    {
        public List<(ParameterExpression Slot, Expression Query)> Pending { get; } = new();

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // EF.Parameter(v) solo tiene sentido dentro de una consulta: en memoria es v.
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Parameter))
                return Visit(node.Arguments[0]);

            // Any/Count/... sobre un DbSet (scopes): ya no depende de x, se ejecuta en la BD.
            if (node.Method.DeclaringType == typeof(Queryable) && !typeof(IQueryable).IsAssignableFrom(node.Type))
            {
                var slot = Expression.Parameter(node.Type, "sub" + Pending.Count);
                Pending.Add((slot, node));
                return slot;
            }
            return base.VisitMethodCall(node);
        }
    }
}
