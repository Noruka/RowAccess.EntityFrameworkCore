namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Thrown when a protected entity is read without <see cref="AccessQueryableExtensions.ApplyAccessFilter{T}(Microsoft.EntityFrameworkCore.DbSet{T})"/>, or reached through a navigation that has no filter. Queries fail closed.
/// </summary>
public sealed class UnguardedQueryException : AccessControlException
{
    /// <summary>Initializes a new instance of the <see cref="UnguardedQueryException"/> class.</summary>
    public UnguardedQueryException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="UnguardedQueryException"/> class with a message.</summary>
    /// <param name="message">The message that describes the error.</param>
    public UnguardedQueryException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="UnguardedQueryException"/> class with a message and an inner exception.</summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public UnguardedQueryException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
