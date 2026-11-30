namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The caller whose access is being evaluated: a user or a machine client, with optional roles.
/// </summary>
/// <param name="Id">The subject identifier, for example the <c>sub</c> claim of a user.</param>
/// <param name="Kind">Whether the subject is a user or a machine client.</param>
/// <param name="Roles">Optional roles. Each role is matched against grants stored with the key <c>r:{role}</c>.</param>
public sealed record AccessSubject(string Id, SubjectKind Kind = SubjectKind.User, IReadOnlyList<string>? Roles = null)
{
    /// <summary>
    /// Returns the subject keys used to look up grants: the subject itself (<c>u:{id}</c> or <c>m:{id}</c>)
    /// followed by one <c>r:{role}</c> key per role.
    /// </summary>
    /// <returns>The grant subject keys for this subject.</returns>
    public IReadOnlyList<string> GrantKeys()
    {
        var keys = new List<string> { (Kind == SubjectKind.Machine ? "m:" : "u:") + Id };
        if (Roles is not null)
        {
            keys.AddRange(Roles.Select(r => "r:" + r));
        }

        return keys;
    }
}
