namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Wraps the real context for <c>IgnoreAccessFilter()</c>: no filter applies, but the subject is still visible to events.
/// </summary>
internal sealed class IgnoredAccessContext(IAccessContext inner) : IAccessContext
{
    public AccessSubject? Subject => inner.Subject;

    public string? ContextKey => inner.ContextKey;

    public IReadOnlyList<string> ContextKeys => inner.ContextKeys;

    public bool Bypass => true;

    public IReadOnlyList<AccessGrant> Grants => inner.Grants;
}
