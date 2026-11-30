namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The actions RowAccess controls. Each action has its own permission and its own grants.
/// </summary>
public enum AccessAction
{
    /// <summary>Reading rows. Enforced by filtering queries.</summary>
    Read,

    /// <summary>Inserting rows. Enforced in <c>SaveChanges</c> against the new row.</summary>
    Create,

    /// <summary>Updating rows. Enforced in <c>SaveChanges</c> against the stored and the resulting row, and in <c>ExecuteUpdate</c>.</summary>
    Update,

    /// <summary>Deleting rows. Enforced in <c>SaveChanges</c> against the stored row, and in <c>ExecuteDelete</c>.</summary>
    Delete,
}
