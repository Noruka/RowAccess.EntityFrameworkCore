namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Thrown when a query or write needs an identity or context that is not present and the configured behavior is to throw.
/// </summary>
public sealed class AccessContextMissingException : AccessControlException
{
    /// <summary>Initializes a new instance of the <see cref="AccessContextMissingException"/> class.</summary>
    public AccessContextMissingException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessContextMissingException"/> class with a message.</summary>
    /// <param name="message">The message that describes the error.</param>
    public AccessContextMissingException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessContextMissingException"/> class with a message and an inner exception.</summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public AccessContextMissingException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
