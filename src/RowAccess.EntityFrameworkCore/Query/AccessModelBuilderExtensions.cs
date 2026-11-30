using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Model configuration for RowAccess.
/// </summary>
public static class AccessModelBuilderExtensions
{
    /// <summary>
    /// Maps the <see cref="AccessGrant"/> table used by <see cref="EfAccessGrantStore"/> and <see cref="EfAccessGrantAdmin"/>,
    /// with an index on the subject key.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="table">The table name.</param>
    /// <returns>The same model builder.</returns>
    public static ModelBuilder ApplyRowAccess(this ModelBuilder modelBuilder, string table = "AccessGrants")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        var grant = modelBuilder.Entity<AccessGrant>();
        // Same annotation as ToTable(), without a dependency on the relational package.
        grant.HasAnnotation("Relational:TableName", table);
        grant.HasIndex(g => g.SubjectKey);
        return modelBuilder;
    }
}
