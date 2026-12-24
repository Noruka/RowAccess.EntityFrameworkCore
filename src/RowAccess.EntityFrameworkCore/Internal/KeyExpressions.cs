using System.Collections;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RowAccess.EntityFrameworkCore;

/// <summary>Reads and compares the key properties of an EF model.</summary>
internal static class KeyExpressions
{
    /// <summary>Compares key values element by element, and arrays (binary keys) by content.</summary>
    public static readonly IEqualityComparer<object?[]> Comparer = EqualityComparer<object?[]>.Create(
        (a, b) => StructuralComparisons.StructuralEqualityComparer.Equals(a, b),
        a => StructuralComparisons.StructuralEqualityComparer.GetHashCode(a));

    /// <summary><c>EF.Property&lt;T&gt;(x, name)</c>, which also reaches shadow properties and fields.</summary>
    public static MethodCallExpression Property(Expression x, IProperty property)
        => Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], x, Expression.Constant(property.Name));
}
