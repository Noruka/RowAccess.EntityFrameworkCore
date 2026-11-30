namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Base type of every exception thrown by RowAccess.
/// </summary>
public class AccessControlException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="AccessControlException"/> class.</summary>
    public AccessControlException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessControlException"/> class with a message.</summary>
    /// <param name="message">The message that describes the error.</param>
    public AccessControlException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AccessControlException"/> class with a message and an inner exception.</summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public AccessControlException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
