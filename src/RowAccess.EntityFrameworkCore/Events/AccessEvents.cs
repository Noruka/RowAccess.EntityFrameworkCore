namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Events raised while access filters are built.
/// </summary>
/// <remarks>
/// Handlers run synchronously while the query is being built and must be thread-safe.
/// </remarks>
public sealed class AccessEvents
{
    /// <summary>Raised before the filter of an entity is built. Handlers can bypass it or add predicates.</summary>
    public event Action<BeforeAccessFilterArgs>? OnBeforeAccessFilter;

    /// <summary>Raised after the filter of an entity is built, with the decision and the denied columns.</summary>
    public event Action<AfterAccessFilterArgs>? OnAfterAccessFilter;

    internal void RaiseBefore(BeforeAccessFilterArgs args) => OnBeforeAccessFilter?.Invoke(args);

    internal void RaiseAfter(AfterAccessFilterArgs args) => OnAfterAccessFilter?.Invoke(args);
}
