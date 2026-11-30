using System.Diagnostics;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Default mutable implementation of <see cref="IAccessContext"/>.
/// </summary>
public sealed class AccessContext : IAccessContext
{
    private IReadOnlyList<string> _contextKeys = [];

    /// <inheritdoc />
    public AccessSubject? Subject { get; set; }

    /// <summary>
    /// Gets or sets a single active context. When several contexts are active, the getter returns the first one.
    /// </summary>
    public string? ContextKey
    {
        get => _contextKeys.Count > 0 ? _contextKeys[0] : null;
        set => _contextKeys = value is null ? [] : [value];
    }

    /// <summary>
    /// Gets or sets the active context keys. Duplicates are removed.
    /// </summary>
    public IReadOnlyList<string> ContextKeys
    {
        get => _contextKeys;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _contextKeys = value.Distinct(StringComparer.Ordinal).ToList();
        }
    }

    /// <inheritdoc />
    public bool Bypass { get; set; }

    /// <inheritdoc />
    public IReadOnlyList<AccessGrant> Grants { get; private set; } = [];

    /// <summary>
    /// Replaces the loaded grants.
    /// </summary>
    /// <param name="grants">The grants that apply to the current subject and contexts.</param>
    public void SetGrants(IEnumerable<AccessGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        Grants = grants.ToList();
    }

    /// <summary>
    /// Loads the grants of the current subject for the active contexts. Call it once per unit of work, after setting
    /// <see cref="Subject"/> and the context keys.
    /// </summary>
    /// <param name="store">The grant store to read from.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the grants are loaded.</returns>
    public async Task LoadGrantsAsync(IAccessGrantStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Subject is null)
        {
            Grants = [];
            return;
        }

        var start = RowAccessTelemetry.GrantLoadDuration.Enabled ? Stopwatch.GetTimestamp() : 0;
        using var activity = RowAccessTelemetry.Source.StartActivity("rowaccess.grants.load");
        activity?.SetTag("rowaccess.context.count", ContextKeys.Count);
        string? errorType = null;
        try
        {
            Grants = await store.LoadAsync(Subject.GrantKeys(), ContextKeys, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("rowaccess.grants.count", Grants.Count);
            if (RowAccessTelemetry.GrantsLoaded.Enabled)
            {
                RowAccessTelemetry.GrantsLoaded.Record(Grants.Count);
            }
        }
        catch (Exception ex)
        {
            errorType = ex.GetType().FullName;
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.SetTag(RowAccessTelemetry.ErrorTypeTag, errorType);
            throw;
        }
        finally
        {
            if (start != 0)
            {
                var elapsed = RowAccessTelemetry.ElapsedSeconds(start);
                if (errorType is null)
                {
                    RowAccessTelemetry.GrantLoadDuration.Record(elapsed);
                }
                else
                {
                    RowAccessTelemetry.GrantLoadDuration.Record(elapsed, new KeyValuePair<string, object?>(RowAccessTelemetry.ErrorTypeTag, errorType));
                }
            }
        }
    }
}
