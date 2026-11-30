using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Information about a denied write, passed to <see cref="AccessOptions.OnWriteDenied"/> or
/// <see cref="EntityAccessBuilder{T}.OnWriteDenied"/>.
/// </summary>
/// <param name="Entry">The change tracker entry being saved.</param>
/// <param name="Action">The action that was denied.</param>
/// <param name="Reason">A human-readable reason.</param>
/// <param name="Access">The current access context.</param>
public sealed record WriteDeniedContext(EntityEntry Entry, AccessAction Action, string Reason, IAccessContext Access);
