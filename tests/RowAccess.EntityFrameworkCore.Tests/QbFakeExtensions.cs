namespace Microsoft.EntityFrameworkCore.QbFake;

/// <summary>A user type in an EF Core namespace: only EF Core's own assemblies are trusted not to receive whole entities.</summary>
public static class QbFakeExtensions
{
    public static string? Peek(RowAccess.EntityFrameworkCore.Tests.QbEmp? e) => e?.Salary;
}
