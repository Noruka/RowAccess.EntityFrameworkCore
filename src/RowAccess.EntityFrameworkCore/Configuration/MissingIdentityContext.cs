namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Information passed to a handler registered with <see cref="EntityAccessBuilder{T}.OnMissingIdentity"/>.
/// </summary>
/// <param name="EntityType">The entity being filtered.</param>
/// <param name="Reason">What is missing.</param>
/// <param name="Access">The current access context.</param>
public sealed record MissingIdentityContext(Type EntityType, MissingReason Reason, IAccessContext Access);
