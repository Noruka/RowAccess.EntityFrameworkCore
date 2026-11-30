namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Holds a value read through a member access, the way a closure variable is captured. EF Core extracts such values as
/// query parameters.
/// </summary>
internal sealed class Box<T>(T value)
{
    public T Value { get; } = value;
}
