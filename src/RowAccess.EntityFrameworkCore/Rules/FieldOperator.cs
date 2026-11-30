namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// The closed set of operators available to a <see cref="FieldCondition"/>.
/// </summary>
public enum FieldOperator
{
    /// <summary>Equal to the single value.</summary>
    Eq,

    /// <summary>Not equal to the single value.</summary>
    Ne,

    /// <summary>Equal to any of the values (one or more).</summary>
    In,

    /// <summary>Not equal to any of the values (one or more).</summary>
    NotIn,

    /// <summary>Between the two values, both inclusive.</summary>
    Between,

    /// <summary>Greater than the single value.</summary>
    Gt,

    /// <summary>Greater than or equal to the single value.</summary>
    Ge,

    /// <summary>Less than the single value.</summary>
    Lt,

    /// <summary>Less than or equal to the single value.</summary>
    Le,

    /// <summary>Is <see langword="null"/>. Takes no values.</summary>
    IsNull,

    /// <summary>Is not <see langword="null"/>. Takes no values.</summary>
    IsNotNull,
}
