namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Thrown when an operation is not allowed: a denied write, a disallowed <c>IgnoreAccessFilter()</c>, or a misuse of a write filter.
/// </summary>
public sealed class AccessDeniedException : AccessControlException
{
    /// <summary>Initializes a new instance of the <see cref="AccessDeniedException"/> class.</summary>
    public AccessDeniedException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessDeniedException"/> class with a message.</summary>
    /// <param name="message">The message that describes the error.</param>
    public AccessDeniedException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessDeniedException"/> class with a message and an inner exception.</summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public AccessDeniedException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
