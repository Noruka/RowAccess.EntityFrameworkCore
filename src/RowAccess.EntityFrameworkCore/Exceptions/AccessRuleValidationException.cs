namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Thrown when a grant does not match the access configuration. See <see cref="AccessGrantValidator"/>.
/// </summary>
public sealed class AccessRuleValidationException : AccessControlException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AccessRuleValidationException"/> class.
    /// </summary>
    /// <param name="errors">The validation errors.</param>
    public AccessRuleValidationException(IReadOnlyList<string> errors)
        : base("Invalid grant: " + string.Join(" | ", errors ?? throw new ArgumentNullException(nameof(errors))))
    {
        Errors = errors;
    }

    /// <summary>Gets the validation errors.</summary>
    public IReadOnlyList<string> Errors { get; }
}
