namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Why a <see cref="MissingIdentityContext"/> was raised.
/// </summary>
public enum MissingReason
{
    /// <summary>There is no subject.</summary>
    NoSubject,

    /// <summary>The entity is bound to a context and there is no active context.</summary>
    NoContext,
}
