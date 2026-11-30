namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Thrown when a query uses a denied column in a filter, ordering or join, or materializes a whole entity that has denied columns.
/// </summary>
public sealed class DeniedColumnException : AccessControlException
{
    /// <summary>Initializes a new instance of the <see cref="DeniedColumnException"/> class.</summary>
    public DeniedColumnException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="DeniedColumnException"/> class with a message.</summary>
    /// <param name="message">The message that describes the error.</param>
    public DeniedColumnException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="DeniedColumnException"/> class with a message and an inner exception.</summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public DeniedColumnException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
