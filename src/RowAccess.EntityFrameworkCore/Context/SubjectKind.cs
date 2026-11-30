namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Identifies what kind of caller an <see cref="AccessSubject"/> represents.
/// </summary>
public enum SubjectKind
{
    /// <summary>An interactive user. Its grant key is <c>u:{id}</c>.</summary>
    User,

    /// <summary>A machine-to-machine client such as a service or background job. Its grant key is <c>m:{id}</c>.</summary>
    Machine,
}
