using System.Collections;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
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
/// <item><description>Owned entities (added, modified or deleted): the stored row of their protected owner must satisfy the
/// owner's update rule, unless the owner itself is added or deleted in the same save.</description></item>
/// <item><description>Deleting any row (protected or not) whose relationships cascade in the database
/// (<see cref="DeleteBehavior.Cascade"/>, <see cref="DeleteBehavior.SetNull"/>) to protected rows: those rows must satisfy
/// the delete rule (cascade) or the update rule (set null).</description></item>
/// </list>
/// What happens on a denied write is decided by <see cref="AccessOptions.OnWriteDenied"/>. Stored rows are checked in
/// batches: one query per entity type and action when the key is a single column. In <c>SaveChangesAsync</c> every query
/// is asynchronous.
/// </remarks>
public sealed class AccessSaveChangesInterceptor : SaveChangesInterceptor
{
    /// <summary>The maximum number of keys per validation query, to stay within provider parameter limits.</summary>
    internal const int BatchSize = 500;

    /// <summary>The maximum number of levels of database cascades followed from a deleted row.</summary>
    private const int MaxCascadeDepth = 8;

    private static readonly MethodInfo AnyMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Any) && m.GetParameters().Length == 1);

    private static readonly MethodInfo WhereMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Where)
                     && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);

    private static readonly MethodInfo SetMethod =
        typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);

    private static readonly MethodInfo StoredKeysMethod =
        typeof(AccessSaveChangesInterceptor).GetMethod(nameof(StoredKeysMatchingCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>Compares key values (with their <see cref="IKey"/> first) element by element.</summary>
    private static readonly IEqualityComparer<object?[]> KeyComparer = EqualityComparer<object?[]>.Create(
        (a, b) => StructuralComparisons.StructuralEqualityComparer.Equals(a, b),
        a => StructuralComparisons.StructuralEqualityComparer.GetHashCode(a));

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

    /// <summary>
    /// An entry to validate. <paramref name="Target"/> is the protected entity type whose rules apply: the entry's own type,
    /// or the non-owned owner of an owned entry. <paramref name="Key"/> is the primary key of the stored <paramref name="Target"/>
    /// row; null when there is none, or when the owner of an owned entry cannot be determined.
    /// </summary>
    private sealed record Check(EntityEntry Entry, IEntityType Target, AccessAction Action, bool Stored, bool Current, object?[]? Key)
    {
        public Type Type => Target.ClrType;

        public bool Owned => Target != Entry.Metadata;
    }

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

        CascadeChanges(db);
        var checks = Checks(db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList());
        if (checks.Count == 0)
        {
            return;
        }

        var logger = RowAccessLog.For(db);
        var start = Stopwatch.GetTimestamp();
        using var activity = RowAccessTelemetry.Source.StartActivity("rowaccess.write.validate");
        activity?.SetTag("rowaccess.write.entries", checks.Count);
        if (RowAccessTelemetry.WriteChecks.Enabled)
        {
            foreach (var c in checks)
            {
                RowAccessTelemetry.WriteChecks.Add(
                    1,
                    new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, EntityName(c.Type)),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(c.Action)));
            }
        }

        var denied = new StrongBox<int>();
        try
        {
            // A write discarded under Skip may be what another check read (the owner of an owned entry, or a tracked principal
            // of a navigating rule), so the writes that read it are validated again until nothing else is discarded. SaveChanges
            // cascades again, which would apply a discarded client cascade (ClientCascade, ClientSetNull) anyway.
            var skipped = new List<object>();
            var validated = new Dictionary<object, EntityState>(ReferenceEqualityComparer.Instance);
            for (var pending = checks; pending.Count > 0;)
            {
                foreach (var c in pending)
                {
                    validated[c.Entry.Entity] = c.Entry.State;
                }

                var discarded = new List<(object Entity, object?[] Key)>();
                await ValidateChecksAsync(db, access, pending, logger, denied, discarded, isAsync, ct).ConfigureAwait(false);
                if (discarded.Count == 0)
                {
                    break;
                }

                skipped.AddRange(discarded.Select(d => d.Entity));
                CascadeChanges(db);
                if (skipped.Select(e => db.Entry(e)).FirstOrDefault(e => e.State is not (EntityState.Unchanged or EntityState.Detached)) is { } reapplied)
                {
                    throw new AccessDeniedException(
                        $"A denied write on {reapplied.Metadata.ClrType.Name} was skipped, but EF Core would apply it again when it cascades " +
                        "on save. Leave out the change that cascades to it.");
                }

                // The cascade can also change entries that no check read, for example delete the orphans of a detached principal.
                pending = [.. Checks(db.ChangeTracker.Entries()
                    .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                    .ToList()).Where(c => Reads(c, discarded)
                                          || !validated.TryGetValue(c.Entry.Entity, out var state) || state != c.Entry.State)];
            }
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

    /// <summary>
    /// Cascades now, as SaveChanges does, so the dependents are checked: with CascadeTiming.OnSaveChanges EF Core cascades
    /// after this interceptor. ChangeTracker.CascadeChanges() would also force the cascades that CascadeTiming.Never disables.
    /// </summary>
    private static void CascadeChanges(DbContext db)
    {
        if (db.ChangeTracker.AutoDetectChangesEnabled)
        {
            db.ChangeTracker.DetectChanges();
        }

#pragma warning disable EF1001 // IStateManager is an internal EF Core API.
        db.GetService<IStateManager>().CascadeChanges(force: false);
#pragma warning restore EF1001
    }

    private List<Check> Checks(List<EntityEntry> entries)
    {
        var checks = new List<Check>();
        HashSet<object?[]>? addedOrDeleted = null;
        foreach (var e in entries)
        {
            var type = e.Metadata;
            if (type.IsOwned())
            {
                var owner = RootOwner(type);
                if (!_options.IsProtected(owner.ClrType))
                {
                    continue;
                }

                // An owner added or deleted in the same save is covered by its own create or delete check.
                var key = OwnerKey(e);
                addedOrDeleted ??= entries.Where(o => o.State is EntityState.Added or EntityState.Deleted && !o.Metadata.IsOwned())
                    .Select(o => TrackedKey(o.Metadata, StoredKey(o)))
                    .ToHashSet(KeyComparer);
                if (key is null || !addedOrDeleted.Contains(TrackedKey(owner, key)))
                {
                    checks.Add(new Check(e, owner, AccessAction.Update, Stored: true, Current: false, key));
                }
            }
            else if (_options.IsProtected(type.ClrType))
            {
                checks.Add(e.State switch
                {
                    EntityState.Added => new Check(e, type, AccessAction.Create, Stored: false, Current: true, null),
                    EntityState.Modified => new Check(e, type, AccessAction.Update, Stored: true, Current: true, StoredKey(e)),
                    _ => new Check(e, type, AccessAction.Delete, Stored: true, Current: false, StoredKey(e))
                });
            }
            else if (e.State == EntityState.Deleted && ProtectedCascades(type).Any())
            {
                // Not protected, but deleting it makes the database delete or update protected rows.
                checks.Add(new Check(e, type, AccessAction.Delete, Stored: false, Current: false, null));
            }
        }

        return checks;
    }

    /// <summary>Whether a check reads a discarded write: the owner of an owned entry, or a tracked principal of a navigating rule.</summary>
    private static bool Reads(Check c, List<(object Entity, object?[] Key)> discarded)
        => c.Owned
            ? c.Key is not null && discarded.Exists(d => KeyComparer.Equals(d.Key, TrackedKey(c.Target, c.Key)))
            : c.Entry.References.Any(r => r.CurrentValue is { } target && discarded.Exists(d => ReferenceEquals(d.Entity, target)));

    /// <summary>
    /// Validates the checks, counting the denied ones in <paramref name="denied"/> and adding the ones discarded under Skip to
    /// <paramref name="discarded"/>. Throws on the first denial that throws.
    /// </summary>
    private async ValueTask ValidateChecksAsync(DbContext db, IAccessContext access, List<Check> checks, ILogger logger, StrongBox<int> denied,
        List<(object Entity, object?[] Key)> discarded, bool isAsync, CancellationToken ct)
    {
        var predicates = new Dictionary<(Type, AccessAction), (LambdaExpression? Predicate, string Decision)>();
        (LambdaExpression? Predicate, string Decision) Rule(Type type, AccessAction action)
        {
            if (!predicates.TryGetValue((type, action), out var rule))
            {
                predicates[(type, action)] = rule = AccessFilterBuilder.BuildPredicate(type, db, access, _options, action, logger);
            }

            return rule;
        }

        foreach (var c in checks.Where(c => c.Stored || c.Current))
        {
            Rule(c.Type, c.Action);
        }

        // Stored rows, in batches: the keys that still satisfy the rule in the database.
        var storedOk = new HashSet<EntityEntry>(ReferenceEqualityComparer.Instance);
        foreach (var group in checks.Where(c => c.Stored && c.Key is not null && Rule(c.Type, c.Action).Predicate is not null)
                                    .GroupBy(c => (c.Type, c.Action)))
        {
            var predicate = Rule(group.Key.Type, group.Key.Action).Predicate!;
            var target = group.First().Target;
            var pk = target.FindPrimaryKey()!;
            if (pk.Properties.Count == 1)
            {
                foreach (var chunk in group.Chunk(BatchSize))
                {
                    var matching = await StoredKeysMatching(db, group.Key.Type, pk.Properties[0], predicate,
                        chunk.Select(c => c.Key![0]).ToList(), isAsync, ct).ConfigureAwait(false);
                    storedOk.UnionWith(chunk.Where(c => matching.Contains(c.Key![0])).Select(c => c.Entry));
                }
            }
            else
            {
                foreach (var c in group)
                {
                    if (await StoredRowMatches(db, target, c.Key!, predicate, isAsync, ct).ConfigureAwait(false))
                    {
                        storedOk.Add(c.Entry);
                    }
                }
            }
        }

        // New values, per entity type and action. Rows whose stored version already failed are not evaluated.
        var currentOk = new Dictionary<EntityEntry, bool>(ReferenceEqualityComparer.Instance);
        foreach (var group in checks.Where(c => c.Current && Rule(c.Type, c.Action).Predicate is not null
                                                && (!c.Stored || storedOk.Contains(c.Entry)))
                                    .GroupBy(c => (c.Type, c.Action)))
        {
            var entries = group.Select(c => c.Entry).ToList();
            var matches = await RowEvaluator.MatchesManyAsync(db, entries, Rule(group.Key.Type, group.Key.Action).Predicate!, isAsync, ct).ConfigureAwait(false);
            for (var i = 0; i < entries.Count; i++)
            {
                currentOk[entries[i]] = matches[i];
            }
        }

        var reasons = new Dictionary<EntityEntry, string>(ReferenceEqualityComparer.Instance);
        foreach (var c in checks.Where(c => c.Stored || c.Current))
        {
            var (predicate, decision) = Rule(c.Type, c.Action);
            if (predicate is null)
            {
                continue;
            }

            if (c.Stored && !storedOk.Contains(c.Entry))
            {
                reasons[c.Entry] = !c.Owned ? $"the stored row does not satisfy the {c.Action} rule ({decision})"
                    : c.Key is null ? $"its {c.Type.Name} owner cannot be determined from the ownership keys"
                    : $"the stored {c.Type.Name} row that owns it does not satisfy the {c.Action} rule ({decision})";
            }
            else if (c.Owned && ChangedOwnedMember(predicate, c.Entry) is { } member)
            {
                reasons[c.Entry] = $"the {c.Action} rule of {c.Type.Name} ({decision}) reads {member}, which this change modifies";
            }
            else if (c.Current && !currentOk[c.Entry])
            {
                reasons[c.Entry] = c.Entry.State == EntityState.Added
                    ? $"the new row does not satisfy the {c.Action} rule ({decision})"
                    : $"the modified row would not satisfy the {c.Action} rule ({decision})";
            }
        }

        // Database cascades of deleted rows: the rows they reach are not tracked, so nothing else validates them.
        foreach (var group in checks.Where(c => c.Action == AccessAction.Delete && !reasons.ContainsKey(c.Entry))
                                    .GroupBy(c => c.Entry.Metadata))
        {
            var size = group.Key.FindPrimaryKey()!.Properties.Count == 1 ? BatchSize : 1;
            foreach (var chunk in group.Select(c => c.Entry).Chunk(size))
            {
                if (await CascadeReason(db, chunk, Rule, isAsync, ct).ConfigureAwait(false) is not { } reason)
                {
                    continue;
                }

                if (chunk.Length == 1)
                {
                    reasons[chunk[0]] = reason;
                    continue;
                }

                // Some row of the batch cascades to a denied row: find which ones.
                foreach (var entry in chunk)
                {
                    if (await CascadeReason(db, [entry], Rule, isAsync, ct).ConfigureAwait(false) is { } own)
                    {
                        reasons[entry] = own;
                    }
                }
            }
        }

        foreach (var c in checks)
        {
            if (!reasons.TryGetValue(c.Entry, out var reason))
            {
                continue;
            }

            var entry = c.Entry;
            var ctx = new WriteDeniedContext(entry, c.Action, reason, access);
            var config = _options.GetConfig(c.Type);
            var behavior = config?.OnWriteDenied?.Invoke(ctx) ?? _options.OnWriteDenied(ctx);
            var name = EntityName(c.Type);
            if (RowAccessTelemetry.WritesDenied.Enabled)
            {
                RowAccessTelemetry.WritesDenied.Add(
                    1,
                    new KeyValuePair<string, object?>(RowAccessTelemetry.EntityTag, name),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.ActionTag, RowAccessTelemetry.ActionName(c.Action)),
                    new KeyValuePair<string, object?>(RowAccessTelemetry.BehaviorTag, RowAccessTelemetry.BehaviorName(behavior)));
            }

            RowAccessLog.WriteDenied(logger, c.Action, name, reason, behavior);
            denied.Value++;
            switch (behavior)
            {
                case WriteDeniedBehavior.Skip:
                    discarded.Add((entry.Entity, TrackedKey(entry.Metadata, StoredKey(entry))));
                    Discard(entry);
                    break;
                default:
                    throw new AccessDeniedException($"{c.Action} denied on {entry.Metadata.ClrType.Name}: {reason}.");
            }
        }
    }

    private string EntityName(Type type) => _options.GetConfig(type)?.Name ?? type.Name;

    private static void Discard(EntityEntry entry)
    {
        if (entry.State == EntityState.Added) { entry.State = EntityState.Detached; return; }
        if (entry.State == EntityState.Modified)
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
        }

        entry.State = EntityState.Unchanged;
    }

    /// <summary>The value of the row as stored: the original value, or the current one for an added row.</summary>
    private static object? StoredValue(EntityEntry entry, IProperty property)
        => entry.State == EntityState.Added ? entry.CurrentValues[property] : entry.OriginalValues[property];

    private static object?[] StoredKey(EntityEntry entry) => [.. entry.Metadata.FindPrimaryKey()!.Properties.Select(p => StoredValue(entry, p))];

    private static object?[] TrackedKey(IEntityType type, object?[] key) => [type.FindPrimaryKey(), .. key];

    /// <summary>
    /// The member of the owner's rule that an owned change modifies, for example <c>Address.Country</c>; null if the rule does
    /// not read it. The owner's new row cannot be evaluated before saving, so such a change is denied.
    /// </summary>
    private static string? ChangedOwnedMember(LambdaExpression predicate, EntityEntry owned)
    {
        var path = new List<string>();
        for (var type = owned.Metadata; type.FindOwnership() is { } ownership; type = ownership.PrincipalEntityType)
        {
            path.Insert(0, ownership.PrincipalToDependent!.Name);
        }

        var changed = owned.State is EntityState.Added or EntityState.Deleted
            ? owned.Properties.Select(p => p.Metadata.Name).ToHashSet()
            : owned.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToHashSet();
        var found = (string?)null;
        new MemberChains(predicate.Parameters[0], chain =>
        {
            if (found is null && chain.Count >= path.Count && chain.Take(path.Count).SequenceEqual(path)
                && (chain.Count == path.Count || changed.Contains(chain[path.Count])))
            {
                found = string.Join(".", chain);
            }
        }).Visit(predicate.Body);
        return found;
    }

    /// <summary>Reports the longest member chains rooted at a parameter (<c>x.A.B</c> or <c>EF.Property(x, "A")</c>).</summary>
    private sealed class MemberChains(ParameterExpression root, Action<List<string>> report) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            if (node is not null && Chain(node) is { Count: > 0 } chain)
            {
                report(chain);
                return node;
            }

            return base.Visit(node);
        }

        private List<string>? Chain(Expression node) => node switch
        {
            ParameterExpression p when p == root => [],
            MemberExpression { Expression: { } inner } m => Chain(inner) is { } c ? [.. c, m.Member.Name] : null,
            MethodCallExpression { Method.Name: nameof(EF.Property), Arguments: [var inner, ConstantExpression { Value: string name }] } mc
                when mc.Method.DeclaringType == typeof(EF) => Chain(inner) is { } c ? [.. c, name] : null,
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } u => Chain(u.Operand),
            _ => null,
        };
    }

    private static IEntityType RootOwner(IEntityType type)
    {
        while (type.FindOwnership() is { } ownership)
        {
            type = ownership.PrincipalEntityType;
        }

        return type;
    }

    /// <summary>
    /// The primary key of the non-owned owner of an owned entry, mapped from its ownership foreign key through every level of
    /// ownership; null if it cannot be mapped.
    /// </summary>
    private static object?[]? OwnerKey(EntityEntry entry)
    {
        var type = entry.Metadata;
        var values = type.FindOwnership()!.Properties.ToDictionary(p => p, p => StoredValue(entry, p));
        while (type.FindOwnership() is { } ownership)
        {
            var principal = new Dictionary<IProperty, object?>();
            for (var i = 0; i < ownership.Properties.Count; i++)
            {
                if (!values.TryGetValue(ownership.Properties[i], out var value))
                {
                    return null;
                }

                principal[ownership.PrincipalKey.Properties[i]] = value;
            }

            values = principal;
            type = ownership.PrincipalEntityType;
        }

        var key = type.FindPrimaryKey()!.Properties;
        return key.All(p => values.GetValueOrDefault(p) is not null) ? [.. key.Select(p => values[p])] : null;
    }

    /// <summary>
    /// A non-owned relationship that the database applies when the principal is deleted (ON DELETE CASCADE / SET NULL),
    /// including to rows that are not tracked. The key that links a TPT derived table to its base table is the same row,
    /// not a dependent.
    /// </summary>
    internal static bool DbCascades(IForeignKey fk)
        => fk.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull && !fk.IsOwnership && !fk.DeclaringEntityType.IsOwned()
           && !(fk.IsBaseLinking() && fk.PrincipalEntityType.IsAssignableFrom(fk.DeclaringEntityType));

    /// <summary>The cascading relationships of rows of <paramref name="type"/>, which may also be rows of a derived type.</summary>
    internal static IEnumerable<IForeignKey> CascadesFrom(IEntityType type)
        => type.GetDerivedTypesInclusive().SelectMany(t => t.GetReferencingForeignKeys()).Distinct().Where(DbCascades);

    /// <summary>The cascading relationships of a deleted row of <paramref name="type"/> that can reach a protected entity type.</summary>
    private IEnumerable<IForeignKey> ProtectedCascades(IEntityType type)
        => type.GetReferencingForeignKeys().Where(fk => DbCascades(fk) && ProtectedReached(_options, fk, []) is not null);

    /// <summary>A protected entity type the cascade of <paramref name="fk"/> can reach, or null.</summary>
    internal static IEntityType? ProtectedReached(AccessOptions options, IForeignKey fk, HashSet<IForeignKey> seen)
        => fk.DeclaringEntityType.GetDerivedTypesInclusive().FirstOrDefault(t => options.IsProtected(t.ClrType))
           ?? (fk.DeleteBehavior == DeleteBehavior.Cascade
               ? CascadesFrom(fk.DeclaringEntityType).Where(seen.Add).Select(next => ProtectedReached(options, next, seen)).FirstOrDefault(t => t is not null)
               : null);

    /// <summary>
    /// Returns why deleting <paramref name="principals"/> (of one entity type) would make the database delete or update
    /// protected rows the subject may not delete or update, or null. One query per relationship and level.
    /// </summary>
    private async ValueTask<string?> CascadeReason(DbContext db, EntityEntry[] principals,
        Func<Type, AccessAction, (LambdaExpression? Predicate, string Decision)> rule, bool isAsync, CancellationToken ct)
    {
        foreach (var fk in ProtectedCascades(principals[0].Metadata))
        {
            var keys = principals.Select(e => fk.PrincipalKey.Properties.Select(p => e.OriginalValues[p]).ToArray())
                .Where(k => k.All(v => v is not null))
                .ToList();
            if (keys.Count > 0
                && await CascadeLevel(db, fk, x => KeyIn(x, fk.Properties, keys), 1, [fk], rule, isAsync, ct).ConfigureAwait(false) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary>
    /// Checks the rows of <paramref name="fk"/>'s dependent that <paramref name="reached"/> selects, then the levels below
    /// them, each one a subquery over the previous level.
    /// </summary>
    private async ValueTask<string?> CascadeLevel(DbContext db, IForeignKey fk, Func<Expression, Expression> reached, int depth,
        IReadOnlyList<IForeignKey> path, Func<Type, AccessAction, (LambdaExpression? Predicate, string Decision)> rule,
        bool isAsync, CancellationToken ct)
    {
        var setNull = fk.DeleteBehavior == DeleteBehavior.SetNull;
        foreach (var type in fk.DeclaringEntityType.GetDerivedTypesInclusive().Where(t => _options.IsProtected(t.ClrType)))
        {
            var (predicate, decision) = rule(type.ClrType, setNull ? AccessAction.Update : AccessAction.Delete);
            if (predicate is null)
            {
                continue;
            }

            var x = predicate.Parameters[0];
            var denied = Expression.Lambda(Expression.AndAlso(reached(x), Expression.Not(predicate.Body)), x);
            if (await Exists(db, type.ClrType, RootFiltered(db, type.ClrType, denied, out _), isAsync, ct).ConfigureAwait(false))
            {
                return setNull
                    ? $"deleting it would set to null the reference of {type.ClrType.Name} rows the subject may not update ({decision})"
                    : $"deleting it would cascade to {type.ClrType.Name} rows the subject may not delete ({decision})";
            }
        }

        if (setNull)
        {
            return null;
        }

        var dependent = fk.DeclaringEntityType;
        foreach (var next in CascadesFrom(dependent).Where(n => ProtectedReached(_options, n, []) is not null))
        {
            Expression Below(Expression e) => References(db, dependent, reached, next, e);
            if (depth == MaxCascadeDepth || path.Contains(next))
            {
                // ponytail: no recursive SQL, so a cycle (a self-reference) is followed level by level while rows exist,
                // up to MaxCascadeDepth; deeper rows are denied. A recursive CTE per provider would lift the limit.
                var y = Expression.Parameter(next.DeclaringEntityType.ClrType, "y");
                if (!await Exists(db, y.Type, RootFiltered(db, y.Type, Expression.Lambda(Below(y), y), out _), isAsync, ct).ConfigureAwait(false))
                {
                    continue;
                }

                if (depth == MaxCascadeDepth)
                {
                    return $"deleting it would cascade more than {MaxCascadeDepth} levels deep to {y.Type.Name} rows";
                }
            }

            if (await CascadeLevel(db, next, Below, depth + 1, [.. path, next], rule, isAsync, ct).ConfigureAwait(false) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary><c>Set&lt;T&gt;().Any(d =&gt; reached(d) &amp;&amp; d.Key == e.ForeignKey)</c>: <paramref name="e"/> references a reached row.</summary>
    private static Expression References(DbContext db, IEntityType type, Func<Expression, Expression> reached, IForeignKey fk, Expression e)
    {
        var d = Expression.Parameter(type.ClrType, "d");
        Expression match = reached(d);
        for (var i = 0; i < fk.Properties.Count; i++)
        {
            match = Expression.AndAlso(match, Equal(Property(d, fk.PrincipalKey.Properties[i]), Property(e, fk.Properties[i])));
        }

        return Expression.Call(typeof(Queryable), nameof(Queryable.Any), [type.ClrType],
            InternalRoot(db, type.ClrType, out _), Expression.Quote(Expression.Lambda(match, d)));
    }

    /// <summary>The foreign key of <paramref name="x"/> is one of <paramref name="keys"/>.</summary>
    private static Expression KeyIn(Expression x, IReadOnlyList<IProperty> fk, List<object?[]> keys)
    {
        if (fk.Count == 1)
        {
            var values = Array.CreateInstance(fk[0].ClrType, keys.Count);
            for (var i = 0; i < keys.Count; i++)
            {
                values.SetValue(keys[i][0], i);
            }

            return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [fk[0].ClrType],
                RowEvaluator.Captured(values, values.GetType()), Property(x, fk[0]));
        }

        return keys.Select(k => fk.Select((p, i) => (Expression)Expression.Equal(Property(x, p), RowEvaluator.Captured(k[i], p.ClrType)))
                .Aggregate(Expression.AndAlso))
            .Aggregate(Expression.OrElse);
    }

    /// <summary><c>EF.Property&lt;T&gt;(x, name)</c>, which also reaches shadow foreign keys.</summary>
    private static MethodCallExpression Property(Expression x, IProperty property)
        => Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], x, Expression.Constant(property.Name));

    /// <summary><c>a == b</c>, lifting the non-nullable side when only one of them is nullable.</summary>
    private static BinaryExpression Equal(Expression a, Expression b)
        => a.Type == b.Type ? Expression.Equal(a, b)
            : Nullable.GetUnderlyingType(a.Type) is null ? Expression.Equal(Expression.Convert(a, b.Type), b)
            : Expression.Equal(a, Expression.Convert(b, a.Type));

    private static Expression InternalRoot(DbContext db, Type type, out IQueryable set)
    {
        set = (IQueryable)SetMethod.MakeGenericMethod(type).Invoke(db, null)!;
        return Expression.Call(AccessMarkers.InternalMethod.MakeGenericMethod(type), set.Expression);
    }

    private static Expression RootFiltered(DbContext db, Type type, LambdaExpression predicate, out IQueryable set)
        => Expression.Call(AccessMarkers.FilterMethod.MakeGenericMethod(type), InternalRoot(db, type, out set), Expression.Quote(predicate));

    private static async ValueTask<bool> Exists(DbContext db, Type type, Expression query, bool isAsync, CancellationToken ct)
        => (bool)(await QueryExec.Scalar(db, Expression.Call(AnyMethod.MakeGenericMethod(type), query), typeof(bool), isAsync, ct).ConfigureAwait(false))!;

    /// <summary>Returns whether the stored row with the given key satisfies the predicate. Runs one query.</summary>
    private static ValueTask<bool> StoredRowMatches(DbContext db, IEntityType type, object?[] key, LambdaExpression predicate,
        bool isAsync, CancellationToken ct)
    {
        var q = RootFiltered(db, type.ClrType, predicate, out _);
        q = Expression.Call(WhereMethod.MakeGenericMethod(type.ClrType), q, Expression.Quote(RowEvaluator.KeyPredicate(type, key)));
        return Exists(db, type.ClrType, q, isAsync, ct);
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
