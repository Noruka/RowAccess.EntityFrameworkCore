using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Validates writes of protected entities before they are saved.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Added: the new row must satisfy the create rule.</description></item>
/// <item><description>Modified: both the stored row and the resulting row must satisfy the update rule, so a row can neither
/// leave the subject's reach nor enter someone else's.</description></item>
/// <item><description>Deleted: the stored row must satisfy the delete rule.</description></item>
/// </list>
/// What happens on a denied write is decided by <see cref="AccessOptions.OnWriteDenied"/>. Stored rows are checked in
/// batches: one query per entity type and action when the key is a single column. In <c>SaveChangesAsync</c> every query
/// is asynchronous.
/// </remarks>
public sealed class AccessSaveChangesInterceptor : SaveChangesInterceptor
{
    /// <summary>The maximum number of keys per validation query, to stay within provider parameter limits.</summary>
    internal const int BatchSize = 500;

    private static readonly MethodInfo AnyMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 1);

    private static readonly MethodInfo WhereMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Where)
                     && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);

    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    private static readonly MethodInfo StoredKeysMethod =
        typeof(AccessSaveChangesInterceptor).GetMethod(nameof(StoredKeysMatchingCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly AccessOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessSaveChangesInterceptor"/> class.
    /// </summary>
    /// <param name="options">The access configuration.</param>
    public AccessSaveChangesInterceptor(AccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    /// <exception cref="AccessDeniedException">A write is denied and the behavior is <see cref="WriteDeniedBehavior.Throw"/>.</exception>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        ValidateAsync(eventData.Context, isAsync: false, default).GetAwaiter().GetResult();
        return result;
    }

    /// <inheritdoc />
    /// <exception cref="AccessDeniedException">A write is denied and the behavior is <see cref="WriteDeniedBehavior.Throw"/>.</exception>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        await ValidateAsync(eventData.Context, isAsync: true, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private sealed record Check(EntityEntry Entry, AccessAction Action, bool Stored, bool Current);

    private async ValueTask ValidateAsync(DbContext? db, bool isAsync, CancellationToken ct)
    {
        if (db is null)
        {
            return;
        }

        var (access, _) = AccessResolution.Resolve(db, _options);
        if (access.Bypass)
        {
            return;
        }

        var checks = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                        && _options.IsProtected(e.Metadata.ClrType))
            .Select(e => e.State switch
            {
                EntityState.Added => new Check(e, AccessAction.Create, false, true),
                EntityState.Modified => new Check(e, AccessAction.Update, true, true),
                _ => new Check(e, AccessAction.Delete, true, false)
            })
            .ToList();
        if (checks.Count == 0)
        {
            return;
        }

        var logger = RowAccessLog.For(db);
        var start = Stopwatch.GetTimestamp();
        using var activity = RowAccessTelemetry.Source.StartActivity("rowaccess.write.validate");
        activity?.SetTag("rowaccess.write.entries", checks.Count);
        var denied = new StrongBox<int>();
        try
        {
            await ValidateChecksAsync(db, access, checks, logger, denied, isAsync, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.SetTag(RowAccessTelemetry.ErrorTypeTag, ex.GetType().FullName);
            throw;
        }
        finally
        {
            activity?.SetTag("rowaccess.write.denied", denied.Value);
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (RowAccessTelemetry.WriteValidationDuration.Enabled)
            {
                RowAccessTelemetry.WriteValidationDuration.Record(elapsed.TotalSeconds);
            }

            RowAccessLog.WritesValidated(logger, checks.Count, elapsed.TotalMilliseconds, denied.Value);
        }
    }

    /// <summary>Validates the checks, counting the denied ones in <paramref name="denied"/>. Throws on the first denial that throws.</summary>
    private async ValueTask ValidateChecksAsync(DbContext db, IAccessContext access, List<Check> checks, ILogger logger, StrongBox<int> denied, bool isAsync, CancellationToken ct)
    {
        if (RowAccessTelemetry.WriteChecks.Enabled)
        {
            foreach (var c in checks)
            {
                RowAccessTelemetry.WriteChecks.Add(
                    1,
                    new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, _options.GetConfig(c.Entry.Metadata.ClrType)!.Name),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(c.Action)));
            }
        }

        var predicates = new Dictionary<(Type, AccessAction), (LambdaExpression? Predicate, string Decision)>();
        foreach (var c in checks)
        {
            var k = (c.Entry.Metadata.ClrType, c.Action);
            if (!predicates.ContainsKey(k))
            {
                predicates[k] = AccessFilterBuilder.BuildPredicate(k.ClrType, db, access, _options, c.Action, logger);
            }
        }

        // Stored rows, in batches: the keys that still satisfy the rule in the database.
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
                    {
                        if (matching.Contains(c.Entry.OriginalValues[pk.Properties[0]]))
                        {
                            storedOk.Add(c.Entry);
                        }
                    }
                }
            }
            else
            {
                foreach (var c in group)
                {
                    if (await StoredRowMatches(db, c.Entry, predicate, isAsync, ct).ConfigureAwait(false))
                    {
                        storedOk.Add(c.Entry);
                    }
                }
            }
        }

        // New values, per entity type and action. Rows whose stored version already failed are not evaluated.
        var currentOk = new Dictionary<EntityEntry, bool>(ReferenceEqualityComparer.Instance);
        foreach (var group in checks.Where(c => c.Current && predicates[(c.Entry.Metadata.ClrType, c.Action)].Predicate is not null
                                                && (!c.Stored || storedOk.Contains(c.Entry)))
                                    .GroupBy(c => (c.Entry.Metadata.ClrType, c.Action)))
        {
            var entries = group.Select(c => c.Entry).ToList();
            var matches = await RowEvaluator.MatchesManyAsync(db, entries, predicates[group.Key].Predicate!, isAsync, ct).ConfigureAwait(false);
            for (var i = 0; i < entries.Count; i++)
            {
                currentOk[entries[i]] = matches[i];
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
                {
                    reason = $"the stored row does not satisfy the {c.Action} rule ({decision})";
                }
                else if (c.Current && !currentOk[entry])
                {
                    reason = entry.State == EntityState.Added
                        ? $"the new row does not satisfy the {c.Action} rule ({decision})"
                        : $"the modified row would not satisfy the {c.Action} rule ({decision})";
                }
            }
            if (reason is null)
            {
                continue;
            }

            var ctx = new WriteDeniedContext(entry, c.Action, reason, access);
            var config = _options.GetConfig(type)!;
            var behavior = config.OnWriteDenied?.Invoke(ctx) ?? _options.OnWriteDenied(ctx);
            if (RowAccessTelemetry.WritesDenied.Enabled)
            {
                RowAccessTelemetry.WritesDenied.Add(
                    1,
                    new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, config.Name),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(c.Action)),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.BehaviorTag, RowAccessTelemetry.BehaviorName(behavior)));
            }

            RowAccessLog.WriteDenied(logger, c.Action, config.Name, reason, behavior);
            denied.Value++;
            switch (behavior)
            {
                case WriteDeniedBehavior.Skip:
                    Discard(entry);
                    break;
                default:
                    throw new AccessDeniedException($"{c.Action} denied on {type.Name}: {reason}.");
            }
        }
    }

    private static void Discard(EntityEntry entry)
    {
        if (entry.State == EntityState.Added) { entry.State = EntityState.Detached; return; }
        if (entry.State == EntityState.Modified)
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
        }

        entry.State = EntityState.Unchanged;
    }

    private static Expression RootFiltered(DbContext db, Type type, LambdaExpression predicate, out IQueryable set)
    {
        set = (IQueryable)SetMethod.MakeGenericMethod(type).Invoke(db, null)!;
        var root = Expression.Call(AccessMarkers.InternalMethod.MakeGenericMethod(type), set.Expression);
        return Expression.Call(AccessMarkers.FilterMethod.MakeGenericMethod(type), root, Expression.Quote(predicate));
    }

    /// <summary>Returns whether the stored row (by original key) satisfies the predicate. Runs one query.</summary>
    private static async ValueTask<bool> StoredRowMatches(DbContext db, EntityEntry entry, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var type = entry.Metadata.ClrType;
        var q = RootFiltered(db, type, predicate, out _);
        q = Expression.Call(WhereMethod.MakeGenericMethod(type), q, Expression.Quote(RowEvaluator.KeyPredicate(entry, original: true)));
        var any = Expression.Call(AnyMethod.MakeGenericMethod(type), q);
        return (bool)(await QueryExec.Scalar(db, any, typeof(bool), isAsync, ct).ConfigureAwait(false))!;
    }

    /// <summary>Returns which of the original keys still satisfy the predicate in the database. Runs one query per batch.</summary>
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
