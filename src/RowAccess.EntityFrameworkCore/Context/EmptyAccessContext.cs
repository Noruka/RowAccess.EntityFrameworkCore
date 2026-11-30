namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// An access context with no subject, no context and no grants. Queries are resolved according to
/// <see cref="AccessOptions.MissingIdentity"/> (denied by default).
/// </summary>
public sealed class EmptyAccessContext : IAccessContext
{
    private EmptyAccessContext()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    public static EmptyAccessContext Instance { get; } = new();

    /// <inheritdoc />
    public AccessSubject? Subject => null;

    /// <inheritdoc />
    public string? ContextKey => null;

    /// <inheritdoc />
    public bool Bypass => false;

    /// <inheritdoc />
    public IReadOnlyList<AccessGrant> Grants => [];
}
